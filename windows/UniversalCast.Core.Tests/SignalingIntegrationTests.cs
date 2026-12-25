using System.Net;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Models;
using UniversalCast.Core.Pairing;
using UniversalCast.Core.Security;
using UniversalCast.Core.Signaling;
using UniversalCast.Core.Storage;

namespace UniversalCast.Core.Tests;

public class SignalingIntegrationTests : IDisposable
{
    private readonly string _tempDbPath = Path.Combine(Path.GetTempPath(), $"uc-sig-{Guid.NewGuid():N}.db");

    [Fact]
    public async Task QrPairing_ApprovedSessionStartsOfflineOverLoopback()
    {
        using var store = new LocalSettingsStore(_tempDbPath);
        using var rxId = DeviceIdentity.CreateNew("rx-pc");
        using var txId = DeviceIdentity.CreateNew("tx-phone");
        var logger = new SafeLogger();
        var qr = new QrPairingService();
        var invite = new InvitationCodeService();

        var settings = AppSettings.CreateSafeDefaults("Receiver-PC");
        await using var server = new LocalSignalingServer(rxId, () => settings, store, qr, invite, logger)
        {
            ApprovalHandler = _ => Task.FromResult(new PairingDecision(true, RememberAsTrusted: true, "OK"))
        };
        server.Start(IPAddress.Loopback, 0);

        var (payload, _) = qr.CreatePairingQr(rxId, "Receiver-PC", ["127.0.0.1"], server.ListeningPort);

        var sessionStartedTcs = new TaskCompletionSource<StreamConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.SessionStartRequested += (_, cfg) => sessionStartedTcs.TrySetResult(cfg);

        await using var client = new LocalSignalingClient(txId, "Sender-Phone", logger);
        var hello = await client.ConnectAsync("127.0.0.1", server.ListeningPort);
        Assert.Equal("rx-pc", hello.DeviceId);

        var decision = await client.RequestPairingAsync(PairingMethod.QrCode, qrToken: payload.Token);
        Assert.True(decision.Approved);
        Assert.NotNull(store.GetTrustedDevice("tx-phone"));

        var ready = await client.StartSessionAsync(StreamConfig.Baseline720p);
        Assert.True(ready);

        var receivedConfig = await sessionStartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1280, receivedConfig.Width);
        Assert.Equal(720, receivedConfig.Height);
    }

    [Fact]
    public async Task UnauthenticatedSessionStart_AndRejectedPairing_AreBlocked()
    {
        using var store = new LocalSettingsStore(_tempDbPath);
        using var rxId = DeviceIdentity.CreateNew("rx-pc");
        using var txId = DeviceIdentity.CreateNew("tx-unknown");
        var logger = new SafeLogger();

        var settings = AppSettings.CreateSafeDefaults("Receiver-PC");
        await using var server = new LocalSignalingServer(rxId, () => settings, store, new QrPairingService(), new InvitationCodeService(), logger)
        {
            ApprovalHandler = _ => Task.FromResult(new PairingDecision(false, false, "Unknown device"))
        };
        server.Start(IPAddress.Loopback, 0);

        await using var client = new LocalSignalingClient(txId, "Stranger", logger);
        await client.ConnectAsync("127.0.0.1", server.ListeningPort);

        // Attempting to start streaming BEFORE pairing must be rejected
        var unauthorized = await client.StartSessionAsync(StreamConfig.Baseline720p);
        Assert.False(unauthorized);

        // Rejected pairing does NOT establish trust
        var decision = await client.RequestPairingAsync(PairingMethod.Lan);
        Assert.False(decision.Approved);
        Assert.Null(store.GetTrustedDevice("tx-unknown"));
    }

    [Fact]
    public async Task MalformedJson_TriggersErrorWithoutCrashingServer()
    {
        using var store = new LocalSettingsStore(_tempDbPath);
        using var rxId = DeviceIdentity.CreateNew("rx-pc");
        using var txId = DeviceIdentity.CreateNew("tx-bad");
        var logger = new SafeLogger();
        var alertTcs = new TaskCompletionSource<ErrorInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

        var settings = AppSettings.CreateSafeDefaults("Receiver-PC");
        await using var server = new LocalSignalingServer(rxId, () => settings, store, new QrPairingService(), new InvitationCodeService(), logger);
        server.SecurityAlert += err => alertTcs.TrySetResult(err);
        server.Start(IPAddress.Loopback, 0);

        await using var client = new LocalSignalingClient(txId, "BadPeer", logger);
        await client.ConnectAsync("127.0.0.1", server.ListeningPort);
        await client.SendRawFrameAsync("{not-valid-json");

        var alert = await alertTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("SIGNALING_MALFORMED", alert.Code);
        Assert.True(server.IsRunning);
    }

    [Fact]
    public async Task ReusedQrToken_OverSignaling_IsRejected()
    {
        using var store = new LocalSettingsStore(_tempDbPath);
        using var rxId = DeviceIdentity.CreateNew("rx-pc");
        using var tx1 = DeviceIdentity.CreateNew("tx-1");
        using var tx2 = DeviceIdentity.CreateNew("tx-2");
        var logger = new SafeLogger();
        var qr = new QrPairingService();

        var settings = AppSettings.CreateSafeDefaults("Receiver-PC");
        await using var server = new LocalSignalingServer(rxId, () => settings, store, qr, new InvitationCodeService(), logger)
        {
            ApprovalHandler = _ => Task.FromResult(new PairingDecision(true, false, "OK"))
        };
        server.Start(IPAddress.Loopback, 0);

        var (payload, _) = qr.CreatePairingQr(rxId, "Receiver-PC", ["127.0.0.1"], server.ListeningPort);

        await using var client1 = new LocalSignalingClient(tx1, "Phone-1", logger);
        await client1.ConnectAsync("127.0.0.1", server.ListeningPort);
        Assert.True((await client1.RequestPairingAsync(PairingMethod.QrCode, qrToken: payload.Token)).Approved);

        await using var client2 = new LocalSignalingClient(tx2, "Phone-2", logger);
        await client2.ConnectAsync("127.0.0.1", server.ListeningPort);
        var replay = await client2.RequestPairingAsync(PairingMethod.QrCode, qrToken: payload.Token);
        Assert.False(replay.Approved);
        Assert.Equal("QR_CONSUMED", replay.Error?.Code);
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
