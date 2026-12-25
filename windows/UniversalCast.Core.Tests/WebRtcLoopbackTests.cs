using System.Net;
using System.Text.Json;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Models;
using UniversalCast.Core.Pairing;
using UniversalCast.Core.Security;
using UniversalCast.Core.Signaling;
using UniversalCast.Core.Storage;
using UniversalCast.Core.Streaming;

namespace UniversalCast.Core.Tests;

public class WebRtcLoopbackTests : IDisposable
{
    private readonly string _tempDbPath = Path.Combine(Path.GetTempPath(), $"uc-rtc-{Guid.NewGuid():N}.db");

    [Fact]
    public void FramePacketCodec_ChunksAndReassemblesLargeFrames()
    {
        var payload = new byte[55_000];
        Random.Shared.NextBytes(payload);

        var chunks = FramePacketCodec.ChunkFrame(42, 1280, 720, ReassembledFrame.FlagJpegVideo, 123456, payload);
        Assert.True(chunks.Count >= 4);

        var reassembler = new FrameReassembler();
        ReassembledFrame? completed = null;
        foreach (var c in chunks)
            completed = reassembler.Push(c);

        Assert.NotNull(completed);
        Assert.Equal(42u, completed!.FrameId);
        Assert.Equal(1280, completed.Width);
        Assert.Equal(720, completed.Height);
        Assert.Equal(payload, completed.Payload);
    }

    [Fact]
    public void FrameReassembler_EvictsStaleIncompleteFrames()
    {
        var reassembler = new FrameReassembler(maxPendingFrames: 2);
        var payload = new byte[40_000];

        // Push only chunk 0 of 3 for frames 1, 2, 3 (never completing)
        for (uint f = 1; f <= 5; f++)
        {
            var chunks = FramePacketCodec.ChunkFrame(f, 640, 360, ReassembledFrame.FlagJpegVideo, f, payload);
            Assert.Null(reassembler.Push(chunks[0]));
        }

        // Complete frame 99 cleanly
        var completeChunks = FramePacketCodec.ChunkFrame(99, 640, 360, ReassembledFrame.FlagJpegVideo, 99, payload);
        ReassembledFrame? result = null;
        foreach (var c in completeChunks)
            result = reassembler.Push(c);

        Assert.NotNull(result);
        Assert.Equal(99u, result!.FrameId);
    }

    [Fact]
    public async Task WebRtcMediaSession_StreamsEncryptedFramesOverLoopbackViaSignaling()
    {
        var logger = new SafeLogger();
        using var store = new LocalSettingsStore(_tempDbPath);
        using var rxId = DeviceIdentity.CreateNew("rx-rtc");
        using var txId = DeviceIdentity.CreateNew("tx-rtc");
        var settings = AppSettings.CreateSafeDefaults("Receiver-PC");

        await using var rxRtc = new WebRtcMediaSession(logger);
        await using var txRtc = new WebRtcMediaSession(logger);

        var framesReceived = new List<ReassembledFrame>();
        var threeFramesTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rxRtc.FrameReceived += frame =>
        {
            lock (framesReceived)
            {
                framesReceived.Add(frame);
                if (framesReceived.Count >= 3)
                    threeFramesTcs.TrySetResult(true);
            }
        };

        await using var server = new LocalSignalingServer(rxId, () => settings, store, new QrPairingService(), new InvitationCodeService(), logger)
        {
            ApprovalHandler = _ => Task.FromResult(new PairingDecision(true, false, "Loopback test"))
        };
        server.Start(IPAddress.Loopback, 0);

        await using var client = new LocalSignalingClient(txId, "Sender-Test", logger);

        // Wire ICE candidates both ways
        rxRtc.IceCandidateGenerated += cand =>
        {
            // Sent below via active peer when available
        };
        SignalingPeerContext? connectedPeer = null;
        server.SessionStartRequested += (p, _) => connectedPeer = p;
        server.SdpOrIceReceived += async (peer, type, payloadJson) =>
        {
            connectedPeer = peer;
            if (type == SignalingTypes.SdpOffer)
            {
                var answer = await rxRtc.HandleOfferAndCreateAnswerSdpJsonAsync(payloadJson);
                await server.SendAsync(peer, SignalingTypes.SdpAnswer, JsonSerializer.Deserialize<JsonElement>(answer));
            }
            else if (type == SignalingTypes.IceCandidate)
            {
                rxRtc.AddIceCandidateJson(payloadJson);
            }
        };

        txRtc.IceCandidateGenerated += cand =>
        {
            if (client.IsConnected)
                _ = client.SendAsync(SignalingTypes.IceCandidate, JsonSerializer.Deserialize<JsonElement>(cand));
        };
        client.SdpOrIceReceived += (type, payloadJson) =>
        {
            if (type == SignalingTypes.SdpAnswer)
                txRtc.ApplyAnswerSdpJson(payloadJson);
            else if (type == SignalingTypes.IceCandidate)
                txRtc.AddIceCandidateJson(payloadJson);
        };
        rxRtc.IceCandidateGenerated += cand =>
        {
            if (connectedPeer is not null)
                _ = server.SendAsync(connectedPeer, SignalingTypes.IceCandidate, JsonSerializer.Deserialize<JsonElement>(cand));
        };

        await client.ConnectAsync("127.0.0.1", server.ListeningPort);
        Assert.True((await client.RequestPairingAsync(PairingMethod.Lan)).Approved);
        Assert.True(await client.StartSessionAsync(StreamConfig.Baseline720p));

        var offer = await txRtc.CreateOfferSdpJsonAsync();
        await client.SendAsync(SignalingTypes.SdpOffer, JsonSerializer.Deserialize<JsonElement>(offer));

        var opened = await txRtc.WaitForChannelOpenAsync(TimeSpan.FromSeconds(10));
        Assert.True(opened, "Encrypted WebRTC DTLS DataChannel did not open within timeout.");

        var sampleFrame = new byte[24_000];
        Random.Shared.NextBytes(sampleFrame);
        for (var i = 0; i < 3; i++)
        {
            Assert.True(txRtc.TrySendVideoFrame(sampleFrame, 1280, 720));
            await Task.Delay(30);
        }

        await threeFramesTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(rxRtc.FramesReceived >= 3);
        Assert.Equal(sampleFrame, framesReceived[0].Payload);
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
