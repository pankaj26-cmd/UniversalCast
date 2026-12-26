using UniversalCast.Core.Files;
using UniversalCast.Core.Models;
using UniversalCast.Core.Pairing;
using UniversalCast.Core.Storage;
using UniversalCast.Core.Streaming;
using UniversalCast.Core.Updates;
using UniversalCast.Core.Diagnostics;
using Xunit;

namespace UniversalCast.Core.Tests;

public sealed class V2ComprehensiveTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public V2ComprehensiveTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"uc-v2-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void ChatHistory_IsolatesPerUser_SupportsEmojiSearchEditDelete()
    {
        using var store = new LocalSettingsStore(_dbPath);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        store.SaveChatMessage(new ChatEntry("Alice", "sender", "Hello from Alice 👋", now, false, MessageId: "m1"), "peer-alice", "Alice Phone");
        store.SaveChatMessage(new ChatEntry("Me", "receiver", "Hi Alice! 🔥", now + 10, true, MessageId: "m2"), "peer-alice", "Alice Phone");
        store.SaveChatMessage(new ChatEntry("Bob", "sender", "Secret Bob note", now + 20, false, MessageId: "m3"), "peer-bob", "Bob Tablet");
        store.SaveChatMessage(new ChatEntry("Alice", "sender", "", now + 30, false, AudioBase64: "AAAA", DurationSec: 4, MessageId: "m4"), "peer-alice", "Alice Phone");

        var aliceMsgs = store.GetChatMessages("peer-alice");
        var bobMsgs = store.GetChatMessages("peer-bob");
        Assert.Equal(3, aliceMsgs.Count);
        Assert.Single(bobMsgs);
        Assert.Equal("Secret Bob note", bobMsgs[0].Text);

        var searched = store.GetChatMessages("peer-alice", search: "🔥");
        Assert.Single(searched);
        Assert.Equal("m2", searched[0].MessageId);

        Assert.True(store.EditChatMessage("m1", "Hello Alice edited"));
        Assert.True(store.DeleteChatMessage("m2"));

        var updatedAlice = store.GetChatMessages("peer-alice");
        Assert.Equal("Hello Alice edited", updatedAlice[0].Text);
        Assert.True(updatedAlice[0].IsEdited);
        Assert.True(updatedAlice[1].IsDeleted);
        Assert.Equal("Message deleted", updatedAlice[1].DisplayText);
        Assert.True(updatedAlice[2].IsVoiceNote);

        var convs = store.GetChatConversations();
        Assert.Equal(2, convs.Count);
    }

    [Fact]
    public async Task FileTransfer_ComputesAndVerifiesSha256_DetectsTampering()
    {
        var srcFile = Path.Combine(_tempDir, "sample.bin");
        var payload = new byte[4096];
        new Random(42).NextBytes(payload);
        await File.WriteAllBytesAsync(srcFile, payload);

        var expected = await RemoteFileService.ComputeSha256Async(srcFile);
        Assert.Equal(64, expected.Length);
        Assert.True(RemoteFileService.VerifySha256(srcFile, expected));

        // Tamper one byte -> integrity MUST fail!
        payload[100] ^= 0xFF;
        await File.WriteAllBytesAsync(srcFile, payload);
        Assert.False(RemoteFileService.VerifySha256(srcFile, expected));

        using var store = new LocalSettingsStore(_dbPath);
        store.SaveFileTransfer(new FileTransferRecord(
            "tx1", "Test PC", "Receive", "sample.bin", 4096, expected, true, "Completed (SHA-256 ✓)", srcFile,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        var history = store.GetFileTransfers();
        Assert.Single(history);
        Assert.True(history[0].IntegrityVerified);
        Assert.Contains("SHA-256 ✓", history[0].IntegrityLabel);
    }

    [Fact]
    public void LegacyRailwayUrl_AutoMigratesToVercelP2P()
    {
        using var store = new LocalSettingsStore(_dbPath);
        var legacy = AppSettings.CreateSafeDefaults() with
        {
            PublicShareBaseUrl = AppSettings.LegacyRailwayRelayUrl
        };
        store.SaveSettings(legacy);

        var loaded = store.LoadSettings();
        Assert.Equal("https://universalcast-relay.universalcast-relay.workers.dev", loaded.PublicShareBaseUrl);
        Assert.DoesNotContain("railway.app", loaded.PublicShareBaseUrl, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RemoteFileService_RejectsNullByteAndMissingPaths()
    {
        var badList = RemoteFileService.ListDirectory("C:\\foo\0bar");
        Assert.NotEmpty(badList.Error);
        var badOpen = RemoteFileService.OpenFileWithDefaultApp("C:\\foo\0bar");
        Assert.False(badOpen.Ok);
        var missing = RemoteFileService.OpenFileWithDefaultApp(Path.Combine(_tempDir, "does-not-exist.mp4"));
        Assert.False(missing.Ok);
    }

    [Fact]
    public void Security_InviteCodeSingleUseAndInvalidFormatRejected()
    {
        var svc = new InvitationCodeService();
        var issued = svc.IssueCode(TimeSpan.FromSeconds(120));
        Assert.True(InvitationCodeService.IsValidFormat(issued.DisplayCode));
        Assert.False(InvitationCodeService.IsValidFormat("BAD"));

        var first = svc.VerifyAndConsume(issued.DisplayCode);
        Assert.True(first.IsValid);

        // Replay attack MUST fail!
        var replay = svc.VerifyAndConsume(issued.DisplayCode);
        Assert.False(replay.IsValid);
    }

    [Fact]
    public async Task WebRtcMediaSession_InitializesWithAndWithoutPublicStun()
    {
        var logger = new SafeLogger(logDirectory: Path.Combine(_tempDir, "logs"));
        await using var offlineSession = new WebRtcMediaSession(logger, usePublicStun: false);
        await using var stunSession = new WebRtcMediaSession(logger, usePublicStun: true);
        var offer = await stunSession.CreateOfferSdpJsonAsync();
        Assert.Contains("offer", offer);
    }

    [Fact]
    public void ReleaseVersion_IsV210()
    {
        Assert.Equal("2.3.7", UpdateChecker.CurrentAppVersion);
        Assert.Equal("https://universalcast-relay.universalcast-relay.workers.dev", AppSettings.DefaultPublicRelayUrl);
        Assert.Equal("https://universalcast-p2p.vercel.app", AppSettings.DefaultWebAppUrl);
    }

    [Fact]
    public void SeekInterval_SupportsOnly3_5_10_15_AndDefaultsTo10()
    {
        Assert.Equal(new[] { 3, 5, 10, 15 }, AppSettings.AllowedSeekIntervals);
        Assert.Equal(10, AppSettings.CreateSafeDefaults().SeekIntervalSeconds);
        foreach (var sec in new[] { 3, 5, 10, 15 })
            Assert.Equal(sec, AppSettings.NormalizeSeekInterval(sec));
        Assert.Equal(10, AppSettings.NormalizeSeekInterval(0));
        Assert.Equal(10, AppSettings.NormalizeSeekInterval(42));
    }
}
