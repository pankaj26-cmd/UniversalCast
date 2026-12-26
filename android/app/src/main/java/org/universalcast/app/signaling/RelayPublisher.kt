package org.universalcast.app.signaling

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import okio.ByteString.Companion.toByteString
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.util.Base64
import java.util.UUID
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Dual-mode outbound publisher for UniversalCast:
 *  - On Vercel Hobby (no WebSockets): uses HTTP POST/GET /api/frame for live screen frames + two-way chat + voice notes!
 *  - On self-hosted relay/server.mjs URLs: uses WebSocket /ws/publish for HD frames + live voice audio + chat.
 */
class RelayPublisher(
    private val onStatus: (String) -> Unit,
    private val onVoiceFrameReceived: (ByteArray) -> Unit = {},
    private val onChatReceived: (from: String, role: String, text: String, ts: Long, self: Boolean) -> Unit = { _, _, _, _, _ -> },
    private val onVoiceNoteReceived: (from: String, audioB64: String, durationSec: Int, sampleRate: Int, self: Boolean) -> Unit = { _, _, _, _, _ -> },
    private val onViewerCountChanged: (Int) -> Unit = {}
) {
    private val client = OkHttpClient.Builder()
        .connectTimeout(10, TimeUnit.SECONDS)
        .pingInterval(15, TimeUnit.SECONDS)
        .readTimeout(15, TimeUnit.SECONDS)
        .build()

    private val wsClient = OkHttpClient.Builder()
        .connectTimeout(10, TimeUnit.SECONDS)
        .pingInterval(15, TimeUnit.SECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .build()

    private val clientId = "and-" + UUID.randomUUID().toString().replace("-", "").take(10)
    private val jsonMedia = "application/json; charset=utf-8".toMediaType()

    @Volatile private var ws: WebSocket? = null
    @Volatile private var connected: Boolean = false
    @Volatile private var httpMode: Boolean = false
    @Volatile private var httpBaseUrl: String = ""
    @Volatile private var httpRoom: String = ""
    @Volatile private var httpRunning: Boolean = false
    @Volatile private var lastMsgSeq: Int = 0
    @Volatile private var lastSendMs: Long = 0L
    @Volatile private var pendingRawJpeg: ByteArray? = null
    @Volatile private var qualityMode: String = "hd"
    @Volatile private var lastCommEnabled: Boolean = false
    @Volatile private var lastSenderName: String = "Sender"
    @Volatile private var lastAudioState: String = "unknown"
    @Volatile private var lastAudioDetail: String = ""
    private val encoding = AtomicBoolean(false)
    private val seenMsgIds = mutableSetOf<String>()

    fun connect(baseUrl: String, room: String, commEnabled: Boolean = false, senderName: String = "Sender") {
        disconnect()
        lastCommEnabled = commEnabled
        lastSenderName = senderName
        val trimmed = baseUrl.trim().trimEnd('/')
        if (trimmed.isBlank()) return

        // Use HTTP /api/frame mode automatically on Vercel Hobby (no persistent WS support)
        if (trimmed.contains("vercel.app", ignoreCase = true) || trimmed.contains("/api/frame", ignoreCase = true)) {
            startHttpMode(trimmed, room)
            return
        }

        val wsBase = when {
            trimmed.startsWith("https://", ignoreCase = true) -> "wss://" + trimmed.substring(8)
            trimmed.startsWith("http://", ignoreCase = true) -> "ws://" + trimmed.substring(7)
            trimmed.startsWith("wss://", ignoreCase = true) || trimmed.startsWith("ws://", ignoreCase = true) -> trimmed
            else -> "wss://$trimmed"
        }
        val url = "$wsBase/ws/publish?room=$room"
        val req = Request.Builder().url(url).build()
        onStatus("Connecting to relay...")
        ws = wsClient.newWebSocket(req, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                connected = true
                sendCommState(lastCommEnabled, lastSenderName)
                if (lastAudioState != "unknown") {
                    sendAudioState(lastAudioState, lastAudioDetail)
                }
                onStatus("Relay LIVE (HD instant + voice/chat ready)!")
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                val json = try { JSONObject(text) } catch (_: Exception) { return }
                when (json.optString("type")) {
                    "quality" -> {
                        val m = json.optString("mode", "hd")
                        if (m == "ultra" || m == "hd" || m == "fast") qualityMode = m
                    }
                    "viewer_count" -> onViewerCountChanged(json.optInt("count", 0))
                    "chat" -> {
                        val txt = json.optString("text", "")
                        if (txt.isNotBlank()) {
                            onChatReceived(
                                json.optString("from", "Viewer"),
                                json.optString("role", "viewer"),
                                txt,
                                json.optLong("ts", System.currentTimeMillis()),
                                json.optBoolean("self", false)
                            )
                        }
                    }
                    "voice_note" -> {
                        val b64 = json.optString("audioBase64", "")
                        if (b64.isNotBlank()) {
                            onVoiceNoteReceived(
                                json.optString("from", "Viewer"),
                                b64,
                                json.optInt("durationSec", 1),
                                json.optInt("sampleRate", 16000),
                                json.optBoolean("self", false)
                            )
                        }
                    }
                }
            }

            override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                val arr = bytes.toByteArray()
                if (arr.size >= 5 && arr[0] == 0x55.toByte() && arr[1] == 0x41.toByte()) {
                    onVoiceFrameReceived(arr.copyOfRange(3, arr.size))
                }
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                connected = false
                if (ws === webSocket) ws = null
                // Auto-fallback to HTTP /api/frame mode if server doesn't support WebSocket upgrades
                onStatus("Switching to HTTP live mode...")
                startHttpMode(trimmed, room)
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                connected = false
                if (ws === webSocket) ws = null
            }
        })
    }

    private fun startHttpMode(baseUrl: String, room: String) {
        val cleanBase = baseUrl.removeSuffix("/api/frame").trimEnd('/')
        val cleanRoom = room.uppercase().replace(Regex("[^A-Z0-9]"), "").take(16)
        httpBaseUrl = if (cleanBase.startsWith("http")) cleanBase else "https://$cleanBase"
        httpRoom = cleanRoom
        httpMode = true
        httpRunning = true
        connected = true
        lastMsgSeq = 0
        seenMsgIds.clear()

        onStatus("Browser Cast LIVE on room $cleanRoom (HTTP relay + live chat)!")

        // Send hello immediately so viewer knows sender joined!
        postJsonAsync(
            JSONObject()
                .put("code", cleanRoom)
                .put("type", "hello")
                .put("senderName", lastSenderName)
        )

        // Start continuous chat & voice-note poller
        Thread({
            while (httpRunning) {
                try {
                    val req = Request.Builder()
                        .url("$httpBaseUrl/api/frame?code=$cleanRoom&afterFrame=999999999&afterMsg=$lastMsgSeq")
                        .get()
                        .build()
                    client.newCall(req).execute().use { resp ->
                        if (resp.isSuccessful) {
                            val body = resp.body?.string().orEmpty()
                            val json = JSONObject(body)
                            val arr = json.optJSONArray("messages")
                            if (arr != null) {
                                for (i in 0 until arr.length()) {
                                    val m = arr.optJSONObject(i) ?: continue
                                    val seq = m.optInt("seq", 0)
                                    if (seq > lastMsgSeq) lastMsgSeq = seq
                                    val id = m.optString("id", "")
                                    if (m.optString("clientId") == clientId) continue
                                    if (id.isNotBlank() && !seenMsgIds.add(id)) continue
                                    val audioB64 = m.optString("audioBase64", "")
                                    val txt = m.optString("text", "")
                                    if (audioB64.isNotBlank()) {
                                        onVoiceNoteReceived(
                                            m.optString("from", "Viewer"),
                                            audioB64,
                                            m.optInt("durationSec", 1),
                                            m.optInt("sampleRate", 16000),
                                            false
                                        )
                                    } else if (txt.isNotBlank()) {
                                        onChatReceived(
                                            m.optString("from", "Viewer"),
                                            m.optString("role", "viewer"),
                                            txt,
                                            m.optLong("ts", System.currentTimeMillis()),
                                            false
                                        )
                                    }
                                }
                            }
                        }
                    }
                } catch (_: Exception) {
                }
                try { Thread.sleep(1400L) } catch (_: Exception) { break }
            }
        }, "uc-http-chat-poll").apply { isDaemon = true; start() }
    }

    private fun postJsonAsync(payload: JSONObject) {
        if (!httpMode || httpBaseUrl.isBlank() || httpRoom.isBlank()) return
        Thread({
            try {
                val req = Request.Builder()
                    .url("$httpBaseUrl/api/frame?code=$httpRoom")
                    .post(payload.toString().toRequestBody(jsonMedia))
                    .build()
                client.newCall(req).execute().use { /* drain */ }
            } catch (_: Exception) {
            }
        }, "uc-http-post").apply { isDaemon = true; start() }
    }

    fun sendCommState(enabled: Boolean, senderName: String = lastSenderName) {
        lastCommEnabled = enabled
        lastSenderName = senderName
        val sock = ws ?: return
        if (!connected || httpMode) return
        val msg = JSONObject()
            .put("type", "comm_state")
            .put("enabled", enabled)
            .put("senderName", senderName)
        sock.send(msg.toString())
    }

    fun sendAudioState(state: String, detail: String = "") {
        lastAudioState = state
        lastAudioDetail = detail
        val sock = ws ?: return
        if (!connected || httpMode) return
        val msg = JSONObject()
            .put("type", "audio_state")
            .put("state", state)
            .put("detail", detail)
        sock.send(msg.toString())
    }

    fun sendChat(from: String, text: String): Boolean {
        val trimmed = text.trim()
        if (trimmed.isBlank()) return false
        if (httpMode && httpRunning) {
            val id = "$clientId-${System.currentTimeMillis()}"
            seenMsgIds.add(id)
            postJsonAsync(
                JSONObject()
                    .put("code", httpRoom)
                    .put("type", "chat")
                    .put("id", id)
                    .put("clientId", clientId)
                    .put("role", "sender")
                    .put("from", from)
                    .put("text", trimmed)
            )
            return true
        }
        val sock = ws ?: return false
        if (!connected) return false
        val msg = JSONObject()
            .put("type", "chat")
            .put("from", from)
            .put("text", trimmed)
        return sock.send(msg.toString())
    }

    fun sendVoiceNote(from: String, audioBase64: String, durationSec: Int, sampleRate: Int = 16000): Boolean {
        if (audioBase64.isBlank()) return false
        if (httpMode && httpRunning) {
            val id = "$clientId-vn-${System.currentTimeMillis()}"
            seenMsgIds.add(id)
            postJsonAsync(
                JSONObject()
                    .put("code", httpRoom)
                    .put("type", "chat")
                    .put("id", id)
                    .put("clientId", clientId)
                    .put("role", "sender")
                    .put("from", from)
                    .put("audioBase64", audioBase64)
                    .put("mime", "audio/pcm")
                    .put("durationSec", durationSec.coerceIn(1, 30))
                    .put("sampleRate", sampleRate)
            )
            return true
        }
        val sock = ws ?: return false
        if (!connected) return false
        val msg = JSONObject()
            .put("type", "voice_note")
            .put("from", from)
            .put("audioBase64", audioBase64)
            .put("durationSec", durationSec.coerceIn(1, 30))
            .put("sampleRate", sampleRate)
        return sock.send(msg.toString())
    }

    fun sendVoicePcm16(pcmBytes: ByteArray): Boolean {
        if (httpMode) return false // Live PCM stream uses WebSocket mode; use Voice Notes on HTTP mode
        val sock = ws ?: return false
        if (!connected || pcmBytes.isEmpty()) return false
        if (sock.queueSize() > 224 * 1024L) return false
        val pkt = ByteArray(3 + pcmBytes.size)
        pkt[0] = 0x55
        pkt[1] = 0x41
        pkt[2] = 1
        System.arraycopy(pcmBytes, 0, pkt, 3, pcmBytes.size)
        return sock.send(pkt.toByteString(0, pkt.size))
    }

    fun sendJpegFrame(jpegBytes: ByteArray) {
        if (!connected || jpegBytes.isEmpty()) return
        if (!httpMode) {
            val sock = ws ?: return
            if (sock.queueSize() > MAX_QUEUE_BYTES) return
        }
        val now = System.currentTimeMillis()
        val minInterval = if (httpMode) HTTP_MIN_FRAME_INTERVAL_MS else MIN_FRAME_INTERVAL_MS
        if (now - lastSendMs < minInterval) return

        pendingRawJpeg = jpegBytes
        if (!encoding.compareAndSet(false, true)) return

        Thread({
            try {
                while (connected) {
                    val raw = pendingRawJpeg ?: break
                    pendingRawJpeg = null
                    if (httpMode && httpRunning) {
                        val compact = reencodeForRelay(raw, 1024, 62) ?: continue
                        val b64 = Base64.getEncoder().encodeToString(compact.bytes)
                        val body = JSONObject()
                            .put("code", httpRoom)
                            .put("type", "frame")
                            .put("senderName", lastSenderName)
                            .put("w", compact.width)
                            .put("h", compact.height)
                            .put("frame", b64)
                        val req = Request.Builder()
                            .url("$httpBaseUrl/api/frame?code=$httpRoom")
                            .post(body.toString().toRequestBody(jsonMedia))
                            .build()
                        lastSendMs = System.currentTimeMillis()
                        client.newCall(req).execute().use { /* drain */ }
                    } else {
                        val currentSock = ws ?: break
                        val qBytes = currentSock.queueSize()
                        if (!connected || qBytes > MAX_QUEUE_BYTES) continue
                        // Fast zero-copy path! Skip expensive decode+re-encode whenever frame is already crisp & compact!
                        if (raw.size <= 165 * 1024 && qualityMode != "fast") {
                            lastSendMs = System.currentTimeMillis()
                            currentSock.send(raw.toByteString(0, raw.size))
                            continue
                        }
                        val (targetDim, targetQ) = when {
                            qBytes > 64 * 1024L -> 900 to 56
                            qualityMode == "ultra" -> 1600 to 80
                            qualityMode == "fast" -> 854 to 58
                            else -> 1280 to 74
                        }
                        val compact = reencodeForRelay(raw, targetDim, targetQ) ?: continue
                        lastSendMs = System.currentTimeMillis()
                        currentSock.send(compact.bytes.toByteString(0, compact.bytes.size))
                    }
                }
            } catch (_: Exception) {
            } finally {
                encoding.set(false)
            }
        }, "uc-relay-enc").apply { isDaemon = true; start() }
    }

    private data class EncodedFrame(val bytes: ByteArray, val width: Int, val height: Int)

    private fun reencodeForRelay(rawJpeg: ByteArray, maxRelayDim: Int, jpegQuality: Int): EncodedFrame? {
        return try {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            BitmapFactory.decodeByteArray(rawJpeg, 0, rawJpeg.size, bounds)
            val srcMax = maxOf(bounds.outWidth, bounds.outHeight)
            if (srcMax <= 0) return EncodedFrame(rawJpeg, 0, 0)

            var sample = 1
            while (srcMax / (sample * 2) >= maxRelayDim) sample *= 2
            val opts = BitmapFactory.Options().apply {
                inSampleSize = sample
                inPreferredConfig = Bitmap.Config.RGB_565
            }
            val decoded = BitmapFactory.decodeByteArray(rawJpeg, 0, rawJpeg.size, opts) ?: return null
            val maxDim = maxOf(decoded.width, decoded.height)
            val scaled = if (maxDim > maxRelayDim) {
                val ratio = maxRelayDim.toFloat() / maxDim.toFloat()
                val tw = maxOf(2, (decoded.width * ratio).toInt())
                val th = maxOf(2, (decoded.height * ratio).toInt())
                Bitmap.createScaledBitmap(decoded, tw, th, true)
            } else decoded

            val baos = ByteArrayOutputStream(64 * 1024)
            scaled.compress(Bitmap.CompressFormat.JPEG, jpegQuality, baos)
            val w = scaled.width
            val h = scaled.height
            if (scaled !== decoded) scaled.recycle()
            decoded.recycle()
            EncodedFrame(baos.toByteArray(), w, h)
        } catch (_: Exception) {
            null
        }
    }

    fun disconnect() {
        val wasHttp = httpMode && httpRunning
        val oldBase = httpBaseUrl
        val oldRoom = httpRoom
        connected = false
        httpRunning = false
        httpMode = false
        pendingRawJpeg = null
        try { ws?.close(1000, "Stopped") } catch (_: Exception) {}
        ws = null
        if (wasHttp && oldBase.isNotBlank() && oldRoom.isNotBlank()) {
            Thread({
                try {
                    val req = Request.Builder()
                        .url("$oldBase/api/frame?code=$oldRoom")
                        .post(JSONObject().put("code", oldRoom).put("type", "stop").toString().toRequestBody(jsonMedia))
                        .build()
                    client.newCall(req).execute().use {}
                } catch (_: Exception) {}
            }, "uc-http-stop").apply { isDaemon = true; start() }
        }
    }

    companion object {
        private const val MIN_FRAME_INTERVAL_MS = 40L
        private const val HTTP_MIN_FRAME_INTERVAL_MS = 160L
        private const val MAX_QUEUE_BYTES = 128 * 1024L
    }
}
