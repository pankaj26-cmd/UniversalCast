package org.universalcast.app.signaling

import org.json.JSONObject
import org.universalcast.app.model.PairingMethod
import org.universalcast.app.model.PlatformKind
import org.universalcast.app.security.EncryptedVideoFrame
import org.universalcast.app.security.SessionFrameCipher
import org.universalcast.app.security.TrustStore
import org.universalcast.app.security.TrustedDevice
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.IOException
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.KeyPair
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
import java.util.UUID
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicBoolean

data class IncomingPairingRequest(
    val peerDeviceId: String,
    val peerName: String,
    val peerPlatform: PlatformKind,
    val peerFingerprintHex: String,
    val peerPublicKeySpki: String,
    val method: PairingMethod
)

data class PairingDecision(
    val approved: Boolean,
    val rememberTrusted: Boolean,
    val reason: String = ""
)

/**
 * Pure Kotlin RFC 6455 WebSocket signaling server listening on TCP port 48210 (/ws/v1).
 * Interoperates byte-for-byte with Windows LocalSignalingServer/LocalSignalingClient.
 */
class LocalSignalingServer(
    private val trustStore: TrustStore,
    private val displayNameProvider: () -> String,
    private val qrTokenValidator: (String) -> Pair<Boolean, String>,
    private val inviteCodeValidator: (String) -> Pair<Boolean, String>,
    private val onApprovalNeeded: (IncomingPairingRequest, (PairingDecision) -> Unit) -> Unit,
    private val onSessionStarted: (peerName: String, width: Int, height: Int, fps: Int) -> Unit,
    private val onVideoFrameReceived: (EncryptedVideoFrame) -> Unit,
    private val onSessionStopped: (reason: String) -> Unit,
    private val onDiagnostic: (String) -> Unit = {},
    private val onRemoteMediaControl: (String) -> Unit = {},
    private val onRemoteFileListRequested: (String, (JSONObject) -> Unit) -> Unit = { _, _ -> },
    private val onRemoteFileListReceived: (JSONObject) -> Unit = {},
    private val onRemoteFileOpenRequested: (String, (Boolean, String, String) -> Unit) -> Unit = { _, _ -> },
    private val onRemoteFileOpenResultReceived: (Boolean, String, String) -> Unit = { _, _, _ -> },
    private val onRemoteFileDownloadRequested: (String, (JSONObject) -> Unit, (JSONObject) -> Unit, (JSONObject) -> Unit) -> Unit = { _, _, _, _ -> },
    private val onRemoteFileTransferStart: (JSONObject) -> Unit = {},
    private val onRemoteFileTransferChunk: (JSONObject) -> Unit = {},
    private val onRemoteFileTransferError: (JSONObject) -> Unit = {},
    private val browserCastHtmlProvider: () -> String = { "<html><body>UniversalCast Web Sender</body></html>" },
    private val browserWatchHtmlProvider: () -> String = { "<html><body>UniversalCast Live Viewer</body></html>" },
    private val watchTokenProvider: () -> String = { "" },
    private val autoAcceptTrustedProvider: () -> Boolean = { false },
    private val onChatMessageReceived: (sender: String, role: String, text: String, ts: Long) -> Unit = { _, _, _, _ -> },
    private val onVoiceNoteReceived: (sender: String, audioB64: String, durationSec: Int, sampleRate: Int) -> Unit = { _, _, _, _ -> }
) {
    private val running = AtomicBoolean(false)
    private var serverSocket: ServerSocket? = null
    private val activeSockets = CopyOnWriteArrayList<Socket>()
    private val mjpegClients = CopyOnWriteArrayList<Pair<Socket, BufferedOutputStream>>()
    @Volatile private var activeSender: ((String, JSONObject) -> Unit)? = null
    @Volatile private var activeVoiceSender: ((ByteArray, Int, Int) -> Unit)? = null
    @Volatile private var lastBroadcastMs: Long = 0L
    var listeningPort: Int = 48210
        private set

    fun broadcastMjpegFrame(jpegBytes: ByteArray) {
        if (mjpegClients.isEmpty() || jpegBytes.isEmpty()) return
        val now = System.currentTimeMillis()
        if (now - lastBroadcastMs < 45L) return // cap ~20 FPS smooth
        lastBroadcastMs = now

        val header = ("--ucframe\r\nContent-Type: image/jpeg\r\nContent-Length: ${jpegBytes.size}\r\n\r\n")
            .toByteArray(Charsets.US_ASCII)
        val tail = "\r\n".toByteArray(Charsets.US_ASCII)

        for (pair in mjpegClients) {
            val (sock, out) = pair
            try {
                if (sock.isClosed) {
                    mjpegClients.remove(pair)
                    continue
                }
                synchronized(out) {
                    out.write(header)
                    out.write(jpegBytes)
                    out.write(tail)
                    out.flush()
                }
            } catch (_: Exception) {
                mjpegClients.remove(pair)
                try { sock.close() } catch (_: Exception) {}
            }
        }
    }

    fun sendToActivePeer(type: String, payload: JSONObject): Boolean {
        val sender = activeSender ?: return false
        Thread({
            try { sender(type, payload) } catch (_: Exception) {}
        }, "uc-ws-send").apply { isDaemon = true; start() }
        return true
    }

    fun sendEncryptedVoiceToPeer(pcm16Bytes: ByteArray, sampleRate: Int = 16000, channels: Int = 1): Boolean {
        val sender = activeVoiceSender ?: return false
        Thread({
            try { sender(pcm16Bytes, sampleRate, channels) } catch (_: Exception) {}
        }, "uc-ws-voice").apply { isDaemon = true; start() }
        return true
    }

    fun sendChatMessage(sender: String, text: String, role: String = "receiver", audioBase64: String = "", durationSec: Int = 0, sampleRate: Int = 16000): Boolean =
        sendToActivePeer("chat_message", JSONObject()
            .put("sender", sender)
            .put("role", role)
            .put("text", text.trim().take(500))
            .put("audioBase64", audioBase64)
            .put("durationSec", durationSec)
            .put("sampleRate", sampleRate)
            .put("ts", System.currentTimeMillis()))

    fun start(preferredPort: Int = 48210): Int {
        if (running.getAndSet(true)) return listeningPort
        val ss = try {
            ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress("0.0.0.0", preferredPort), 50)
            }
        } catch (_: Exception) {
            ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress("0.0.0.0", 0), 50)
            }
        }
        serverSocket = ss
        listeningPort = ss.localPort
        Thread({
            while (running.get()) {
                try {
                    val client = ss.accept()
                    client.tcpNoDelay = true
                    activeSockets.add(client)
                    Thread({ handleClient(client) }, "uc-ws-peer").apply { isDaemon = true; start() }
                } catch (_: Exception) {
                    if (!running.get()) break
                }
            }
        }, "uc-ws-accept").apply { isDaemon = true; start() }
        return listeningPort
    }

    fun stopAllSessions(reason: String = "Stopped by receiver") {
        for (sock in activeSockets) {
            try { sock.close() } catch (_: Exception) {}
        }
        activeSockets.clear()
        onSessionStopped(reason)
    }

    fun stop() {
        running.set(false)
        for ((sock, _) in mjpegClients) {
            try { sock.close() } catch (_: Exception) {}
        }
        mjpegClients.clear()
        stopAllSessions("Receiver stopped")
        try { serverSocket?.close() } catch (_: Exception) {}
        serverSocket = null
    }

    private fun handleClient(socket: Socket) {
        val writeLock = Any()
        var peerId = ""
        var peerName = "Peer"
        var peerPlatform = PlatformKind.UNKNOWN
        var peerSpki = ""
        var peerFp = ""
        var lastChallenge = ""
        var ephemeralEcdh: KeyPair? = null
        var frameCipher: SessionFrameCipher? = null
        var authenticated = false
        var approved = false

        try {
            val rawIn = BufferedInputStream(socket.getInputStream())
            val rawOut = BufferedOutputStream(socket.getOutputStream())
            val dataIn = DataInputStream(rawIn)

            // 1. Read HTTP Upgrade request
            val headerBytes = ByteArrayOutputStream()
            var prev3 = 0; var prev2 = 0; var prev1 = 0
            while (headerBytes.size() < 16384) {
                val b = rawIn.read()
                if (b == -1) return
                headerBytes.write(b)
                if (prev3 == '\r'.code && prev2 == '\n'.code && prev1 == '\r'.code && b == '\n'.code) break
                prev3 = prev2; prev2 = prev1; prev1 = b
            }
            val headerText = headerBytes.toString("US-ASCII")
            val requestLine = headerText.lineSequence().firstOrNull() ?: return
            val reqPath = requestLine.split(" ").getOrNull(1) ?: ""
            val wsKey = headerText.lineSequence()
                .firstOrNull { it.startsWith("Sec-WebSocket-Key:", ignoreCase = true) }
                ?.substringAfter(":")?.trim()

            fun writeHttpAndClose(status: String, contentType: String, body: ByteArray) {
                val httpResp = "HTTP/1.1 $status\r\n" +
                    "Content-Type: $contentType\r\n" +
                    "Content-Length: ${body.size}\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "Access-Control-Allow-Origin: *\r\n" +
                    "Connection: close\r\n\r\n"
                rawOut.write(httpResp.toByteArray(Charsets.US_ASCII))
                if (body.isNotEmpty()) rawOut.write(body)
                rawOut.flush()
                try { socket.shutdownOutput() } catch (_: Exception) {}
                try { Thread.sleep(80) } catch (_: Exception) {}
            }

            if (wsKey.isNullOrBlank() && reqPath.startsWith("/favicon.ico", ignoreCase = true)) {
                writeHttpAndClose("204 No Content", "image/x-icon", ByteArray(0))
                return
            }

            if (wsKey.isNullOrBlank() && reqPath.startsWith("/health", ignoreCase = true)) {
                val json = """{"ok":true,"author":"Pankaj (pankaj26-cmd)"}""".toByteArray(Charsets.UTF_8)
                writeHttpAndClose("200 OK", "application/json", json)
                return
            }

            // Serve zero-install shareable Browser Cast web app at GET / or GET /cast
            if (wsKey.isNullOrBlank() && (reqPath == "/" || reqPath.startsWith("/cast", ignoreCase = true))) {
                writeHttpAndClose("200 OK", "text/html; charset=utf-8", browserCastHtmlProvider().toByteArray(Charsets.UTF_8))
                return
            }

            // Serve zero-install Browser Watch viewer at GET /watch?t=<token>
            if (wsKey.isNullOrBlank() && reqPath.startsWith("/watch", ignoreCase = true)) {
                writeHttpAndClose("200 OK", "text/html; charset=utf-8", browserWatchHtmlProvider().toByteArray(Charsets.UTF_8))
                return
            }

            // Stream live MJPEG video to ANY browser display (Smart TV / PC / Mac / iPad) over plain HTTP
            if (wsKey.isNullOrBlank() && reqPath.startsWith("/stream.mjpeg", ignoreCase = true)) {
                val expectedToken = watchTokenProvider()
                val query = reqPath.substringAfter("?", "")
                val providedToken = query.split("&")
                    .firstOrNull { it.startsWith("t=") || it.startsWith("room=") }
                    ?.substringAfter("=")
                    ?.trim() ?: ""
                if (expectedToken.isNotBlank() && !expectedToken.equals(providedToken, ignoreCase = true)) {
                    writeHttpAndClose("403 Forbidden", "text/plain", "Invalid watch token".toByteArray(Charsets.UTF_8))
                    return
                }
                val hdr = "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: multipart/x-mixed-replace; boundary=ucframe\r\n" +
                    "Cache-Control: no-cache, no-store, must-revalidate\r\n" +
                    "Pragma: no-cache\r\n" +
                    "Connection: close\r\n\r\n"
                rawOut.write(hdr.toByteArray(Charsets.US_ASCII))
                rawOut.flush()
                val entry = socket to rawOut
                mjpegClients.add(entry)
                // Keep socket alive until client disconnects or server stops
                try {
                    while (running.get() && !socket.isClosed) {
                        if (rawIn.read() == -1) break
                    }
                } catch (_: Exception) {
                } finally {
                    mjpegClients.remove(entry)
                }
                return
            }

            if (wsKey.isNullOrBlank()) return

            val accept = Base64.getEncoder().encodeToString(
                MessageDigest.getInstance("SHA-1")
                    .digest((wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").toByteArray(Charsets.US_ASCII))
            )
            val resp = "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                "Sec-WebSocket-Accept: $accept\r\n\r\n"
            rawOut.write(resp.toByteArray(Charsets.US_ASCII))
            rawOut.flush()

            fun sendJson(type: String, payload: JSONObject) {
                val nonce = ByteArray(16).also { SecureRandom().nextBytes(it) }
                val env = JSONObject()
                    .put("v", 1)
                    .put("type", type)
                    .put("id", UUID.randomUUID().toString().replace("-", ""))
                    .put("ts", System.currentTimeMillis())
                    .put("nonce", Base64.getEncoder().encodeToString(nonce))
                    .put("payload", payload)
                    .toString()
                    .toByteArray(Charsets.UTF_8)
                writeWsFrame(rawOut, writeLock, 0x1, env)
            }

            fun sendError(code: String, title: String, message: String) {
                sendJson("error", JSONObject().put("code", code).put("title", title).put("message", message).put("retryable", true))
            }

            // Send initial server hello
            activeSender = { t, p -> sendJson(t, p) }
            activeVoiceSender = { pcm, sr, ch ->
                val cipher = frameCipher
                if (cipher != null) {
                    val enc = cipher.encryptFrame(pcm, sr, ch, SessionFrameCipher.FLAG_VOICE_AUDIO)
                    writeWsFrame(rawOut, writeLock, 0x2, enc)
                }
            }
            sendJson(
                "hello",
                JSONObject()
                    .put("deviceId", trustStore.deviceId)
                    .put("name", displayNameProvider())
                    .put("platform", "android")
                    .put("publicKeySpki", trustStore.publicKeySpkiBase64)
                    .put("fingerprint", trustStore.fingerprintHex)
                    .put("protocolVersion", 1)
            )

            // 2. Receive loop (with full RFC 6455 fragmented message reassembly)
            var fragOpcode = 0
            var fragBuffer: ByteArrayOutputStream? = null
            var rxFrames = 0L

            while (running.get() && !socket.isClosed) {
                val frame = readWsFrame(dataIn) ?: break
                val effectiveOpcode: Int
                val messagePayload: ByteArray

                if (frame.opcode == 0x8 || frame.opcode == 0x9 || frame.opcode == 0xA) {
                    effectiveOpcode = frame.opcode
                    messagePayload = frame.payload
                } else if (!frame.fin) {
                    if (frame.opcode != 0x0) {
                        fragOpcode = frame.opcode
                        fragBuffer = ByteArrayOutputStream(frame.payload.size * 2)
                    }
                    fragBuffer?.write(frame.payload)
                    continue
                } else if (frame.opcode == 0x0 && fragBuffer != null) {
                    fragBuffer.write(frame.payload)
                    effectiveOpcode = fragOpcode
                    messagePayload = fragBuffer.toByteArray()
                    fragBuffer = null
                    fragOpcode = 0
                } else {
                    effectiveOpcode = frame.opcode
                    messagePayload = frame.payload
                }

                when (effectiveOpcode) {
                    0x8 -> break // Close
                    0x9 -> writeWsFrame(rawOut, writeLock, 0xA, messagePayload) // Ping -> Pong
                    0x2 -> { // Binary AES-256-GCM video frame
                        if (!authenticated || !approved || frameCipher == null) {
                            val msg = "Blocked binary frame (auth=$authenticated, approved=$approved, cipher=${frameCipher != null})"
                            onDiagnostic(msg)
                            sendError("SESSION_UNAUTHORIZED", "Authentication required", msg)
                            break
                        }
                        val decrypted = frameCipher.decryptFrame(messagePayload)
                        if (decrypted == null) {
                            onDiagnostic("Frame decrypt failed (${messagePayload.size} bytes)")
                        } else {
                            rxFrames++
                            if (rxFrames == 1L) {
                                onDiagnostic("First frame received: ${decrypted.width}×${decrypted.height} (${decrypted.payload.size / 1024} KB)")
                            }
                            onVideoFrameReceived(decrypted)
                        }
                    }
                    0x1 -> { // Text JSON signaling
                        val msg = try { JSONObject(String(messagePayload, Charsets.UTF_8)) } catch (_: Exception) {
                            sendError("SIGNALING_MALFORMED", "Invalid JSON", "Malformed signaling message blocked.")
                            continue
                        }
                        if (msg.optInt("v", 0) != 1) {
                            sendError("SIGNALING_MALFORMED", "Unsupported version", "Expected protocol v1.")
                            continue
                        }
                        val type = msg.optString("type")
                        val payload = msg.optJSONObject("payload") ?: JSONObject()

                        when (type) {
                            "hello" -> {
                                peerId = payload.optString("deviceId")
                                peerName = payload.optString("name", "Device").take(64)
                                peerSpki = payload.optString("publicKeySpki")
                                peerPlatform = when (payload.optString("platform").lowercase()) {
                                    "windows" -> PlatformKind.WINDOWS
                                    "android" -> PlatformKind.ANDROID
                                    else -> PlatformKind.UNKNOWN
                                }
                                peerFp = try {
                                    TrustStore.sha256Hex(Base64.getDecoder().decode(peerSpki))
                                } catch (_: Exception) {
                                    sendError("SIGNALING_MALFORMED", "Invalid key", "Peer public key invalid.")
                                    continue
                                }
                                val chBytes = ByteArray(24).also { SecureRandom().nextBytes(it) }
                                lastChallenge = Base64.getEncoder().encodeToString(chBytes)
                                val (kp, pubB64) = SessionFrameCipher.createEphemeralKeyPair()
                                ephemeralEcdh = kp
                                sendJson("pair_challenge", JSONObject().put("challenge", lastChallenge).put("ecdhPub", pubB64))
                            }

                            "pair_request" -> {
                                val sig = payload.optString("signature")
                                if (peerSpki.isBlank() || lastChallenge.isBlank() || !TrustStore.verifySignature(peerSpki, lastChallenge, sig)) {
                                    sendError("SIGNALING_MALFORMED", "Invalid signature", "Could not verify peer identity.")
                                    continue
                                }
                                val method = when (payload.optString("method").lowercase()) {
                                    "qrcode", "qr_code" -> PairingMethod.QR_CODE
                                    "invitationcode", "invitation_code" -> PairingMethod.INVITATION_CODE
                                    "bluetooth" -> PairingMethod.BLUETOOTH
                                    "manualip", "manual_ip" -> PairingMethod.MANUAL_IP
                                    else -> PairingMethod.LAN
                                }

                                if (method == PairingMethod.QR_CODE) {
                                    val (ok, errMsg) = qrTokenValidator(payload.optString("qrToken"))
                                    if (!ok) {
                                        sendError("QR_INVALID", "QR rejected", errMsg)
                                        sendJson("pair_decision", JSONObject().put("approved", false).put("reason", errMsg))
                                        continue
                                    }
                                } else if (method == PairingMethod.INVITATION_CODE) {
                                    val (ok, errMsg) = inviteCodeValidator(payload.optString("inviteCode"))
                                    if (!ok) {
                                        sendError("INVITE_INVALID", "Invitation code rejected", errMsg)
                                        sendJson("pair_decision", JSONObject().put("approved", false).put("reason", errMsg))
                                        continue
                                    }
                                }

                                val peerEcdhPub = payload.optString("ecdhPub")
                                if (peerEcdhPub.isNotBlank() && ephemeralEcdh != null) {
                                    frameCipher = try {
                                        SessionFrameCipher.deriveFromEcdh(ephemeralEcdh, peerEcdhPub, lastChallenge)
                                    } catch (e: Exception) {
                                        onDiagnostic("ECDH derivation failed: ${e.message}")
                                        null
                                    }
                                } else {
                                    onDiagnostic("Peer omitted ECDH public key")
                                }
                                authenticated = true

                                val isTrustedMatch = trustStore.getTrustedDevices()
                                    .any { it.deviceId == peerId && it.fingerprintHex.equals(peerFp, ignoreCase = true) }

                                val decision = if (isTrustedMatch && autoAcceptTrustedProvider()) {
                                    PairingDecision(true, true, "Trusted device")
                                } else {
                                    val decisionLatch = java.util.concurrent.CountDownLatch(1)
                                    var d = PairingDecision(false, false, "Timed out")
                                    onApprovalNeeded(
                                        IncomingPairingRequest(peerId, peerName, peerPlatform, peerFp, peerSpki, method)
                                    ) { reply ->
                                        d = reply
                                        decisionLatch.countDown()
                                    }
                                    decisionLatch.await(60, java.util.concurrent.TimeUnit.SECONDS)
                                    d
                                }

                                if (!decision.approved) {
                                    sendJson("pair_decision", JSONObject().put("approved", false).put("reason", decision.reason))
                                    continue
                                }

                                approved = true
                                if (decision.rememberTrusted) {
                                    trustStore.saveTrustedDevice(
                                        TrustedDevice(peerId, peerName, peerPlatform, peerSpki, peerFp, method)
                                    )
                                }
                                sendJson("pair_decision", JSONObject().put("approved", true).put("reason", "Approved"))
                            }

                            "session_start" -> {
                                if (!authenticated || !approved) {
                                    sendError("SESSION_UNAUTHORIZED", "Authentication required", "Pair and approve first.")
                                    continue
                                }
                                val w = payload.optInt("Width", payload.optInt("width", 1280))
                                val h = payload.optInt("Height", payload.optInt("height", 720))
                                val fps = payload.optInt("TargetFps", payload.optInt("targetFps", 30))
                                sendJson("session_ready", JSONObject().put("accepted", true))
                                onSessionStarted(peerName, w, h, fps)
                            }

                            "session_stop" -> {
                                approved = false
                                onSessionStopped(payload.optString("reason", "Stopped by peer"))
                            }

                            "ping" -> sendJson("pong", JSONObject().put("echoTs", msg.optLong("ts")))

                            "remote_media_control" -> {
                                if (authenticated && approved) {
                                    val action = payload.optString("action")
                                    if (action.isNotBlank()) onRemoteMediaControl(action)
                                }
                            }

                            "remote_file_list_request" -> {
                                if (authenticated && approved) {
                                    onRemoteFileListRequested(payload.optString("path", "")) { resp ->
                                        sendJson("remote_file_list_response", resp)
                                    }
                                }
                            }

                            "remote_file_list_response" -> {
                                if (authenticated && approved) {
                                    onRemoteFileListReceived(payload)
                                }
                            }

                            "remote_file_open" -> {
                                if (authenticated && approved) {
                                    onRemoteFileOpenRequested(payload.optString("path", "")) { ok, p, m ->
                                        sendJson("remote_file_open_result", JSONObject().put("ok", ok).put("path", p).put("message", m))
                                    }
                                }
                            }

                            "remote_file_open_result" -> {
                                if (authenticated && approved) {
                                    onRemoteFileOpenResultReceived(
                                        payload.optBoolean("ok", false),
                                        payload.optString("path", ""),
                                        payload.optString("message", "")
                                    )
                                }
                            }

                            "remote_file_download_request" -> {
                                if (authenticated && approved) {
                                    onRemoteFileDownloadRequested(
                                        payload.optString("path", ""),
                                        { st -> sendJson("remote_file_transfer_start", st) },
                                        { ck -> sendJson("remote_file_transfer_chunk", ck) },
                                        { er -> sendJson("remote_file_transfer_error", er) }
                                    )
                                }
                            }

                            "remote_file_transfer_start" -> {
                                if (authenticated && approved) onRemoteFileTransferStart(payload)
                            }

                            "remote_file_transfer_chunk" -> {
                                if (authenticated && approved) onRemoteFileTransferChunk(payload)
                            }

                            "remote_file_transfer_error" -> {
                                if (authenticated && approved) onRemoteFileTransferError(payload)
                            }

                            "chat_message" -> {
                                if (authenticated && approved) {
                                    val txt = payload.optString("text", "")
                                    val audioB64 = payload.optString("audioBase64", "")
                                    if (audioB64.isNotBlank()) {
                                        onVoiceNoteReceived(
                                            payload.optString("sender", peerName),
                                            audioB64,
                                            payload.optInt("durationSec", 1),
                                            payload.optInt("sampleRate", 16000)
                                        )
                                    } else if (txt.isNotBlank()) {
                                        onChatMessageReceived(
                                            payload.optString("sender", peerName),
                                            payload.optString("role", "sender"),
                                            txt,
                                            payload.optLong("ts", System.currentTimeMillis())
                                        )
                                    }
                                }
                            }
                        }
                    }
                }
            }
        } catch (e: Exception) {
            onDiagnostic("Connection error: ${e.javaClass.simpleName}: ${e.message}")
        } finally {
            activeSockets.remove(socket)
            if (activeSockets.isEmpty()) {
                activeSender = null
                activeVoiceSender = null
            }
            try { socket.close() } catch (_: Exception) {}
            if (approved) onSessionStopped("Peer disconnected")
        }
    }

    private data class WsFrame(val fin: Boolean, val opcode: Int, val payload: ByteArray)

    private fun readWsFrame(input: DataInputStream): WsFrame? {
        return try {
            val b0 = input.readUnsignedByte()
            val fin = (b0 and 0x80) != 0
            val opcode = b0 and 0x0F
            val b1 = input.readUnsignedByte()
            val masked = (b1 and 0x80) != 0
            var length = (b1 and 0x7F).toLong()
            if (length == 126L) length = input.readUnsignedShort().toLong()
            else if (length == 127L) length = input.readLong()
            val maxAllowed = if (opcode == 0x2 || opcode == 0x0) 8 * 1024 * 1024L else 1024 * 1024L
            if (length < 0 || length > maxAllowed) throw IOException("Frame exceeds limit: $length")
            val mask = if (masked) ByteArray(4).also { input.readFully(it) } else null
            val data = ByteArray(length.toInt())
            input.readFully(data)
            if (mask != null) {
                for (i in data.indices) data[i] = (data[i].toInt() xor mask[i and 3].toInt()).toByte()
            }
            WsFrame(fin, opcode, data)
        } catch (_: Exception) {
            null
        }
    }

    private fun writeWsFrame(out: BufferedOutputStream, lock: Any, opcode: Int, payload: ByteArray) {
        synchronized(lock) {
            out.write(0x80 or opcode)
            when {
                payload.size < 126 -> out.write(payload.size)
                payload.size <= 65535 -> {
                    out.write(126)
                    out.write((payload.size shr 8) and 0xFF)
                    out.write(payload.size and 0xFF)
                }
                else -> {
                    out.write(127)
                    for (shift in 56 downTo 0 step 8) out.write(((payload.size.toLong() shr shift) and 0xFF).toInt())
                }
            }
            out.write(payload)
            out.flush()
        }
    }
}
