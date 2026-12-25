using System.Text;
using UniversalCast.Core.Security;

namespace UniversalCast.Core.Tests;

public class CrossPlatformCryptoCheckTests
{
    [Fact]
    public void SessionFrameCipher_ProducesExactRfcCompatibleWireFormat()
    {
        var (txKey, txPub) = SessionFrameCipher.CreateEphemeralKeyPair();
        var (rxKey, rxPub) = SessionFrameCipher.CreateEphemeralKeyPair();
        using (txKey)
        using (rxKey)
        {
            const string challenge = "test-challenge-nonce-1234";
            using var tx = SessionFrameCipher.DeriveFromEcdh(txKey, rxPub, challenge);
            using var rx = SessionFrameCipher.DeriveFromEcdh(rxKey, txPub, challenge);

            // Large 120 KB JPEG-sized payload (> 65535 bytes!)
            var large = new byte[120_000];
            Random.Shared.NextBytes(large);
            var wire = tx.EncryptFrame(large, 1280, 720);

            Assert.Equal(SessionFrameCipher.Magic0, wire[0]);
            Assert.Equal(SessionFrameCipher.Magic1, wire[1]);
            Assert.Equal(SessionFrameCipher.OverheadSize + large.Length, wire.Length);
            Assert.True(rx.TryDecryptFrame(wire, out var outFrame));
            Assert.Equal(large, outFrame!.Payload);
            Assert.Equal(1280, outFrame.Width);
            Assert.Equal(720, outFrame.Height);
        }
    }
}
