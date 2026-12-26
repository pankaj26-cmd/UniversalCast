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
