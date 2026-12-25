package org.universalcast.app.signaling

import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import org.json.JSONObject
import java.util.Base64
import java.util.UUID
import java.util.concurrent.TimeUnit

/**
 * Local WebSocket signaling client matching Windows LocalSignalingServer (/ws/v1).
 * Never contacts any cloud endpoint or external relay (US-13).
 */
class LocalSignalingClient(
    private val deviceId: String,
    private val displayName: String,
    private val onEvent: (type: String, payload: JSONObject) -> Unit,
    private val onClosed: (reason: String) -> Unit
) {
    private val client = OkHttpClient.Builder()
        .pingInterval(15, TimeUnit.SECONDS)
        .connectTimeout(5, TimeUnit.SECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .build()

    private var webSocket: WebSocket? = null

    fun connect(host: String, port: Int) {
        val formattedHost = if (host.contains(":") && !host.startsWith("[")) "[$host]" else host
        val request = Request.Builder()
            .url("ws://$formattedHost:$port/ws/v1")
            .build()

        webSocket = client.newWebSocket(request, object : WebSocketListener() {
            override fun onMessage(webSocket: WebSocket, text: String) {
                try {
                    val envelope = JSONObject(text)
                    if (envelope.optInt("v", 0) != 1) return
                    val type = envelope.optString("type")
                    val payload = envelope.optJSONObject("payload") ?: JSONObject()
                    onEvent(type, payload)
                } catch (_: Exception) {
                    // Ignore malformed incoming frame safely
                }
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                onClosed(t.message ?: "Connection failed")
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                onClosed(reason.ifBlank { "Disconnected" })
            }
        })
    }

    fun send(type: String, payload: JSONObject) {
        val nonce = ByteArray(16).also { java.security.SecureRandom().nextBytes(it) }
        val envelope = JSONObject()
            .put("v", 1)
            .put("type", type)
            .put("id", UUID.randomUUID().toString().replace("-", ""))
            .put("ts", System.currentTimeMillis())
            .put("nonce", Base64.getEncoder().encodeToString(nonce))
            .put("payload", payload)
        webSocket?.send(envelope.toString())
    }

    fun stopSession(reason: String = "Stopped by Android user") {
        send("session_stop", JSONObject().put("reason", reason))
    }

    fun disconnect() {
        webSocket?.close(1000, "Bye")
        webSocket = null
    }
}
