using System.Security.Cryptography;
using System.Text;

namespace UniversalCast.Core.Security;

/// <summary>
/// Per-device ECDSA P-256 identity used to authenticate local signaling and pin trusted peers (US-15).
/// Private keys remain strictly local and are never transmitted or logged.
/// </summary>
public sealed class DeviceIdentity : IDisposable
{
    private readonly ECDsa _key;

    public string DeviceId { get; }
    public string PublicKeySpkiBase64 { get; }
    public string FingerprintHex { get; }
    public string FingerprintPreview => FingerprintHex.Length >= 16 ? FingerprintHex[..16] : FingerprintHex;

    private DeviceIdentity(string deviceId, ECDsa key)
    {
        DeviceId = deviceId;
        _key = key;
        var spki = _key.ExportSubjectPublicKeyInfo();
        PublicKeySpkiBase64 = Convert.ToBase64String(spki);
        FingerprintHex = ComputeFingerprintHex(spki);
    }

    public static DeviceIdentity CreateNew(string? deviceId = null)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var id = string.IsNullOrWhiteSpace(deviceId)
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()
            : deviceId.Trim();
        return new DeviceIdentity(id, key);
    }

    public static DeviceIdentity FromPkcs8Base64(string deviceId, string pkcs8Base64)
    {
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(pkcs8Base64), out _);
        return new DeviceIdentity(deviceId, key);
    }

    public string ExportPkcs8Base64() => Convert.ToBase64String(_key.ExportPkcs8PrivateKey());

    public string SignBase64(byte[] data)
    {
        // RFC 3279 ASN.1 DER matches Java/Android SHA256withECDSA natively!
        var sig = _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return Convert.ToBase64String(sig);
    }

    public string SignUtf8Base64(string text) => SignBase64(Encoding.UTF8.GetBytes(text));

    public static bool VerifySignature(string publicKeySpkiBase64, byte[] data, string signatureBase64)
    {
        try
        {
            var spki = Convert.FromBase64String(publicKeySpkiBase64);
            var sig = Convert.FromBase64String(signatureBase64);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out _);
            // Accept both RFC 3279 DER (Android/Java standard & UniversalCast v0.2.1+) and IEEE P1363 (legacy v0.2.0 Windows)
            if (ecdsa.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                return true;
            return ecdsa.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch
        {
            return false;
        }
    }

    public static bool VerifyUtf8Signature(string publicKeySpkiBase64, string text, string signatureBase64)
        => VerifySignature(publicKeySpkiBase64, Encoding.UTF8.GetBytes(text), signatureBase64);

    public static string ComputeFingerprintHex(byte[] spkiBytes)
        => Convert.ToHexString(SHA256.HashData(spkiBytes)).ToLowerInvariant();

    public static string ComputeFingerprintFromSpkiBase64(string spkiBase64)
        => ComputeFingerprintHex(Convert.FromBase64String(spkiBase64));

    public static string GenerateNonceBase64(int byteLength = 16)
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteLength));

    public static string GenerateBase64UrlToken(int byteLength = 16)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public static byte[] ComputeSha256(string input) => SHA256.HashData(Encoding.UTF8.GetBytes(input));

    public static bool FixedTimeEqualsHex(string hexA, string hexB)
    {
        if (hexA.Length != hexB.Length)
            return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(hexA.ToLowerInvariant()),
            Encoding.ASCII.GetBytes(hexB.ToLowerInvariant()));
    }

    public void Dispose() => _key.Dispose();
}
