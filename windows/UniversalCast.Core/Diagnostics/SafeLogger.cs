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
/// Local diagnostic logger that redacts pairing codes, QR tokens, nonces,
/// signatures, and secrets so they are never persisted or shown in plaintext (US-05, US-15, US-20).
/// </summary>
public sealed partial class SafeLogger
{
    private readonly int _maxEntries;
    private readonly ConcurrentQueue<LogEntry> _entries = new();

    public event Action<LogEntry>? EntryLogged;

    public SafeLogger(int maxEntries = 500)
    {
        _maxEntries = Math.Max(50, maxEntries);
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
        EntryLogged?.Invoke(entry);
    }

    public void Clear()
    {
        while (_entries.TryDequeue(out _)) { }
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

    // Matches XXXX-XXXX Crockford Base32 invitation codes
    [GeneratedRegex(@"\b[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}\b", RegexOptions.IgnoreCase)]
    private static partial Regex InviteCodeRegex();

    // Matches tok=..., nonce=..., sig=..., code=... query params
    [GeneratedRegex(@"\b(tok|token|nonce|sig|signature|code|secret|proof)=([^&\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex TokenParamRegex();

    // Matches JSON-like "nonce":"...", "token":"...", "code":"...", "publicKeySpki":"..."
    [GeneratedRegex("(\"(?:nonce|token|code|codeProof|signature|secret|privateKey)\"\\s*:\\s*)\"[^\"]+\"", RegexOptions.IgnoreCase)]
    private static partial Regex BearerOrSecretFieldRegex();

    // Matches long opaque base64 blobs (>= 44 chars) that may carry keys/signatures
    [GeneratedRegex(@"\b[A-Za-z0-9+/=_-]{44,}\b")]
    private static partial Regex Base64BlobRegex();
}
