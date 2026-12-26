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
