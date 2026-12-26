package org.universalcast.app.signaling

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
import java.util.Base64
import java.util.UUID
import java.util.concurrent.TimeUnit

/**
 * In-app global WebSocket viewer client for UniversalCast's Railway Relay (/ws/watch?room=CODE).
 * Lets Android phones receive live HD screen casts + two-way voice mic + live chat
 * from ANY phone across ANY network (4G/5G/Wi-Fi/different countries) with ZERO router setup!
 */
class RelayViewerClient(
    private val onStatus: (String) -> Unit,
    private val onVideoFrame: (ByteArray) -> Unit,
    private val onVoiceFrame: (ByteArray) -> Unit = {},
    private val onChatMessage: (from: String, role: String, text: String, ts: Long, self: Boolean) -> Unit = { _, _, _, _, _ -> },
    private val onVoiceNoteReceived: (from: String, audioB64: String, durationSec: Int, sampleRate: Int, self: Boolean) -> Unit = { _, _, _, _, _ -> },
    private val onCommStateChanged: (Boolean) -> Unit = {},
    private val onViewerCountChanged: (Int) -> Unit = {},
    private val onClosed: (String) -> Unit = {}
) {
    private val client = OkHttpClient.Builder()
        .connectTimeout(10, TimeUnit.SECONDS)
        .pingInterval(15, TimeUnit.SECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .build()

    @Volatile private var ws: WebSocket? = null
    @Volatile private var connected: Boolean = false
    @Volatile private var httpMode: Boolean = false
    @Volatile private var httpRunning: Boolean = false
    @Volatile private var httpBaseUrl: String = ""
    @Volatile private var httpRoom: String = ""
    @Volatile private var lastFrameSeq: Int = 0
    @Volatile private var lastMsgSeq: Int = 0
    private val clientId = "rx-" + UUID.randomUUID().toString().replace("-", "").take(10)
    private val jsonMedia = "application/json; charset=utf-8".toMediaType()
    private val httpClient = OkHttpClient.Builder()
        .connectTimeout(10, TimeUnit.SECONDS)
        .readTimeout(15, TimeUnit.SECONDS)
        .build()
    private val seenMsgIds = mutableSetOf<String>()
    val isConnected: Boolean get() = connected

    fun connect(baseUrl: String, room: String, qualityMode: String = "hd") {
        disconnect()
        val trimmed = baseUrl.trim().trimEnd('/')
        val code = room.trim().uppercase().replace(Regex("[^A-Z0-9]"), "").take(16)
        if (trimmed.isBlank() || code.isBlank()) return

        if (trimmed.contains("vercel.app", ignoreCase = true) || trimmed.contains("/api/frame", ignoreCase = true)) {
            startHttpViewer(trimmed, code)
            return
        }

        val wsBase = when {
            trimmed.startsWith("https://", ignoreCase = true) -> "wss://" + trimmed.substring(8)
            trimmed.startsWith("http://", ignoreCase = true) -> "ws://" + trimmed.substring(7)
            trimmed.startsWith("wss://", ignoreCase = true) || trimmed.startsWith("ws://", ignoreCase = true) -> trimmed
            else -> "wss://$trimmed"
        }
        val url = "$wsBase/ws/watch?room=$code"
        val req = Request.Builder().url(url).build()
        onStatus("Connecting to room $code...")
        ws = client.newWebSocket(req, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                if (ws !== webSocket) return
                connected = true
                sendQuality(qualityMode)
                onStatus("Connected to room $code — waiting for frames...")
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                if (ws !== webSocket) return
                val json = try { JSONObject(text) } catch (_: Exception) { return }
                when (json.optString("type")) {
                    "comm_state" -> onCommStateChanged(json.optBoolean("enabled", true))
                    "viewer_count" -> onViewerCountChanged(json.optInt("count", 0))
                    "chat_history" -> {
                        val arr = json.optJSONArray("items") ?: return
                        for (i in 0 until arr.length()) {
                            val obj = arr.optJSONObject(i) ?: continue
                            val txt = obj.optString("text", "")
                            if (txt.isNotBlank()) {
                                onChatMessage(
                                    obj.optString("from", "Peer"),
                                    obj.optString("role", "sender"),
                                    txt,
                                    obj.optLong("ts", System.currentTimeMillis()),
                                    false
                                )
                            }
                        }
                    }
                    "chat" -> {
                        val txt = json.optString("text", "")
                        if (txt.isNotBlank()) {
                            onChatMessage(
                                json.optString("from", "Sender"),
                                json.optString("role", "sender"),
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
                                json.optString("from", "Sender"),
                                b64,
                                json.optInt("durationSec", 1),
                                json.optInt("sampleRate", 16000),
                                json.optBoolean("self", false)
                            )
                        }
                    }
                    "system" -> {
                        val txt = json.optString("text", "")
                        if (txt.isNotBlank()) onStatus(txt)
                    }
                }
            }

            override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                if (ws !== webSocket) return
                val arr = bytes.toByteArray()
                if (arr.size >= 5 && arr[0] == 0x55.toByte() && arr[1] == 0x41.toByte()) {
                    onVoiceFrame(arr.copyOfRange(3, arr.size))
                } else if (arr.isNotEmpty()) {
                    onVideoFrame(arr)
                }
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (ws !== webSocket) return
                connected = false
                ws = null
                onClosed(t.message ?: "Relay connection failed")
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                if (ws !== webSocket) return
                connected = false
                ws = null
                onClosed(reason.ifBlank { "Disconnected from room" })
            }
        })
    }

    private fun startHttpViewer(baseUrl: String, code: String) {
        val cleanBase = baseUrl.removeSuffix("/api/frame").trimEnd('/')
        httpBaseUrl = if (cleanBase.startsWith("http")) cleanBase else "https://$cleanBase"
        httpRoom = code
        httpMode = true
        httpRunning = true
        connected = true
        lastFrameSeq = 0
        lastMsgSeq = 0
        seenMsgIds.clear()
        onStatus("Connected to room $code (HTTP relay) — waiting for frames...")

        Thread({
            while (httpRunning) {
                try {
                    val req = Request.Builder()
                        .url("$httpBaseUrl/api/frame?code=$httpRoom&afterFrame=$lastFrameSeq&afterMsg=$lastMsgSeq")
                        .get()
                        .build()
                    httpClient.newCall(req).execute().use { resp ->
                        if (resp.isSuccessful) {
                            val json = JSONObject(resp.body?.string().orEmpty())
                            val frameB64 = json.optString("frame", "")
                            val fSeq = json.optInt("frameSeq", 0)
                            if (frameB64.isNotBlank() && frameB64 != "null" && fSeq > lastFrameSeq) {
                                lastFrameSeq = fSeq
                                onVideoFrame(Base64.getDecoder().decode(frameB64))
                                onStatus("LIVE from ${json.optString("senderName", "Sender")} ($httpRoom)")
                            }
                            val arr = json.optJSONArray("messages")
                            if (arr != null) {
                                for (i in 0 until arr.length()) {
                                    val m = arr.optJSONObject(i) ?: continue
                                    val seq = m.optInt("seq", 0)
                                    if (seq > lastMsgSeq) lastMsgSeq = seq
                                    if (m.optString("clientId") == clientId) continue
                                    val id = m.optString("id", "")
                                    if (id.isNotBlank() && !seenMsgIds.add(id)) continue
                                    val audioB64 = m.optString("audioBase64", "")
                                    val txt = m.optString("text", "")
                                    if (audioB64.isNotBlank()) {
                                        onVoiceNoteReceived(
                                            m.optString("from", "Sender"),
                                            audioB64,
                                            m.optInt("durationSec", 1),
                                            m.optInt("sampleRate", 16000),
                                            false
                                        )
                                    } else if (txt.isNotBlank()) {
                                        onChatMessage(
                                            m.optString("from", "Sender"),
                                            m.optString("role", "sender"),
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
                try { Thread.sleep(320L) } catch (_: Exception) { break }
            }
        }, "uc-http-rx").apply { isDaemon = true; start() }
    }

    fun sendQuality(mode: String) {
        val sock = ws ?: return
        if (!connected || httpMode) return
        sock.send(JSONObject().put("type", "quality").put("mode", mode).toString())
    }

    fun sendChat(from: String, text: String): Boolean {
        val trimmed = text.trim()
        if (trimmed.isBlank()) return false
        if (httpMode && httpRunning) {
            val id = "$clientId-${System.currentTimeMillis()}"
            seenMsgIds.add(id)
            Thread({
                try {
                    val body = JSONObject()
                        .put("code", httpRoom)
                        .put("type", "chat")
                        .put("id", id)
                        .put("clientId", clientId)
                        .put("role", "viewer")
                        .put("from", from)
                        .put("text", trimmed)
                    val req = Request.Builder()
                        .url("$httpBaseUrl/api/frame?code=$httpRoom")
                        .post(body.toString().toRequestBody(jsonMedia))
                        .build()
                    httpClient.newCall(req).execute().use {}
                } catch (_: Exception) {}
            }, "uc-http-rx-chat").apply { isDaemon = true; start() }
            return true
        }
        val sock = ws ?: return false
        if (!connected) return false
        return sock.send(JSONObject().put("type", "chat").put("from", from).put("text", trimmed).toString())
    }

    fun sendVoiceNote(from: String, audioBase64: String, durationSec: Int, sampleRate: Int = 16000): Boolean {
        if (audioBase64.isBlank()) return false
        if (httpMode && httpRunning) {
            val id = "$clientId-vn-${System.currentTimeMillis()}"
            seenMsgIds.add(id)
            Thread({
                try {
                    val body = JSONObject()
                        .put("code", httpRoom)
                        .put("type", "chat")
                        .put("id", id)
                        .put("clientId", clientId)
                        .put("role", "viewer")
                        .put("from", from)
                        .put("audioBase64", audioBase64)
                        .put("mime", "audio/pcm")
                        .put("durationSec", durationSec.coerceIn(1, 30))
                        .put("sampleRate", sampleRate)
                    val req = Request.Builder()
                        .url("$httpBaseUrl/api/frame?code=$httpRoom")
                        .post(body.toString().toRequestBody(jsonMedia))
                        .build()
                    httpClient.newCall(req).execute().use {}
                } catch (_: Exception) {}
            }, "uc-http-rx-vn").apply { isDaemon = true; start() }
            return true
        }
        val sock = ws ?: return false
        if (!connected) return false
        return sock.send(
            JSONObject()
                .put("type", "voice_note")
                .put("from", from)
                .put("audioBase64", audioBase64)
                .put("durationSec", durationSec.coerceIn(1, 30))
                .put("sampleRate", sampleRate)
                .toString()
        )
    }

    fun sendVoicePcm16(pcmBytes: ByteArray): Boolean {
        if (httpMode) return false
        val sock = ws ?: return false
        if (!connected || pcmBytes.isEmpty()) return false
        if (sock.queueSize() > 64 * 1024L) return false
        val pkt = ByteArray(3 + pcmBytes.size)
        pkt[0] = 0x55
        pkt[1] = 0x41
        pkt[2] = 2 // role=2 (viewer)
        System.arraycopy(pcmBytes, 0, pkt, 3, pcmBytes.size)
        return sock.send(pkt.toByteString(0, pkt.size))
    }

    fun disconnect() {
        connected = false
        httpRunning = false
        httpMode = false
        val old = ws
        ws = null
        try { old?.close(1000, "Stopped") } catch (_: Exception) {}
    }
}
