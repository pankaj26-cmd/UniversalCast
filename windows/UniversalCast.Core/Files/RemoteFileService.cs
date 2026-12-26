using System.Diagnostics;
using UniversalCast.Core.Models;

namespace UniversalCast.Core.Files;

/// <summary>
/// Cross-platform helper for opt-in remote file browsing and opening/playing files
/// with the OS default application on the sender's device.
/// Always gated by AppSettings.AllowRemoteFileAccess (OFF by default).
/// </summary>
public static class RemoteFileService
{
    public const int DefaultMaxEntries = 200;
    public const int TransferChunkBytes = 96 * 1024; // ~128 KB Base64 — safe inside 1 MB WS text frames

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool VerifySha256(string filePath, string? expectedHex)
    {
        if (string.IsNullOrWhiteSpace(expectedHex) || !File.Exists(filePath))
            return false;
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
        return string.Equals(actual, expectedHex.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static string GetReceiveDownloadsDirectory()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(userProfile, "Downloads", "UniversalCast");
        Directory.CreateDirectory(downloads);
        return downloads;
    }

    public static string GetUniqueDestinationPath(string directory, string rawFileName)
    {
        var safeName = Path.GetFileName(rawFileName.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "transferred-file.bin";
        foreach (var ch in Path.GetInvalidFileNameChars())
            safeName = safeName.Replace(ch, '_');

        Directory.CreateDirectory(directory);
        var candidate = Path.Combine(directory, safeName);
        if (!File.Exists(candidate))
            return candidate;

        var stem = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);
        for (var i = 1; i < 10000; i++)
        {
            var next = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(next))
                return next;
        }
        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{ext}");
    }

    public static async Task SendFileAsync(
        string requestedPath,
        Func<RemoteFileTransferStart, Task> sendStart,
        Func<RemoteFileTransferChunk, Task> sendChunk,
        Func<RemoteFileTransferError, Task> sendError,
        CancellationToken cancellationToken = default)
    {
        var transferId = Guid.NewGuid().ToString("N")[..12];
        if (string.IsNullOrWhiteSpace(requestedPath) || requestedPath.Contains('\0'))
        {
            await sendError(new RemoteFileTransferError(transferId, "Invalid file path.")).ConfigureAwait(false);
            return;
        }

        string fullPath;
        try { fullPath = Path.GetFullPath(requestedPath.Trim()); }
        catch (Exception ex)
        {
            await sendError(new RemoteFileTransferError(transferId, $"Invalid path: {ex.Message}")).ConfigureAwait(false);
            return;
        }

        if (!File.Exists(fullPath))
        {
            await sendError(new RemoteFileTransferError(transferId, "File not found on sender device.")).ConfigureAwait(false);
            return;
        }

        try
        {
            var fi = new FileInfo(fullPath);
            var sha256 = await ComputeSha256Async(fullPath, cancellationToken).ConfigureAwait(false);
            await sendStart(new RemoteFileTransferStart(transferId, fi.Name, fi.Length, sha256)).ConfigureAwait(false);

            await using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, TransferChunkBytes, useAsync: true);
            var buffer = new byte[TransferChunkBytes];
            var index = 0;

            if (fi.Length == 0)
            {
                await sendChunk(new RemoteFileTransferChunk(transferId, 0, "", true)).ConfigureAwait(false);
                return;
            }

            long remaining = fi.Length;
            int read;
            while ((read = await fs.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                remaining -= read;
                var isLast = remaining <= 0;
                var b64 = Convert.ToBase64String(buffer, 0, read);
                await sendChunk(new RemoteFileTransferChunk(transferId, index++, b64, isLast)).ConfigureAwait(false);
                if (isLast) break;
            }
        }
        catch (Exception ex)
        {
            await sendError(new RemoteFileTransferError(transferId, $"Transfer failed: {ex.Message}")).ConfigureAwait(false);
        }
    }

