using System.Collections.Concurrent;
using QRCoder;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Models;
using UniversalCast.Core.Security;

namespace UniversalCast.Core.Pairing;

public sealed record QrPairingPayload(
    int Version,
    string DeviceId,
    string DisplayName,
    IReadOnlyList<string> HostAddresses,
    int Port,
    string Token,
    DateTimeOffset ExpiresAtUtc,
    string FingerprintHex,
    string RelayUrl = "",
    string BridgeCode = "");

public sealed record QrValidationResult(
    bool IsValid,
    QrPairingPayload? Payload = null,
    ErrorInfo? Error = null);

/// <summary>
/// Generates, renders, parses, validates, and atomically consumes single-use 2-minute QR pairing codes (US-04).
/// Never embeds permanent reusable credentials or private keys.
/// </summary>
public sealed class QrPairingService
{
    public const string Scheme = "universalcast";
    public const string Host = "pair";
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _issuedTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _consumedTokens = new(StringComparer.Ordinal);
    private readonly object _consumeLock = new();

    public (QrPairingPayload Payload, string Uri) CreatePairingQr(
        DeviceIdentity identity,
        string displayName,
        IReadOnlyList<string> hostAddresses,
        int port,
        TimeSpan? lifetime = null,
        DateTimeOffset? nowUtc = null,
        string? relayUrl = null,
        string? bridgeCode = null)
    {
        var ttl = lifetime ?? DefaultLifetime;
        if (ttl <= TimeSpan.Zero || ttl > TimeSpan.FromMinutes(10))
            ttl = DefaultLifetime;

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var expiresAt = now + ttl;
        var token = DeviceIdentity.GenerateBase64UrlToken(16);
        var expUnix = expiresAt.ToUnixTimeSeconds();

        // Only store token hash in memory as issued token
        var tokenHash = ComputeTokenHash(token);
        _issuedTokens[tokenHash] = expiresAt;
        PruneExpired(now);

        // Keep QR compact & low-density so phone cameras decode instantly off LCD monitors!
        var primaryHost = hostAddresses.FirstOrDefault(h => !string.IsNullOrWhiteSpace(h) && !h.Contains(':'))
            ?? hostAddresses.FirstOrDefault(h => !string.IsNullOrWhiteSpace(h))
            ?? "127.0.0.1";
        var extra = !string.IsNullOrWhiteSpace(relayUrl) && !string.IsNullOrWhiteSpace(bridgeCode)
            ? $"&relay={Uri.EscapeDataString(relayUrl.TrimEnd('/'))}&code={Uri.EscapeDataString(bridgeCode.Trim().ToUpperInvariant().Replace("-", ""))}"
            : string.Empty;
        var uri = $"{Scheme}://{Host}?v=1" +
                  $"&id={Uri.EscapeDataString(identity.DeviceId)}" +
                  $"&name={Uri.EscapeDataString(displayName)}" +
                  $"&hosts={Uri.EscapeDataString(primaryHost)}" +
                  $"&port={port}" +
                  $"&tok={Uri.EscapeDataString(token)}" +
                  $"&exp={expUnix}" +
                  $"&fp={Uri.EscapeDataString(identity.FingerprintPreview)}" +
                  extra;

        var payload = new QrPairingPayload(
            1,
            identity.DeviceId,
            displayName,
            hostAddresses,
            port,
            token,
            expiresAt,
            identity.FingerprintHex,
            relayUrl?.TrimEnd('/') ?? string.Empty,
            bridgeCode?.Trim().ToUpperInvariant().Replace("-", "") ?? string.Empty);

        return (payload, uri);
    }

    public static byte[] RenderQrPng(string qrUri, int pixelsPerModule = 8)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(qrUri, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data);
        return png.GetGraphic(Math.Clamp(pixelsPerModule, 4, 20));
    }

    public static QrValidationResult ParseUri(string rawUri, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(rawUri) ||
            !Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase))
        {
            return new QrValidationResult(false, Error: ErrorCatalog.QrInvalid());
        }

        var query = ParseQuery(uri.Query);
        if (!query.TryGetValue("v", out var versionStr) || versionStr != "1" ||
            !query.TryGetValue("id", out var deviceId) || string.IsNullOrWhiteSpace(deviceId) ||
            !query.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name) ||
            !query.TryGetValue("port", out var portStr) || !int.TryParse(portStr, out var port) || port is < 1 or > 65535 ||
            !query.TryGetValue("tok", out var token) || token.Length < 16 ||
            !query.TryGetValue("exp", out var expStr) || !long.TryParse(expStr, out var expUnix) ||
            !query.TryGetValue("fp", out var fingerprint) || fingerprint.Length < 16)
        {
            return new QrValidationResult(false, Error: ErrorCatalog.QrInvalid());
        }

        var hosts = query.TryGetValue("hosts", out var hostsRaw)
            ? hostsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(expUnix);
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        if (now >= expiresAt)
            return new QrValidationResult(false, Error: ErrorCatalog.QrExpired());

        var relayUrl = query.TryGetValue("relay", out var rRaw) ? rRaw.Trim() : string.Empty;
        var bridgeCode = query.TryGetValue("code", out var cRaw) ? cRaw.Trim().ToUpperInvariant().Replace("-", "") : string.Empty;
        var payload = new QrPairingPayload(1, deviceId, name, hosts, port, token, expiresAt, fingerprint.ToLowerInvariant(), relayUrl, bridgeCode);
        return new QrValidationResult(true, Payload: payload);
    }

    /// <summary>
    /// Validates and atomically consumes a QR token on the receiver side (single-use + expiry check).
    /// </summary>
    public QrValidationResult TryConsumeToken(string token, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(token))
            return new QrValidationResult(false, Error: ErrorCatalog.QrInvalid());

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var hash = ComputeTokenHash(token);

        lock (_consumeLock)
        {
            PruneExpired(now);

            if (_consumedTokens.ContainsKey(hash))
                return new QrValidationResult(false, Error: ErrorCatalog.QrAlreadyUsed());

            if (!_issuedTokens.TryGetValue(hash, out var expiresAt))
                return new QrValidationResult(false, Error: ErrorCatalog.QrInvalid());

            if (now >= expiresAt)
            {
                _issuedTokens.TryRemove(hash, out _);
                return new QrValidationResult(false, Error: ErrorCatalog.QrExpired());
            }

            // Atomically consume so it can never be replayed
            _issuedTokens.TryRemove(hash, out _);
            _consumedTokens[hash] = 0;
            return new QrValidationResult(true);
        }
    }

    public void InvalidateAll()
    {
        lock (_consumeLock)
        {
            _issuedTokens.Clear();
        }
    }

    private void PruneExpired(DateTimeOffset now)
    {
        foreach (var kv in _issuedTokens)
        {
            if (now >= kv.Value)
                _issuedTokens.TryRemove(kv.Key, out _);
        }
    }

    private static string ComputeTokenHash(string token)
        => Convert.ToHexString(DeviceIdentity.ComputeSha256(token)).ToLowerInvariant();

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var trimmed = query.TrimStart('?');
        if (string.IsNullOrEmpty(trimmed))
            return result;

        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx <= 0) continue;
            var key = Uri.UnescapeDataString(pair[..idx]);
            var val = Uri.UnescapeDataString(pair[(idx + 1)..]);
            result[key] = val;
        }
        return result;
    }
}
