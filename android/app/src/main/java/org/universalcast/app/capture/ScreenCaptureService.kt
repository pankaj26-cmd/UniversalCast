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
import android.media.ImageReader
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import java.io.ByteArrayOutputStream

/**
 * Foreground service hosting REAL Android MediaProjection screen capture (US-07, US-09, US-15).
 * Streams JPEG frames via frameListener for AES-256-GCM encrypted WebSocket transmission.
 */
class ScreenCaptureService : Service() {
    private var mediaProjection: MediaProjection? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var imageReader: ImageReader? = null
    private var workerThread: HandlerThread? = null
    private var lastFrameMs: Long = 0L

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
            val nativeRes = intent?.getBooleanExtra(EXTRA_NATIVE_RES, true) ?: true
            startProjection(resultCode, dataIntent, nativeRes)
        }

        return START_NOT_STICKY
    }

    private fun startProjection(resultCode: Int, data: Intent, preserveNativeRes: Boolean) {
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

        // Default: FULL NATIVE 1:1 mobile resolution with ZERO downscaling and high JPEG quality!
        val scale = if (preserveNativeRes) 1.0 else minOf(1.0, 1280.0 / maxOf(fullW, fullH).toDouble())
        val width = maxOf(320, (fullW * scale).toInt() and 0xFFFE)
        val height = maxOf(240, (fullH * scale).toInt() and 0xFFFE)
        val jpegQuality = if (preserveNativeRes) 86 else 70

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
                frameListener?.invoke(baos.toByteArray(), width, height)
            } catch (_: Exception) {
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
    }

    private fun cleanup() {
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

        @Volatile var frameListener: ((ByteArray, Int, Int) -> Unit)? = null
        @Volatile var onStoppedBySystem: (() -> Unit)? = null
    }
}
