using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Models;
using UniversalCast.Core.Pairing;
using UniversalCast.Core.Security;
using UniversalCast.Core.Storage;
using UniversalCast.Core.Web;

namespace UniversalCast.Core.Signaling;

public sealed class SignalingPeerContext
{
    public required string ConnectionId { get; init; }
    public string RemoteEndpoint { get; init; } = string.Empty;
    public WebSocket Socket { get; init; } = null!;
    public string? PeerDeviceId { get; set; }
    public string? PeerDisplayName { get; set; }
    public PlatformKind PeerPlatform { get; set; } = PlatformKind.Unknown;
    public string? PeerPublicKeySpki { get; set; }
    public string? PeerFingerprintHex { get; set; }
    public string? LastChallengeNonce { get; set; }
    public string? RoomId { get; set; }
    public bool IsAuthenticated { get; set; }
    public bool IsApprovedForSession { get; set; }
    public System.Security.Cryptography.ECDiffieHellman? EphemeralEcdh { get; set; }
    public SessionFrameCipher? FrameCipher { get; set; }
    public ReplayGuard ReplayGuard { get; } = new();
    public SemaphoreSlim SendLock { get; } = new(1, 1);
}

/// <summary>
/// Admin-free local WebSocket signaling server built on TcpListener + RFC 6455 upgrade + WebSocket.CreateFromStream.
/// Enforces explicit receiver approval, ECDSA challenge-response, QR/invite token validation,
/// nonce replay protection, malformed/oversized message rejection, and trusted-device revocation (US-04, US-05, US-15).
/// </summary>
public sealed class LocalSignalingServer : IAsyncDisposable
{
    public const string PathPrefix = "/ws/v1";
    public const int MaxMessageBytes = 256 * 1024;
    public const int MaxBinaryFrameBytes = 8 * 1024 * 1024; // Supports crisp native phone resolutions!
    private const string WsMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly DeviceIdentity _identity;
    private readonly Func<AppSettings> _settingsProvider;
    private readonly LocalSettingsStore _store;
    private readonly QrPairingService _qrService;
    private readonly InvitationCodeService _inviteService;
    private readonly SafeLogger _logger;
    private readonly ConcurrentDictionary<string, SignalingPeerContext> _peers = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public int ListeningPort { get; private set; }
    public bool IsRunning => _listener is not null && _cts is not null && !_cts.IsCancellationRequested;

    public Func<PairingRequestInfo, Task<PairingDecision>>? ApprovalHandler { get; set; }
    public event Action<SignalingPeerContext, StreamConfig>? SessionStartRequested;
    public event Action<SignalingPeerContext, string>? SessionStopped;
    public event Action<SignalingPeerContext, SessionStats>? StatsReceived;
    public event Action<SignalingPeerContext, string, string>? SdpOrIceReceived;
    public event Action<SignalingPeerContext, EncryptedVideoFrame>? VideoFrameReceived;
    public event Action<SignalingPeerContext, string>? RemoteMediaControlRequested;
    public event Action<SignalingPeerContext, JsonElement>? RemoteInputRequested;
    public event Action<SignalingPeerContext, string>? RemoteFileListRequested;
    public event Action<SignalingPeerContext, RemoteFileListResponse>? RemoteFileListReceived;
    public event Action<SignalingPeerContext, string>? RemoteFileOpenRequested;
    public event Action<SignalingPeerContext, RemoteFileOpenResult>? RemoteFileOpenResultReceived;
    public event Action<SignalingPeerContext, string>? RemoteFileDownloadRequested;
    public event Action<SignalingPeerContext, RemoteFileTransferStart>? RemoteFileTransferStarted;
    public event Action<SignalingPeerContext, RemoteFileTransferChunk>? RemoteFileTransferChunkReceived;
    public event Action<SignalingPeerContext, RemoteFileTransferError>? RemoteFileTransferErrorReceived;
    public event Action<SignalingPeerContext, ChatEntry>? ChatMessageReceived;
    public event Action<ErrorInfo>? SecurityAlert;

