using System.Text.Json;
using SIPSorcery.Net;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Models;

namespace UniversalCast.Core.Streaming;

/// <summary>
/// Real encrypted WebRTC peer session (DTLS 1.2 + SCTP) using SIPSorcery with
/// zero cloud STUN/TURN servers — strictly local LAN host ICE candidates (US-10, US-13, US-15).
/// </summary>
public sealed class WebRtcMediaSession : IAsyncDisposable
{
    public const string DataChannelLabel = "uc-frames-v1";

    private readonly SafeLogger _logger;
    private readonly RTCPeerConnection _pc;
    private readonly FrameReassembler _reassembler = new();
    private RTCDataChannel? _channel;
    private uint _nextFrameId;
    private long _bytesSent;
    private long _bytesReceived;
    private long _framesSent;
    private long _framesReceived;
    private readonly DateTimeOffset _createdUtc = DateTimeOffset.UtcNow;
    private readonly TaskCompletionSource<bool> _channelOpenTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset _lastWindowUtc = DateTimeOffset.UtcNow;
    private long _windowFrames;
    private long _windowBytes;
    private int _lastWidth;
    private int _lastHeight;

    public bool IsDataChannelOpen => _channel?.readyState == RTCDataChannelState.open;
    public RTCPeerConnectionState ConnectionState => _pc.connectionState;
    public long FramesSent => Interlocked.Read(ref _framesSent);
    public long FramesReceived => Interlocked.Read(ref _framesReceived);

    public event Action<string>? IceCandidateGenerated;
    public event Action<ReassembledFrame>? FrameReceived;
    public event Action<RTCPeerConnectionState>? ConnectionStateChanged;
    public event Action<SessionStats>? StatsUpdated;

    public static readonly string[] DefaultPublicStunUrls =
    [
        "stun:stun.l.google.com:19302",
        "stun:stun1.l.google.com:19302",
        "stun:stun.cloudflare.com:3478"
    ];

    public WebRtcMediaSession(SafeLogger logger, bool usePublicStun = false, IReadOnlyList<string>? customIceUrls = null)
    {
        _logger = logger;

        // Offline-first by default (no external calls). Enable usePublicStun=true for cross-network P2P NAT traversal.
        var iceList = new List<RTCIceServer>();
        if (customIceUrls is { Count: > 0 })
        {
            foreach (var u in customIceUrls.Where(x => !string.IsNullOrWhiteSpace(x)))
                iceList.Add(new RTCIceServer { urls = u.Trim() });
        }
        else if (usePublicStun)
        {
            foreach (var u in DefaultPublicStunUrls)
                iceList.Add(new RTCIceServer { urls = u });
        }

        var config = new RTCConfiguration
        {
            iceServers = iceList,
            X_UseRtpFeedbackProfile = true
        };

        _pc = new RTCPeerConnection(config);
        _pc.onicecandidate += candidate =>
        {
            if (candidate is not null)
            {
                var json = JsonSerializer.Serialize(new
                {
                    candidate = candidate.candidate,
                    sdpMid = candidate.sdpMid,
                    sdpMLineIndex = candidate.sdpMLineIndex
                });
                IceCandidateGenerated?.Invoke(json);
            }
        };

        _pc.onconnectionstatechange += state =>
        {
            _logger.Info("WebRTC", $"Peer connection state: {state}");
            ConnectionStateChanged?.Invoke(state);
        };

        _pc.ondatachannel += dc =>
        {
            if (dc.label == DataChannelLabel)
            {
                AttachDataChannel(dc);
            }
        };
    }

    public async Task<string> CreateOfferSdpJsonAsync()
    {
        var dc = await _pc.createDataChannel(DataChannelLabel, new RTCDataChannelInit
        {
            ordered = true
        }).ConfigureAwait(false);
        AttachDataChannel(dc);

        var offer = _pc.createOffer(null);
        await _pc.setLocalDescription(offer).ConfigureAwait(false);
        _logger.Info("WebRTC", "Created encrypted DTLS-SCTP SDP offer");
        return JsonSerializer.Serialize(new { type = "offer", sdp = offer.sdp });
    }

