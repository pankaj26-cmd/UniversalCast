package org.universalcast.app.signaling

import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString.Companion.toByteString
import org.json.JSONObject
import org.universalcast.app.model.PairingMethod
import org.universalcast.app.security.EncryptedVideoFrame
import org.universalcast.app.security.SessionFrameCipher
import org.universalcast.app.security.TrustStore
import java.security.SecureRandom
import java.util.Base64
import java.util.UUID
import java.util.concurrent.TimeUnit

/**
 * Full encrypted WebSocket signaling & media client matching Windows LocalSignalingServer (/ws/v1).
 * Performs ECDSA P-256 identity auth, ECDH P-256 key agreement, and AES-256-GCM frame encryption.
 */
class LocalSignalingClient(
    private val trustStore: TrustStore,
    private val displayName: String,
    private val onStatus: (String) -> Unit,
    private val onPairApproved: () -> Unit,
    private val onPairRejected: (String) -> Unit,
    private val onSessionReady: () -> Unit,
    private val onVideoFrameReceived: (EncryptedVideoFrame) -> Unit = {},
    private val onRemoteMediaControl: (String) -> Unit = {},
    private val onRemoteFileListRequested: (String) -> Unit = {},
    private val onRemoteFileListReceived: (JSONObject) -> Unit = {},
    private val onRemoteFileOpenRequested: (String) -> Unit = {},
    private val onRemoteFileOpenResultReceived: (Boolean, String, String) -> Unit = { _, _, _ -> },
    private val onRemoteFileDownloadRequested: (String) -> Unit = {},
    private val onRemoteFileTransferStart: (JSONObject) -> Unit = {},
    private val onRemoteFileTransferChunk: (JSONObject) -> Unit = {},
    private val onRemoteFileTransferError: (JSONObject) -> Unit = {},
    private val onChatMessageReceived: (sender: String, role: String, text: String, ts: Long) -> Unit = { _, _, _, _ -> },
    private val onVoiceNoteReceived: (sender: String, audioB64: String, durationSec: Int, sampleRate: Int) -> Unit = { _, _, _, _ -> },
    private val onClosed: (reason: String) -> Unit
) {
    private val client = OkHttpClient.Builder()
        .pingInterval(15, TimeUnit.SECONDS)
        .connectTimeout(10, TimeUnit.SECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .build()

    private var webSocket: WebSocket? = null
    private var frameCipher: SessionFrameCipher? = null
    private var pendingMethod: PairingMethod = PairingMethod.MANUAL_IP
    private var pendingQrToken: String? = null
    private var pendingInviteCode: String? = null
    var remotePeerName: String = "Receiver"
        private set
    var remotePeerPlatform: String = ""
        private set
    @Volatile private var isBridgeMode: Boolean = false
    @Volatile private var txFrameCount: Long = 0L
    @Volatile private var pendingRawJpeg: ByteArray? = null
    private val encodingVideo = java.util.concurrent.atomic.AtomicBoolean(false)
    val isConnected: Boolean get() = webSocket != null

    fun connectAndPair(
        host: String,
        port: Int,
        method: PairingMethod,
        qrToken: String? = null,
        inviteCode: String? = null,
        connectTimeoutSeconds: Long = 10L
    ) {
        val formattedHost = if (host.contains(":") && !host.startsWith("[")) "[$host]" else host
        connectUrlAndPair("ws://$formattedHost:$port/ws/v1", method, qrToken, inviteCode, connectTimeoutSeconds)
    }

    fun connectUrlAndPair(
        wsUrl: String,
        method: PairingMethod,
        qrToken: String? = null,
        inviteCode: String? = null,
        connectTimeoutSeconds: Long = 10L
    ) {
        pendingMethod = method
        pendingQrToken = qrToken
        pendingInviteCode = inviteCode
        isBridgeMode = wsUrl.contains("/ws/bridge", ignoreCase = true)
        txFrameCount = 0L

        val activeClient = if (connectTimeoutSeconds == 10L) client else client.newBuilder()
            .connectTimeout(connectTimeoutSeconds.coerceIn(2L, 20L), TimeUnit.SECONDS)
            .build()

        val request = Request.Builder().url(wsUrl).build()
        val displayTarget = wsUrl.substringAfter("://").substringBefore("?")
        onStatus("Connecting to $displayTarget...")
        webSocket = activeClient.newWebSocket(request, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                send(
                    "hello",
                    JSONObject()
                        .put("deviceId", trustStore.deviceId)
                        .put("name", displayName)
                        .put("platform", "android")
                        .put("publicKeySpki", trustStore.publicKeySpkiBase64)
                        .put("fingerprint", trustStore.fingerprintHex)
                        .put("protocolVersion", 1)
                )
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                val envelope = try { JSONObject(text) } catch (_: Exception) { return }
                if (envelope.optInt("v", 0) != 1) return
                val type = envelope.optString("type")
                val payload = envelope.optJSONObject("payload") ?: JSONObject()

                when (type) {
                    "hello" -> {
                        remotePeerName = payload.optString("name", "Receiver")
                        remotePeerPlatform = payload.optString("platform", "").lowercase()
                        onStatus("Connected to $remotePeerName — authenticating...")
                    }
                    "bridge_ready" -> {
                        // Both sender & receiver matched on global relay; re-send hello to kick handshake
                        onStatus("Relay bridge matched — handshaking E2EE...")
                        send(
                            "hello",
                            JSONObject()
                                .put("deviceId", trustStore.deviceId)
                                .put("name", displayName)
                                .put("platform", "android")
                                .put("publicKeySpki", trustStore.publicKeySpkiBase64)
                                .put("fingerprint", trustStore.fingerprintHex)
                                .put("protocolVersion", 1)
                        )
                    }
                    "pair_challenge" -> {
                        val challenge = payload.optString("challenge")
                        val remoteEcdhPub = payload.optString("ecdhPub")
                        val sig = trustStore.signUtf8Base64(challenge)

                        var localEcdhPub = ""
                        if (remoteEcdhPub.isNotBlank()) {
                            val (kp, pubB64) = SessionFrameCipher.createEphemeralKeyPair()
                            localEcdhPub = pubB64
                            frameCipher = try {
                                SessionFrameCipher.deriveFromEcdh(kp, remoteEcdhPub, challenge)
                            } catch (_: Exception) { null }
                        }

                        val methodStr = when (pendingMethod) {
                            PairingMethod.QR_CODE -> "QrCode"
                            PairingMethod.INVITATION_CODE -> "InvitationCode"
                            PairingMethod.BLUETOOTH -> "Bluetooth"
                            PairingMethod.MANUAL_IP -> "ManualIp"
                            PairingMethod.LAN -> "Lan"
                        }
                        onStatus("Waiting for $remotePeerName to approve pairing...")
                        send(
                            "pair_request",
                            JSONObject()
                                .put("method", methodStr)
                                .put("signature", sig)
                                .put("qrToken", pendingQrToken ?: JSONObject.NULL)
                                .put("inviteCode", pendingInviteCode ?: JSONObject.NULL)
                                .put("ecdhPub", localEcdhPub)
                        )
                    }
                    "pair_decision" -> {
                        if (payload.optBoolean("approved", false)) {
                            onStatus("Approved by $remotePeerName — starting stream...")
                            onPairApproved()
                        } else {
                            val reason = payload.optString("reason", "Rejected by receiver")
                            onPairRejected(reason)
                            disconnect()
                        }
                    }
                    "session_ready" -> {
                        if (payload.optBoolean("accepted", false)) {
                            onSessionReady()
                        }
                    }
                    "session_stop" -> {
                        onClosed(payload.optString("reason", "Stopped by receiver"))
                        disconnect()
                    }
                    "remote_media_control" -> {
                        val action = payload.optString("action")
                        if (action.isNotBlank()) onRemoteMediaControl(action)
                    }
                    "remote_file_list_request" -> {
                        onRemoteFileListRequested(payload.optString("path", ""))
                    }
                    "remote_file_list_response" -> {
                        onRemoteFileListReceived(payload)
                    }
                    "remote_file_open" -> {
                        onRemoteFileOpenRequested(payload.optString("path", ""))
                    }
                    "remote_file_open_result" -> {
                        onRemoteFileOpenResultReceived(
                            payload.optBoolean("ok", false),
                            payload.optString("path", ""),
                            payload.optString("message", "")
                        )
                    }
                    "remote_file_download_request" -> {
                        onRemoteFileDownloadRequested(payload.optString("path", ""))
                    }
                    "remote_file_transfer_start" -> {
                        onRemoteFileTransferStart(payload)
                    }
                    "remote_file_transfer_chunk" -> {
                        onRemoteFileTransferChunk(payload)
                    }
                    "remote_file_transfer_error" -> {
                        onRemoteFileTransferError(payload)
                    }
                    "chat_message" -> {
                        val txt = payload.optString("text", "")
                        val audioB64 = payload.optString("audioBase64", "")
                        if (audioB64.isNotBlank()) {
                            onVoiceNoteReceived(
                                payload.optString("sender", remotePeerName),
                                audioB64,
                                payload.optInt("durationSec", 1),
                                payload.optInt("sampleRate", 16000)
                            )
                        } else if (txt.isNotBlank()) {
                            onChatMessageReceived(
                                payload.optString("sender", remotePeerName),
                                payload.optString("role", "receiver"),
                                txt,
                                payload.optLong("ts", System.currentTimeMillis())
                            )
                        }
                    }
                    "error" -> {
                        val msg = payload.optString("message", payload.optString("title", "Signaling error"))
                        onPairRejected(msg)
                    }
                }
            }

            override fun onMessage(webSocket: WebSocket, bytes: okio.ByteString) {
                frameCipher?.decryptFrame(bytes.toByteArray())?.let(onVideoFrameReceived)
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                val detail = t.message?.takeIf { it.isNotBlank() } ?: "Could not reach receiver"
                onClosed("$detail (Check same Wi-Fi/Hotspot, or use Room Code for Any Network)")
                this@LocalSignalingClient.webSocket = null
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                onClosed(reason.ifBlank { "Disconnected" })
                this@LocalSignalingClient.webSocket = null
            }
        })
    }

    fun startSession(width: Int = 1280, height: Int = 720, fps: Int = 20) {
        send(
            "session_start",
            JSONObject()
                .put("Width", width)
                .put("Height", height)
                .put("TargetFps", fps)
                .put("AudioEnabled", false)
                .put("VideoCodec", "JPEG-AESGCM")
        )
    }

    fun sendEncryptedVideoFrame(jpegBytes: ByteArray, width: Int, height: Int): Boolean {
        val cipher = frameCipher ?: return false
        val ws = webSocket ?: return false
        if (jpegBytes.isEmpty()) return false

        val needCompact = isBridgeMode || remotePeerPlatform == "android" || jpegBytes.size > 220 * 1024
        if (!needCompact) {
            if (ws.queueSize() > 512 * 1024L) return false
            val encrypted = cipher.encryptFrame(jpegBytes, width, height, SessionFrameCipher.FLAG_JPEG_VIDEO)
            val ok = ws.send(encrypted.toByteString(0, encrypted.size))
            if (ok) markFrameSent(width, height, jpegBytes.size)
            return ok
        }

        // Single-slot latest-frame-wins compact encoding (~45–95 KB crisp HD) so mobile-to-mobile & relay NEVER choke!
        if (ws.queueSize() > 256 * 1024L) return false
        pendingRawJpeg = jpegBytes
        if (!encodingVideo.compareAndSet(false, true)) return true

        Thread({
            try {
                while (true) {
                    val raw = pendingRawJpeg ?: break
                    pendingRawJpeg = null
                    val currentWs = webSocket ?: break
                    val currentCipher = frameCipher ?: break
                    val q = currentWs.queueSize()
                    if (q > 256 * 1024L) continue

                    val maxDim = if (q > 96 * 1024L) 854 else 1080
                    val quality = if (q > 96 * 1024L) 56 else 68
                    val (compact, cw, ch) = compressForMobileOrRelay(raw, width, height, maxDim, quality)
                    if (compact != null && compact.isNotEmpty()) {
                        val encrypted = currentCipher.encryptFrame(compact, cw, ch, SessionFrameCipher.FLAG_JPEG_VIDEO)
                        if (currentWs.send(encrypted.toByteString(0, encrypted.size))) {
                            markFrameSent(cw, ch, compact.size)
                        }
                    }
                }
            } catch (_: Exception) {
            } finally {
                encodingVideo.set(false)
            }
        }, "uc-tx-enc").apply { isDaemon = true; start() }
        return true
    }

    private fun markFrameSent(w: Int, h: Int, bytes: Int) {
        val n = ++txFrameCount
        if (n == 1L || n % 25L == 0L) {
            val mode = if (isBridgeMode) "Relay E2EE" else "Direct LAN"
            onStatus("LIVE ($mode) · ${w}×${h} · #$n (${bytes / 1024} KB)")
        }
    }

    private fun compressForMobileOrRelay(
        rawJpeg: ByteArray,
        origW: Int,
        origH: Int,
        maxDim: Int,
        quality: Int
    ): Triple<ByteArray?, Int, Int> {
        if (rawJpeg.size <= 90 * 1024) return Triple(rawJpeg, origW, origH)
        return try {
            val bounds = android.graphics.BitmapFactory.Options().apply { inJustDecodeBounds = true }
            android.graphics.BitmapFactory.decodeByteArray(rawJpeg, 0, rawJpeg.size, bounds)
            val srcMax = maxOf(bounds.outWidth, bounds.outHeight)
            if (srcMax <= 0) return Triple(rawJpeg, origW, origH)

            var sample = 1
            while (srcMax / (sample * 2) >= maxDim) sample *= 2
            val opts = android.graphics.BitmapFactory.Options().apply {
                inSampleSize = sample
                inPreferredConfig = android.graphics.Bitmap.Config.RGB_565
            }
            val decoded = android.graphics.BitmapFactory.decodeByteArray(rawJpeg, 0, rawJpeg.size, opts)
                ?: return Triple(null, origW, origH)
            val dMax = maxOf(decoded.width, decoded.height)
            val scaled = if (dMax > maxDim) {
                val ratio = maxDim.toFloat() / dMax.toFloat()
                android.graphics.Bitmap.createScaledBitmap(
                    decoded,
                    maxOf(2, (decoded.width * ratio).toInt()),
                    maxOf(2, (decoded.height * ratio).toInt()),
                    true
                )
            } else decoded
            val baos = java.io.ByteArrayOutputStream(48 * 1024)
            scaled.compress(android.graphics.Bitmap.CompressFormat.JPEG, quality, baos)
            val outW = scaled.width
            val outH = scaled.height
            if (scaled !== decoded) scaled.recycle()
            decoded.recycle()
            Triple(baos.toByteArray(), outW, outH)
        } catch (_: Exception) {
            Triple(null, origW, origH)
        }
    }

    fun sendEncryptedAudioFrame(pcm16Bytes: ByteArray, sampleRate: Int = 16000, channels: Int = 1): Boolean {
        val cipher = frameCipher ?: return false
        val ws = webSocket ?: return false
        val encrypted = cipher.encryptFrame(pcm16Bytes, sampleRate, channels, SessionFrameCipher.FLAG_PCM_AUDIO)
        return ws.send(encrypted.toByteString(0, encrypted.size))
    }

    fun sendEncryptedVoiceFrame(pcm16Bytes: ByteArray, sampleRate: Int = 16000, channels: Int = 1): Boolean {
        val cipher = frameCipher ?: return false
        val ws = webSocket ?: return false
        if (ws.queueSize() > 64 * 1024L) return false
        val encrypted = cipher.encryptFrame(pcm16Bytes, sampleRate, channels, SessionFrameCipher.FLAG_VOICE_AUDIO)
        return ws.send(encrypted.toByteString(0, encrypted.size))
    }

    fun sendChatMessage(sender: String, text: String, role: String = "sender", audioBase64: String = "", durationSec: Int = 0, sampleRate: Int = 16000) {
        send("chat_message", JSONObject()
            .put("sender", sender)
            .put("role", role)
            .put("text", text.trim().take(500))
            .put("audioBase64", audioBase64)
            .put("durationSec", durationSec)
            .put("sampleRate", sampleRate)
            .put("ts", System.currentTimeMillis()))
    }

    fun send(type: String, payload: JSONObject) {
        val nonce = ByteArray(16).also { SecureRandom().nextBytes(it) }
        val envelope = JSONObject()
            .put("v", 1)
            .put("type", type)
            .put("id", UUID.randomUUID().toString().replace("-", ""))
            .put("ts", System.currentTimeMillis())
            .put("nonce", Base64.getEncoder().encodeToString(nonce))
            .put("payload", payload)
        webSocket?.send(envelope.toString())
    }

    fun sendRemoteMediaControl(action: String) {
        send("remote_media_control", JSONObject().put("action", action))
    }

    fun sendRemoteTap(nx: Double, ny: Double) {
        send("remote_input", JSONObject().put("kind", "tap").put("nx", nx).put("ny", ny))
    }

    fun requestRemoteFileList(path: String) {
        send("remote_file_list_request", JSONObject().put("path", path))
    }

    fun sendRemoteFileListResponse(payload: JSONObject) {
        send("remote_file_list_response", payload)
    }

    fun requestRemoteFileOpen(path: String) {
        send("remote_file_open", JSONObject().put("path", path))
    }

    fun sendRemoteFileOpenResult(ok: Boolean, path: String, message: String) {
        send("remote_file_open_result", JSONObject().put("ok", ok).put("path", path).put("message", message))
    }

    fun requestRemoteFileDownload(path: String) {
        send("remote_file_download_request", JSONObject().put("path", path))
    }

    fun sendRemoteFileTransferStart(payload: JSONObject) = send("remote_file_transfer_start", payload)
    fun sendRemoteFileTransferChunk(payload: JSONObject) = send("remote_file_transfer_chunk", payload)
    fun sendRemoteFileTransferError(payload: JSONObject) = send("remote_file_transfer_error", payload)

    fun stopSession(reason: String = "Stopped by Android user") {
        send("session_stop", JSONObject().put("reason", reason))
    }

    fun disconnect() {
        webSocket?.close(1000, "Bye")
        webSocket = null
        frameCipher = null
    }
}