    public LocalSignalingServer(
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

    public void Start(IPAddress? bindAddress = null, int port = 48210)
    {
        if (IsRunning)
            return;

        var ip = bindAddress ?? IPAddress.Any;
        var listener = new TcpListener(ip, port);
        try
        {
            listener.Start();
        }
        catch
        {
            listener.Stop();
            throw;
        }

        _cts = new CancellationTokenSource();
        _listener = listener;
        ListeningPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token), _cts.Token);
        _logger.Info("Signaling", $"Local WebSocket server listening on {ip}:{ListeningPort}{PathPrefix}");
    }

    public async Task RevokePeerAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        _store.RevokeTrustedDevice(deviceId);
        foreach (var peer in _peers.Values.Where(p => p.PeerDeviceId == deviceId))
        {
            peer.IsApprovedForSession = false;
            peer.IsAuthenticated = false;
            try
            {
                await SendAsync(peer, SignalingTypes.PairRevoke, new { reason = "Trust revoked by receiver" }, cancellationToken).ConfigureAwait(false);
                await peer.Socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Trust revoked", cancellationToken).ConfigureAwait(false);
            }
            catch { }
        }
        _logger.Info("Security", $"Revoked trusted peer {deviceId}");
    }

    public async Task StopActiveSessionsAsync(string reason = "Stopped by receiver", CancellationToken cancellationToken = default)
    {
        foreach (var peer in _peers.Values)
        {
            peer.IsApprovedForSession = false;
            try
            {
                await SendAsync(peer, SignalingTypes.SessionStop, new { reason }, cancellationToken).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, token), token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Debug("Signaling", $"Accept loop error: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        var connId = Guid.NewGuid().ToString("N")[..12];
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        SignalingPeerContext? peer = null;

        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var (ok, wsKey, reqPath) = await ReadHttpUpgradeHeaderAsync(stream, token).ConfigureAwait(false);
            if (!ok)
            {
                await WriteHttpErrorAsync(stream, 400, "Bad Request", token).ConfigureAwait(false);
                SecurityAlert?.Invoke(ErrorCatalog.MalformedSignaling("Invalid HTTP request"));
                return;
            }

            if (string.IsNullOrEmpty(wsKey) && reqPath.StartsWith("/favicon.ico", StringComparison.OrdinalIgnoreCase))
            {
                var emptyHdr = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(emptyHdr, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                return;
            }

            // Serve zero-install shareable Browser Cast web app at GET / or GET /cast
            if (string.IsNullOrEmpty(wsKey) && (reqPath == "/" || reqPath.StartsWith("/cast", StringComparison.OrdinalIgnoreCase)))
            {
                var bodyBytes = Encoding.UTF8.GetBytes(BrowserCastPage.Html);
                var header = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nCache-Control: no-store\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, token).ConfigureAwait(false);
                await stream.WriteAsync(bodyBytes, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                await Task.Delay(50, token).ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrEmpty(wsKey))
            {
                await WriteHttpErrorAsync(stream, 404, "Not Found", token).ConfigureAwait(false);
                return;
            }

            var accept = ComputeWebSocketAcceptKey(wsKey);
            var response =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);

            using var ws = WebSocket.CreateFromStream(
                stream,
                new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(15) });

            peer = new SignalingPeerContext
            {
                ConnectionId = connId,
                RemoteEndpoint = remote,
                Socket = ws
            };
            _peers[connId] = peer;

            // Send initial server hello immediately
            var settings = _settingsProvider();
            await SendAsync(peer, SignalingTypes.Hello, new
            {
                deviceId = _identity.DeviceId,
                name = settings.DeviceName,
                platform = "windows",
                publicKeySpki = _identity.PublicKeySpkiBase64,
                fingerprint = _identity.FingerprintHex,
                protocolVersion = 1
            }, token).ConfigureAwait(false);

            await ReceiveLoopAsync(peer, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Debug("Signaling", $"Peer {connId} disconnected ({ex.GetType().Name})");
        }
        finally
        {
            if (peer is not null)
            {
                _peers.TryRemove(connId, out _);
                if (peer.IsApprovedForSession)
                    SessionStopped?.Invoke(peer, "Connection closed");
                peer.FrameCipher?.Dispose();
                peer.EphemeralEcdh?.Dispose();
                peer.SendLock.Dispose();
            }
            client.Dispose();
        }
    }

    private async Task ReceiveLoopAsync(SignalingPeerContext peer, CancellationToken token)
    {
        var buffer = new byte[8192];
        while (!token.IsCancellationRequested && peer.Socket.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            var oversized = false;

            do
            {
                result = await peer.Socket.ReceiveAsync(buffer, token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return;

                var limit = result.MessageType == WebSocketMessageType.Binary ? MaxBinaryFrameBytes : MaxMessageBytes;
                if (ms.Length + result.Count > limit)
                {
                    oversized = true;
                    break;
                }

                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            if (oversized)
            {
                var err = ErrorCatalog.MalformedSignaling($"Message exceeded frame limit");
                await SendErrorAsync(peer, err, token).ConfigureAwait(false);
                SecurityAlert?.Invoke(err);
                return;
            }

            if (result.MessageType == WebSocketMessageType.Binary)
            {
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession)
                {
                    await SendErrorAsync(peer, ErrorCatalog.UnauthenticatedSession(), token).ConfigureAwait(false);
                    SecurityAlert?.Invoke(ErrorCatalog.UnauthenticatedSession());
                    return;
                }

                var bin = ms.ToArray();
                // In Hub Server Mode, relay opaque encrypted frames to other approved peers in the same room!
                if (_settingsProvider().HubServerModeEnabled && !string.IsNullOrEmpty(peer.RoomId))
                {
                    await RelayBinaryToRoomPeersAsync(peer, bin, token).ConfigureAwait(false);
                }

                if (peer.FrameCipher is not null && peer.FrameCipher.TryDecryptFrame(bin, out var frame) && frame is not null)
                {
                    VideoFrameReceived?.Invoke(peer, frame);
                }
                continue;
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                await SendErrorAsync(peer, ErrorCatalog.MalformedSignaling("Unsupported WebSocket frame type"), token).ConfigureAwait(false);
                continue;
            }

            var json = Encoding.UTF8.GetString(ms.ToArray());
            await HandleMessageAsync(peer, json, token).ConfigureAwait(false);
        }
    }

    private async Task HandleMessageAsync(SignalingPeerContext peer, string json, CancellationToken token)
    {
        SignalingMessage? msg;
        try
        {
            msg = JsonSerializer.Deserialize<SignalingMessage>(json);
        }
        catch
        {
            var err = ErrorCatalog.MalformedSignaling("Invalid JSON payload");
            await SendErrorAsync(peer, err, token).ConfigureAwait(false);
            SecurityAlert?.Invoke(err);
            return;
        }

        if (msg is null || msg.Version != 1 || string.IsNullOrWhiteSpace(msg.Type))
        {
            var err = ErrorCatalog.MalformedSignaling("Unsupported protocol version or missing message type");
            await SendErrorAsync(peer, err, token).ConfigureAwait(false);
            SecurityAlert?.Invoke(err);
            return;
        }

        // Replay protection on every message that supplies a nonce
        if (!string.IsNullOrEmpty(msg.Nonce) && !peer.ReplayGuard.TryAccept(msg.Nonce))
        {
            var err = ErrorCatalog.ReplayDetected();
            await SendErrorAsync(peer, err, token).ConfigureAwait(false);
            SecurityAlert?.Invoke(err);
            return;
        }

        switch (msg.Type)
        {
            case SignalingTypes.Hello:
                await HandleHelloAsync(peer, msg.Payload, token).ConfigureAwait(false);
                break;

            case SignalingTypes.PairRequest:
                await HandlePairRequestAsync(peer, msg.Payload, token).ConfigureAwait(false);
                break;

            case SignalingTypes.SessionStart:
                await HandleSessionStartAsync(peer, msg.Payload, token).ConfigureAwait(false);
                break;

            case SignalingTypes.SessionStop:
                peer.IsApprovedForSession = false;
                var stopReason = TryGetString(msg.Payload, "reason") ?? "Stopped by peer";
                SessionStopped?.Invoke(peer, stopReason);
                break;

            case SignalingTypes.SdpOffer:
            case SignalingTypes.SdpAnswer:
            case SignalingTypes.IceCandidate:
                if (!peer.IsApprovedForSession)
                {
                    await SendErrorAsync(peer, ErrorCatalog.UnauthenticatedSession(), token).ConfigureAwait(false);
                    SecurityAlert?.Invoke(ErrorCatalog.UnauthenticatedSession());
                    return;
                }
                SdpOrIceReceived?.Invoke(peer, msg.Type, msg.Payload.GetRawText());
                break;

            case SignalingTypes.StatsReport:
                if (peer.IsApprovedForSession)
                {
                    try
                    {
                        var stats = JsonSerializer.Deserialize<SessionStats>(msg.Payload.GetRawText());
                        if (stats is not null)
                            StatsReceived?.Invoke(peer, stats);
                    }
                    catch { }
                }
                break;

            case SignalingTypes.Ping:
                await SendAsync(peer, SignalingTypes.Pong, new { echoTs = msg.TimestampMs }, token).ConfigureAwait(false);
                break;

            case SignalingTypes.PairRevoke:
                if (!string.IsNullOrEmpty(peer.PeerDeviceId))
                    _store.RevokeTrustedDevice(peer.PeerDeviceId);
                peer.IsApprovedForSession = false;
                peer.IsAuthenticated = false;
                SessionStopped?.Invoke(peer, "Peer revoked trust");
                break;

            case SignalingTypes.HubJoinRoom:
                if (!_settingsProvider().HubServerModeEnabled)
                {
                    await SendErrorAsync(peer, ErrorCatalog.MalformedSignaling("Hub Server mode is disabled in receiver Settings."), token).ConfigureAwait(false);
                    break;
                }
                var room = (TryGetString(msg.Payload, "roomId") ?? "default").Trim().ToLowerInvariant();
                peer.RoomId = room.Length > 32 ? room[..32] : room;
                peer.IsAuthenticated = true;
                peer.IsApprovedForSession = true;
                await BroadcastHubPeerListAsync(peer.RoomId, token).ConfigureAwait(false);
                _logger.Info("Hub", $"{peer.PeerDisplayName ?? peer.ConnectionId} joined room '{peer.RoomId}'");
                break;

            case SignalingTypes.RemoteMediaControl:
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession)
                {
                    await SendErrorAsync(peer, ErrorCatalog.UnauthenticatedSession(), token).ConfigureAwait(false);
                    break;
                }
                if (!_settingsProvider().AllowRemoteMediaControl)
                {
                    await SendErrorAsync(peer, ErrorCatalog.MalformedSignaling("Remote media control is disabled in Settings."), token).ConfigureAwait(false);
                    break;
                }
                var action = TryGetString(msg.Payload, "action") ?? "";
                if (!string.IsNullOrWhiteSpace(action))
                    RemoteMediaControlRequested?.Invoke(peer, action);
                break;

            case SignalingTypes.RemoteInput:
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession)
                {
                    await SendErrorAsync(peer, ErrorCatalog.UnauthenticatedSession(), token).ConfigureAwait(false);
                    break;
                }
                if (!_settingsProvider().AllowRemoteDeviceControl)
                {
                    await SendErrorAsync(peer, ErrorCatalog.MalformedSignaling("Remote device control is disabled in Settings."), token).ConfigureAwait(false);
                    break;
                }
                RemoteInputRequested?.Invoke(peer, msg.Payload.Clone());
                break;

            case SignalingTypes.RemoteFileListRequest:
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession)
                {
                    await SendErrorAsync(peer, ErrorCatalog.UnauthenticatedSession(), token).ConfigureAwait(false);
                    break;
                }
                var reqPath = TryGetString(msg.Payload, "path") ?? "";
                if (!_settingsProvider().AllowRemoteFileAccess)
                {
                    var denied = new RemoteFileListResponse(reqPath, "", false, "Remote file access is disabled in Settings & Trust.", []);
                    await SendAsync(peer, SignalingTypes.RemoteFileListResponse, denied, token).ConfigureAwait(false);
                    break;
                }
                RemoteFileListRequested?.Invoke(peer, reqPath);
                break;

            case SignalingTypes.RemoteFileListResponse:
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession)
                    break;
                try
                {
                    var resp = JsonSerializer.Deserialize<RemoteFileListResponse>(msg.Payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (resp is not null) RemoteFileListReceived?.Invoke(peer, resp);
                }
                catch { }
                break;

            case SignalingTypes.RemoteFileOpen:
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession)
                {
                    await SendErrorAsync(peer, ErrorCatalog.UnauthenticatedSession(), token).ConfigureAwait(false);
                    break;
                }
                var openPath = TryGetString(msg.Payload, "path") ?? "";
                if (!_settingsProvider().AllowRemoteFileAccess)
                {
                    var denied = new RemoteFileOpenResult(false, openPath, "Remote file access is disabled in Settings & Trust.");
                    await SendAsync(peer, SignalingTypes.RemoteFileOpenResult, denied, token).ConfigureAwait(false);
                    break;
                }
                RemoteFileOpenRequested?.Invoke(peer, openPath);
                break;

            case SignalingTypes.RemoteFileOpenResult:
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession)
                    break;
                try
                {
                    var res = JsonSerializer.Deserialize<RemoteFileOpenResult>(msg.Payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (res is not null) RemoteFileOpenResultReceived?.Invoke(peer, res);
                }
                catch { }
                break;

            case SignalingTypes.RemoteFileDownloadRequest:
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession)
                {
                    await SendErrorAsync(peer, ErrorCatalog.UnauthenticatedSession(), token).ConfigureAwait(false);
                    break;
                }
                var dlPath = TryGetString(msg.Payload, "path") ?? "";
                if (!_settingsProvider().AllowRemoteFileAccess)
                {
                    await SendAsync(peer, SignalingTypes.RemoteFileTransferError,
                        new RemoteFileTransferError("denied", "Remote file access is disabled in Settings & Trust."), token).ConfigureAwait(false);
                    break;
                }
                RemoteFileDownloadRequested?.Invoke(peer, dlPath);
                break;

            case SignalingTypes.RemoteFileTransferStart:
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession) break;
                try
                {
                    var st = JsonSerializer.Deserialize<RemoteFileTransferStart>(msg.Payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (st is not null) RemoteFileTransferStarted?.Invoke(peer, st);
                }
                catch { }
                break;

            case SignalingTypes.RemoteFileTransferChunk:
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession) break;
                try
                {
                    var ck = JsonSerializer.Deserialize<RemoteFileTransferChunk>(msg.Payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (ck is not null) RemoteFileTransferChunkReceived?.Invoke(peer, ck);
                }
                catch { }
                break;

            case SignalingTypes.RemoteFileTransferError:
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession) break;
                try
                {
                    var er = JsonSerializer.Deserialize<RemoteFileTransferError>(msg.Payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (er is not null) RemoteFileTransferErrorReceived?.Invoke(peer, er);
                }
                catch { }
                break;

            case SignalingTypes.ChatMessage:
                if (!peer.IsAuthenticated || !peer.IsApprovedForSession) break;
                var chatText = TryGetString(msg.Payload, "text") ?? "";
                var chatAudio = TryGetString(msg.Payload, "audioBase64") ?? "";
                if (!string.IsNullOrWhiteSpace(chatText) || !string.IsNullOrWhiteSpace(chatAudio))
                {
                    var chatSender = TryGetString(msg.Payload, "sender") ?? (peer.PeerDisplayName ?? "Peer");
                    var chatRole = TryGetString(msg.Payload, "role") ?? "sender";
                    var chatTs = msg.Payload.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out var tsVal)
                        ? tsVal : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var dur = msg.Payload.TryGetProperty("durationSec", out var dEl) && dEl.TryGetInt32(out var dv) ? dv : 0;
                    var sr = msg.Payload.TryGetProperty("sampleRate", out var sEl) && sEl.TryGetInt32(out var sv) ? sv : 16000;
                    ChatMessageReceived?.Invoke(peer, new ChatEntry(chatSender, chatRole, chatText, chatTs, false, chatAudio, dur, sr));
                }
                break;

            default:
                await SendErrorAsync(peer, ErrorCatalog.MalformedSignaling($"Unknown message type: {msg.Type}"), token).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleHelloAsync(SignalingPeerContext peer, JsonElement payload, CancellationToken token)
    {
        var deviceId = TryGetString(payload, "deviceId");
        var name = TryGetString(payload, "name");
        var spki = TryGetString(payload, "publicKeySpki");
        var claimedFp = TryGetString(payload, "fingerprint");
        var platformStr = TryGetString(payload, "platform");

        if (string.IsNullOrWhiteSpace(deviceId) ||
            string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(spki))
        {
            await SendErrorAsync(peer, ErrorCatalog.MalformedSignaling("Hello missing required identity fields"), token).ConfigureAwait(false);
            return;
        }

        string computedFp;
        try
        {
            computedFp = DeviceIdentity.ComputeFingerprintFromSpkiBase64(spki);
        }
        catch
        {
            await SendErrorAsync(peer, ErrorCatalog.MalformedSignaling("Invalid public key SPKI encoding"), token).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrEmpty(claimedFp) && !DeviceIdentity.FixedTimeEqualsHex(claimedFp, computedFp))
        {
            await SendErrorAsync(peer, ErrorCatalog.MalformedSignaling("Public key fingerprint mismatch"), token).ConfigureAwait(false);
            return;
        }

        peer.PeerDeviceId = deviceId;
        peer.PeerDisplayName = name.Length > 64 ? name[..64] : name;
        peer.PeerPlatform = Enum.TryParse<PlatformKind>(platformStr, true, out var plat) ? plat : PlatformKind.Unknown;
        peer.PeerPublicKeySpki = spki;
        peer.PeerFingerprintHex = computedFp;

        var challenge = DeviceIdentity.GenerateNonceBase64(24);
        peer.LastChallengeNonce = challenge;
        peer.EphemeralEcdh?.Dispose();
        var (ecdh, ecdhPub) = SessionFrameCipher.CreateEphemeralKeyPair();
        peer.EphemeralEcdh = ecdh;

        await SendAsync(peer, SignalingTypes.PairChallenge, new { challenge, ecdhPub }, token).ConfigureAwait(false);
        _logger.Info("Signaling", $"Hello accepted from {peer.PeerDisplayName} ({peer.PeerPlatform})");
    }

    private async Task HandlePairRequestAsync(SignalingPeerContext peer, JsonElement payload, CancellationToken token)
    {
        if (string.IsNullOrEmpty(peer.PeerDeviceId) ||
            string.IsNullOrEmpty(peer.PeerPublicKeySpki) ||
            string.IsNullOrEmpty(peer.PeerFingerprintHex) ||
            string.IsNullOrEmpty(peer.LastChallengeNonce))
        {
            await SendErrorAsync(peer, ErrorCatalog.UnauthenticatedSession(), token).ConfigureAwait(false);
            return;
        }

        // Verify signature proving peer owns private key matching hello SPKI
        var signature = TryGetString(payload, "signature");
        if (string.IsNullOrWhiteSpace(signature) ||
            !DeviceIdentity.VerifyUtf8Signature(peer.PeerPublicKeySpki, peer.LastChallengeNonce, signature))
        {
            var err = ErrorCatalog.MalformedSignaling("Invalid peer identity signature");
            await SendErrorAsync(peer, err, token).ConfigureAwait(false);
            SecurityAlert?.Invoke(err);
            return;
        }

        var methodStr = TryGetString(payload, "method");
        var method = Enum.TryParse<PairingMethod>(methodStr, true, out var parsedMethod) ? parsedMethod : PairingMethod.Lan;

        // Validate QR token or Invitation code when used
        if (method == PairingMethod.QrCode)
        {
            var qrToken = TryGetString(payload, "qrToken") ?? string.Empty;
            var qrCheck = _qrService.TryConsumeToken(qrToken);
            if (!qrCheck.IsValid)
            {
                await SendErrorAsync(peer, qrCheck.Error ?? ErrorCatalog.QrInvalid(), token).ConfigureAwait(false);
                await SendAsync(peer, SignalingTypes.PairDecision, new { approved = false, reason = qrCheck.Error?.Title ?? "Invalid QR" }, token).ConfigureAwait(false);
                return;
            }
        }
        else if (method == PairingMethod.InvitationCode)
        {
            var inviteCode = TryGetString(payload, "inviteCode") ?? string.Empty;
            var codeCheck = _inviteService.VerifyAndConsume(inviteCode);
            if (!codeCheck.IsValid)
            {
                await SendErrorAsync(peer, codeCheck.Error ?? ErrorCatalog.InviteInvalid(), token).ConfigureAwait(false);
                await SendAsync(peer, SignalingTypes.PairDecision, new { approved = false, reason = codeCheck.Error?.Title ?? "Invalid code" }, token).ConfigureAwait(false);
                return;
            }
        }

        peer.IsAuthenticated = true;

        // Derive optional AES-256-GCM ephemeral session key if peer supplied ecdhPub (used by cross-platform Windows<->Android stream)
        var peerEcdhPub = TryGetString(payload, "ecdhPub");
        if (!string.IsNullOrWhiteSpace(peerEcdhPub) && peer.EphemeralEcdh is not null)
        {
            try
            {
                peer.FrameCipher?.Dispose();
                peer.FrameCipher = SessionFrameCipher.DeriveFromEcdh(peer.EphemeralEcdh, peerEcdhPub, peer.LastChallengeNonce);
            }
            catch (Exception ex)
            {
                _logger.Warn("Security", $"ECDH key derivation skipped ({ex.GetType().Name})");
            }
        }

        var trusted = _store.GetTrustedDevice(peer.PeerDeviceId);
        var isTrustedMatch = trusted is not null &&
                             DeviceIdentity.FixedTimeEqualsHex(trusted.FingerprintHex, peer.PeerFingerprintHex);

        var settings = _settingsProvider();
        PairingDecision decision;

        if (isTrustedMatch && settings.AutoAcceptTrustedDevices)
        {
            decision = new PairingDecision(true, true, "Trusted device");
        }
        else if (ApprovalHandler is not null)
        {
            var req = new PairingRequestInfo
            {
                RequestId = Guid.NewGuid().ToString("N")[..12],
                PeerDeviceId = peer.PeerDeviceId,
                PeerDisplayName = peer.PeerDisplayName ?? "Unknown device",
                PeerPlatform = peer.PeerPlatform,
                PeerFingerprintHex = peer.PeerFingerprintHex,
                PeerPublicKeySpkiBase64 = peer.PeerPublicKeySpki,
                Method = method,
                IsPreviouslyTrusted = isTrustedMatch
            };
            decision = await ApprovalHandler(req).ConfigureAwait(false);
        }
        else
        {
            // Secure-by-default: reject unknown peers when no receiver approval UI is attached
            decision = new PairingDecision(false, false, "Receiver approval is required");
        }

        if (!decision.Approved)
        {
            peer.IsApprovedForSession = false;
            await SendAsync(peer, SignalingTypes.PairDecision, new { approved = false, reason = decision.Reason }, token).ConfigureAwait(false);
            _logger.Info("Security", $"Pairing rejected for {peer.PeerDisplayName}");
            return;
        }

        peer.IsApprovedForSession = true;
        if (decision.RememberAsTrusted)
        {
            _store.SaveTrustedDevice(new TrustedDevice
            {
                DeviceId = peer.PeerDeviceId,
                DisplayName = peer.PeerDisplayName ?? "Device",
                Platform = peer.PeerPlatform,
                PublicKeySpkiBase64 = peer.PeerPublicKeySpki,
                FingerprintHex = peer.PeerFingerprintHex,
                PairedVia = method,
                PairedAtUtc = trusted?.PairedAtUtc ?? DateTimeOffset.UtcNow,
                LastConnectedUtc = DateTimeOffset.UtcNow
            });
        }

        await SendAsync(peer, SignalingTypes.PairDecision, new
        {
            approved = true,
            reason = "Approved",
            remembered = decision.RememberAsTrusted
        }, token).ConfigureAwait(false);

        _logger.Info("Security", $"Pairing approved for {peer.PeerDisplayName} via {method}");
    }

    private async Task HandleSessionStartAsync(SignalingPeerContext peer, JsonElement payload, CancellationToken token)
    {
        if (!peer.IsAuthenticated || !peer.IsApprovedForSession)
        {
            var err = ErrorCatalog.UnauthenticatedSession();
            await SendErrorAsync(peer, err, token).ConfigureAwait(false);
            SecurityAlert?.Invoke(err);
            return;
        }

        StreamConfig config;
        try
        {
            config = JsonSerializer.Deserialize<StreamConfig>(payload.GetRawText()) ?? StreamConfig.Baseline720p;
        }
        catch
        {
            config = StreamConfig.Baseline720p;
        }

        await SendAsync(peer, SignalingTypes.SessionReady, new { accepted = true, config }, token).ConfigureAwait(false);
        SessionStartRequested?.Invoke(peer, config);
    }

    private async Task RelayBinaryToRoomPeersAsync(SignalingPeerContext sender, byte[] data, CancellationToken token)
    {
        foreach (var target in _peers.Values)
        {
            if (target.ConnectionId == sender.ConnectionId || target.RoomId != sender.RoomId || target.Socket.State != WebSocketState.Open)
                continue;
            await target.SendLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (target.Socket.State == WebSocketState.Open)
                    await target.Socket.SendAsync(data, WebSocketMessageType.Binary, true, token).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                target.SendLock.Release();
            }
        }
    }

    private async Task BroadcastHubPeerListAsync(string roomId, CancellationToken token)
    {
        var members = _peers.Values
            .Where(p => p.RoomId == roomId)
            .Select(p => new { id = p.PeerDeviceId ?? p.ConnectionId, name = p.PeerDisplayName ?? "Peer", platform = p.PeerPlatform.ToString() })
            .ToArray();
        foreach (var target in _peers.Values.Where(p => p.RoomId == roomId))
        {
            try { await SendAsync(target, SignalingTypes.HubPeerList, new { roomId, peers = members }, token).ConfigureAwait(false); }
            catch { }
        }
    }

    public async Task<bool> SendEncryptedVoiceFrameAsync(SignalingPeerContext peer, byte[] pcm16Bytes, int sampleRate = 16000, int channels = 1, CancellationToken cancellationToken = default)
    {
        if (peer.FrameCipher is null || peer.Socket.State != WebSocketState.Open || pcm16Bytes.Length < 2)
            return false;
        var encrypted = peer.FrameCipher.EncryptFrame(pcm16Bytes, sampleRate, channels, SessionFrameCipher.FlagVoiceAudio);
        await peer.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (peer.Socket.State != WebSocketState.Open) return false;
            await peer.Socket.SendAsync(encrypted, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            peer.SendLock.Release();
        }
    }

    public Task SendChatMessageAsync(SignalingPeerContext peer, string sender, string text, string role = "receiver", CancellationToken cancellationToken = default, string audioBase64 = "", int durationSec = 0, int sampleRate = 16000)
        => SendAsync(peer, SignalingTypes.ChatMessage, new
        {
            sender,
            role,
            text = text.Trim().Length > 500 ? text.Trim()[..500] : text.Trim(),
            audioBase64,
            durationSec,
            sampleRate,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }, cancellationToken);

    public async Task SendAsync(SignalingPeerContext peer, string type, object payload, CancellationToken cancellationToken = default)
    {
        if (peer.Socket.State != WebSocketState.Open)
            return;

        var msg = new SignalingMessage
        {
            Version = 1,
            Type = type,
            Nonce = DeviceIdentity.GenerateNonceBase64(16),
            Payload = JsonSerializer.SerializeToElement(payload)
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg);
        await peer.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (peer.Socket.State == WebSocketState.Open)
                await peer.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            peer.SendLock.Release();
        }
    }

    private Task SendErrorAsync(SignalingPeerContext peer, ErrorInfo err, CancellationToken token)
        => SendAsync(peer, SignalingTypes.Error, new { code = err.Code, title = err.Title, message = err.Message, retryable = err.Retryable }, token);

    private static async Task<(bool Ok, string? Key, string Path)> ReadHttpUpgradeHeaderAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[4096];
        var total = 0;
        var text = new StringBuilder();

        while (total < 16384)
        {
            var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0)
                return (false, null, "");

            total += read;
            text.Append(Encoding.ASCII.GetString(buffer, 0, read));
            var raw = text.ToString();
            if (raw.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var lines = raw.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0 || !lines[0].StartsWith("GET ", StringComparison.OrdinalIgnoreCase))
                    return (false, null, "");

                var parts = lines[0].Split(' ');
                if (parts.Length < 2)
                    return (false, null, "");

                var reqPath = parts[1];
                if (reqPath == "/" || reqPath.StartsWith("/cast", StringComparison.OrdinalIgnoreCase) || reqPath.StartsWith("/favicon.ico", StringComparison.OrdinalIgnoreCase))
                    return (true, null, reqPath);

                if (!reqPath.StartsWith(PathPrefix, StringComparison.OrdinalIgnoreCase))
                    return (false, null, reqPath);

                string? wsKey = null;
                foreach (var line in lines.Skip(1))
                {
                    if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                        wsKey = line["Sec-WebSocket-Key:".Length..].Trim();
                }

                return (!string.IsNullOrEmpty(wsKey), wsKey, reqPath);
            }
        }

        return (false, null, "");
    }

    private static Task WriteHttpErrorAsync(NetworkStream stream, int code, string reason, CancellationToken token)
    {
        var body = $"HTTP/1.1 {code} {reason}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
        return stream.WriteAsync(Encoding.ASCII.GetBytes(body), token).AsTask();
    }

    private static string ComputeWebSocketAcceptKey(string wsKey)
        => Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey.Trim() + WsMagicGuid)));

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
        if (_cts is null)
            return;

        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        _listener = null;

        foreach (var peer in _peers.Values)
        {
            try { peer.Socket.Dispose(); } catch { }
        }
        _peers.Clear();

        if (_acceptTask is not null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { }
        }

        _cts.Dispose();
        _cts = null;
    }
}
