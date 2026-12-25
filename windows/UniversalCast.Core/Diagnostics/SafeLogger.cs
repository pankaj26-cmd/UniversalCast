using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace UniversalCast.Core.Diagnostics;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error
}

public sealed record LogEntry(
    DateTimeOffset TimestampUtc,
    LogLevel Level,
    string Category,
    string Message);

/// <summary>
/// Thread-safe local logger that writes redacted entries in memory AND in parallel
/// to a rotating daily log file on disk (never logging codes, tokens, nonces, or screen bytes).
/// </summary>
public sealed partial class SafeLogger : IDisposable
{
    private readonly int _maxEntries;
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private readonly ConcurrentQueue<string> _fileQueue = new();
    private readonly object _fileWriteLock = new();
    private readonly AutoResetEvent _flushSignal = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task? _writerTask;

    public string LogDirectory { get; }
    public string CurrentLogFilePath => Path.Combine(LogDirectory, $"universalcast-{DateTime.UtcNow:yyyy-MM-dd}.log");

    public event Action<LogEntry>? EntryLogged;

    public SafeLogger(int maxEntries = 500, string? logDirectory = null, bool enableFileLogging = true)
    {
        _maxEntries = Math.Max(50, maxEntries);
        LogDirectory = string.IsNullOrWhiteSpace(logDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UniversalCast", "logs")
            : logDirectory;

        if (enableFileLogging)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                _writerTask = Task.Run(() => FileWriterLoop(_cts.Token));
            }
            catch
            {
                // Fall back to memory-only logging safely if filesystem is read-only
            }
        }
    }

    public IReadOnlyList<LogEntry> GetEntries() => _entries.ToArray();

    public void Debug(string category, string message) => Log(LogLevel.Debug, category, message);
    public void Info(string category, string message) => Log(LogLevel.Info, category, message);
    public void Warn(string category, string message) => Log(LogLevel.Warning, category, message);
    public void Error(string category, string message, Exception? ex = null)
    {
        var full = ex is null ? message : $"{message} ({ex.GetType().Name}: {ex.Message})";
        Log(LogLevel.Error, category, full);
    }

    public void Log(LogLevel level, string category, string message)
    {
        var entry = new LogEntry(
            DateTimeOffset.UtcNow,
            level,
            category,
            RedactSecrets(message));

        _entries.Enqueue(entry);
        while (_entries.Count > _maxEntries && _entries.TryDequeue(out _)) { }

        _fileQueue.Enqueue($"[{entry.TimestampUtc:O}] [{entry.Level}] [{entry.Category}] {entry.Message}");
        _flushSignal.Set();

        EntryLogged?.Invoke(entry);
    }

    public void Clear()
    {
        while (_entries.TryDequeue(out _)) { }
    }

    public void FlushPendingToDisk(TimeSpan timeout)
    {
        var batch = new List<string>(32);
        while (_fileQueue.TryDequeue(out var line))
            batch.Add(line);

        lock (_fileWriteLock)
        {
            if (batch.Count == 0)
                return;
            try
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllLines(CurrentLogFilePath, batch);
            }
            catch { }
        }
    }

    private void FileWriterLoop(CancellationToken token)
    {
        var batch = new List<string>(32);
        while (!token.IsCancellationRequested || !_fileQueue.IsEmpty)
        {
            if (_fileQueue.IsEmpty)
            {
                _flushSignal.WaitOne(500);
            }

            while (batch.Count < 128 && _fileQueue.TryDequeue(out var line))
                batch.Add(line);

            if (batch.Count == 0)
                continue;

            lock (_fileWriteLock)
            {
                try
                {
                    Directory.CreateDirectory(LogDirectory);
                    File.AppendAllLines(CurrentLogFilePath, batch);
                }
                catch { }
                finally
                {
                    batch.Clear();
                }
            }
        }
    }

    public static string RedactSecrets(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var redacted = InviteCodeRegex().Replace(input, "[REDACTED-CODE]");
        redacted = TokenParamRegex().Replace(redacted, "$1=[REDACTED]");
        redacted = BearerOrSecretFieldRegex().Replace(redacted, "$1\"[REDACTED]\"");
        redacted = Base64BlobRegex().Replace(redacted, "[REDACTED-BLOB]");
        return redacted;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _flushSignal.Set();
        try { _writerTask?.Wait(1500); } catch { }
        _flushSignal.Dispose();
        _cts.Dispose();
    }

    [GeneratedRegex(@"\b[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}\b", RegexOptions.IgnoreCase)]
    private static partial Regex InviteCodeRegex();

    [GeneratedRegex(@"\b(tok|token|nonce|sig|signature|code|secret|proof)=([^&\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex TokenParamRegex();

    [GeneratedRegex("(\"(?:nonce|token|code|codeProof|signature|secret|privateKey)\"\\s*:\\s*)\"[^\"]+\"", RegexOptions.IgnoreCase)]
    private static partial Regex BearerOrSecretFieldRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9+/=_-]{44,}\b")]
    private static partial Regex Base64BlobRegex();
}
