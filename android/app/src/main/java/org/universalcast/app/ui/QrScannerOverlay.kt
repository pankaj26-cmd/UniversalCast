package org.universalcast.app.ui

import android.util.Size
import androidx.camera.core.Camera
import androidx.camera.core.CameraSelector
import androidx.camera.core.FocusMeteringAction
import androidx.camera.core.ImageAnalysis
import androidx.camera.core.Preview
import androidx.camera.core.SurfaceOrientedMeteringPointFactory
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.camera.view.PreviewView
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Button
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.google.zxing.BarcodeFormat
import com.google.zxing.BinaryBitmap
import com.google.zxing.DecodeHintType
import com.google.zxing.MultiFormatReader
import com.google.zxing.NotFoundException
import com.google.zxing.PlanarYUVLuminanceSource
import com.google.zxing.common.GlobalHistogramBinarizer
import com.google.zxing.common.HybridBinarizer
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

/**
 * High-reliability 100% offline CameraX + ZXing QR scanner (US-04).
 * Properly handles Y-plane rowStride padding (Nothing/Pixel/Samsung), LCD glare via
 * GlobalHistogramBinarizer + HybridBinarizer, TRY_HARDER, tap-to-focus, and torch toggle.
 */
@Composable
fun QrScannerOverlay(
    onQrScanned: (String) -> Unit,
    onClose: () -> Unit
) {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val scannedOnce = remember { AtomicBoolean(false) }
    val executor = remember { Executors.newSingleThreadExecutor() }
    var cameraRef by remember { mutableStateOf<Camera?>(null) }
    var torchOn by remember { mutableStateOf(false) }
    var statusText by remember { mutableStateOf("Align the UniversalCast QR code inside the frame") }

    DisposableEffect(Unit) {
        onDispose { executor.shutdown() }
    }

    Box(modifier = Modifier.fillMaxSize().background(Color.Black)) {
        AndroidView(
            modifier = Modifier.fillMaxSize().pointerInput(Unit) {
                detectTapGestures { offset ->
                    val cam = cameraRef ?: return@detectTapGestures
                    val factory = SurfaceOrientedMeteringPointFactory(size.width.toFloat(), size.height.toFloat())
                    val pt = factory.createPoint(offset.x, offset.y)
                    cam.cameraControl.startFocusAndMetering(FocusMeteringAction.Builder(pt).build())
                }
            },
            factory = { ctx ->
                val previewView = PreviewView(ctx)
                val cameraProviderFuture = ProcessCameraProvider.getInstance(ctx)
                cameraProviderFuture.addListener({
                    val cameraProvider = cameraProviderFuture.get()
                    val preview = Preview.Builder().build().also {
                        it.setSurfaceProvider(previewView.surfaceProvider)
                    }
                    val hints = mapOf(
                        DecodeHintType.POSSIBLE_FORMATS to listOf(BarcodeFormat.QR_CODE),
                        DecodeHintType.TRY_HARDER to true,
                        DecodeHintType.ALSO_INVERTED to true
                    )
                    val reader = MultiFormatReader().apply { setHints(hints) }

                    @Suppress("DEPRECATION")
                    val analysis = ImageAnalysis.Builder()
                        .setTargetResolution(Size(1280, 720))
                        .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST)
                        .build()
                        .also { ia ->
                            ia.setAnalyzer(executor) { imageProxy ->
                                try {
                                    if (!scannedOnce.get()) {
                                        val plane = imageProxy.planes[0]
                                        val buf = plane.buffer
                                        val rowStride = plane.rowStride
                                        val width = imageProxy.width
                                        val height = imageProxy.height
                                        val rawY = ByteArray(buf.remaining())
                                        buf.get(rawY)

                                        // Strip rowStride padding into a clean width*height luminance array
                                        val cleanY = if (rowStride == width) {
                                            rawY
                                        } else {
                                            ByteArray(width * height).also { dst ->
                                                for (y in 0 until height) {
                                                    val srcOffset = y * rowStride
                                                    if (srcOffset + width <= rawY.size) {
                                                        System.arraycopy(rawY, srcOffset, dst, y * width, width)
                                                    }
                                                }
                                            }
                                        }

                                        val text = tryDecodeY(reader, cleanY, width, height)
                                            ?: run {
                                                // Try 90-degree rotated buffer (portrait phones)
                                                val rot = rotate90(cleanY, width, height)
                                                tryDecodeY(reader, rot, height, width)
                                            }

                                        if (!text.isNullOrBlank()) {
                                            if (text.startsWith("universalcast://", ignoreCase = true)) {
                                                if (scannedOnce.compareAndSet(false, true)) {
                                                    ContextCompat.getMainExecutor(ctx).execute {
                                                        onQrScanned(text)
                                                    }
                                                }
                                            } else {
                                                ContextCompat.getMainExecutor(ctx).execute {
                                                    statusText = "QR detected, but not a UniversalCast code"
                                                }
                                            }
                                        }
                                    }
                                } catch (_: Exception) {
                                } finally {
                                    reader.reset()
                                    imageProxy.close()
                                }
                            }
                        }

                    try {
                        cameraProvider.unbindAll()
                        cameraRef = cameraProvider.bindToLifecycle(
                            lifecycleOwner,
                            CameraSelector.DEFAULT_BACK_CAMERA,
                            preview,
                            analysis
                        )
                    } catch (_: Exception) {
                        statusText = "Could not open camera"
                    }
                }, ContextCompat.getMainExecutor(ctx))
                previewView
            }
        )

        // Crisp aiming box
        Box(
            modifier = Modifier
                .size(260.dp)
                .align(Alignment.Center)
                .border(3.dp, Color(0xFF38BDF8), RoundedCornerShape(16.dp))
        )

        Column(
            modifier = Modifier.align(Alignment.BottomCenter).padding(24.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            Text(statusText, color = Color.White, fontSize = 14.sp, fontWeight = FontWeight.Medium)
            Text("Tap screen to focus if blurry", color = Color(0xFFCBD5E1), fontSize = 12.sp)
            Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                OutlinedButton(onClick = {
                    torchOn = !torchOn
                    cameraRef?.cameraControl?.enableTorch(torchOn)
                }) {
                    Text(if (torchOn) "Flash Off" else "Flash On", color = Color.White)
                }
                Button(onClick = onClose) {
                    Text("Cancel Scan")
                }
            }
        }
    }
}

private fun tryDecodeY(reader: MultiFormatReader, yData: ByteArray, w: Int, h: Int): String? {
    val source = PlanarYUVLuminanceSource(yData, w, h, 0, 0, w, h, false)
    return try {
        reader.decodeWithState(BinaryBitmap(HybridBinarizer(source))).text
    } catch (_: NotFoundException) {
        reader.reset()
        try {
            reader.decodeWithState(BinaryBitmap(GlobalHistogramBinarizer(source))).text
        } catch (_: NotFoundException) {
            null
        }
    } finally {
        reader.reset()
    }
}

private fun rotate90(src: ByteArray, w: Int, h: Int): ByteArray {
    val dst = ByteArray(src.size)
    var idx = 0
    for (x in 0 until w) {
        for (y in h - 1 downTo 0) {
            val s = y * w + x
            if (s < src.size && idx < dst.size) dst[idx++] = src[s]
        }
    }
    return dst
}
