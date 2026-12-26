package org.universalcast.app.audio

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Low-latency two-way voice microphone capture (16 kHz mono PCM16 LE, ~60 ms chunks).
 * Uses VOICE_COMMUNICATION for hardware echo cancellation & noise suppression when available.
 * Only starts after explicit user action (Unmute Mic) and RECORD_AUDIO permission.
 */
class VoiceMicHelper(
    private val onPcmChunk: (ByteArray) -> Unit,
    private val onError: (String) -> Unit = {}
) {
    private val running = AtomicBoolean(false)
    @Volatile private var recorder: AudioRecord? = null
    @Volatile private var thread: Thread? = null

    val isRecording: Boolean get() = running.get()

    @SuppressLint("MissingPermission")
    fun start(): Boolean {
        if (running.get()) return true
        return try {
            val minBuf = AudioRecord.getMinBufferSize(
                SAMPLE_RATE,
                AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT
            ).coerceAtLeast(CHUNK_BYTES * 2)

            val rec = AudioRecord.Builder()
                .setAudioSource(MediaRecorder.AudioSource.MIC)
                .setAudioFormat(
                    AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(SAMPLE_RATE)
                        .setChannelMask(AudioFormat.CHANNEL_IN_MONO)
                        .build()
                )
                .setBufferSizeInBytes(minBuf)
                .build()

            if (rec.state != AudioRecord.STATE_INITIALIZED) {
                rec.release()
                onError("Microphone unavailable on this device.")
                return false
            }

            try {
                if (android.media.audiofx.NoiseSuppressor.isAvailable()) {
                    android.media.audiofx.NoiseSuppressor.create(rec.audioSessionId)?.enabled = true
                }
                if (android.media.audiofx.AcousticEchoCanceler.isAvailable()) {
                    android.media.audiofx.AcousticEchoCanceler.create(rec.audioSessionId)?.enabled = true
                }
            } catch (_: Exception) {}

            recorder = rec
            running.set(true)
            rec.startRecording()

            thread = Thread({
                val buf = ByteArray(CHUNK_BYTES)
                try {
                    while (running.get()) {
                        val read = try { rec.read(buf, 0, buf.size) } catch (_: Exception) { -1 }
                        if (read > 0 && running.get()) {
                            onPcmChunk(buf.copyOf(read))
                        } else if (read < 0) {
                            break
                        }
                    }
                } finally {
                    stopInternal()
                }
            }, "uc-voice-mic").apply { isDaemon = true; start() }
            true
        } catch (se: SecurityException) {
            onError("Microphone permission denied.")
            false
        } catch (e: Exception) {
            onError("Mic start failed: ${e.message ?: "unknown"}")
            false
        }
    }

    fun stop() {
        running.set(false)
        stopInternal()
    }

    @Synchronized
    private fun stopInternal() {
        val r = recorder ?: return
        recorder = null
        try { r.stop() } catch (_: Exception) {}
        try { r.release() } catch (_: Exception) {}
    }

    companion object {
        const val SAMPLE_RATE = 16000
        const val CHANNELS = 1
        const val CHUNK_BYTES = 1920 // 60 ms @ 16 kHz mono PCM16 LE
    }
}
