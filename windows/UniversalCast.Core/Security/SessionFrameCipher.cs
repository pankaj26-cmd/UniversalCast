using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace UniversalCast.Core.Security;

public sealed record EncryptedVideoFrame(
    uint FrameId,
    int Width,
    int Height,
    byte Flags,
    byte[] Payload);

/// <summary>
/// Cross-platform ephemeral ECDH P-256 -> SHA-256 -> AES-256-GCM frame cipher.
/// Binary wire layout (interoperable byte-for-byte with Android SessionFrameCipher.kt):
/// [0..1]   Magic 'U','E' (0x55, 0x45)
/// [2..5]   FrameId (uint32 LE)
/// [6..7]   Width (uint16 LE)
/// [8..9]   Height (uint16 LE)
/// [10]     Flags (1=JPEG video, 2=Opus audio)
/// [11..22] Nonce (12 bytes random IV)
/// [23..38] Auth Tag (16 bytes GCM tag)
/// [39..]   Ciphertext (AES-256-GCM, AAD = bytes[0..11])
/// </summary>
public sealed class SessionFrameCipher : IDisposable
{
    public const byte Magic0 = 0x55; // 'U'
    public const byte Magic1 = 0x45; // 'E'
    public const int HeaderSize = 11;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int OverheadSize = HeaderSize + NonceSize + TagSize; // 39 bytes
    public const byte FlagJpegVideo = 1;
    public const byte FlagOpusAudio = 2;
    public const byte FlagPcmAudio = 3; // Raw 16-bit LE PCM (Width=sampleRate, Height=channels)
    public const byte FlagVoiceAudio = 4; // Two-way voice mic PCM16 LE (Width=sampleRate, Height=channels)

    private readonly byte[] _key;
    private readonly AesGcm _aesGcm;
    private uint _nextFrameId;

    public SessionFrameCipher(byte[] key32Bytes)
    {
        if (key32Bytes.Length != 32)
            throw new ArgumentException("AES-256-GCM key must be 32 bytes.", nameof(key32Bytes));
        _key = (byte[])key32Bytes.Clone();
        _aesGcm = new AesGcm(_key, TagSize);
    }

    public static (ECDiffieHellman KeyPair, string PublicSpkiBase64) CreateEphemeralKeyPair()
    {
        var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var spki = Convert.ToBase64String(ecdh.ExportSubjectPublicKeyInfo());
        return (ecdh, spki);
    }

    public static SessionFrameCipher DeriveFromEcdh(
        ECDiffieHellman localKeyPair,
        string remotePublicSpkiBase64,
        string challengeNonce)
    {
        using var remote = ECDiffieHellman.Create();
        remote.ImportSubjectPublicKeyInfo(Convert.FromBase64String(remotePublicSpkiBase64), out _);
        var sharedSecret = localKeyPair.DeriveRawSecretAgreement(remote.PublicKey);

        var prefix = Encoding.UTF8.GetBytes("universalcast-aes256gcm-v1");
        var challengeBytes = Encoding.UTF8.GetBytes(challengeNonce);
        var combined = new byte[prefix.Length + sharedSecret.Length + challengeBytes.Length];
        Buffer.BlockCopy(prefix, 0, combined, 0, prefix.Length);
        Buffer.BlockCopy(sharedSecret, 0, combined, prefix.Length, sharedSecret.Length);
        Buffer.BlockCopy(challengeBytes, 0, combined, prefix.Length + sharedSecret.Length, challengeBytes.Length);

        var key = SHA256.HashData(combined);
        CryptographicOperations.ZeroMemory(sharedSecret);
        CryptographicOperations.ZeroMemory(combined);
        return new SessionFrameCipher(key);
    }

    public byte[] EncryptFrame(ReadOnlySpan<byte> payload, int width, int height, byte flags = FlagJpegVideo)
    {
        var frameId = Interlocked.Increment(ref _nextFrameId);
        var output = new byte[OverheadSize + payload.Length];

        output[0] = Magic0;
        output[1] = Magic1;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(2, 4), frameId);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6, 2), (ushort)Math.Clamp(width, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(8, 2), (ushort)Math.Clamp(height, 0, ushort.MaxValue));
        output[10] = flags;

        var nonceSpan = output.AsSpan(HeaderSize, NonceSize);
        RandomNumberGenerator.Fill(nonceSpan);
        var tagSpan = output.AsSpan(HeaderSize + NonceSize, TagSize);
        var cipherSpan = output.AsSpan(OverheadSize, payload.Length);
        var aadSpan = output.AsSpan(0, HeaderSize);

        _aesGcm.Encrypt(nonceSpan, payload, cipherSpan, tagSpan, aadSpan);
        return output;
    }

    public bool TryDecryptFrame(ReadOnlySpan<byte> packet, out EncryptedVideoFrame? frame)
    {
        frame = null;
        if (packet.Length < OverheadSize || packet[0] != Magic0 || packet[1] != Magic1)
            return false;

        var frameId = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(2, 4));
        var width = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(6, 2));
        var height = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(8, 2));
        var flags = packet[10];

        var aadSpan = packet[..HeaderSize];
        var nonceSpan = packet.Slice(HeaderSize, NonceSize);
        var tagSpan = packet.Slice(HeaderSize + NonceSize, TagSize);
        var cipherSpan = packet[OverheadSize..];
        var plaintext = new byte[cipherSpan.Length];

        try
        {
            _aesGcm.Decrypt(nonceSpan, cipherSpan, tagSpan, plaintext, aadSpan);
            frame = new EncryptedVideoFrame(frameId, width, height, flags, plaintext);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_key);
        _aesGcm.Dispose();
    }
}
