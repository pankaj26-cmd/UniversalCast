using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Models;
using UniversalCast.Core.Security;

namespace UniversalCast.Core.Signaling;

public sealed record PeerHelloInfo(
    string DeviceId,
    string DisplayName,
    PlatformKind Platform,
    string PublicKeySpki,
    string FingerprintHex);

public sealed record PairDecisionResult(
    bool Approved,
    string Reason,
    ErrorInfo? Error = null);

/// <summary>
/// Local WebSocket signaling client matching PROTOCOL.md (/ws/v1).
/// Used by Windows senders connecting to Windows or Android receivers.
/// </summary>
public sealed class LocalSignalingClient : IAsyncDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly string _displayName;
    private readonly SafeLogger _logger;
    private readonly ReplayGuard _replayGuard = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;

    private TaskCompletionSource<PeerHelloInfo>? _helloTcs;
    private TaskCompletionSource<(string Challenge, string? RemoteEcdhPub)>? _challengeTcs;
    private TaskCompletionSource<PairDecisionResult>? _decisionTcs;
    private TaskCompletionSource<bool>? _sessionReadyTcs;
    private SessionFrameCipher? _frameCipher;
    private ErrorInfo? _lastError;

    public PeerHelloInfo? RemotePeer { get; private set; }
    public bool IsConnected => _ws?.State == WebSocketState.Open;
    public bool HasFrameCipher => _frameCipher is not null;

    public event Action<string>? SessionStopped;
    public event Action<ErrorInfo>? ErrorReceived;
    public event Action<string, string>? SdpOrIceReceived;
    public event Action<EncryptedVideoFrame>? VideoFrameReceived;
    public event Action<string>? RemoteMediaControlReceived;
    public event Action<string>? RemoteFileListRequested;
    public event Action<RemoteFileListResponse>? RemoteFileListReceived;
    public event Action<string>? RemoteFileOpenRequested;
    public event Action<RemoteFileOpenResult>? RemoteFileOpenResultReceived;
    public event Action<string>? RemoteFileDownloadRequested;
    public event Action<RemoteFileTransferStart>? RemoteFileTransferStarted;
    public event Action<RemoteFileTransferChunk>? RemoteFileTransferChunkReceived;
    public event Action<RemoteFileTransferError>? RemoteFileTransferErrorReceived;
    public event Action<ChatEntry>? ChatMessageReceived;

    public LocalSignalingClient(DeviceIdentity identity, string displayName, SafeLogger logger)
    {
        _identity = identity;
        _displayName = displayName;
        _logger = logger;
    }

    public async Task<PeerHelloInfo> ConnectAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        var formattedHost = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        return await ConnectUriAsync(new Uri($"ws://{formattedHost}:{port}{LocalSignalingServer.PathPrefix}"), cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeerHelloInfo> ConnectUriAsync(Uri endpointUri, CancellationToken cancellationToken = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ws = new ClientWebSocket();
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

        _helloTcs = new TaskCompletionSource<PeerHelloInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        _challengeTcs = new TaskCompletionSource<(string, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _lastError = null;

        await _ws.ConnectAsync(endpointUri, cancellationToken).ConfigureAwait(false);
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token), _cts.Token);

        await SendAsync(SignalingTypes.Hello, new
        {
            deviceId = _identity.DeviceId,
            name = _displayName,
            platform = "windows",
            publicKeySpki = _identity.PublicKeySpkiBase64,
            fingerprint = _identity.FingerprintHex,
            protocolVersion = 1
        }, cancellationToken).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        await using var reg = timeoutCts.Token.Register(() => _helloTcs.TrySetCanceled());

        RemotePeer = await _helloTcs.Task.ConfigureAwait(false);
        _logger.Info("Signaling", $"Connected to {RemotePeer.DisplayName} ({RemotePeer.Platform})");
        return RemotePeer;
    }

    public async Task<PairDecisionResult> RequestPairingAsync(
        PairingMethod method,
        string? qrToken = null,
        string? inviteCode = null,
        CancellationToken cancellationToken = default)
    {
        if (_challengeTcs is null)
            throw new InvalidOperationException("ConnectAsync must be called before RequestPairingAsync.");

        _lastError = null;
        _decisionTcs = new TaskCompletionSource<PairDecisionResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (challenge, remoteEcdhPub) = await _challengeTcs.Task.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
        var signature = _identity.SignUtf8Base64(challenge);

        string? localEcdhPub = null;
        if (!string.IsNullOrWhiteSpace(remoteEcdhPub))
        {
            var (ecdh, pubSpki) = SessionFrameCipher.CreateEphemeralKeyPair();
            using (ecdh)
            {
                localEcdhPub = pubSpki;
                _frameCipher?.Dispose();
                _frameCipher = SessionFrameCipher.DeriveFromEcdh(ecdh, remoteEcdhPub, challenge);
            }
        }

        await SendAsync(SignalingTypes.PairRequest, new
        {
            method = method.ToString(),
            signature,
            qrToken,
            inviteCode,
            ecdhPub = localEcdhPub
        }, cancellationToken).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
        await using var reg = timeoutCts.Token.Register(() => _decisionTcs.TrySetCanceled());

        return await _decisionTcs.Task.ConfigureAwait(false);
    }

    public async Task<bool> StartSessionAsync(StreamConfig config, CancellationToken cancellationToken = default)
    {
        _sessionReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await SendAsync(SignalingTypes.SessionStart, config, cancellationToken).ConfigureAwait(false);
        return await _sessionReadyTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SendEncryptedVideoFrameAsync(byte[] jpegBytes, int width, int height, CancellationToken cancellationToken = default)
    {
        if (_frameCipher is null || _ws is null || _ws.State != WebSocketState.Open || jpegBytes.Length == 0)
            return false;

        var encrypted = _frameCipher.EncryptFrame(jpegBytes, width, height, SessionFrameCipher.FlagJpegVideo);
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ws.State != WebSocketState.Open)
                return false;
            await _ws.SendAsync(encrypted, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<bool> SendEncryptedAudioFrameAsync(byte[] pcm16Bytes, int sampleRate = 16000, int channels = 1, CancellationToken cancellationToken = default)
    {
        if (_frameCipher is null || _ws is null || _ws.State != WebSocketState.Open || pcm16Bytes.Length < 2)
            return false;

        var encrypted = _frameCipher.EncryptFrame(pcm16Bytes, sampleRate, channels, SessionFrameCipher.FlagPcmAudio);
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ws.State != WebSocketState.Open)
                return false;
            await _ws.SendAsync(encrypted, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<bool> SendEncryptedVoiceFrameAsync(byte[] pcm16Bytes, int sampleRate = 16000, int channels = 1, CancellationToken cancellationToken = default)
    {
        if (_frameCipher is null || _ws is null || _ws.State != WebSocketState.Open || pcm16Bytes.Length < 2)
            return false;

        var encrypted = _frameCipher.EncryptFrame(pcm16Bytes, sampleRate, channels, SessionFrameCipher.FlagVoiceAudio);
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ws.State != WebSocketState.Open)
                return false;
            await _ws.SendAsync(encrypted, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public Task SendChatMessageAsync(string sender, string text, string role = "sender", CancellationToken cancellationToken = default, string audioBase64 = "", int durationSec = 0, int sampleRate = 16000)
        => SendAsync(SignalingTypes.ChatMessage, new
        {
            sender,
            role,
            text = text.Trim().Length > 500 ? text.Trim()[..500] : text.Trim(),
            audioBase64,
            durationSec,
            sampleRate,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }, cancellationToken);

    public Task StopSessionAsync(string reason = "Stopped by sender", CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.SessionStop, new { reason }, cancellationToken);

    public Task SendRemoteMediaControlAsync(string action, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.RemoteMediaControl, new { action }, cancellationToken);

    public Task SendRemoteInputAsync(string kind, double nx, double ny, string? key = null, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.RemoteInput, new { kind, nx, ny, key }, cancellationToken);

    public Task JoinHubRoomAsync(string roomId, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.HubJoinRoom, new { roomId }, cancellationToken);

    public Task RequestRemoteFileListAsync(string path, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.RemoteFileListRequest, new { path }, cancellationToken);

    public Task SendRemoteFileListResponseAsync(RemoteFileListResponse response, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.RemoteFileListResponse, response, cancellationToken);

    public Task RequestRemoteFileOpenAsync(string path, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.RemoteFileOpen, new { path }, cancellationToken);

    public Task SendRemoteFileOpenResultAsync(RemoteFileOpenResult result, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.RemoteFileOpenResult, result, cancellationToken);

    public Task RequestRemoteFileDownloadAsync(string path, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.RemoteFileDownloadRequest, new { path }, cancellationToken);

    public Task SendRemoteFileTransferStartAsync(RemoteFileTransferStart start, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.RemoteFileTransferStart, start, cancellationToken);

    public Task SendRemoteFileTransferChunkAsync(RemoteFileTransferChunk chunk, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.RemoteFileTransferChunk, chunk, cancellationToken);

    public Task SendRemoteFileTransferErrorAsync(RemoteFileTransferError error, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.RemoteFileTransferError, error, cancellationToken);

    public Task SendStatsAsync(SessionStats stats, CancellationToken cancellationToken = default)
        => SendAsync(SignalingTypes.StatsReport, stats, cancellationToken);

    public Task SendRawFrameAsync(string text, CancellationToken cancellationToken = default)
        => SendRawBytesAsync(Encoding.UTF8.GetBytes(text), cancellationToken);

    public async Task SendAsync(string type, object payload, CancellationToken cancellationToken = default)
    {
        var msg = new SignalingMessage
        {
            Version = 1,
            Type = type,
            Nonce = DeviceIdentity.GenerateNonceBase64(16),
            Payload = JsonSerializer.SerializeToElement(payload)
        };
        await SendRawBytesAsync(JsonSerializer.SerializeToUtf8Bytes(msg), cancellationToken).ConfigureAwait(false);
    }

    private async Task SendRawBytesAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        if (_ws is null || _ws.State != WebSocketState.Open)
            throw new InvalidOperationException("Signaling WebSocket is not connected.");

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        var buffer = new byte[8192];
        try
        {
            while (!token.IsCancellationRequested && _ws is not null && _ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(buffer, token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        SessionStopped?.Invoke("Receiver closed connection");
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage && ms.Length <= LocalSignalingServer.MaxBinaryFrameBytes);

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    if (_frameCipher is not null && _frameCipher.TryDecryptFrame(ms.ToArray(), out var frame) && frame is not null)
                        VideoFrameReceived?.Invoke(frame);
                    continue;
                }

                var json = Encoding.UTF8.GetString(ms.ToArray());
                ProcessIncoming(json);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Debug("Signaling", $"Client receive loop ended ({ex.GetType().Name})");
            SessionStopped?.Invoke("Connection lost");
        }
    }

    private void ProcessIncoming(string json)
    {
        SignalingMessage? msg;
        try { msg = JsonSerializer.Deserialize<SignalingMessage>(json); }
        catch { return; }

        if (msg is null || msg.Version != 1)
            return;

        if (!string.IsNullOrEmpty(msg.Nonce) && !_replayGuard.TryAccept(msg.Nonce))
        {
            ErrorReceived?.Invoke(ErrorCatalog.ReplayDetected());
            return;
        }

        switch (msg.Type)
        {
            case SignalingTypes.Hello:
                var deviceId = TryGetString(msg.Payload, "deviceId") ?? "";
                var name = TryGetString(msg.Payload, "name") ?? "Receiver";
                var spki = TryGetString(msg.Payload, "publicKeySpki") ?? "";
                var fp = TryGetString(msg.Payload, "fingerprint") ?? "";
                var plat = Enum.TryParse<PlatformKind>(TryGetString(msg.Payload, "platform"), true, out var p) ? p : PlatformKind.Unknown;
                _helloTcs?.TrySetResult(new PeerHelloInfo(deviceId, name, plat, spki, fp));
                break;

            case "bridge_ready":
                _ = SendAsync(SignalingTypes.Hello, new
                {
                    deviceId = _identity.DeviceId,
                    name = _displayName,
                    platform = "windows",
                    publicKeySpki = _identity.PublicKeySpkiBase64,
                    fingerprint = _identity.FingerprintHex,
                    protocolVersion = 1
                });
                break;

            case SignalingTypes.PairChallenge:
                var ch = TryGetString(msg.Payload, "challenge");
                var ecdhPub = TryGetString(msg.Payload, "ecdhPub");
                if (!string.IsNullOrEmpty(ch))
                    _challengeTcs?.TrySetResult((ch, ecdhPub));
                break;

            case SignalingTypes.PairDecision:
                var approved = msg.Payload.TryGetProperty("approved", out var a) && a.GetBoolean();
                var reason = TryGetString(msg.Payload, "reason") ?? string.Empty;
                _decisionTcs?.TrySetResult(new PairDecisionResult(approved, reason, approved ? null : (_lastError ?? ErrorCatalog.PairingRejected(reason))));
                break;

            case SignalingTypes.SessionReady:
                var accepted = msg.Payload.TryGetProperty("accepted", out var acc) && acc.GetBoolean();
                _sessionReadyTcs?.TrySetResult(accepted);
                break;

            case SignalingTypes.SessionStop:
                SessionStopped?.Invoke(TryGetString(msg.Payload, "reason") ?? "Stopped by receiver");
                break;

            case SignalingTypes.PairRevoke:
                ErrorReceived?.Invoke(ErrorCatalog.TrustRevoked());
                SessionStopped?.Invoke("Trust revoked");
                break;

            case SignalingTypes.SdpOffer:
            case SignalingTypes.SdpAnswer:
            case SignalingTypes.IceCandidate:
                SdpOrIceReceived?.Invoke(msg.Type, msg.Payload.GetRawText());
                break;

            case SignalingTypes.RemoteMediaControl:
                var mediaAction = TryGetString(msg.Payload, "action");
                if (!string.IsNullOrWhiteSpace(mediaAction))
                    RemoteMediaControlReceived?.Invoke(mediaAction);
                break;

            case SignalingTypes.RemoteFileListRequest:
                RemoteFileListRequested?.Invoke(TryGetString(msg.Payload, "path") ?? "");
                break;

            case SignalingTypes.RemoteFileListResponse:
                try
                {
                    var resp = JsonSerializer.Deserialize<RemoteFileListResponse>(msg.Payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (resp is not null) RemoteFileListReceived?.Invoke(resp);
                }
                catch { }
                break;

            case SignalingTypes.RemoteFileOpen:
                RemoteFileOpenRequested?.Invoke(TryGetString(msg.Payload, "path") ?? "");
                break;

            case SignalingTypes.RemoteFileOpenResult:
                try
                {
                    var res = JsonSerializer.Deserialize<RemoteFileOpenResult>(msg.Payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (res is not null) RemoteFileOpenResultReceived?.Invoke(res);
                }
                catch { }
                break;

            case SignalingTypes.RemoteFileDownloadRequest:
                RemoteFileDownloadRequested?.Invoke(TryGetString(msg.Payload, "path") ?? "");
                break;

            case SignalingTypes.RemoteFileTransferStart:
                try
                {
                    var st = JsonSerializer.Deserialize<RemoteFileTransferStart>(msg.Payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (st is not null) RemoteFileTransferStarted?.Invoke(st);
                }
                catch { }
                break;

            case SignalingTypes.RemoteFileTransferChunk:
                try
                {
                    var ck = JsonSerializer.Deserialize<RemoteFileTransferChunk>(msg.Payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (ck is not null) RemoteFileTransferChunkReceived?.Invoke(ck);
                }
                catch { }
                break;

            case SignalingTypes.RemoteFileTransferError:
                try
                {
                    var er = JsonSerializer.Deserialize<RemoteFileTransferError>(msg.Payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (er is not null) RemoteFileTransferErrorReceived?.Invoke(er);
                }
                catch { }
                break;

            case SignalingTypes.ChatMessage:
                var chatText = TryGetString(msg.Payload, "text") ?? "";
                var chatAudio = TryGetString(msg.Payload, "audioBase64") ?? "";
                if (!string.IsNullOrWhiteSpace(chatText) || !string.IsNullOrWhiteSpace(chatAudio))
                {
                    var chatSender = TryGetString(msg.Payload, "sender") ?? (RemotePeer?.DisplayName ?? "Peer");
                    var chatRole = TryGetString(msg.Payload, "role") ?? "receiver";
                    var chatTs = msg.Payload.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out var tsVal)
                        ? tsVal : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var dur = msg.Payload.TryGetProperty("durationSec", out var dEl) && dEl.TryGetInt32(out var dv) ? dv : 0;
                    var sr = msg.Payload.TryGetProperty("sampleRate", out var sEl) && sEl.TryGetInt32(out var sv) ? sv : 16000;
                    ChatMessageReceived?.Invoke(new ChatEntry(chatSender, chatRole, chatText, chatTs, false, chatAudio, dur, sr));
                }
                break;

            case SignalingTypes.Error:
                var code = TryGetString(msg.Payload, "code") ?? "ERROR";
                var title = TryGetString(msg.Payload, "title") ?? "Error";
                var message = TryGetString(msg.Payload, "message") ?? "Signaling error";
                var retryable = !msg.Payload.TryGetProperty("retryable", out var r) || r.GetBoolean();
                var err = new ErrorInfo(code, title, message, "", retryable);
                _lastError = err;
                _sessionReadyTcs?.TrySetResult(false);
                ErrorReceived?.Invoke(err);
                break;
        }
    }

    private static string? TryGetString(JsonElement el, string propName)
    {
        if (el.ValueKind == JsonValueKind.Object &&
            el.TryGetProperty(propName, out var val) &&
            val.ValueKind == JsonValueKind.String)
        {
            return val.GetString();
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
            _cts = null;
        }

        if (_ws is not null)
        {
            try
            {
                if (_ws.State == WebSocketState.Open)
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Bye", CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            _ws.Dispose();
            _ws = null;
        }

        if (_receiveTask is not null)
        {
            try { await _receiveTask.ConfigureAwait(false); } catch { }
        }

        _frameCipher?.Dispose();
        _frameCipher = null;
        _sendLock.Dispose();
    }
}
