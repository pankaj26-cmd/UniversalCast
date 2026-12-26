package org.universalcast.app.signaling

import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import okio.ByteString.Companion.toByteString
import org.json.JSONObject
import org.universalcast.app.model.PairingMethod
import org.universalcast.app.model.PlatformKind
import org.universalcast.app.security.EncryptedVideoFrame
import org.universalcast.app.security.SessionFrameCipher
import org.universalcast.app.security.TrustStore
import org.universalcast.app.security.TrustedDevice
import java.security.KeyPair
import java.security.SecureRandom
import java.util.Base64
import java.util.UUID
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Outbound WSS End-to-End Encrypted Signaling & Media Receiver Bridge (/ws/bridge?role=receiver&code=CODE).
 * Allows QR Code & Invitation Code pairing to work across ANY network (4G/5G/Wi-Fi/different countries/AP isolation)
 * without opening router ports. Relay only forwards opaque AES-256-GCM packets.
 */
class BridgeReceiverClient(
    private val trustStore: TrustStore,
    private val displayNameProvider: () -> String,
    private val qrTokenValidator: (String) -> Pair<Boolean, String>,
    private val inviteCodeValidator: (String) -> Pair<Boolean, String>,
    private val autoAcceptTrustedProvider: () -> Boolean,
    private val onStatus: (String) -> Unit,
    private val onApprovalNeeded: (IncomingPairingRequest, (PairingDecision) -> Unit) -> Unit,
    private val onSessionStarted: (peerName: String, width: Int, height: Int, fps: Int) -> Unit,
    private val onVideoFrameReceived: (EncryptedVideoFrame) -> Unit,
    private val onSessionStopped: (reason: String) -> Unit,
    private val onRemoteMediaControl: (String) -> Unit = {},
    private val onRemoteFileListRequested: (String, (JSONObject) -> Unit) -> Unit = { _, _ -> },
    private val onRemoteFileOpenRequested: (String, (Boolean, String, String) -> Unit) -> Unit = { _, _ -> },
    private val onRemoteFileDownloadRequested: (String, (JSONObject) -> Unit, (JSONObject) -> Unit, (JSONObject) -> Unit) -> Unit = { _, _, _, _ -> },
    private val onChatMessageReceived: (sender: String, role: String, text: String, ts: Long) -> Unit = { _, _, _, _ -> },
    private val onVoiceNoteReceived: (sender: String, audioB64: String, durationSec: Int, sampleRate: Int) -> Unit = { _, _, _, _ -> }
) {
    private val client = OkHttpClient.Builder()
        .connectTimeout(10, TimeUnit.SECONDS)
        .pingInterval(15, TimeUnit.SECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .build()

    @Volatile private var ws: WebSocket? = null
    @Volatile private var frameCipher: SessionFrameCipher? = null
    @Volatile private var connected = false
    @Volatile private var activeBaseUrl = ""
    @Volatile private var activeCode = ""
    private val disposed = AtomicBoolean(false)

    @Volatile private var peerId = ""
    @Volatile private var peerName = "Peer"
    @Volatile private var peerPlatform = PlatformKind.UNKNOWN
    @Volatile private var peerSpki = ""
    @Volatile private var peerFp = ""
    @Volatile private var lastChallenge = ""
    @Volatile private var ephemeralEcdh: KeyPair? = null
    @Volatile private var authenticated = false
    @Volatile private var approved = false

    val isReady: Boolean get() = connected
    val hasActiveSession: Boolean get() = connected && approved

    fun register(baseUrl: String, normalizedCode: String) {
        val code = normalizedCode.uppercase().replace(Regex("[^A-Z0-9]"), "")
        val trimmed = baseUrl.trim().trimEnd('/')
        if (code.isBlank() || trimmed.isBlank() || disposed.get()) return
        if (connected && activeBaseUrl == trimmed && activeCode == code) return

        activeBaseUrl = trimmed
        activeCode = code
        openSocket(trimmed, code)
    }

    private fun openSocket(baseUrl: String, code: String) {
        try { ws?.close(1000, "Switch code") } catch (_: Exception) {}
        resetSessionState()

        val wsBase = when {
            baseUrl.startsWith("https://", ignoreCase = true) -> "wss://" + baseUrl.substring(8)
            baseUrl.startsWith("http://", ignoreCase = true) -> "ws://" + baseUrl.substring(7)
            baseUrl.startsWith("wss://", ignoreCase = true) || baseUrl.startsWith("ws://", ignoreCase = true) -> baseUrl
            else -> "wss://$baseUrl"
        }
        val url = "$wsBase/ws/bridge?role=receiver&code=$code"
        val req = Request.Builder().url(url).build()
        val sockRef = client.newWebSocket(req, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                if (ws !== webSocket) return
                connected = true
                onStatus("Any-Network Relay ready (Code: $code)")
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                if (ws !== webSocket) return
                handleTextMessage(text)
            }

            override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                if (ws !== webSocket) return
                if (!authenticated || !approved) return
                val cipher = frameCipher ?: return
                cipher.decryptFrame(bytes.toByteArray())?.let(onVideoFrameReceived)
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (ws !== webSocket) return
                connected = false
                if (approved) onSessionStopped("Relay link dropped")
                resetSessionState()
                scheduleReconnect()
            }

            override fun onClosed(webSocket: WebSocket, codeInt: Int, reason: String) {
                if (ws !== webSocket) return
                connected = false
                if (approved) onSessionStopped(reason.ifBlank { "Relay closed" })
                resetSessionState()
                scheduleReconnect()
            }
        })
        ws = sockRef
    }

    private fun scheduleReconnect() {
        if (disposed.get() || activeCode.isBlank() || activeBaseUrl.isBlank()) return
        val b = activeBaseUrl
        val c = activeCode
        Thread({
            try { Thread.sleep(3500L) } catch (_: InterruptedException) { return@Thread }
            if (!disposed.get() && !connected && activeBaseUrl == b && activeCode == c) {
                openSocket(b, c)
            }
        }, "uc-bridge-rx-retry").apply { isDaemon = true; start() }
    }

    private fun resetSessionState() {
        peerId = ""
        peerName = "Peer"
        peerPlatform = PlatformKind.UNKNOWN
        peerSpki = ""
        peerFp = ""
        lastChallenge = ""
        ephemeralEcdh = null
        frameCipher = null
        authenticated = false
        approved = false
    }

    private fun sendHello() {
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
    }

    private fun sendJson(type: String, payload: JSONObject) {
        val sock = ws ?: return
        val nonce = ByteArray(16).also { SecureRandom().nextBytes(it) }
        val env = JSONObject()
            .put("v", 1)
            .put("type", type)
            .put("id", UUID.randomUUID().toString().replace("-", ""))
            .put("ts", System.currentTimeMillis())
            .put("nonce", Base64.getEncoder().encodeToString(nonce))
            .put("payload", payload)
        sock.send(env.toString())
    }

    private fun handleTextMessage(raw: String) {
        val msg = try { JSONObject(raw) } catch (_: Exception) { return }
        if (msg.optInt("v", 0) != 1) return
        val type = msg.optString("type")
        val payload = msg.optJSONObject("payload") ?: JSONObject()

        when (type) {
            "bridge_ready" -> {
                resetSessionState()
                sendHello()
            }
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
                    sendJson("error", JSONObject().put("code", "SIGNALING_MALFORMED").put("title", "Invalid key").put("message", "Peer public key invalid."))
                    return
                }
                val chBytes = ByteArray(24).also { SecureRandom().nextBytes(it) }
                lastChallenge = Base64.getEncoder().encodeToString(chBytes)
                val (kp, pubB64) = SessionFrameCipher.createEphemeralKeyPair()
                ephemeralEcdh = kp
                sendJson("pair_challenge", JSONObject().put("challenge", lastChallenge).put("ecdhPub", pubB64))
            }
            "pair_request" -> {
                Thread({
                    val sig = payload.optString("signature")
                    if (peerSpki.isBlank() || lastChallenge.isBlank() || !TrustStore.verifySignature(peerSpki, lastChallenge, sig)) {
                        sendJson("error", JSONObject().put("code", "SIGNALING_MALFORMED").put("title", "Invalid signature").put("message", "Could not verify peer identity."))
                        return@Thread
                    }
                    val method = when (payload.optString("method").lowercase()) {
                        "qrcode", "qr_code" -> PairingMethod.QR_CODE
                        "invitationcode", "invitation_code" -> PairingMethod.INVITATION_CODE
                        else -> PairingMethod.INVITATION_CODE
                    }
                    if (method == PairingMethod.QR_CODE) {
                        val (ok, errMsg) = qrTokenValidator(payload.optString("qrToken"))
                        if (!ok) {
                            sendJson("error", JSONObject().put("code", "QR_INVALID").put("title", "QR rejected").put("message", errMsg))
                            sendJson("pair_decision", JSONObject().put("approved", false).put("reason", errMsg))
                            return@Thread
                        }
                    } else if (method == PairingMethod.INVITATION_CODE) {
                        val (ok, errMsg) = inviteCodeValidator(payload.optString("inviteCode"))
                        if (!ok) {
                            sendJson("error", JSONObject().put("code", "INVITE_INVALID").put("title", "Invitation code rejected").put("message", errMsg))
                            sendJson("pair_decision", JSONObject().put("approved", false).put("reason", errMsg))
                            return@Thread
                        }
                    }
                    val peerEcdhPub = payload.optString("ecdhPub")
                    val kp = ephemeralEcdh
                    if (peerEcdhPub.isNotBlank() && kp != null) {
                        frameCipher = try {
                            SessionFrameCipher.deriveFromEcdh(kp, peerEcdhPub, lastChallenge)
                        } catch (_: Exception) { null }
                    }
                    authenticated = true

                    val isTrustedMatch = trustStore.getTrustedDevices()
                        .any { it.deviceId == peerId && it.fingerprintHex.equals(peerFp, ignoreCase = true) }

                    val decision = if (isTrustedMatch && autoAcceptTrustedProvider()) {
                        PairingDecision(true, true, "Trusted device")
                    } else {
                        val latch = java.util.concurrent.CountDownLatch(1)
                        var d = PairingDecision(false, false, "Timed out")
                        onApprovalNeeded(IncomingPairingRequest(peerId, peerName, peerPlatform, peerFp, peerSpki, method)) { reply ->
                            d = reply
                            latch.countDown()
                        }
                        latch.await(60, java.util.concurrent.TimeUnit.SECONDS)
                        d
                    }

                    if (!decision.approved) {
                        sendJson("pair_decision", JSONObject().put("approved", false).put("reason", decision.reason))
                        return@Thread
                    }
                    approved = true
                    if (decision.rememberTrusted) {
                        trustStore.saveTrustedDevice(TrustedDevice(peerId, peerName, peerPlatform, peerSpki, peerFp, method))
                    }
                    sendJson("pair_decision", JSONObject().put("approved", true).put("reason", "Approved"))
                    onStatus("Approved $peerName — waiting for sender to start screen share...")
                }, "uc-bridge-rx-pair").apply { isDaemon = true; start() }
            }
            "session_start" -> {
                if (!authenticated || !approved) return
                val w = payload.optInt("Width", payload.optInt("width", 1280))
                val h = payload.optInt("Height", payload.optInt("height", 720))
                val fps = payload.optInt("TargetFps", payload.optInt("targetFps", 20))
                sendJson("session_ready", JSONObject().put("accepted", true))
                onSessionStarted(peerName, w, h, fps)
            }
            "session_stop" -> {
                if (approved) {
                    approved = false
                    onSessionStopped(payload.optString("reason", "Stopped by peer"))
                }
            }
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
            "remote_file_open" -> {
                if (authenticated && approved) {
                    onRemoteFileOpenRequested(payload.optString("path", "")) { ok, p, m ->
                        sendJson("remote_file_open_result", JSONObject().put("ok", ok).put("path", p).put("message", m))
                    }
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

    fun sendToActivePeer(type: String, payload: JSONObject): Boolean {
        if (!hasActiveSession) return false
        sendJson(type, payload)
        return true
    }

    fun sendChatMessage(sender: String, text: String, role: String = "receiver", audioBase64: String = "", durationSec: Int = 0, sampleRate: Int = 16000): Boolean =
        sendToActivePeer(
            "chat_message",
            JSONObject()
                .put("sender", sender)
                .put("role", role)
                .put("text", text.trim().take(500))
                .put("audioBase64", audioBase64)
                .put("durationSec", durationSec)
                .put("sampleRate", sampleRate)
                .put("ts", System.currentTimeMillis())
        )

    fun sendEncryptedVoiceToPeer(pcmBytes: ByteArray, sampleRate: Int = 16000, channels: Int = 1): Boolean {
        if (!hasActiveSession) return false
        val cipher = frameCipher ?: return false
        val sock = ws ?: return false
        if (sock.queueSize() > 64 * 1024L) return false
        val enc = cipher.encryptFrame(pcmBytes, sampleRate, channels, SessionFrameCipher.FLAG_VOICE_AUDIO)
        return sock.send(enc.toByteString(0, enc.size))
    }

    fun stopActiveSession(reason: String = "Stopped by receiver") {
        if (approved) {
            sendJson("session_stop", JSONObject().put("reason", reason))
            approved = false
            onSessionStopped(reason)
        }
    }

    fun dispose() {
        disposed.set(true)
        connected = false
        try { ws?.close(1000, "Disposed") } catch (_: Exception) {}
        ws = null
    }
}
