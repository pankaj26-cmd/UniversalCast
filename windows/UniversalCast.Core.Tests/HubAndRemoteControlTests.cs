using System.Net;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Files;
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

    [Fact]
    public void RemoteFileService_ListsFoldersFirst_AndBlocksNullBytes()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"uc-files-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "ZFolder"));
        File.WriteAllText(Path.Combine(dir, "alpha.txt"), "hello");
        try
        {
            var listed = RemoteFileService.ListDirectory(dir);
            Assert.True(listed.Allowed);
            Assert.Empty(listed.Error);
            Assert.Equal(2, listed.Items.Count);
            Assert.True(listed.Items[0].IsDirectory);
            Assert.Equal("ZFolder", listed.Items[0].Name);
            Assert.False(listed.Items[1].IsDirectory);
            Assert.Equal("alpha.txt", listed.Items[1].Name);

            var bad = RemoteFileService.ListDirectory(dir + "\0evil");
            Assert.NotEmpty(bad.Error);

            string? launched = null;
            var opened = RemoteFileService.OpenFileWithDefaultApp(Path.Combine(dir, "alpha.txt"), p => { launched = p; return true; });
            Assert.True(opened.Ok);
            Assert.Equal(Path.GetFullPath(Path.Combine(dir, "alpha.txt")), launched);

            var missing = RemoteFileService.OpenFileWithDefaultApp(Path.Combine(dir, "nope.mp4"), _ => true);
            Assert.False(missing.Ok);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task RemoteVolumeAndFiles_GatedBySettingsOverLoopback()
    {
        using var store = new LocalSettingsStore(_tempDbPath);
        using var rxId = DeviceIdentity.CreateNew("srv-rf");
        using var txId = DeviceIdentity.CreateNew("cli-rf");
        using var logger = new SafeLogger(enableFileLogging: false);

        var settings = AppSettings.CreateSafeDefaults("PC") with { AllowRemoteMediaControl = true, AllowRemoteFileAccess = false };
        var actions = new List<string>();
        var listReqs = new List<string>();
        var deniedListTcs = new TaskCompletionSource<RemoteFileListResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deniedOpenTcs = new TaskCompletionSource<RemoteFileOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new LocalSignalingServer(rxId, () => settings, store, new QrPairingService(), new InvitationCodeService(), logger)
        {
            ApprovalHandler = _ => Task.FromResult(new PairingDecision(true, false, "OK"))
        };
        server.RemoteMediaControlRequested += (_, a) => actions.Add(a);
        server.RemoteFileListRequested += (_, p) => listReqs.Add(p);
        server.Start(IPAddress.Loopback, 0);

        await using var client = new LocalSignalingClient(txId, "Phone", logger);
        client.RemoteFileListReceived += r => deniedListTcs.TrySetResult(r);
        client.RemoteFileOpenResultReceived += r => deniedOpenTcs.TrySetResult(r);
        await client.ConnectAsync("127.0.0.1", server.ListeningPort);
        Assert.True((await client.RequestPairingAsync(PairingMethod.Lan)).Approved);

        // Volume actions pass through when media control is ON
        await client.SendRemoteMediaControlAsync("vol_up");
        await client.SendRemoteMediaControlAsync("vol_down");
        await client.SendRemoteMediaControlAsync("mute");
        await Task.Delay(120);
        Assert.Contains("vol_up", actions);
        Assert.Contains("vol_down", actions);
        Assert.Contains("mute", actions);

        // File browse & open blocked when AllowRemoteFileAccess is OFF
        await client.RequestRemoteFileListAsync("");
        await client.RequestRemoteFileOpenAsync("C:\\test.mp4");
        var listResp = await deniedListTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var openResp = await deniedOpenTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(listResp.Allowed);
        Assert.False(openResp.Ok);
        Assert.Empty(listReqs);

        // File browse reaches server once enabled
        settings = settings with { AllowRemoteFileAccess = true };
        await client.RequestRemoteFileListAsync("C:\\Temp");
        await Task.Delay(120);
        Assert.Contains("C:\\Temp", listReqs);
    }

    [Fact]
    public async Task BrowserCastPage_ServedAtRootAndCastPath()
    {
        using var store = new LocalSettingsStore(_tempDbPath);
        using var rxId = DeviceIdentity.CreateNew("web-srv");
        using var logger = new SafeLogger(enableFileLogging: false);
        var settings = AppSettings.CreateSafeDefaults("PC");

        await using var server = new LocalSignalingServer(rxId, () => settings, store, new QrPairingService(), new InvitationCodeService(), logger);
        server.Start(IPAddress.Loopback, 0);

        using var http = new HttpClient();
        var html = await http.GetStringAsync($"http://127.0.0.1:{server.ListeningPort}/cast?code=PVW8-TMVW");
        Assert.Contains("UniversalCast Web Sender", html);
        Assert.Contains("getDisplayMedia", html);
        Assert.Contains("AES-GCM", html);
    }

    [Fact]
    public void SessionFrameCipher_RoundTripsPcmAudioFlag()
    {
        var key = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(key);
        using var cipher = new SessionFrameCipher(key);
        var pcm = new byte[320];
        for (var i = 0; i < pcm.Length; i++) pcm[i] = (byte)(i % 255);

        var encrypted = cipher.EncryptFrame(pcm, 16000, 1, SessionFrameCipher.FlagPcmAudio);
        Assert.True(cipher.TryDecryptFrame(encrypted, out var frame));
        Assert.NotNull(frame);
        Assert.Equal(SessionFrameCipher.FlagPcmAudio, frame!.Flags);
        Assert.Equal(16000, frame.Width);
        Assert.Equal(1, frame.Height);
        Assert.Equal(pcm, frame.Payload);
    }

    [Fact]
    public async Task RemoteFileService_TransfersMultiChunkFileAccurately()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"uc-xfer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var srcPath = Path.Combine(dir, "sample.bin");
            var original = new byte[RemoteFileService.TransferChunkBytes * 2 + 1234];
            System.Security.Cryptography.RandomNumberGenerator.Fill(original);
            await File.WriteAllBytesAsync(srcPath, original);

            RemoteFileTransferStart? started = null;
            using var reassembled = new MemoryStream();
            var chunks = 0;
            var gotLast = false;

            await RemoteFileService.SendFileAsync(
                srcPath,
                st => { started = st; return Task.CompletedTask; },
                ck =>
                {
                    chunks++;
                    var bytes = Convert.FromBase64String(ck.DataBase64);
                    reassembled.Write(bytes, 0, bytes.Length);
                    if (ck.IsLast) gotLast = true;
                    return Task.CompletedTask;
                },
                er => throw new InvalidOperationException(er.Message));

            Assert.NotNull(started);
            Assert.Equal("sample.bin", started!.FileName);
            Assert.Equal(original.Length, started.SizeBytes);
            Assert.True(chunks >= 3);
            Assert.True(gotLast);
            Assert.Equal(original, reassembled.ToArray());

            var unique = RemoteFileService.GetUniqueDestinationPath(dir, "sample.bin");
            Assert.EndsWith("sample (1).bin", unique);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_tempDbPath)) try { File.Delete(_tempDbPath); } catch { }
        if (Directory.Exists(_tempLogDir)) try { Directory.Delete(_tempLogDir, true); } catch { }
    }
}
