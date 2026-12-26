package org.universalcast.app.signaling

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import okio.ByteString.Companion.toByteString
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/**
 * High-quality, instant-loading outbound WebSocket publisher for UniversalCast's global Relay Server (/ws/publish).
 * Supports:
 *  - Crisp adaptive JPEG tiers (Ultra 1600px Q78 / HD 1280px Q70 / Fast 854px Q56) with automatic congestion fallback
 *  - Single-slot latest-frame-wins encoding so frames never queue up behind slow links
 *  - Two-way live voice mic audio ("UA" binary frames: [0x55, 0x41, role, ...PCM16LE@16kHz])
 *  - Two-way live chat & comm_state signaling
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
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .build()

    @Volatile private var ws: WebSocket? = null
    @Volatile private var connected: Boolean = false
    @Volatile private var lastSendMs: Long = 0L
    @Volatile private var pendingRawJpeg: ByteArray? = null
    @Volatile private var qualityMode: String = "hd" // "ultra" | "hd" | "fast"
    @Volatile private var lastCommEnabled: Boolean = false
    @Volatile private var lastSenderName: String = "Sender"
    private val encoding = AtomicBoolean(false)

    fun connect(baseUrl: String, room: String, commEnabled: Boolean = false, senderName: String = "Sender") {
        disconnect()
        lastCommEnabled = commEnabled
        lastSenderName = senderName
        val trimmed = baseUrl.trim().trimEnd('/')
        if (trimmed.isBlank()) return

        val wsBase = when {
            trimmed.startsWith("https://", ignoreCase = true) -> "wss://" + trimmed.substring(8)
            trimmed.startsWith("http://", ignoreCase = true) -> "ws://" + trimmed.substring(7)
            trimmed.startsWith("wss://", ignoreCase = true) || trimmed.startsWith("ws://", ignoreCase = true) -> trimmed
            else -> "wss://$trimmed"
        }
        val url = "$wsBase/ws/publish?room=$room"
        val req = Request.Builder().url(url).build()
        onStatus("Connecting to global relay...")
        ws = client.newWebSocket(req, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                connected = true
                sendCommState(lastCommEnabled, lastSenderName)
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
                onStatus("Relay error: ${t.message ?: "Could not reach relay URL"}")
                if (ws === webSocket) ws = null
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                connected = false
                if (ws === webSocket) ws = null
            }
        })
    }

    fun sendCommState(enabled: Boolean, senderName: String = lastSenderName) {
        lastCommEnabled = enabled
        lastSenderName = senderName
        val sock = ws ?: return
        if (!connected) return
        val msg = JSONObject()
            .put("type", "comm_state")
            .put("enabled", enabled)
            .put("senderName", senderName)
        sock.send(msg.toString())
    }

    fun sendChat(from: String, text: String): Boolean {
        val sock = ws ?: return false
        if (!connected || text.isBlank()) return false
        val msg = JSONObject()
            .put("type", "chat")
            .put("from", from)
            .put("text", text.trim())
        return sock.send(msg.toString())
    }

    fun sendVoiceNote(from: String, audioBase64: String, durationSec: Int, sampleRate: Int = 16000): Boolean {
        val sock = ws ?: return false
        if (!connected || audioBase64.isBlank()) return false
        val msg = JSONObject()
            .put("type", "voice_note")
            .put("from", from)
            .put("audioBase64", audioBase64)
            .put("durationSec", durationSec.coerceIn(1, 30))
            .put("sampleRate", sampleRate)
        return sock.send(msg.toString())
    }

    fun sendVoicePcm16(pcmBytes: ByteArray): Boolean {
        val sock = ws ?: return false
        if (!connected || pcmBytes.isEmpty()) return false
        if (sock.queueSize() > 64 * 1024L) return false
        val pkt = ByteArray(3 + pcmBytes.size)
        pkt[0] = 0x55 // 'U'
        pkt[1] = 0x41 // 'A'
        pkt[2] = 1    // role=1 (publisher/sender)
        System.arraycopy(pcmBytes, 0, pkt, 3, pcmBytes.size)
        return sock.send(pkt.toByteString(0, pkt.size))
    }

    fun sendJpegFrame(jpegBytes: ByteArray) {
        val sock = ws ?: return
        if (!connected || jpegBytes.isEmpty()) return

        // Strict backpressure: drop stale frames instead of building lag!
        val queued = sock.queueSize()
        if (queued > MAX_QUEUE_BYTES) return

        val now = System.currentTimeMillis()
        if (now - lastSendMs < MIN_FRAME_INTERVAL_MS) return

        // Single-slot latest-frame-wins encoding off the capture thread
        pendingRawJpeg = jpegBytes
        if (!encoding.compareAndSet(false, true)) return

        Thread({
            try {
                while (true) {
                    val raw = pendingRawJpeg ?: break
                    pendingRawJpeg = null
                    val currentSock = ws ?: break
                    val qBytes = currentSock.queueSize()
                    if (!connected || qBytes > MAX_QUEUE_BYTES) continue

                    // Adaptive crispness: step down briefly ONLY if link backs up (>64 KB queued)
                    val (targetDim, targetQ) = when {
                        qBytes > 64 * 1024L -> 900 to 56
                        qualityMode == "ultra" -> 1600 to 78
                        qualityMode == "fast" -> 854 to 56
                        else -> 1280 to 70 // Crisp instant HD default!
                    }
                    val compact = reencodeForRelay(raw, targetDim, targetQ)
                    if (compact != null && compact.isNotEmpty()) {
                        lastSendMs = System.currentTimeMillis()
                        currentSock.send(compact.toByteString(0, compact.size))
                    }
                }
            } catch (_: Exception) {
            } finally {
                encoding.set(false)
            }
        }, "uc-relay-enc").apply { isDaemon = true; start() }
    }

    private fun reencodeForRelay(rawJpeg: ByteArray, maxRelayDim: Int, jpegQuality: Int): ByteArray? {
        // Fast path if already small and crisp enough
        if (rawJpeg.size <= 75 * 1024 && maxRelayDim >= 1280) return rawJpeg
        return try {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            BitmapFactory.decodeByteArray(rawJpeg, 0, rawJpeg.size, bounds)
            val srcMax = maxOf(bounds.outWidth, bounds.outHeight)
            if (srcMax <= 0) return rawJpeg

            var sample = 1
            while (srcMax / (sample * 2) >= maxRelayDim) sample *= 2
            val opts = BitmapFactory.Options().apply {
                inSampleSize = sample
                inPreferredConfig = Bitmap.Config.RGB_565 // 2x faster & half RAM!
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
            if (scaled !== decoded) scaled.recycle()
            decoded.recycle()
            baos.toByteArray()
        } catch (_: Exception) {
            null
        }
    }

    fun disconnect() {
        connected = false
        pendingRawJpeg = null
        try { ws?.close(1000, "Stopped") } catch (_: Exception) {}
        ws = null
    }

    companion object {
        private const val MIN_FRAME_INTERVAL_MS = 55L   // Up to ~18 FPS instant real-time
        private const val MAX_QUEUE_BYTES = 192 * 1024L // Drop old frames quickly instead of buffering lag
    }
}
