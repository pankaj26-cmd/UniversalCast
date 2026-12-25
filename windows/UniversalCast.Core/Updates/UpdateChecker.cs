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
    string StatusMessage = "");

/// <summary>
/// Optional, non-blocking update checker against GitHub Releases (or configured feed).
/// Reports clear, distinct status for UpToDate, UpdateAvailable, NoPublishedRelease (404),
/// PrivateOrUnauthorized (401/403), and Offline/Network error.
/// Never blocks offline LAN casting (US-13).
/// </summary>
public sealed class UpdateChecker
{
    public const string CurrentAppVersion = "0.2.4";
    public const string DefaultFeedUrl = "https://api.github.com/repos/pankaj26-cmd/UniversalCast/releases/latest";

    private readonly HttpClient _http;
    private readonly SafeLogger _logger;

    public UpdateChecker(SafeLogger logger, HttpClient? httpClient = null)
    {
        _logger = logger;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
            _http.DefaultRequestHeaders.UserAgent.ParseAdd($"UniversalCast/{CurrentAppVersion}");
        if (!_http.DefaultRequestHeaders.Accept.Any())
            _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public async Task<UpdateInfo> CheckForUpdateAsync(
        string? feedUrl = null,
        string? currentVersion = null,
        CancellationToken cancellationToken = default)
    {
        var url = string.IsNullOrWhiteSpace(feedUrl) ? DefaultFeedUrl : feedUrl.Trim();
        var current = string.IsNullOrWhiteSpace(currentVersion) ? CurrentAppVersion : currentVersion.Trim();

        try
        {
            using var resp = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateInfo(
                    current, current, "", "", false,
                    UpdateCheckOutcome.NoPublishedRelease,
                    $"Installed v{current}. No public GitHub Release published yet (publish a release tag or make repo public for automatic checks).");
            }
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new UpdateInfo(
                    current, current, "", "", false,
                    UpdateCheckOutcome.PrivateOrUnauthorized,
                    $"Installed v{current}. Update feed returned HTTP {(int)resp.StatusCode} (private repo or rate-limited).");
            }
            if (!resp.IsSuccessStatusCode)
            {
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
            _logger.Debug("Updates", $"Update check skipped ({ex.GetType().Name})");
            return new UpdateInfo(
                current, current, "", "", false,
                UpdateCheckOutcome.OfflineOrError,
                $"Offline — cannot reach update server (installed v{current}). Local LAN casting still works.");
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
                StatusMessage: msg);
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
