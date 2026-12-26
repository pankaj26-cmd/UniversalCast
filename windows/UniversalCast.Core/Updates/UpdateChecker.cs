using System.Diagnostics;
using System.Net;
using System.Text.Json;
using UniversalCast.Core.Diagnostics;

namespace UniversalCast.Core.Updates;

public enum UpdateCheckOutcome
{
    UpToDate,
    UpdateAvailable,
    NoPublishedRelease,
    PrivateOrUnauthorized,
    OfflineOrError
}

public sealed record UpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string ReleaseNotes,
    bool IsUpdateAvailable,
    UpdateCheckOutcome Outcome = UpdateCheckOutcome.UpToDate,
    string StatusMessage = "",
    string WindowsAssetUrl = "",
    string AndroidAssetUrl = "");

/// <summary>
/// Optional, non-blocking update checker & in-app downloader against GitHub Releases.
/// Downloads the Windows EXE asset directly with progress and replaces the running EXE automatically.
/// Never blocks offline LAN casting (US-13).
/// </summary>
public sealed class UpdateChecker
{
    public const string CurrentAppVersion = "1.4.0";
    public const string DefaultFeedUrl = "https://api.github.com/repos/pankaj26-cmd/UniversalCast/releases/latest";
    public const string HtmlLatestReleaseUrl = "https://github.com/pankaj26-cmd/UniversalCast/releases/latest";
    public const string RepoReleasesDownloadBase = "https://github.com/pankaj26-cmd/UniversalCast/releases/download";

    private readonly HttpClient _http;
    private readonly HttpClient _checkHttp;
    private readonly SafeLogger _logger;

    public UpdateChecker(SafeLogger logger, HttpClient? httpClient = null)
    {
        _logger = logger;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        _checkHttp = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        foreach (var c in new[] { _http, _checkHttp })
        {
            if (!c.DefaultRequestHeaders.UserAgent.Any())
                c.DefaultRequestHeaders.UserAgent.ParseAdd($"UniversalCast/{CurrentAppVersion}");
            c.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        }
        if (!_http.DefaultRequestHeaders.Accept.Any())
            _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        if (!_checkHttp.DefaultRequestHeaders.Accept.Any())
            _checkHttp.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public async Task<UpdateInfo> CheckForUpdateAsync(
        string? feedUrl = null,
        string? currentVersion = null,
        CancellationToken cancellationToken = default)
    {
        var isDefaultFeed = string.IsNullOrWhiteSpace(feedUrl);
        var url = isDefaultFeed ? DefaultFeedUrl : feedUrl!.Trim();
        var current = string.IsNullOrWhiteSpace(currentVersion) ? CurrentAppVersion : currentVersion.Trim();

        try
        {
            using var resp = await _checkHttp.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateInfo(
                    current, current, "", "", false,
                    UpdateCheckOutcome.NoPublishedRelease,
                    $"Installed v{current}. No public GitHub Release published yet.");
            }
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                if (isDefaultFeed)
                {
                    var fallback = await TryFallbackViaHtmlRedirectAsync(current, cancellationToken).ConfigureAwait(false);
                    if (fallback is not null) return fallback;
                }
                return new UpdateInfo(
                    current, current, "", "", false,
                    UpdateCheckOutcome.PrivateOrUnauthorized,
                    $"Installed v{current}. Update feed rate-limited/denied (HTTP {(int)resp.StatusCode}). Try again shortly.");
            }
            if (!resp.IsSuccessStatusCode)
            {
                if (isDefaultFeed)
                {
                    var fallback = await TryFallbackViaHtmlRedirectAsync(current, cancellationToken).ConfigureAwait(false);
                    if (fallback is not null) return fallback;
                }
                return new UpdateInfo(
                    current, current, "", "", false,
                    UpdateCheckOutcome.OfflineOrError,
                    $"Installed v{current}. Update server returned HTTP {(int)resp.StatusCode}.");
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseReleaseJson(json, current) ?? new UpdateInfo(
                current, current, "", "", false,
                UpdateCheckOutcome.OfflineOrError,
                $"Installed v{current}. Could not parse release feed response.");
        }
        catch (Exception ex)
        {
            if (isDefaultFeed)
            {
                var fallback = await TryFallbackViaHtmlRedirectAsync(current, cancellationToken).ConfigureAwait(false);
                if (fallback is not null) return fallback;
            }
            _logger.Debug("Updates", $"Update check skipped ({ex.GetType().Name})");
            return new UpdateInfo(
                current, current, "", "", false,
                UpdateCheckOutcome.OfflineOrError,
                $"Offline — cannot reach update server (installed v{current}). Local LAN casting still works.");
        }
    }

