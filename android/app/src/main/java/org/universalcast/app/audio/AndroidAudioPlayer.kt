package org.universalcast.app.audio

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack

/**
 * Low-latency PCM16 audio player using Android AudioTrack for encrypted
 * sender-to-receiver audio streaming (FlagPcmAudio = 3, 16 kHz mono 16-bit LE).
 */
class AndroidAudioPlayer {
    @Volatile var isMuted: Boolean = false
    private var track: AudioTrack? = null
    private var currentSampleRate = 0
    private var currentChannels = 0

    @Synchronized
    fun playPcm16(pcmBytes: ByteArray, sampleRate: Int = 16000, channels: Int = 1) {
        if (isMuted || pcmBytes.size < 2) return
        val sr = sampleRate.coerceIn(8000, 48000)
        val ch = if (channels == 2) 2 else 1
        try {
            if (track == null || currentSampleRate != sr || currentChannels != ch) {
                release()
                val chMask = if (ch == 2) AudioFormat.CHANNEL_OUT_STEREO else AudioFormat.CHANNEL_OUT_MONO
                val minBuf = AudioTrack.getMinBufferSize(sr, chMask, AudioFormat.ENCODING_PCM_16BIT)
                    .coerceAtLeast(3200 * 2)
                val t = AudioTrack.Builder()
                    .setAudioAttributes(
                        AudioAttributes.Builder()
                            .setUsage(AudioAttributes.USAGE_MEDIA)
                            .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
                            .build()
                    )
                    .setAudioFormat(
                        AudioFormat.Builder()
                            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                            .setSampleRate(sr)
                            .setChannelMask(chMask)
                            .build()
                    )
                    .setBufferSizeInBytes(minBuf)
                    .setTransferMode(AudioTrack.MODE_STREAM)
                    .build()
                t.play()
                track = t
                currentSampleRate = sr
                currentChannels = ch
            }
            track?.write(pcmBytes, 0, pcmBytes.size, AudioTrack.WRITE_NON_BLOCKING)
        } catch (_: Exception) {
        }
    }

    /**
     * Plays a complete PCM16 voice note cleanly with soft peak normalization
     * and blocking writes (zero pops, zero gaps, crystal-clear speech).
     */
    fun playCompletePcm16(rawPcm: ByteArray, sampleRate: Int = 16000, channels: Int = 1) {
        if (isMuted || rawPcm.size < 4) return
        val sr = sampleRate.coerceIn(8000, 48000)
        val chMask = if (channels == 2) AudioFormat.CHANNEL_OUT_STEREO else AudioFormat.CHANNEL_OUT_MONO
        val normalized = normalizePcm16(rawPcm)
        var t: AudioTrack? = null
        try {
            val minBuf = AudioTrack.getMinBufferSize(sr, chMask, AudioFormat.ENCODING_PCM_16BIT).coerceAtLeast(normalized.size.coerceAtMost(32768))
            t = AudioTrack.Builder()
                .setAudioAttributes(
                    AudioAttributes.Builder()
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH)
                        .build()
                )
                .setAudioFormat(
                    AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(sr)
                        .setChannelMask(chMask)
                        .build()
                )
                .setBufferSizeInBytes(minBuf)
                .setTransferMode(AudioTrack.MODE_STREAM)
                .build()
            t.play()
            var offset = 0
            while (offset < normalized.size) {
                val len = minOf(4096, normalized.size - offset)
                val written = t.write(normalized, offset, len, AudioTrack.WRITE_BLOCKING)
                if (written <= 0) break
                offset += written
            }
            val durationMs = ((normalized.size.toLong() * 1000L) / (sr * 2L * if (channels == 2) 2L else 1L)).coerceIn(200L, 35_000L)
            Thread.sleep(minOf(400L, durationMs / 2L))
        } catch (_: Exception) {
        } finally {
            try { t?.stop(); t?.release() } catch (_: Exception) {}
        }
    }

    private fun normalizePcm16(src: ByteArray): ByteArray {
        val samples = src.size / 2
        if (samples == 0) return src
        var peak = 1
        for (i in 0 until samples) {
            val lo = src[i * 2].toInt() and 0xFF
            val hi = src[i * 2 + 1].toInt()
            val s = ((hi shl 8) or lo).toShort().toInt()
            val a = kotlin.math.abs(s)
            if (a > peak) peak = a
        }
        // Boost quiet speech cleanly up to ~80% full scale (max 4.5x gain to avoid amplifying noise floor)
        val gain = (26000.0 / peak.toDouble()).coerceIn(1.0, 4.5)
        if (gain <= 1.05) return src
        val out = ByteArray(samples * 2)
        for (i in 0 until samples) {
            val lo = src[i * 2].toInt() and 0xFF
            val hi = src[i * 2 + 1].toInt()
            val s = ((hi shl 8) or lo).toShort().toInt()
            val v = (s * gain).toInt().coerceIn(-32767, 32767)
            out[i * 2] = (v and 0xFF).toByte()
            out[i * 2 + 1] = ((v shr 8) and 0xFF).toByte()
        }
        return out
    }

    @Synchronized
    fun release() {
        try {
            track?.stop()
            track?.release()
        } catch (_: Exception) {
        }
        track = null
    }
}
