using System.Security.Cryptography;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Models;
using UniversalCast.Core.Security;

namespace UniversalCast.Core.Pairing;

public sealed record InvitationCodeIssue(
    string DisplayCode,
    DateTimeOffset ExpiresAtUtc);

public sealed record InvitationVerificationResult(
    bool IsValid,
    ErrorInfo? Error = null);

/// <summary>
/// Generates and verifies short-lived, single-use, rate-limited invitation codes (US-05).
/// Stores only the SHA-256 hash of the active code and never logs plaintext codes.
/// </summary>
public sealed class InvitationCodeService
{
    // Crockford Base32 alphabet (omits I, L, O, U for readability)
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(2);
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromSeconds(60);

    private readonly object _lock = new();
    private string? _activeCodeHash;
    private DateTimeOffset _activeExpiryUtc;
    private bool _activeConsumed;
    private readonly List<DateTimeOffset> _failedAttempts = [];
    private DateTimeOffset? _lockoutUntilUtc;
    private readonly HashSet<string> _consumedHashes = new(StringComparer.Ordinal);

    public InvitationCodeIssue IssueCode(TimeSpan? lifetime = null, DateTimeOffset? nowUtc = null)
    {
        var ttl = lifetime ?? DefaultLifetime;
        if (ttl <= TimeSpan.Zero || ttl > TimeSpan.FromMinutes(10))
            ttl = DefaultLifetime;

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var chars = new char[8];
        var bytes = RandomNumberGenerator.GetBytes(8);
        for (var i = 0; i < 8; i++)
            chars[i] = Alphabet[bytes[i] % Alphabet.Length];

        var display = $"{new string(chars, 0, 4)}-{new string(chars, 4, 4)}";
        var normalized = NormalizeCode(display);
        var hash = HashCode(normalized);

        lock (_lock)
        {
            _activeCodeHash = hash;
            _activeExpiryUtc = now + ttl;
            _activeConsumed = false;
        }

        return new InvitationCodeIssue(display, now + ttl);
    }

    public static string NormalizeCode(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var clean = raw.Trim().ToUpperInvariant().Replace("-", "").Replace(" ", "");
        return clean;
    }

    public static bool IsValidFormat(string raw)
    {
        var normalized = NormalizeCode(raw);
        if (normalized.Length != 8)
            return false;

        return normalized.All(c => Alphabet.Contains(c));
    }

    /// <summary>
    /// Verifies and consumes a candidate invitation code with rolling-window rate limiting.
    /// </summary>
    public InvitationVerificationResult VerifyAndConsume(string candidate, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;

        lock (_lock)
        {
            if (_lockoutUntilUtc is { } lockedUntil)
            {
                if (now < lockedUntil)
                    return new InvitationVerificationResult(false, ErrorCatalog.InviteRateLimited(lockedUntil - now));

                _lockoutUntilUtc = null;
                _failedAttempts.Clear();
            }

            if (!IsValidFormat(candidate))
            {
                RecordFailure(now);
                return new InvitationVerificationResult(false, ErrorCatalog.InviteInvalid());
            }

            var candidateHash = HashCode(NormalizeCode(candidate));

            if (_consumedHashes.Contains(candidateHash))
            {
                RecordFailure(now);
                return new InvitationVerificationResult(false, ErrorCatalog.InviteAlreadyUsed());
            }

            if (_activeCodeHash is null)
            {
                RecordFailure(now);
                return new InvitationVerificationResult(false, ErrorCatalog.InviteInvalid());
            }

            if (DeviceIdentity.FixedTimeEqualsHex(candidateHash, _activeCodeHash))
            {
                if (_activeConsumed)
                {
                    RecordFailure(now);
                    return new InvitationVerificationResult(false, ErrorCatalog.InviteAlreadyUsed());
                }

                if (now >= _activeExpiryUtc)
                    return new InvitationVerificationResult(false, ErrorCatalog.InviteExpired());

                _activeConsumed = true;
                _consumedHashes.Add(candidateHash);
                _failedAttempts.Clear();
                return new InvitationVerificationResult(true);
            }

            RecordFailure(now);
            if (_lockoutUntilUtc is { } newLock && now < newLock)
                return new InvitationVerificationResult(false, ErrorCatalog.InviteRateLimited(newLock - now));

            return new InvitationVerificationResult(false, ErrorCatalog.InviteInvalid());
        }
    }

    public void RevokeActive()
    {
        lock (_lock)
        {
            _activeCodeHash = null;
            _activeConsumed = true;
        }
    }

    public TimeSpan? GetRemainingLockout(DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_lock)
        {
            if (_lockoutUntilUtc is { } lockedUntil && now < lockedUntil)
                return lockedUntil - now;
            return null;
        }
    }

    private void RecordFailure(DateTimeOffset now)
    {
        var cutoff = now - LockoutDuration;
        _failedAttempts.RemoveAll(t => t < cutoff);
        _failedAttempts.Add(now);

        if (_failedAttempts.Count >= MaxFailedAttempts)
            _lockoutUntilUtc = now + LockoutDuration;
    }

    private static string HashCode(string normalized)
        => Convert.ToHexString(DeviceIdentity.ComputeSha256($"universalcast-invite-v1:{normalized}")).ToLowerInvariant();
}