    private async Task<UpdateInfo?> TryFallbackViaHtmlRedirectAsync(string current, CancellationToken token)
    {
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"UniversalCast/{CurrentAppVersion}");
            using var resp = await client.GetAsync(HtmlLatestReleaseUrl, token).ConfigureAwait(false);
            var loc = resp.Headers.Location?.ToString() ?? "";
            var idx = loc.LastIndexOf("/tag/", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;

            var tag = loc[(idx + 5)..].Trim().Trim('/');
            var latest = NormalizeVersion(tag);
            var cur = NormalizeVersion(current);
            if (latest is null || cur is null) return null;

            var isNewer = latest > cur;
            var exeUrl = $"{RepoReleasesDownloadBase}/{tag}/UniversalCast-{tag}-win-x64.exe";
            var apkUrl = $"{RepoReleasesDownloadBase}/{tag}/UniversalCast-{tag}-android-release.apk";
            var hasExe = isNewer && await UrlExistsAsync(client, exeUrl, token).ConfigureAwait(false);

            return new UpdateInfo(
                CurrentVersion: cur.ToString(),
                LatestVersion: latest.ToString(),
                ReleaseUrl: loc,
                ReleaseNotes: "",
                IsUpdateAvailable: isNewer,
                Outcome: isNewer ? UpdateCheckOutcome.UpdateAvailable : UpdateCheckOutcome.UpToDate,
                StatusMessage: isNewer
                    ? $"Update available: v{latest} (installed: v{cur})."
                    : $"You are up to date (v{cur}).",
                WindowsAssetUrl: hasExe ? exeUrl : "",
                AndroidAssetUrl: isNewer ? apkUrl : "");
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> UrlExistsAsync(HttpClient client, string url, CancellationToken token)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await client.SendAsync(req, token).ConfigureAwait(false);
            return (int)resp.StatusCode is >= 200 and < 400;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> DownloadFileWithProgressAsync(
        string downloadUrl,
        string targetPath,
        Action<int>? onProgressPercent = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(downloadUrl))
            return null;

        try
        {
            using var resp = await _http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var total = resp.Content.Headers.ContentLength ?? -1L;
            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            await using var src = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var dst = File.Create(targetPath);
            var buffer = new byte[64 * 1024];
            long readTotal = 0;
            var lastPct = -1;
            int read;

            while ((read = await src.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                readTotal += read;
                if (total > 0)
                {
                    var pct = (int)Math.Clamp(readTotal * 100L / total, 0, 100);
                    if (pct != lastPct)
                    {
                        lastPct = pct;
                        onProgressPercent?.Invoke(pct);
                    }
                }
            }

            onProgressPercent?.Invoke(100);
            return targetPath;
        }
        catch (Exception ex)
        {
            _logger.Error("Updates", "In-app update download failed", ex);
            return null;
        }
    }

    /// <summary>
    /// Launches a short detached updater script that waits for the current EXE to close,
    /// replaces it with the downloaded EXE, and relaunches the updated version.
    /// </summary>
    public static bool LaunchSelfUpdate(string downloadedExePath)
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(downloadedExePath))
            return false;

        try
        {
            var pid = Environment.ProcessId;
            var scriptPath = Path.Combine(Path.GetTempPath(), $"uc-apply-update-{pid}.ps1");
            var script = $"""
                $ErrorActionPreference = 'SilentlyContinue'
                Wait-Process -Id {pid} -Timeout 15
                Start-Sleep -Milliseconds 400
                Copy-Item -Path '{downloadedExePath.Replace("'", "''")}' -Destination '{currentExe.Replace("'", "''")}' -Force
                Start-Process -FilePath '{currentExe.Replace("'", "''")}'
                Remove-Item -Path '{downloadedExePath.Replace("'", "''")}' -Force
                Remove-Item -Path $MyInvocation.MyCommand.Path -Force
                """;
            File.WriteAllText(scriptPath, script);

            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static UpdateInfo? ParseReleaseJson(string json, string currentVersion = CurrentAppVersion)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("tag_name", out var tagEl) || tagEl.ValueKind != JsonValueKind.String)
                return null;

            var rawTag = tagEl.GetString() ?? "";
            var latest = NormalizeVersion(rawTag);
            var current = NormalizeVersion(currentVersion);
            if (latest is null || current is null)
                return null;

            var url = root.TryGetProperty("html_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                ? urlEl.GetString() ?? ""
                : "";
            var body = root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String
                ? (bodyEl.GetString() ?? "").Trim()
                : "";
            if (body.Length > 240)
                body = body[..240] + "...";

            var winAsset = "";
            var androidAsset = "";
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var dl = asset.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() ?? "" : "";
                    if (string.IsNullOrEmpty(dl)) continue;
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) winAsset = dl;
                    else if (name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) androidAsset = dl;
                }
            }

            var isNewer = latest > current;
            var outcome = isNewer ? UpdateCheckOutcome.UpdateAvailable : UpdateCheckOutcome.UpToDate;
            var msg = isNewer
                ? $"Update available: v{latest} (installed: v{current})."
                : $"You are up to date (v{current}).";
            return new UpdateInfo(
                CurrentVersion: current.ToString(),
                LatestVersion: latest.ToString(),
                ReleaseUrl: url,
                ReleaseNotes: body,
                IsUpdateAvailable: isNewer,
                Outcome: outcome,
                StatusMessage: msg,
                WindowsAssetUrl: winAsset,
                AndroidAssetUrl: androidAsset);
        }
        catch
        {
            return null;
        }
    }

    public static Version? NormalizeVersion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var clean = raw.Trim().TrimStart('v', 'V');
        var dashIdx = clean.IndexOf('-');
        if (dashIdx > 0) clean = clean[..dashIdx];
        if (!clean.Contains('.')) clean += ".0";
        return Version.TryParse(clean, out var parsed) ? parsed : null;
    }
}
