using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Pairing;
using UniversalCast.Core.Security;

namespace UniversalCast.Core.Tests;

public class PairingAndSecurityTests
{
    [Fact]
    public void QrPairingService_ValidatesExpiresAndPreventsReplay()
    {
        using var identity = DeviceIdentity.CreateNew("dev-rx");
        var qr = new QrPairingService();
        var now = DateTimeOffset.UtcNow;

        var (payload, uri) = qr.CreatePairingQr(identity, "Receiver PC", ["192.168.1.10"], 48210, TimeSpan.FromMinutes(2), now);
        Assert.StartsWith("universalcast://pair?v=1", uri);
        Assert.DoesNotContain(identity.ExportPkcs8Base64(), uri);

        var parsed = QrPairingService.ParseUri(uri, now.AddSeconds(30));
        Assert.True(parsed.IsValid);
        Assert.Equal(payload.Token, parsed.Payload!.Token);

        var png = QrPairingService.RenderQrPng(uri, 4);
        Assert.True(png.Length > 100);

        // First consumption succeeds
        Assert.True(qr.TryConsumeToken(payload.Token, now.AddSeconds(30)).IsValid);

        // Replay is rejected with distinct QR_CONSUMED error
        var replay = qr.TryConsumeToken(payload.Token, now.AddSeconds(35));
        Assert.False(replay.IsValid);
        Assert.Equal("QR_CONSUMED", replay.Error?.Code);

        // Expired QR URI is rejected
        var expired = QrPairingService.ParseUri(uri, now.AddMinutes(3));
        Assert.False(expired.IsValid);
        Assert.Equal("QR_EXPIRED", expired.Error?.Code);
    }

    [Fact]
    public void InvitationCodeService_EnforcesExpirySingleUseAndRateLimit()
    {
        var service = new InvitationCodeService();
        var now = DateTimeOffset.UtcNow;
        var issue = service.IssueCode(TimeSpan.FromMinutes(2), now);

        Assert.True(InvitationCodeService.IsValidFormat(issue.DisplayCode));

        // 4 wrong guesses allowed, 5th triggers lockout
        for (var i = 0; i < 4; i++)
        {
            var bad = service.VerifyAndConsume("AAAA-BBBB", now.AddSeconds(i));
            Assert.False(bad.IsValid);
            Assert.Equal("INVITE_INVALID", bad.Error?.Code);
        }

        var locked = service.VerifyAndConsume("AAAA-BBBB", now.AddSeconds(5));
        Assert.False(locked.IsValid);
        Assert.Equal("INVITE_RATE_LIMITED", locked.Error?.Code);

        // Even the real code is blocked while locked out
        var duringLock = service.VerifyAndConsume(issue.DisplayCode, now.AddSeconds(10));
        Assert.False(duringLock.IsValid);
        Assert.Equal("INVITE_RATE_LIMITED", duringLock.Error?.Code);

        // After lockout window, valid code works once and cannot be reused
        var afterLock = now.AddSeconds(70);
        Assert.True(service.VerifyAndConsume(issue.DisplayCode, afterLock).IsValid);

        var reuse = service.VerifyAndConsume(issue.DisplayCode, afterLock.AddSeconds(1));
        Assert.False(reuse.IsValid);
        Assert.Equal("INVITE_CONSUMED", reuse.Error?.Code);
    }

    [Fact]
    public void InvitationCodeService_RejectsExpiredCode()
    {
        var service = new InvitationCodeService();
        var now = DateTimeOffset.UtcNow;
        var issue = service.IssueCode(TimeSpan.FromMinutes(1), now);

        var expired = service.VerifyAndConsume(issue.DisplayCode, now.AddMinutes(2));
        Assert.False(expired.IsValid);
        Assert.Equal("INVITE_EXPIRED", expired.Error?.Code);
    }

    [Fact]
    public void DeviceIdentity_SignsAndVerifiesEcdsaChallenge()
    {
        using var alice = DeviceIdentity.CreateNew();
        using var bob = DeviceIdentity.CreateNew();
        var challenge = DeviceIdentity.GenerateNonceBase64(24);
        var signature = alice.SignUtf8Base64(challenge);

        Assert.True(DeviceIdentity.VerifyUtf8Signature(alice.PublicKeySpkiBase64, challenge, signature));
        Assert.False(DeviceIdentity.VerifyUtf8Signature(bob.PublicKeySpkiBase64, challenge, signature));
        Assert.False(DeviceIdentity.VerifyUtf8Signature(alice.PublicKeySpkiBase64, challenge + "x", signature));

        // Verify DER signature starts with ASN.1 SEQUENCE tag (0x30) — required for Android SHA256withECDSA!
        var derBytes = Convert.FromBase64String(signature);
        Assert.Equal(0x30, derBytes[0]);

        // Also confirm legacy IEEE P1363 signatures remain accepted during transitions
        using var tmp = System.Security.Cryptography.ECDsa.Create();
        tmp.ImportPkcs8PrivateKey(Convert.FromBase64String(alice.ExportPkcs8Base64()), out _);
        var p1363Sig = Convert.ToBase64String(tmp.SignData(
            System.Text.Encoding.UTF8.GetBytes(challenge),
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        Assert.True(DeviceIdentity.VerifyUtf8Signature(alice.PublicKeySpkiBase64, challenge, p1363Sig));
    }

    [Fact]
    public void ReplayGuard_RejectsDuplicateNonces()
    {
        var guard = new ReplayGuard(TimeSpan.FromMinutes(2));
        var now = DateTimeOffset.UtcNow;

        Assert.True(guard.TryAccept("nonce-1", now));
        Assert.False(guard.TryAccept("nonce-1", now.AddSeconds(1)));
        Assert.True(guard.TryAccept("nonce-2", now.AddSeconds(1)));
        Assert.False(guard.TryAccept("", now));
    }

    [Fact]
    public void SafeLogger_RedactsCodesTokensAndJsonSecrets()
    {
        var logger = new SafeLogger();
        logger.Info("Pairing", "Attempted code ABCD-EFGH and tok=superSecretToken123456 {\"nonce\":\"abcdef123456\"}");

        var entries = logger.GetEntries();
        Assert.Single(entries);
        var msg = entries[0].Message;
        Assert.DoesNotContain("ABCD-EFGH", msg);
        Assert.DoesNotContain("superSecretToken123456", msg);
        Assert.DoesNotContain("abcdef123456", msg);
        Assert.Contains("[REDACTED-CODE]", msg);
    }
}