    public async Task<string> HandleOfferAndCreateAnswerSdpJsonAsync(string offerPayloadJson)
    {
        using var doc = JsonDocument.Parse(offerPayloadJson);
        var sdp = doc.RootElement.GetProperty("sdp").GetString() ?? throw new InvalidOperationException("Missing offer SDP.");

        var setResult = _pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.offer,
            sdp = sdp
        });
        if (setResult != SetDescriptionResultEnum.OK)
            throw new InvalidOperationException($"Failed to set remote offer SDP: {setResult}");

        var answer = _pc.createAnswer(null);
        await _pc.setLocalDescription(answer).ConfigureAwait(false);
        _logger.Info("WebRTC", "Created encrypted DTLS-SCTP SDP answer");
        return JsonSerializer.Serialize(new { type = "answer", sdp = answer.sdp });
    }

    public void ApplyAnswerSdpJson(string answerPayloadJson)
    {
        using var doc = JsonDocument.Parse(answerPayloadJson);
        var sdp = doc.RootElement.GetProperty("sdp").GetString() ?? throw new InvalidOperationException("Missing answer SDP.");

        var setResult = _pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = sdp
        });
        if (setResult != SetDescriptionResultEnum.OK)
            throw new InvalidOperationException($"Failed to set remote answer SDP: {setResult}");
        _logger.Info("WebRTC", "Applied remote SDP answer");
    }

    public void AddIceCandidateJson(string candidatePayloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(candidatePayloadJson);
            var cand = doc.RootElement.GetProperty("candidate").GetString();
            if (string.IsNullOrWhiteSpace(cand))
                return;

            var sdpMid = doc.RootElement.TryGetProperty("sdpMid", out var midEl) ? midEl.GetString() : "0";
            var mlineIdx = doc.RootElement.TryGetProperty("sdpMLineIndex", out var idxEl) && idxEl.ValueKind == JsonValueKind.Number
                ? (ushort)idxEl.GetInt32()
                : (ushort)0;

            _pc.addIceCandidate(new RTCIceCandidateInit
            {
                candidate = cand,
                sdpMid = sdpMid,
                sdpMLineIndex = mlineIdx
            });
        }
        catch (Exception ex)
        {
            _logger.Debug("WebRTC", $"Skipped malformed ICE candidate ({ex.GetType().Name})");
        }
    }

    public Task<bool> WaitForChannelOpenAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => WaitWithTimeoutAsync(_channelOpenTcs.Task, timeout, cancellationToken);

    public bool TrySendVideoFrame(byte[] jpegBytes, int width, int height)
    {
        if (_channel is null || _channel.readyState != RTCDataChannelState.open || jpegBytes.Length == 0)
            return false;

        var frameId = Interlocked.Increment(ref _nextFrameId);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var chunks = FramePacketCodec.ChunkFrame(frameId, width, height, ReassembledFrame.FlagJpegVideo, ts, jpegBytes);

        foreach (var chunk in chunks)
        {
            if (_channel.readyState != RTCDataChannelState.open)
                return false;
            _channel.send(chunk);
        }

        Interlocked.Increment(ref _framesSent);
        Interlocked.Add(ref _bytesSent, jpegBytes.Length);
        UpdateStatsWindow(width, height, jpegBytes.Length, isSender: true);
        return true;
    }

    private void AttachDataChannel(RTCDataChannel dc)
    {
        _channel = dc;
        dc.onopen += () =>
        {
            _logger.Info("WebRTC", $"Encrypted data channel '{dc.label}' opened");
            _channelOpenTcs.TrySetResult(true);
        };
        dc.onclose += () =>
        {
            _logger.Info("WebRTC", $"Data channel '{dc.label}' closed");
            _reassembler.Reset();
        };
        dc.onmessage += (_, _, data) =>
        {
            var frame = _reassembler.Push(data);
            if (frame is not null)
            {
                Interlocked.Increment(ref _framesReceived);
                Interlocked.Add(ref _bytesReceived, frame.Payload.Length);
                UpdateStatsWindow(frame.Width, frame.Height, frame.Payload.Length, isSender: false);
                FrameReceived?.Invoke(frame);
            }
        };

        if (dc.readyState == RTCDataChannelState.open)
            _channelOpenTcs.TrySetResult(true);
    }

    private void UpdateStatsWindow(int width, int height, int bytes, bool isSender)
    {
        _lastWidth = width;
        _lastHeight = height;
        _windowFrames++;
        _windowBytes += bytes;

        var now = DateTimeOffset.UtcNow;
        var elapsed = (now - _lastWindowUtc).TotalSeconds;
        if (elapsed >= 1.0)
        {
            var fps = _windowFrames / elapsed;
            var kbps = (_windowBytes * 8.0 / 1000.0) / elapsed;
            _windowFrames = 0;
            _windowBytes = 0;
            _lastWindowUtc = now;

            StatsUpdated?.Invoke(new SessionStats
            {
                ActualWidth = _lastWidth,
                ActualHeight = _lastHeight,
                ActualFps = fps,
                BitrateKbps = kbps,
                FramesTransferred = isSender ? FramesSent : FramesReceived,
                Duration = now - _createdUtc
            });
        }
    }

    private static async Task<bool> WaitWithTimeoutAsync(Task<bool> task, TimeSpan timeout, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        var completed = await Task.WhenAny(task, Task.Delay(Timeout.Infinite, cts.Token)).ConfigureAwait(false);
        return completed == task && await task.ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        try { _channel?.close(); } catch { }
        try { _pc.close(); } catch { }
        _reassembler.Reset();
        return ValueTask.CompletedTask;
    }
}
