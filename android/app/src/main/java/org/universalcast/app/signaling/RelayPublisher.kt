package org.universalcast.app.signaling

import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString.Companion.toByteString
import java.util.concurrent.TimeUnit

/**
 * Outbound WebSocket JPEG publisher for UniversalCast's free any-network Relay Server (/ws/publish).
 * Works across 4G/5G/Jio/Airtel CGNAT and different Wi-Fi networks with zero port forwarding.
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
    @Volatile private var lastSendMs: Long = 0L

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
        onStatus("Connecting to relay for any-network casting...")
        ws = client.newWebSocket(req, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                onStatus("Relay LIVE — anyone with the link on ANY network can watch!")
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                onStatus("Relay error: ${t.message ?: "Could not reach relay URL"}")
                if (ws === webSocket) ws = null
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                if (ws === webSocket) ws = null
            }
        })
    }

    fun sendJpegFrame(jpegBytes: ByteArray) {
        val sock = ws ?: return
        if (jpegBytes.isEmpty()) return
        val now = System.currentTimeMillis()
        if (now - lastSendMs < 60L) return // smooth ~16 FPS friendly on mobile data
        lastSendMs = now
        sock.send(jpegBytes.toByteString(0, jpegBytes.size))
    }

    fun disconnect() {
        try { ws?.close(1000, "Stopped") } catch (_: Exception) {}
        ws = null
    }
}
