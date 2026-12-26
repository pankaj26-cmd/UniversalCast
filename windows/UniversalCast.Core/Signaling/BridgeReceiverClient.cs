using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Models;
using UniversalCast.Core.Pairing;
using UniversalCast.Core.Security;
using UniversalCast.Core.Storage;

namespace UniversalCast.Core.Signaling;

/// <summary>
/// Outbound WSS End-to-End Encrypted Signaling & Media Receiver Bridge (/ws/bridge?role=receiver&code=CODE).
/// Enables QR Code and Invitation Code pairing across ANY network (4G/5G/Wi-Fi/different countries)
/// without router port forwarding. All frames stay AES-256-GCM encrypted end-to-end.
/// </summary>
public sealed class BridgeReceiverClient : IAsyncDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly Func<AppSettings> _settingsProvider;
    private readonly LocalSettingsStore _store;
    private readonly QrPairingService _qrService;
    private readonly InvitationCodeService _inviteService;
    private readonly SafeLogger _logger;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private string _activeBaseUrl = string.Empty;
    private string _activeCode = string.Empty;
    private bool _disposed;

    private string _peerId = string.Empty;
    private string _peerName = "Peer";
    private PlatformKind _peerPlatform = PlatformKind.Unknown;
    private string _peerSpki = string.Empty;
    private string _peerFp = string.Empty;
    private string _lastChallenge = string.Empty;
    private ECDiffieHellman? _ephemeralEcdh;
    private SessionFrameCipher? _frameCipher;
    private bool _authenticated;
    private bool _approved;

    public bool HasActiveSession => _ws?.State == WebSocketState.Open && _approved;
    public Func<PairingRequestInfo, Task<PairingDecision>>? ApprovalHandler { get; set; }

    public event Action<string>? StatusChanged;
    public event Action<string, StreamConfig>? SessionStarted;
    public event Action<EncryptedVideoFrame>? VideoFrameReceived;
    public event Action<string>? SessionStopped;
    public event Action<string>? RemoteMediaControlRequested;
    public event Action<JsonElement>? RemoteInputRequested;
    public event Action<string>? RemoteFileListRequested;
    public event Action<string>? RemoteFileOpenRequested;
    public event Action<string>? RemoteFileDownloadRequested;
    public event Action<ChatEntry>? ChatMessageReceived;

    public BridgeReceiverClient(
        DeviceIdentity identity,
        Func<AppSettings> settingsProvider,
        LocalSettingsStore store,
        QrPairingService qrService,
        InvitationCodeService inviteService,
        SafeLogger logger)
    {
        _identity = identity;
        _settingsProvider = settingsProvider;
        _store = store;
        _qrService = qrService;
        _inviteService = inviteService;
        _logger = logger;
    }

    public void Register(string baseUrl, string code)
    {
        if (_disposed) return;
        var norm = InvitationCodeService.NormalizeCode(code);
        var trimmed = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(norm) || string.IsNullOrWhiteSpace(trimmed)) return;
        if (_activeBaseUrl == trimmed && _activeCode == norm && _ws?.State == WebSocketState.Open) return;

        _activeBaseUrl = trimmed;
        _activeCode = norm;
        _ = Task.Run(() => RunBridgeLoopAsync(trimmed, norm));
    }

    private static string ToWsBase(string url)
    {
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "wss://" + url[8..];
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "ws://" + url[7..];
        if (url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)) return url;
        return "wss://" + url;
    }

    private async Task RunBridgeLoopAsync(string baseUrl, string code)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        var cts = new CancellationTokenSource();
        _cts = cts;

        while (!cts.IsCancellationRequested && !_disposed && _activeBaseUrl == baseUrl && _activeCode == code)
        {
            ResetSession();
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            _ws = ws;
            try
            {
                var uri = new Uri($"{ToWsBase(baseUrl)}/ws/bridge?role=receiver&code={code}");
                await ws.ConnectAsync(uri, cts.Token).ConfigureAwait(false);
                StatusChanged?.Invoke($"Any-Network Relay ready (Code: {code})");
                _logger.Info("BridgeRx", $"Connected to {uri}");

                var buffer = new byte[16384];
                while (!cts.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(buffer, cts.Token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close) goto Ended;
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage && ms.Length <= LocalSignalingServer.MaxBinaryFrameBytes);

                    if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        if (_authenticated && _approved && _frameCipher is not null &&
                            _frameCipher.TryDecryptFrame(ms.ToArray(), out var frame) && frame is not null)
                        {
                            VideoFrameReceived?.Invoke(frame);
                        }
                        continue;
                    }

                    await HandleTextAsync(Encoding.UTF8.GetString(ms.ToArray()), cts.Token).ConfigureAwait(false);
                }
            Ended:
                if (_approved) SessionStopped?.Invoke("Relay peer disconnected");
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.Debug("BridgeRx", $"Bridge loop retry: {ex.Message}");
                if (_approved) SessionStopped?.Invoke("Relay connection dropped");
            }
            finally
            {
                if (_ws == ws) _ws = null;
                ResetSession();
            }

            try { await Task.Delay(3500, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void ResetSession()
    {
        _ephemeralEcdh?.Dispose();
        _ephemeralEcdh = null;
        _frameCipher?.Dispose();
        _frameCipher = null;
        _authenticated = false;
        _approved = false;
        _lastChallenge = string.Empty;
        _peerSpki = string.Empty;
    }

    private async Task HandleTextAsync(string json, CancellationToken token)
    {
        SignalingMessage? msg;
        try { msg = JsonSerializer.Deserialize<SignalingMessage>(json); }
        catch { return; }
        if (msg is null || msg.Version != 1) return;

        switch (msg.Type)
        {
            case "bridge_ready":
                ResetSession();
                await SendAsync(SignalingTypes.Hello, new
                {
                    deviceId = _identity.DeviceId,
                    name = _settingsProvider().DeviceName,
                    platform = "windows",
                    publicKeySpki = _identity.PublicKeySpkiBase64,
                    fingerprint = _identity.FingerprintHex,
                    protocolVersion = 1
                }, token).ConfigureAwait(false);
                break;

            case SignalingTypes.Hello:
                _peerId = TryGetString(msg.Payload, "deviceId") ?? "";
                _peerName = TryGetString(msg.Payload, "name") ?? "Device";
                _peerSpki = TryGetString(msg.Payload, "publicKeySpki") ?? "";
                _peerPlatform = Enum.TryParse<PlatformKind>(TryGetString(msg.Payload, "platform"), true, out var pl) ? pl : PlatformKind.Unknown;
                try { _peerFp = DeviceIdentity.ComputeFingerprintHex(Convert.FromBase64String(_peerSpki)); }
                catch { break; }
                _lastChallenge = DeviceIdentity.GenerateNonceBase64(24);
                var (ecdh, ecdhPub) = SessionFrameCipher.CreateEphemeralKeyPair();
                _ephemeralEcdh?.Dispose();
                _ephemeralEcdh = ecdh;
                await SendAsync(SignalingTypes.PairChallenge, new { challenge = _lastChallenge, ecdhPub }, token).ConfigureAwait(false);
                break;

            case SignalingTypes.PairRequest:
                var sig = TryGetString(msg.Payload, "signature") ?? "";
                if (string.IsNullOrWhiteSpace(_peerSpki) || string.IsNullOrWhiteSpace(_lastChallenge) ||
                    !DeviceIdentity.VerifySignature(_peerSpki, Encoding.UTF8.GetBytes(_lastChallenge), sig))
                {
                    await SendAsync(SignalingTypes.Error, new { code = "SIGNALING_MALFORMED", title = "Invalid signature", message = "Identity check failed." }, token).ConfigureAwait(false);
                    break;
                }
                var method = Enum.TryParse<PairingMethod>(TryGetString(msg.Payload, "method"), true, out var m) ? m : PairingMethod.InvitationCode;
                if (method == PairingMethod.QrCode)
                {
                    var qrRes = _qrService.TryConsumeToken(TryGetString(msg.Payload, "qrToken") ?? "");
                    if (!qrRes.IsValid)
                    {
                        await SendAsync(SignalingTypes.PairDecision, new { approved = false, reason = qrRes.Error?.Message ?? "Invalid QR" }, token).ConfigureAwait(false);
                        break;
                    }
                }
                else
                {
                    var invRes = _inviteService.VerifyAndConsume(TryGetString(msg.Payload, "inviteCode") ?? "");
                    if (!invRes.IsValid)
                    {
                        await SendAsync(SignalingTypes.PairDecision, new { approved = false, reason = invRes.Error?.Message ?? "Invalid code" }, token).ConfigureAwait(false);
                        break;
                    }
                }
                var peerEcdh = TryGetString(msg.Payload, "ecdhPub");
                if (!string.IsNullOrWhiteSpace(peerEcdh) && _ephemeralEcdh is not null)
                {
                    try { _frameCipher = SessionFrameCipher.DeriveFromEcdh(_ephemeralEcdh, peerEcdh, _lastChallenge); }
                    catch { }
                }
                _authenticated = true;

                var trusted = _store.GetTrustedDevice(_peerId);
                var isTrustedMatch = trusted is not null && string.Equals(trusted.FingerprintHex, _peerFp, StringComparison.OrdinalIgnoreCase);
                PairingDecision decision;
                if (isTrustedMatch && _settingsProvider().AutoAcceptTrustedDevices)
                {
                    decision = new PairingDecision(true, true, "Trusted device");
                }
                else if (ApprovalHandler is not null)
                {
                    decision = await ApprovalHandler(new PairingRequestInfo
                    {
                        RequestId = Guid.NewGuid().ToString("N"),
                        PeerDeviceId = _peerId,
                        PeerDisplayName = _peerName,
                        PeerPlatform = _peerPlatform,
                        PeerFingerprintHex = _peerFp,
                        PeerPublicKeySpkiBase64 = _peerSpki,
                        Method = method,
                        IsPreviouslyTrusted = isTrustedMatch
                    }).ConfigureAwait(false);
                }
                else
                {
                    decision = new PairingDecision(false, false, "Receiver approval required");
                }

                if (!decision.Approved)
                {
                    await SendAsync(SignalingTypes.PairDecision, new { approved = false, reason = decision.Reason }, token).ConfigureAwait(false);
                    break;
                }
                _approved = true;
                if (decision.RememberAsTrusted)
                {
                    _store.SaveTrustedDevice(new TrustedDevice
                    {
                        DeviceId = _peerId,
                        DisplayName = _peerName,
                        Platform = _peerPlatform,
                        PublicKeySpkiBase64 = _peerSpki,
                        FingerprintHex = _peerFp,
                        PairedVia = method,
                        LastConnectedUtc = DateTimeOffset.UtcNow
                    });
                }
                await SendAsync(SignalingTypes.PairDecision, new { approved = true, reason = "Approved" }, token).ConfigureAwait(false);
                break;

            case SignalingTypes.SessionStart:
                if (!_authenticated || !_approved) break;
                var cfg = JsonSerializer.Deserialize<StreamConfig>(msg.Payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? StreamConfig.Baseline720p;
                await SendAsync(SignalingTypes.SessionReady, new { accepted = true, config = cfg }, token).ConfigureAwait(false);
                SessionStarted?.Invoke(_peerName, cfg);
                break;

            case SignalingTypes.SessionStop:
                if (_approved)
                {
                    _approved = false;
                    SessionStopped?.Invoke(TryGetString(msg.Payload, "reason") ?? "Stopped by peer");
                }
                break;

            case SignalingTypes.RemoteMediaControl:
                if (_authenticated && _approved && _settingsProvider().AllowRemoteMediaControl)
                {
                    var act = TryGetString(msg.Payload, "action");
                    if (!string.IsNullOrWhiteSpace(act)) RemoteMediaControlRequested?.Invoke(act);
                }
                break;

            case SignalingTypes.RemoteInput:
                if (_authenticated && _approved && _settingsProvider().AllowRemoteDeviceControl)
                    RemoteInputRequested?.Invoke(msg.Payload.Clone());
                break;

            case SignalingTypes.RemoteFileListRequest:
                if (_authenticated && _approved)
                {
                    var p = TryGetString(msg.Payload, "path") ?? "";
                    if (!_settingsProvider().AllowRemoteFileAccess)
                        await SendAsync(SignalingTypes.RemoteFileListResponse, new RemoteFileListResponse(p, "", false, "Remote file access disabled in Settings.", []), token).ConfigureAwait(false);
                    else RemoteFileListRequested?.Invoke(p);
                }
                break;

            case SignalingTypes.RemoteFileOpen:
                if (_authenticated && _approved)
                {
                    var p = TryGetString(msg.Payload, "path") ?? "";
                    if (!_settingsProvider().AllowRemoteFileAccess)
                        await SendAsync(SignalingTypes.RemoteFileOpenResult, new RemoteFileOpenResult(false, p, "Remote file access disabled in Settings."), token).ConfigureAwait(false);
                    else RemoteFileOpenRequested?.Invoke(p);
                }
                break;

            case SignalingTypes.RemoteFileDownloadRequest:
                if (_authenticated && _approved)
                {
                    var p = TryGetString(msg.Payload, "path") ?? "";
                    if (!_settingsProvider().AllowRemoteFileAccess)
                        await SendAsync(SignalingTypes.RemoteFileTransferError, new RemoteFileTransferError("denied", "Remote file access disabled in Settings."), token).ConfigureAwait(false);
                    else RemoteFileDownloadRequested?.Invoke(p);
                }
                break;

            case SignalingTypes.ChatMessage:
                if (_authenticated && _approved)
                {
                    var txt = TryGetString(msg.Payload, "text") ?? "";
                    var audioB64 = TryGetString(msg.Payload, "audioBase64") ?? "";
                    if (!string.IsNullOrWhiteSpace(txt) || !string.IsNullOrWhiteSpace(audioB64))
                    {
                        var sender = TryGetString(msg.Payload, "sender") ?? _peerName;
                        var role = TryGetString(msg.Payload, "role") ?? "sender";
                        var ts = msg.Payload.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out var tv) ? tv : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        var dur = msg.Payload.TryGetProperty("durationSec", out var dEl) && dEl.TryGetInt32(out var dv) ? dv : 0;
                        var sr = msg.Payload.TryGetProperty("sampleRate", out var sEl) && sEl.TryGetInt32(out var sv) ? sv : 16000;
                        ChatMessageReceived?.Invoke(new ChatEntry(sender, role, txt, ts, false, audioB64, dur, sr));
                    }
                }
                break;
        }
    }

    public async Task<bool> SendEncryptedVoiceFrameAsync(byte[] pcm16Bytes, int sampleRate = 16000, int channels = 1)
    {
        if (!HasActiveSession || _frameCipher is null || _ws is null) return false;
        var enc = _frameCipher.EncryptFrame(pcm16Bytes, sampleRate, channels, SessionFrameCipher.FlagVoiceAudio);
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_ws.State != WebSocketState.Open) return false;
            await _ws.SendAsync(enc, WebSocketMessageType.Binary, true, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
        finally { _sendLock.Release(); }
    }

    public Task SendChatMessageAsync(string sender, string text, string role = "receiver", string audioBase64 = "", int durationSec = 0, int sampleRate = 16000)
        => SendAsync(SignalingTypes.ChatMessage, new
        {
            sender,
            role,
            text = text.Trim().Length > 500 ? text.Trim()[..500] : text.Trim(),
            audioBase64,
            durationSec,
            sampleRate,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

    public async Task SendAsync(string type, object payload, CancellationToken cancellationToken = default)
    {
        if (_ws is null || _ws.State != WebSocketState.Open) return;
        var msg = new SignalingMessage
        {
            Version = 1,
            Type = type,
            Nonce = DeviceIdentity.GenerateNonceBase64(16),
            Payload = JsonSerializer.SerializeToElement(payload)
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg);
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        catch { }
        finally { _sendLock.Release(); }
    }

    public Task StopActiveSessionAsync(string reason = "Stopped by receiver")
    {
        if (!_approved) return Task.CompletedTask;
        _approved = false;
        SessionStopped?.Invoke(reason);
        return SendAsync(SignalingTypes.SessionStop, new { reason });
    }

    private static string? TryGetString(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
            _cts = null;
        }
        ResetSession();
        _sendLock.Dispose();
    }
}
