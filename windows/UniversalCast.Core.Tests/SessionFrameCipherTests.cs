using System.Net;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Discovery;
using UniversalCast.Core.Models;
using UniversalCast.Core.Pairing;
using UniversalCast.Core.Security;
using UniversalCast.Core.Signaling;
using UniversalCast.Core.Storage;

namespace UniversalCast.Core.Tests;

public class SessionFrameCipherTests : IDisposable
{
    private readonly string _tempDbPath = Path.Combine(Path.GetTempPath(), $"uc-aes-{Guid.NewGuid():N}.db");

    [Fact]
    public void SessionFrameCipher_EcdhDerivesMatchingKeyAndRejectsTampering()
    {
        var (rxKey, rxPub) = SessionFrameCipher.CreateEphemeralKeyPair();
        var (txKey, txPub) = SessionFrameCipher.CreateEphemeralKeyPair();
        using (rxKey)
        using (txKey)
        {
            var challenge = DeviceIdentity.GenerateNonceBase64(24);
            using var rxCipher = SessionFrameCipher.DeriveFromEcdh(rxKey, txPub, challenge);
            using var txCipher = SessionFrameCipher.DeriveFromEcdh(txKey, rxPub, challenge);

            var sample = new byte[12_345];
            Random.Shared.NextBytes(sample);

            var encrypted = txCipher.EncryptFrame(sample, 1280, 720);
            Assert.True(rxCipher.TryDecryptFrame(encrypted, out var frame));
            Assert.NotNull(frame);
            Assert.Equal(1280, frame!.Width);
            Assert.Equal(720, frame.Height);
            Assert.Equal(sample, frame.Payload);

            // Tamper with ciphertext -> GCM auth tag check MUST reject!
            encrypted[^1] ^= 0xFF;
            Assert.False(rxCipher.TryDecryptFrame(encrypted, out _));
        }
    }

    [Fact]
    public async Task InviteCodePairing_StreamsAes256GcmFramesEndToEnd()
    {
        using var store = new LocalSettingsStore(_tempDbPath);
        using var rxId = DeviceIdentity.CreateNew("rx-win");
        using var txId = DeviceIdentity.CreateNew("tx-android");
        var logger = new SafeLogger();
        var invite = new InvitationCodeService();
        var issue = invite.IssueCode(TimeSpan.FromMinutes(2));

        var settings = AppSettings.CreateSafeDefaults("Receiver-Win");
        await using var server = new LocalSignalingServer(rxId, () => settings, store, new QrPairingService(), invite, logger)
        {
            ApprovalHandler = _ => Task.FromResult(new PairingDecision(true, false, "Approved"))
        };

        var receivedFrames = new List<EncryptedVideoFrame>();
        var twoFramesTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.VideoFrameReceived += (_, f) =>
        {
            lock (receivedFrames)
            {
                receivedFrames.Add(f);
                if (receivedFrames.Count >= 2)
                    twoFramesTcs.TrySetResult(true);
            }
        };

        server.Start(IPAddress.Loopback, 0);

        await using var client = new LocalSignalingClient(txId, "Phone-Tx", logger);
        await client.ConnectAsync("127.0.0.1", server.ListeningPort);
        var decision = await client.RequestPairingAsync(PairingMethod.InvitationCode, inviteCode: issue.DisplayCode);
        Assert.True(decision.Approved);
        Assert.True(client.HasFrameCipher);
        Assert.True(await client.StartSessionAsync(StreamConfig.Baseline720p));

        var frameBytes = new byte[18_000];
        Random.Shared.NextBytes(frameBytes);
        Assert.True(await client.SendEncryptedVideoFrameAsync(frameBytes, 960, 540));
        Assert.True(await client.SendEncryptedVideoFrameAsync(frameBytes, 960, 540));

        await twoFramesTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(960, receivedFrames[0].Width);
        Assert.Equal(540, receivedFrames[0].Height);
        Assert.Equal(frameBytes, receivedFrames[0].Payload);
    }

    [Fact]
    public void GetLocalAddresses_PrefersRealLanOverVirtualAdapters()
    {
        var addresses = LanDiscoveryService.GetLocalAddresses();
        if (addresses.Count > 0)
        {
            var first = addresses[0];
            Assert.DoesNotContain("vEthernet", first.InterfaceName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WSL", first.InterfaceName, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_tempDbPath))
        {
            try { File.Delete(_tempDbPath); } catch { }
        }
    }
}
