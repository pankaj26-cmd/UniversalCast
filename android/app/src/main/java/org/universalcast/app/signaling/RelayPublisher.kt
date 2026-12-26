package org.universalcast.app.signaling

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString.Companion.toByteString
import java.io.ByteArrayOutputStream
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Low-latency outbound WebSocket JPEG publisher for UniversalCast's global Relay Server (/ws/publish).
 * Uses:
 *  - Compact resize (max 720px on longest side for relay, ~20–45 KB JPEG Q52) = ~20x smaller than native 1:1
 *  - Strict queue backpressure drop (never queues stale frames behind slow 4G/international links)
 *  - Background single-slot encoder (always encodes the newest frame, drops older ones)
 */
class RelayPublisher(
    private val onStatus: (String) -> Unit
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
    private val encoding = AtomicBoolean(false)

    fun connect(baseUrl: String, room: String) {
        disconnect()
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
                onStatus("Relay LIVE (low-latency global mode)!")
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

    fun sendJpegFrame(jpegBytes: ByteArray) {
        val sock = ws ?: return
        if (!connected || jpegBytes.isEmpty()) return

        // Strict backpressure: drop stale frames instead of building seconds of lag!
        if (sock.queueSize() > MAX_QUEUE_BYTES) return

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
                    if (!connected || currentSock.queueSize() > MAX_QUEUE_BYTES) continue

                    val compact = reencodeForRelay(raw)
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

    private fun reencodeForRelay(rawJpeg: ByteArray): ByteArray? {
        // Fast path if already tiny (< 55 KB)
        if (rawJpeg.size <= 55 * 1024) return rawJpeg
        return try {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            BitmapFactory.decodeByteArray(rawJpeg, 0, rawJpeg.size, bounds)
            val srcMax = maxOf(bounds.outWidth, bounds.outHeight)
            if (srcMax <= 0) return rawJpeg

            // Downsample cleanly before decoding to save CPU & RAM
            var sample = 1
            while (srcMax / (sample * 2) >= MAX_RELAY_DIM) sample *= 2
            val opts = BitmapFactory.Options().apply {
                inSampleSize = sample
                inPreferredConfig = Bitmap.Config.RGB_565 // 2x faster & half memory!
            }
            val decoded = BitmapFactory.decodeByteArray(rawJpeg, 0, rawJpeg.size, opts) ?: return null
            val maxDim = maxOf(decoded.width, decoded.height)
            val scaled = if (maxDim > MAX_RELAY_DIM) {
                val ratio = MAX_RELAY_DIM.toFloat() / maxDim.toFloat()
                val tw = maxOf(2, (decoded.width * ratio).toInt())
                val th = maxOf(2, (decoded.height * ratio).toInt())
                Bitmap.createScaledBitmap(decoded, tw, th, true)
            } else decoded

            val baos = ByteArrayOutputStream(32 * 1024)
            scaled.compress(Bitmap.CompressFormat.JPEG, RELAY_JPEG_QUALITY, baos)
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
        private const val MAX_RELAY_DIM = 854          // Crisp 480p–854p for super-fast global streaming
        private const val RELAY_JPEG_QUALITY = 54      // ~20–45 KB per frame instead of 600–1200 KB!
        private const val MIN_FRAME_INTERVAL_MS = 70L  // Up to ~14 FPS smooth real-time
        private const val MAX_QUEUE_BYTES = 128 * 1024L // Drop old frames if >128 KB queued
    }
}
