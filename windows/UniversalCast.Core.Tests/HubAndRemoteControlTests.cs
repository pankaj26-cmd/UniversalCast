using System.Net;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Models;
using UniversalCast.Core.Pairing;
using UniversalCast.Core.Security;
using UniversalCast.Core.Signaling;
using UniversalCast.Core.Storage;

namespace UniversalCast.Core.Tests;

public class HubAndRemoteControlTests : IDisposable
{
    private readonly string _tempDbPath = Path.Combine(Path.GetTempPath(), $"uc-hub-{Guid.NewGuid():N}.db");
    private readonly string _tempLogDir = Path.Combine(Path.GetTempPath(), $"uc-logs-{Guid.NewGuid():N}");

    [Fact]
    public void SafeLogger_WritesRedactedEntriesToParallelDailyFile()
    {
        using var logger = new SafeLogger(logDirectory: _tempLogDir, enableFileLogging: true);
        logger.Info("Pairing", "User entered ABCD-EFGH and tok=mySecretToken999");
        logger.FlushPendingToDisk(TimeSpan.FromSeconds(2));

        Assert.True(File.Exists(logger.CurrentLogFilePath));
        var contents = File.ReadAllText(logger.CurrentLogFilePath);
        Assert.DoesNotContain("ABCD-EFGH", contents);
        Assert.DoesNotContain("mySecretToken999", contents);
        Assert.Contains("[REDACTED-CODE]", contents);
    }

    [Fact]
    public async Task RemoteMediaControl_BlockedWhenDisabled_AllowedWhenEnabled()
    {
        using var store = new LocalSettingsStore(_tempDbPath);
        using var rxId = DeviceIdentity.CreateNew("rx-ctrl");
        using var txId = DeviceIdentity.CreateNew("tx-ctrl");
        using var logger = new SafeLogger(enableFileLogging: false);

        var settings = AppSettings.CreateSafeDefaults("Receiver-PC") with { AllowRemoteMediaControl = false };
        var receivedActions = new List<string>();
        var alertTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new LocalSignalingServer(rxId, () => settings, store, new QrPairingService(), new InvitationCodeService(), logger)
        {
            ApprovalHandler = _ => Task.FromResult(new PairingDecision(true, false, "OK"))
        };
        server.RemoteMediaControlRequested += (_, action) => receivedActions.Add(action);
        server.Start(IPAddress.Loopback, 0);

        await using var client = new LocalSignalingClient(txId, "Phone", logger);
        client.ErrorReceived += err => alertTcs.TrySetResult(err.Message);
        await client.ConnectAsync("127.0.0.1", server.ListeningPort);
        Assert.True((await client.RequestPairingAsync(PairingMethod.Lan)).Approved);

        // When OFF -> MUST be rejected
        await client.SendRemoteMediaControlAsync("play_pause");
        var errMsg = await alertTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("disabled", errMsg, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(receivedActions);

        // When ON -> MUST execute!
        settings = settings with { AllowRemoteMediaControl = true };
        await client.SendRemoteMediaControlAsync("play_pause");
        await Task.Delay(120);
        Assert.Contains("play_pause", receivedActions);
    }

    [Fact]
    public async Task HubServerMode_AllowsJoiningRoomWhenEnabled()
    {
        using var store = new LocalSettingsStore(_tempDbPath);
        using var rxId = DeviceIdentity.CreateNew("hub-srv");
        using var txId = DeviceIdentity.CreateNew("hub-peer");
        using var logger = new SafeLogger(enableFileLogging: false);

        var settings = AppSettings.CreateSafeDefaults("Hub-PC") with { HubServerModeEnabled = true };
        await using var server = new LocalSignalingServer(rxId, () => settings, store, new QrPairingService(), new InvitationCodeService(), logger);
        server.Start(IPAddress.Loopback, 0);

        await using var client = new LocalSignalingClient(txId, "Remote-Phone", logger);
        await client.ConnectAsync("127.0.0.1", server.ListeningPort);
        await client.JoinHubRoomAsync("team-demo");
        await Task.Delay(100);
        Assert.True(server.IsRunning);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_tempDbPath)) try { File.Delete(_tempDbPath); } catch { }
        if (Directory.Exists(_tempLogDir)) try { Directory.Delete(_tempLogDir, true); } catch { }
    }
}
