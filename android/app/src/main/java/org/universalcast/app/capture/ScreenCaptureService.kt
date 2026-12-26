package org.universalcast.app.capture

import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.Bitmap
import android.graphics.PixelFormat
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.ImageReader
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import java.io.ByteArrayOutputStream
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Foreground service hosting REAL Android MediaProjection screen capture (US-07, US-09, US-15).
 * Streams JPEG frames via frameListener for AES-256-GCM encrypted WebSocket transmission.
 */
class ScreenCaptureService : Service() {
    private var mediaProjection: MediaProjection? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var imageReader: ImageReader? = null
    private var workerThread: HandlerThread? = null
    private var webRtcPublisher: org.universalcast.app.streaming.WebRtcScreenPublisher? = null
    private var lastFrameMs: Long = 0L
    @Volatile private var lastJpegBytes: ByteArray? = null
    @Volatile private var lastWidth: Int = 0
    @Volatile private var lastHeight: Int = 0
    @Volatile private var heartbeatRunning: Boolean = false
    private var audioRecord: AudioRecord? = null
    private val audioRunning = AtomicBoolean(false)

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            cleanup()
            stopSelf()
            return START_NOT_STICKY
        }

        ensureNotificationChannel()
        val notification = Notification.Builder(this, CHANNEL_ID)
            .setContentTitle("UniversalCast Active")
            .setContentText("Sharing your screen over encrypted local LAN")
            .setOngoing(true)
            .setSmallIcon(android.R.drawable.stat_notify_sync)
            .build()

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }

        val resultCode = intent?.getIntExtra(EXTRA_RESULT_CODE, Activity.RESULT_CANCELED) ?: Activity.RESULT_CANCELED
        val dataIntent = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            intent?.getParcelableExtra(EXTRA_RESULT_DATA, Intent::class.java)
        } else {
            @Suppress("DEPRECATION")
            intent?.getParcelableExtra(EXTRA_RESULT_DATA)
        }

        if (resultCode == Activity.RESULT_OK && dataIntent != null) {
            val webrtcRoom = intent?.getStringExtra(EXTRA_WEBRTC_ROOM).orEmpty()
            val webrtcRelay = intent?.getStringExtra(EXTRA_WEBRTC_RELAY).orEmpty()
            val captureAudio = intent?.getBooleanExtra(EXTRA_AUDIO_ENABLED, false) ?: false
            if (webrtcRoom.isNotBlank() && webrtcRelay.isNotBlank()) {
                val rtc = org.universalcast.app.streaming.WebRtcScreenPublisher(
                    context = this,
                    onStatus = { msg -> onStatusChanged?.invoke(msg) },
                    onStoppedBySystem = { onStoppedBySystem?.invoke(); cleanup(); stopSelf() },
                    onRelayFallbackFrame = { jpeg, w, h -> frameListener?.invoke(jpeg, w, h) },
                    onProjectionReady = { proj ->
                        if (captureAudio && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                            startAudioPlaybackCapture(proj)
                        }
                    }
                )
                webRtcPublisher = rtc
                rtc.start(dataIntent, webrtcRelay, webrtcRoom)
            } else {
                val nativeRes = intent?.getBooleanExtra(EXTRA_NATIVE_RES, true) ?: true
                val browserFast = intent?.getBooleanExtra(EXTRA_BROWSER_FAST, false) ?: false
                startProjection(resultCode, dataIntent, nativeRes, captureAudio, browserFast)
            }
        }

        return START_NOT_STICKY
    }

    private fun startProjection(resultCode: Int, data: Intent, preserveNativeRes: Boolean, captureAudio: Boolean, browserFast: Boolean = false) {
        val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        val proj = mpm.getMediaProjection(resultCode, data) ?: return
        mediaProjection = proj

        val metrics = resources.displayMetrics
        val wm = getSystemService(Context.WINDOW_SERVICE) as android.view.WindowManager
        val (fullW, fullH) = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val b = wm.maximumWindowMetrics.bounds
            b.width() to b.height()
        } else {
            metrics.widthPixels to metrics.heightPixels
        }

        // Scale by SHORT side for portrait phone clarity (720×1600 crisp text, NOT blurry 384×854!)
        val shortSide = minOf(fullW, fullH).coerceAtLeast(1)
        val scale = when {
            browserFast -> minOf(1.0, 720.0 / shortSide.toDouble())
            preserveNativeRes -> 1.0
            else -> minOf(1.0, 720.0 / shortSide.toDouble())
        }
        val width = maxOf(320, (fullW * scale).toInt() and 0xFFFE)
        val height = maxOf(240, (fullH * scale).toInt() and 0xFFFE)
        val jpegQuality = when {
            browserFast -> 76
            preserveNativeRes -> 86
            else -> 70
        }

        val thread = HandlerThread("uc-mp-capture").apply { start() }
        workerThread = thread
        val handler = Handler(thread.looper)

        val reader = ImageReader.newInstance(width, height, PixelFormat.RGBA_8888, 2)
        imageReader = reader

        proj.registerCallback(object : MediaProjection.Callback() {
            override fun onStop() {
                onStoppedBySystem?.invoke()
                cleanup()
                stopSelf()
            }
        }, handler)

        reader.setOnImageAvailableListener({ ir ->
            val img = ir.acquireLatestImage() ?: return@setOnImageAvailableListener
            try {
                val now = System.currentTimeMillis()
                if (now - lastFrameMs < 50L) return@setOnImageAvailableListener // up to ~20 FPS smooth
                lastFrameMs = now

                val plane = img.planes[0]
                val buffer = plane.buffer
                val pixelStride = plane.pixelStride
                val rowStride = plane.rowStride
                val rowPadding = rowStride - pixelStride * width
                val bmp = Bitmap.createBitmap(width + rowPadding / pixelStride, height, Bitmap.Config.ARGB_8888)
                bmp.copyPixelsFromBuffer(buffer)
                val cropped = if (rowPadding > 0) Bitmap.createBitmap(bmp, 0, 0, width, height) else bmp
                val baos = ByteArrayOutputStream(128 * 1024)
                cropped.compress(Bitmap.CompressFormat.JPEG, jpegQuality, baos)
                if (cropped !== bmp) cropped.recycle()
                bmp.recycle()
                val jpegOut = baos.toByteArray()
                lastJpegBytes = jpegOut
                lastWidth = width
                lastHeight = height
                frameListener?.invoke(jpegOut, width, height)
            } catch (e: Exception) {
                onCaptureError?.invoke("Capture frame error: ${e.message ?: e.javaClass.simpleName}")
            } finally {
                img.close()
            }
        }, handler)

        virtualDisplay = proj.createVirtualDisplay(
            "UniversalCast",
            width,
            height,
            metrics.densityDpi,
            DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
            reader.surface,
            null,
            handler
        )

        heartbeatRunning = true
        val hbInterval = if (browserFast) 1200L else 2500L
        val hbIdleThreshold = if (browserFast) 1000L else 2200L
        Thread({
            while (heartbeatRunning) {
                try { Thread.sleep(hbInterval) } catch (_: Exception) { break }
                val b = lastJpegBytes
                if (heartbeatRunning && b != null && (System.currentTimeMillis() - lastFrameMs) >= hbIdleThreshold) {
                    frameListener?.invoke(b, lastWidth, lastHeight)
                }
            }
        }, "uc-mp-hb").apply { isDaemon = true; start() }

        if (captureAudio && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startAudioPlaybackCapture(proj)
        }
    }

    private fun startAudioPlaybackCapture(proj: MediaProjection) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return
        try {
            val config = AudioPlaybackCaptureConfiguration.Builder(proj)
                .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
                .addMatchingUsage(AudioAttributes.USAGE_GAME)
                .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
                .build()
            val sampleRate = 16000
            val minBuf = AudioRecord.getMinBufferSize(
                sampleRate,
                AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT
            ).coerceAtLeast(3200 * 2)
            val rec = AudioRecord.Builder()
                .setAudioFormat(
                    AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(sampleRate)
                        .setChannelMask(AudioFormat.CHANNEL_IN_MONO)
                        .build()
                )
                .setBufferSizeInBytes(minBuf)
                .setAudioPlaybackCaptureConfig(config)
                .build()
            if (rec.state != AudioRecord.STATE_INITIALIZED) {
                rec.release()
                return
            }
            audioRecord = rec
            audioRunning.set(true)
            rec.startRecording()
            Thread({
                val buf = ByteArray(3200) // ~100 ms @ 16 kHz PCM16 mono
                while (audioRunning.get()) {
                    val read = try { rec.read(buf, 0, buf.size) } catch (_: Exception) { -1 }
                    if (read > 0) {
                        audioListener?.invoke(buf.copyOf(read), sampleRate, 1)
                    } else if (read < 0) {
                        break
                    }
                }
            }, "uc-audio-cap").apply { isDaemon = true; start() }
            onStatusChanged?.invoke("Phone audio capture ACTIVE (system/media audio)")
        } catch (_: SecurityException) {
            onCaptureError?.invoke("Phone audio needs Microphone permission — grant it and restart cast.")
        } catch (e: Exception) {
            onCaptureError?.invoke("Phone audio capture unavailable: ${e.message ?: e.javaClass.simpleName}")
        }
    }

    private fun cleanup() {
        try { webRtcPublisher?.stop() } catch (_: Exception) {}
        webRtcPublisher = null
        heartbeatRunning = false
        lastJpegBytes = null
        audioRunning.set(false)
        try { audioRecord?.stop(); audioRecord?.release() } catch (_: Exception) {}
        audioRecord = null
        try { virtualDisplay?.release() } catch (_: Exception) {}
        virtualDisplay = null
        try { imageReader?.close() } catch (_: Exception) {}
        imageReader = null
        try { mediaProjection?.stop() } catch (_: Exception) {}
        mediaProjection = null
        try { workerThread?.quitSafely() } catch (_: Exception) {}
        workerThread = null
    }

    override fun onDestroy() {
        cleanup()
        super.onDestroy()
        stopForeground(STOP_FOREGROUND_REMOVE)
    }

    private fun ensureNotificationChannel() {
        val manager = getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(
            NotificationChannel(CHANNEL_ID, "Screen Casting Status", NotificationManager.IMPORTANCE_LOW)
        )
    }

    companion object {
        const val CHANNEL_ID = "universalcast_capture"
        const val NOTIFICATION_ID = 4821
        const val ACTION_STOP = "org.universalcast.app.STOP_CAPTURE"
        const val EXTRA_RESULT_CODE = "result_code"
        const val EXTRA_RESULT_DATA = "result_data"
        const val EXTRA_NATIVE_RES = "native_res"
        const val EXTRA_BROWSER_FAST = "browser_fast"
        const val EXTRA_WEBRTC_RELAY = "webrtc_relay"
        const val EXTRA_WEBRTC_ROOM = "webrtc_room"
        const val EXTRA_AUDIO_ENABLED = "audio_enabled"

        @Volatile var frameListener: ((ByteArray, Int, Int) -> Unit)? = null
        @Volatile var audioListener: ((ByteArray, Int, Int) -> Unit)? = null
        @Volatile var isMicMuted: Boolean = false
        @Volatile var onStoppedBySystem: (() -> Unit)? = null
        @Volatile var onCaptureError: ((String) -> Unit)? = null
        @Volatile var onStatusChanged: ((String) -> Unit)? = null
    }
}