    public static RemoteFileListResponse ListDirectory(string? requestedPath, int maxEntries = DefaultMaxEntries)
    {
        var cap = Math.Clamp(maxEntries, 10, 500);
        try
        {
            if (string.IsNullOrWhiteSpace(requestedPath))
                return BuildRootResponse();

            if (requestedPath.Contains('\0'))
                return new RemoteFileListResponse(requestedPath, "", true, "Invalid file path.", []);

            var fullPath = Path.GetFullPath(requestedPath.Trim());
            if (!Directory.Exists(fullPath))
                return new RemoteFileListResponse(fullPath, "", true, "Folder does not exist or cannot be accessed.", []);

            var items = new List<RemoteFileEntry>(Math.Min(cap, 64));
            var di = new DirectoryInfo(fullPath);

            try
            {
                foreach (var dir in di.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (items.Count >= cap) break;
                    if ((dir.Attributes & FileAttributes.System) != 0 && (dir.Attributes & FileAttributes.Hidden) != 0)
                        continue;
                    items.Add(new RemoteFileEntry(dir.Name, dir.FullName, true, 0));
                }
            }
            catch { }

            try
            {
                foreach (var file in di.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (items.Count >= cap) break;
                    items.Add(new RemoteFileEntry(file.Name, file.FullName, false, file.Length));
                }
            }
            catch { }

            var parent = di.Parent?.FullName ?? "";
            return new RemoteFileListResponse(fullPath, parent, true, "", items);
        }
        catch (UnauthorizedAccessException)
        {
            return new RemoteFileListResponse(requestedPath ?? "", "", true, "Permission denied for this folder.", []);
        }
        catch (Exception ex)
        {
            return new RemoteFileListResponse(requestedPath ?? "", "", true, ex.Message, []);
        }
    }

    public static RemoteFileOpenResult OpenFileWithDefaultApp(string? requestedPath, Func<string, bool>? customLauncher = null)
    {
        if (string.IsNullOrWhiteSpace(requestedPath) || requestedPath.Contains('\0'))
            return new RemoteFileOpenResult(false, requestedPath ?? "", "Invalid file path.");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(requestedPath.Trim());
        }
        catch (Exception ex)
        {
            return new RemoteFileOpenResult(false, requestedPath, $"Invalid path: {ex.Message}");
        }

        if (!File.Exists(fullPath))
            return new RemoteFileOpenResult(false, fullPath, "File not found on sender device.");

        try
        {
            if (customLauncher is not null)
            {
                var ok = customLauncher(fullPath);
                return new RemoteFileOpenResult(ok, fullPath, ok ? $"Opened {Path.GetFileName(fullPath)}" : "Failed to launch file.");
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = fullPath,
                UseShellExecute = true
            });
            return new RemoteFileOpenResult(true, fullPath, $"Opened {Path.GetFileName(fullPath)} on sender device.");
        }
        catch (Exception ex)
        {
            return new RemoteFileOpenResult(false, fullPath, $"Could not open file: {ex.Message}");
        }
    }

    private static RemoteFileListResponse BuildRootResponse()
    {
        var roots = new List<RemoteFileEntry>();
        var candidates = new (string Label, Environment.SpecialFolder Folder)[]
        {
            ("Desktop", Environment.SpecialFolder.DesktopDirectory),
            ("Documents", Environment.SpecialFolder.MyDocuments),
            ("Downloads", Environment.SpecialFolder.UserProfile),
            ("Music", Environment.SpecialFolder.MyMusic),
            ("Pictures", Environment.SpecialFolder.MyPictures),
            ("Videos", Environment.SpecialFolder.MyVideos)
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (label, folder) in candidates)
        {
            try
            {
                var path = Environment.GetFolderPath(folder);
                if (label == "Downloads" && !string.IsNullOrWhiteSpace(path))
                    path = Path.Combine(path, "Downloads");

                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path) && seen.Add(path))
                    roots.Add(new RemoteFileEntry(label, path, true, 0));
            }
            catch { }
        }

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.IsReady && seen.Add(drive.RootDirectory.FullName))
                {
                    var label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                        ? drive.Name.TrimEnd('\\')
                        : $"{drive.Name.TrimEnd('\\')} ({drive.VolumeLabel})";
                    roots.Add(new RemoteFileEntry(label, drive.RootDirectory.FullName, true, 0));
                }
            }
        }
        catch { }

        return new RemoteFileListResponse("", "", true, "", roots);
    }
}
