using System.Text.Json;
using UniversalCast.Core.Diagnostics;

namespace UniversalCast.Core.Updates;

public sealed record UpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string ReleaseNotes,
    bool IsUpdateAvailable);

/// <summary>
/// Optional, non-blocking update checker against GitHub Releases (or configured feed).
/// Checks silently on launch and periodically; keeps notifying until latest version is installed.
/// Never blocks offline LAN casting or fails when internet is unavailable (US-13).
/// </summary>
public sealed class UpdateChecker
{
    public const string CurrentAppVersion = "0.2.2";
    public const string DefaultFeedUrl = "https://api.github.com/repos/pankaj26-cmd/UniversalCast/releases/latest";

    private readonly HttpClient _http;
    private readonly SafeLogger _logger;

    public UpdateChecker(SafeLogger logger, HttpClient? httpClient = null)
    {
        _logger = logger;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
            _http.DefaultRequestHeaders.UserAgent.ParseAdd($"UniversalCast/{CurrentAppVersion}");
    }

    public async Task<UpdateInfo?> CheckForUpdateAsync(
        string? feedUrl = null,
        string? currentVersion = null,
        CancellationToken cancellationToken = default)
    {
        var url = string.IsNullOrWhiteSpace(feedUrl) ? DefaultFeedUrl : feedUrl.Trim();
        var current = string.IsNullOrWhiteSpace(currentVersion) ? CurrentAppVersion : currentVersion.Trim();

        try
        {
            using var resp = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseReleaseJson(json, current);
        }
        catch (Exception ex)
        {
            // Offline LAN or rate-limited — stay silent and never disrupt casting
            _logger.Debug("Updates", $"Update check skipped ({ex.GetType().Name})");
            return null;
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
            return new UpdateInfo(
                CurrentVersion: current.ToString(),
                LatestVersion: latest.ToString(),
                ReleaseUrl: url,
                ReleaseNotes: body,
                IsUpdateAvailable: isNewer);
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
