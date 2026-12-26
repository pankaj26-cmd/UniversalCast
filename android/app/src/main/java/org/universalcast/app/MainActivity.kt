package org.universalcast.app

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.media.AudioManager
import android.media.projection.MediaProjectionManager
import android.view.KeyEvent
import org.universalcast.app.audio.AndroidAudioPlayer
import org.universalcast.app.audio.VoiceMicHelper
import org.universalcast.app.diagnostics.SafeFileLogger
import org.universalcast.app.files.RemoteFileHelper
import org.universalcast.app.files.RemoteFileItem
import org.universalcast.app.security.SessionFrameCipher
import android.provider.Settings
import java.io.FileOutputStream
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.rememberScrollState
import org.json.JSONObject
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.content.ContextCompat
import kotlinx.coroutines.delay
import org.universalcast.app.bluetooth.BluetoothDiscoveryManager
import org.universalcast.app.capture.ScreenCaptureService
import org.universalcast.app.discovery.LanDiscoveryManager
import org.universalcast.app.model.DeviceAvailability
import org.universalcast.app.model.DiscoveredDevice
import org.universalcast.app.model.PairingMethod
import org.universalcast.app.pairing.PairingManager
import org.universalcast.app.pairing.QrBitmapGenerator
import org.universalcast.app.pairing.ValidationResult
import org.universalcast.app.security.TrustStore
import org.universalcast.app.security.TrustedDevice
import org.universalcast.app.signaling.BridgeReceiverClient
import org.universalcast.app.signaling.IncomingPairingRequest
import org.universalcast.app.signaling.LocalSignalingClient
import org.universalcast.app.signaling.LocalSignalingServer
import org.universalcast.app.signaling.PairingDecision
import org.universalcast.app.signaling.RelayPublisher
import org.universalcast.app.signaling.RelayViewerClient
import android.net.Uri
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import android.view.WindowManager
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.ui.input.pointer.pointerInput
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import org.universalcast.app.storage.AppUiTheme
import org.universalcast.app.storage.SettingsRepository
import androidx.compose.ui.res.painterResource
import org.universalcast.app.ui.QrScannerOverlay
import org.universalcast.app.updates.UpdateChecker
import org.universalcast.app.updates.UpdateInfo
import org.universalcast.app.updates.UpdateNotificationHelper
import java.net.Inet4Address
import java.net.NetworkInterface
import java.net.URLEncoder
import java.security.SecureRandom
import java.util.Base64
import java.util.concurrent.atomic.AtomicInteger

class MainActivity : ComponentActivity() {
    private var discoveryManager: LanDiscoveryManager? = null
    private var signalingServer: LocalSignalingServer? = null
    private var signalingClient: LocalSignalingClient? = null
    private val openUpdateFromNotif = mutableStateOf(false)
    private val autoStartUpdateFromNotif = mutableStateOf(false)

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        if (intent.getBooleanExtra(UpdateNotificationHelper.EXTRA_OPEN_UPDATE, false)) {
            openUpdateFromNotif.value = true
            autoStartUpdateFromNotif.value = intent.getBooleanExtra(UpdateNotificationHelper.EXTRA_AUTO_START_UPDATE, false)
        }
    }

    @OptIn(ExperimentalLayoutApi::class)
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val trustStore = TrustStore(this)
        val settingsRepo = SettingsRepository(this)
        val btManager = BluetoothDiscoveryManager(this)
        val fileLogger = SafeFileLogger(this)
        val audioPlayer = AndroidAudioPlayer()
        var onRelayStatus: ((String) -> Unit)? = null
        var onRelayVoice: ((ByteArray) -> Unit)? = null
        var onRelayChat: ((String, String, String, Long, Boolean) -> Unit)? = null
        var onRelayVoiceNote: ((String, String, Int, Int, Boolean) -> Unit)? = null
        var onRelayViewers: ((Int) -> Unit)? = null
        val relayPublisher = RelayPublisher(
            onStatus = { msg ->
                fileLogger.info("Relay", msg)
                runOnUiThread { onRelayStatus?.invoke(msg) }
            },
            onVoiceFrameReceived = { pcm -> onRelayVoice?.invoke(pcm) },
            onChatReceived = { from, role, text, ts, self ->
                runOnUiThread { onRelayChat?.invoke(from, role, text, ts, self) }
            },
            onVoiceNoteReceived = { from, b64, dur, sr, self ->
                runOnUiThread { onRelayVoiceNote?.invoke(from, b64, dur, sr, self) }
            },
            onViewerCountChanged = { count -> runOnUiThread { onRelayViewers?.invoke(count) } }
        )
        fileLogger.info("App", "UniversalCast v${UpdateChecker.CURRENT_VERSION} started (log: ${fileLogger.currentLogPath})")
        UpdateNotificationHelper.schedulePeriodicCheck(this)
        if (intent?.getBooleanExtra(UpdateNotificationHelper.EXTRA_OPEN_UPDATE, false) == true) {
            openUpdateFromNotif.value = true
            autoStartUpdateFromNotif.value = intent.getBooleanExtra(UpdateNotificationHelper.EXTRA_AUTO_START_UPDATE, false)
        }

        fun dispatchAndroidMediaKey(action: String) {
            val am = getSystemService(Context.AUDIO_SERVICE) as? AudioManager ?: return
            val parts = action.lowercase().split(":", limit = 2)
            val act = parts[0]
            val seekSec = parts.getOrNull(1)?.toIntOrNull()?.takeIf { it in listOf(3, 5, 10, 15) }
                ?: settingsRepo.load().seekIntervalSeconds.takeIf { it in listOf(3, 5, 10, 15) }
                ?: 10
            val seekMs = seekSec * 1000L
            when (act) {
                "play_pause", "play", "pause" -> {
                    if (!org.universalcast.app.media.MediaSeekService.controlMedia(this@MainActivity, act, seekSec)) {
                        val key = when (act) {
                            "play" -> KeyEvent.KEYCODE_MEDIA_PLAY
                            "pause" -> KeyEvent.KEYCODE_MEDIA_PAUSE
                            else -> KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE
                        }
                        am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_DOWN, key))
                        am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_UP, key))
                    }
                }
                "seek_back", "rewind" -> {
                    val didSeek = org.universalcast.app.media.MediaSeekService.seekBy(this@MainActivity, -seekMs)
                    if (!didSeek) {
                        am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_MEDIA_REWIND))
                        am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_MEDIA_REWIND))
                        if (!org.universalcast.app.media.MediaSeekService.isEnabled(this@MainActivity)) {
                            val hint = "For ±${seekSec}s seek in YouTube/VLC/Gallery, tap 'Enable Media Seek' in Settings."
                            runOnUiThread {
                                onRelayStatus?.invoke(hint)
                                android.widget.Toast.makeText(this@MainActivity, hint, android.widget.Toast.LENGTH_SHORT).show()
                            }
                        }
                    }
                }
                "seek_forward", "fast_forward" -> {
                    val didSeek = org.universalcast.app.media.MediaSeekService.seekBy(this@MainActivity, seekMs)
                    if (!didSeek) {
                        am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_MEDIA_FAST_FORWARD))
                        am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_MEDIA_FAST_FORWARD))
                        if (!org.universalcast.app.media.MediaSeekService.isEnabled(this@MainActivity)) {
                            val hint = "For ±${seekSec}s seek in YouTube/VLC/Gallery, tap 'Enable Media Seek' in Settings."
                            runOnUiThread {
                                onRelayStatus?.invoke(hint)
                                android.widget.Toast.makeText(this@MainActivity, hint, android.widget.Toast.LENGTH_SHORT).show()
                            }
                        }
                    }
                }
                "next" -> {
                    if (!org.universalcast.app.media.MediaSeekService.controlMedia(this@MainActivity, act, seekSec)) {
                        am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_MEDIA_NEXT))
                        am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_MEDIA_NEXT))
                    }
                }
                "prev", "previous" -> {
                    if (!org.universalcast.app.media.MediaSeekService.controlMedia(this@MainActivity, act, seekSec)) {
                        am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_MEDIA_PREVIOUS))
                        am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_MEDIA_PREVIOUS))
                    }
                }
                "vol_up" -> am.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_RAISE, AudioManager.FLAG_SHOW_UI)
                "vol_down" -> am.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_LOWER, AudioManager.FLAG_SHOW_UI)
                "mute" -> am.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_TOGGLE_MUTE, AudioManager.FLAG_SHOW_UI)
                else -> return
            }
            fileLogger.info("Media", "Dispatched media/volume action: $action (seek=${seekSec}s)")
        }

        // Single-use QR token & invitation code state on receiver side
        var activeQrToken = ""
        var activeQrExpSec = 0L
        var activeQrConsumed = false
        var activeInviteNormalized = ""
        var activeInviteExpSec = 0L
        var activeInviteConsumed = false
        val failedInviteAttempts = AtomicInteger(0)
        var inviteLockoutUntilMs = 0L

        setContent {
            var activeTab by remember { mutableStateOf("Dashboard") }
            var settings by remember { mutableStateOf(settingsRepo.load()) }
            var devices by remember { mutableStateOf<List<DiscoveredDevice>>(emptyList()) }
            var trustedDevices by remember { mutableStateOf(trustStore.getTrustedDevices()) }
            var manualIp by remember { mutableStateOf("") }
            var qrInput by remember { mutableStateOf("") }
            var inviteInput by remember { mutableStateOf("") }
            var activeInviteCode by remember { mutableStateOf("") }
            var qrBitmap by remember { mutableStateOf<Bitmap?>(null) }
            var qrCountdown by remember { mutableStateOf("") }
            var inviteCountdown by remember { mutableStateOf("") }
            var statusMessage by remember { mutableStateOf("Starting offline LAN services...") }
            var showChatDialog by remember { mutableStateOf(false) }
            var chatDraft by remember { mutableStateOf("") }
            var unreadChatCount by remember { mutableIntStateOf(0) }
            var chatMessages by remember { mutableStateOf<List<Triple<String, String, Boolean>>>(emptyList()) }
            val voiceNotePayloads = remember { mutableStateMapOf<Int, Pair<String, Int>>() } // index -> (base64, sampleRate)
            var isRecordingVoiceNote by remember { mutableStateOf(false) }
            var voiceNoteStartMs by remember { mutableLongStateOf(0L) }
            val voiceNoteBuffer = remember { java.io.ByteArrayOutputStream() }
            var isTalkMicOn by remember { mutableStateOf(false) }
            var isRxAudioMuted by remember { mutableStateOf(false) }
            val activeBridgeRxRef = remember { java.util.concurrent.atomic.AtomicReference<BridgeReceiverClient?>(null) }
            var relayViewerCount by remember { mutableIntStateOf(0) }
            var relayViewerActive by remember { mutableStateOf(false) }
            var relayViewerQuality by remember { mutableStateOf("hd") }
            var relayCommAllowed by remember { mutableStateOf(true) }
            var showGuidedTour by remember { mutableStateOf(false) }
            var tourStep by remember { mutableIntStateOf(0) }
            var bugReportText by remember { mutableStateOf("") }
            var bugScreenshotB64 by remember { mutableStateOf("") }
            var bugScreenshotLabel by remember { mutableStateOf("No screenshot attached") }
            var bugReportStatus by remember { mutableStateOf("Found a bug? Attach a screenshot, write what happened, and send to the owner.") }
            var isSubmittingBug by remember { mutableStateOf(false) }
            var submittedBugConfirmId by remember { mutableStateOf<String?>(null) }

            val bugImagePicker = rememberLauncherForActivityResult(
                ActivityResultContracts.GetContent()
            ) { uri ->
                if (uri == null) return@rememberLauncherForActivityResult
                Thread({
                    try {
                        contentResolver.openInputStream(uri)?.use { stream ->
                            val raw = stream.readBytes()
                            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
                            BitmapFactory.decodeByteArray(raw, 0, raw.size, bounds)
                            var sample = 1
                            val maxSrc = maxOf(bounds.outWidth, bounds.outHeight)
                            while (maxSrc / (sample * 2) >= 1024) sample *= 2
                            val bmp = BitmapFactory.decodeByteArray(raw, 0, raw.size, BitmapFactory.Options().apply { inSampleSize = sample })
                            if (bmp != null) {
                                val baos = java.io.ByteArrayOutputStream()
                                bmp.compress(Bitmap.CompressFormat.JPEG, 72, baos)
                                bmp.recycle()
                                val bytes = baos.toByteArray()
                                val b64 = Base64.getEncoder().encodeToString(bytes)
                                runOnUiThread {
                                    bugScreenshotB64 = b64
                                    bugScreenshotLabel = "Attached (${bytes.size / 1024} KB)"
                                    bugReportStatus = "Screenshot ready — add details & tap Send Bug Report."
                                }
                            }
                        }
                    } catch (e: Exception) {
                        runOnUiThread { bugReportStatus = "Could not read screenshot: ${e.message}" }
                    }
                }, "uc-bug-img").apply { isDaemon = true; start() }
            }

            fun submitBugReport() {
                if (isSubmittingBug) return
                val desc = bugReportText.trim()
                if (desc.isBlank()) {
                    bugReportStatus = "Please write a short description first."
                    return
                }
                isSubmittingBug = true
                bugReportStatus = "Sending bug report to owner..."
                val pub = settings.publicShareBaseUrl.trim().trimEnd('/').ifBlank {
                    org.universalcast.app.storage.AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL
                }
                Thread({
                    try {
                        val payload = JSONObject()
                            .put("appVersion", UpdateChecker.CURRENT_VERSION)
                            .put("platform", "Android")
                            .put("deviceName", settings.deviceName)
                            .put("description", desc)
                            .put("mimeType", "image/jpeg")
                            .put("screenshotBase64", bugScreenshotB64)
                            .toString()
                        val conn = (java.net.URL("$pub/api/report").openConnection() as java.net.HttpURLConnection).apply {
                            requestMethod = "POST"
                            connectTimeout = 10000
                            readTimeout = 15000
                            doOutput = true
                            setRequestProperty("Content-Type", "application/json")
                        }
                        conn.outputStream.use { it.write(payload.toByteArray(Charsets.UTF_8)) }
                        val code = conn.responseCode
                        val respText = try {
                            (if (code in 200..299) conn.inputStream else conn.errorStream)?.bufferedReader()?.use { it.readText() }.orEmpty()
                        } catch (_: Exception) { "" }
                        val reportId = try {
                            JSONObject(respText).optString("id", "").ifBlank { "sent" }
                        } catch (_: Exception) { "sent" }
                        runOnUiThread {
                            isSubmittingBug = false
                            if (code in 200..299) {
                                bugReportText = ""
                                bugScreenshotB64 = ""
                                bugScreenshotLabel = "No screenshot attached"
                                bugReportStatus = "✅ Bug report raised (ID #$reportId)! Only you see this confirmation."
                                submittedBugConfirmId = reportId
                            } else {
                                bugReportStatus = "Send failed (HTTP $code)."
                            }
                        }
                    } catch (e: Exception) {
                        runOnUiThread {
                            isSubmittingBug = false
                            bugReportStatus = "Send failed: ${e.message}"
                        }
                    }
                }, "uc-bug-send").apply { isDaemon = true; start() }
            }

            fun pushChat(from: String, text: String, isMine: Boolean, audioB64: String = "", durationSec: Int = 0, sampleRate: Int = 16000) {
                val timeStr = java.text.SimpleDateFormat("HH:mm", java.util.Locale.getDefault()).format(java.util.Date())
                val header = "${if (isMine) "You" else from} · $timeStr"
                val label = if (audioB64.isNotBlank()) "🎙 Voice Note (${durationSec}s) — tap ▶ Play" else text
                val nextList = (chatMessages + Triple(header, label, isMine)).takeLast(100)
                if (audioB64.isNotBlank()) {
                    voiceNotePayloads[nextList.lastIndex] = audioB64 to sampleRate
                }
                chatMessages = nextList
                if (!isMine && !showChatDialog) unreadChatCount++
            }

            fun playVoiceNoteAt(idx: Int) {
                val pair = voiceNotePayloads[idx] ?: return
                Thread({
                    try {
                        val bytes = Base64.getDecoder().decode(pair.first)
                        if (bytes.size < 4) return@Thread
                        val isRiff = bytes[0] == 'R'.code.toByte() && bytes[1] == 'I'.code.toByte() && bytes[2] == 'F'.code.toByte() && bytes[3] == 'F'.code.toByte()
                        val isWebm = bytes[0] == 0x1A.toByte() && bytes[1] == 0x45.toByte() && bytes[2] == 0xDF.toByte() && bytes[3] == 0xA3.toByte()
                        val isOgg = bytes[0] == 'O'.code.toByte() && bytes[1] == 'g'.code.toByte() && bytes[2] == 'g'.code.toByte() && bytes[3] == 'S'.code.toByte()
                        val isMp4 = bytes.size >= 8 && bytes[4] == 'f'.code.toByte() && bytes[5] == 't'.code.toByte() && bytes[6] == 'y'.code.toByte() && bytes[7] == 'p'.code.toByte()

                        if (isRiff || isWebm || isOgg || isMp4) {
                            val ext = when { isRiff -> ".wav"; isWebm -> ".webm"; isOgg -> ".ogg"; else -> ".m4a" }
                            val tmp = java.io.File(cacheDir, "vn_play_${System.currentTimeMillis()}$ext")
                            tmp.writeBytes(bytes)
                            val mp = android.media.MediaPlayer()
                            mp.setAudioAttributes(
                                android.media.AudioAttributes.Builder()
                                    .setUsage(android.media.AudioAttributes.USAGE_MEDIA)
                                    .setContentType(android.media.AudioAttributes.CONTENT_TYPE_SPEECH)
                                    .build()
                            )
                            mp.setDataSource(tmp.absolutePath)
                            mp.setOnCompletionListener { it.release(); tmp.delete() }
                            mp.setOnErrorListener { p, _, _ -> p.release(); tmp.delete(); true }
                            mp.prepare()
                            mp.start()
                        } else {
                            audioPlayer.playCompletePcm16(bytes, pair.second, 1)
                        }
                    } catch (_: Exception) {}
                }, "uc-vn-play").apply { isDaemon = true; start() }
            }

            var isSenderMicMuted by remember { mutableStateOf(false) }
            val stopTalkMicActionRef = remember { java.util.concurrent.atomic.AtomicReference<(() -> Unit)?>(null) }
            var pendingMicForCastAudio by remember { mutableStateOf(false) }
            fun handleRemoteMediaAction(action: String) {
                if (!settingsRepo.load().allowRemoteMediaControl) {
                    val msg = "Blocked '$action' — turn ON 'Allow Media Play/Pause & Volume' in Settings."
                    fileLogger.warn("Security", msg)
                    runOnUiThread {
                        statusMessage = msg
                        android.widget.Toast.makeText(this@MainActivity, msg, android.widget.Toast.LENGTH_SHORT).show()
                    }
                    return
                }
                when (action.lowercase()) {
                    "mic_mute" -> runOnUiThread { isSenderMicMuted = true; ScreenCaptureService.isMicMuted = true; if (isTalkMicOn) { stopTalkMicActionRef.get()?.invoke(); isTalkMicOn = false }; statusMessage = "Sender mic muted by receiver" }
                    "mic_unmute" -> runOnUiThread { isSenderMicMuted = false; ScreenCaptureService.isMicMuted = false; statusMessage = "Sender mic unmuted by receiver" }
                    "mic_toggle" -> runOnUiThread {
                        val next = !isSenderMicMuted
                        isSenderMicMuted = next
                        ScreenCaptureService.isMicMuted = next
                        if (next && isTalkMicOn) { stopTalkMicActionRef.get()?.invoke(); isTalkMicOn = false }
                        statusMessage = if (next) "Sender mic muted by receiver" else "Sender mic unmuted by receiver"
                    }
                    else -> runOnUiThread { dispatchAndroidMediaKey(action) }
                }
            }
            LaunchedEffect(Unit) {
                onRelayStatus = { statusMessage = it }
                onRelayVoice = { pcm ->
                    if (settingsRepo.load().allowMutualComm && !isRxAudioMuted) {
                        audioPlayer.playPcm16(pcm, VoiceMicHelper.SAMPLE_RATE, VoiceMicHelper.CHANNELS)
                    }
                }
                onRelayChat = { from, _, text, _, self ->
                    if (settingsRepo.load().allowMutualComm || self) pushChat(from, text, self)
                }
                onRelayVoiceNote = { from, b64, dur, sr, self ->
                    if (settingsRepo.load().allowMutualComm || self) pushChat(from, "", self, b64, dur, sr)
                }
                onRelayViewers = { count -> relayViewerCount = count }
            }
            var serverPort by remember { mutableIntStateOf(settings.signalingPort) }
            var isCasting by remember { mutableStateOf(false) }
            var isConnecting by remember { mutableStateOf(false) }
            var showRemoteFiles by remember { mutableStateOf(false) }
            var remoteFilesPath by remember { mutableStateOf("") }
            var remoteFilesParent by remember { mutableStateOf("") }
            var remoteFilesStatus by remember { mutableStateOf("Tap 'Files' while connected to browse sender files.") }
            var remoteFileItems by remember { mutableStateOf<List<RemoteFileItem>>(emptyList()) }

            fun applyRemoteFiles(obj: JSONObject) {
                val res = RemoteFileHelper.fromJson(obj)
                remoteFilesPath = res.path
                remoteFilesParent = res.parentPath
                remoteFileItems = res.items
                remoteFilesStatus = when {
                    !res.allowed -> res.error.ifBlank { "Remote file access is disabled on sender." }
                    res.error.isNotBlank() -> res.error
                    res.path.isBlank() -> "Sender Folders (${res.items.size})"
                    else -> "${res.path} (${res.items.size} item(s))"
                }
            }

            fun sendMediaOrVolume(action: String) {
                val sentLan = signalingServer?.sendToActivePeer("remote_media_control", JSONObject().put("action", action)) == true
                val sentBr = activeBridgeRxRef.get()?.sendToActivePeer("remote_media_control", JSONObject().put("action", action)) == true
                if (!sentLan && !sentBr) signalingClient?.sendRemoteMediaControl(action)
                statusMessage = "Sent control: $action"
            }

            fun requestSenderFiles(path: String) {
                remoteFilesStatus = "Loading sender files..."
                val sentLan = signalingServer?.sendToActivePeer("remote_file_list_request", JSONObject().put("path", path)) == true
                val sentBr = activeBridgeRxRef.get()?.sendToActivePeer("remote_file_list_request", JSONObject().put("path", path)) == true
                if (!sentLan && !sentBr) signalingClient?.requestRemoteFileList(path)
            }

            fun requestOpenSenderFile(path: String) {
                remoteFilesStatus = "Opening on sender..."
                val sentLan = signalingServer?.sendToActivePeer("remote_file_open", JSONObject().put("path", path)) == true
                val sentBr = activeBridgeRxRef.get()?.sendToActivePeer("remote_file_open", JSONObject().put("path", path)) == true
                if (!sentLan && !sentBr) signalingClient?.requestRemoteFileOpen(path)
            }

            fun requestDownloadSenderFile(path: String, fileName: String) {
                remoteFilesStatus = "Requesting download: $fileName..."
                val sentLan = signalingServer?.sendToActivePeer("remote_file_download_request", JSONObject().put("path", path)) == true
                val sentBr = activeBridgeRxRef.get()?.sendToActivePeer("remote_file_download_request", JSONObject().put("path", path)) == true
                if (!sentLan && !sentBr) signalingClient?.requestRemoteFileDownload(path)
            }

            val incomingTransfers = remember { mutableMapOf<String, Triple<FileOutputStream, String, Pair<Long, Long>>>() }

            fun handleTransferStart(obj: JSONObject) {
                try {
                    val tid = obj.optString("transferId")
                    val fname = obj.optString("fileName", "received.bin")
                    val total = obj.optLong("sizeBytes", 0L)
                    val target = RemoteFileHelper.getUniqueDestinationFile(RemoteFileHelper.getReceiveDownloadsDir(), fname)
                    val fos = FileOutputStream(target)
                    incomingTransfers[tid] = Triple(fos, target.name, 0L to total)
                    runOnUiThread { remoteFilesStatus = "Downloading ${target.name}... 0%" }
                } catch (e: Exception) {
                    runOnUiThread { remoteFilesStatus = "Save failed: ${e.message}" }
                }
            }

            fun handleTransferChunk(obj: JSONObject) {
                val tid = obj.optString("transferId")
                val entry = incomingTransfers[tid] ?: return
                val (fos, name, progress) = entry
                val (rec, total) = progress
                try {
                    val b64 = obj.optString("dataBase64", "")
                    val bytes = if (b64.isNotEmpty()) Base64.getDecoder().decode(b64) else ByteArray(0)
                    if (bytes.isNotEmpty()) fos.write(bytes)
                    val nextRec = rec + bytes.size
                    if (obj.optBoolean("isLast", false)) {
                        fos.flush()
                        fos.close()
                        incomingTransfers.remove(tid)
                        runOnUiThread {
                            remoteFilesStatus = "Saved to Download/UniversalCast/$name"
                            statusMessage = "File received: $name"
                        }
                    } else {
                        incomingTransfers[tid] = Triple(fos, name, nextRec to total)
                        val pct = if (total > 0) ((nextRec * 100L) / total).toInt().coerceIn(0, 99) else 0
                        runOnUiThread { remoteFilesStatus = "Downloading $name... $pct%" }
                    }
                } catch (e: Exception) {
                    try { fos.close() } catch (_: Exception) {}
                    incomingTransfers.remove(tid)
                    runOnUiThread { remoteFilesStatus = "Transfer failed: ${e.message}" }
                }
            }

            fun handleTransferError(obj: JSONObject) {
                val tid = obj.optString("transferId")
                incomingTransfers.remove(tid)?.first?.let { try { it.close() } catch (_: Exception) {} }
                val msg = obj.optString("message", "Transfer failed.")
                runOnUiThread { remoteFilesStatus = msg; statusMessage = msg }
            }

            fun openAllFilesAccessSettings() {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    try {
                        val intent = Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION, Uri.parse("package:$packageName"))
                        startActivity(intent)
                    } catch (_: Exception) {
                        startActivity(Intent(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION))
                    }
                }
            }
            var lastEndpoint by remember { mutableStateOf<Triple<String, Int, String>?>(null) }
            var canReconnect by remember { mutableStateOf(false) }
            var showQrScanner by remember { mutableStateOf(false) }
            var receivedBitmap by remember { mutableStateOf<Bitmap?>(null) }
            var rxFrameCount by remember { mutableLongStateOf(0L) }
            var fitMode by remember { mutableStateOf(true) }
            var isRxFullScreen by remember { mutableStateOf(false) }
            var showSplash by remember { mutableStateOf(true) }

            // Short 2.3-second launch animation when app opens, then first-time Guided Tour after update
            LaunchedEffect(Unit) {
                delay(2300L)
                showSplash = false
                if (settings.lastSeenTourVersion != UpdateChecker.CURRENT_VERSION) {
                    tourStep = 0
                    showGuidedTour = true
                }
            }

            fun finishGuidedTour() {
                showGuidedTour = false
                val next = settings.copy(lastSeenTourVersion = UpdateChecker.CURRENT_VERSION)
                settingsRepo.save(next)
                settings = next
            }

            // True immersive fullscreen (hides status/nav bars) + keep screen awake while casting/receiving
            LaunchedEffect(isRxFullScreen, isCasting, receivedBitmap != null) {
                val controller = WindowCompat.getInsetsController(window, window.decorView)
                if (isRxFullScreen) {
                    controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
                    controller.hide(WindowInsetsCompat.Type.systemBars())
                } else {
                    controller.show(WindowInsetsCompat.Type.systemBars())
                }
                if (isRxFullScreen || isCasting || receivedBitmap != null) {
                    window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                } else {
                    window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                }
            }
            var rxSessionText by remember { mutableStateOf("Waiting for incoming connection...") }
            var pendingApproval by remember { mutableStateOf<Pair<IncomingPairingRequest, (PairingDecision) -> Unit>?>(null) }
            var availableUpdate by remember { mutableStateOf<UpdateInfo?>(null) }
            var updateCheckStatus by remember { mutableStateOf("Installed: v${UpdateChecker.CURRENT_VERSION}") }
            var isDownloadingUpdate by remember { mutableStateOf(false) }
            var showUpdateDialog by remember { mutableStateOf(false) }
            val notifPermLauncher = rememberLauncherForActivityResult(
                ActivityResultContracts.RequestPermission()
            ) { /* optional permission for update notifications */ }

            fun startInAppUpdate(upd: UpdateInfo) {
                if (isDownloadingUpdate) return
                // STRICT in-app only — NEVER route the user out to GitHub browser!
                if (upd.androidAssetUrl.isBlank()) {
                    updateCheckStatus = "In-app update unavailable: no .apk asset attached on release v${upd.latestVersion} yet."
                    statusMessage = updateCheckStatus
                    fileLogger.warn("Updates", updateCheckStatus)
                    return
                }
                isDownloadingUpdate = true
                updateCheckStatus = "Downloading v${upd.latestVersion}... 0%"
                UpdateChecker.downloadApkInBackground(
                    context = this@MainActivity,
                    downloadUrl = upd.androidAssetUrl,
                    onProgress = { pct ->
                        runOnUiThread {
                            updateCheckStatus = "Downloading v${upd.latestVersion}... $pct%"
                            statusMessage = "Downloading update v${upd.latestVersion}: $pct%"
                        }
                    },
                    onComplete = { apkFile ->
                        runOnUiThread {
                            isDownloadingUpdate = false
                            if (apkFile != null) {
                                updateCheckStatus = "Installing v${upd.latestVersion} in-app..."
                                val ok = UpdateChecker.installDownloadedApk(this@MainActivity, apkFile)
                                if (!ok) {
                                    updateCheckStatus = "Enable 'Install unknown apps' for UniversalCast, then tap Install again."
                                }
                            } else {
                                updateCheckStatus = "In-app download failed. Check connection and retry."
                                fileLogger.error("Updates", "APK download failed for v${upd.latestVersion}")
                            }
                        }
                    }
                )
            }
            var settingsPublicUrl by remember { mutableStateOf(settings.publicShareBaseUrl) }
            var settingsName by remember { mutableStateOf(settings.deviceName) }
            var settingsPort by remember { mutableStateOf(settings.signalingPort.toString()) }
            var btStatus = remember { btManager.getStatus() }
            var localIps by remember { mutableStateOf(getLocalIpv4Addresses()) }
            var isCellularOnly by remember { mutableStateOf(isOnlyCellularIp()) }
            val rxDecodeBusy = remember { java.util.concurrent.atomic.AtomicBoolean(false) }
            var watchRoomInput by remember { mutableStateOf("") }
            var watchToken by remember {
                val chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
                val rng = SecureRandom()
                mutableStateOf((1..8).map { chars[rng.nextInt(chars.length)] }.joinToString(""))
            }
            var isBrowserCasting by remember { mutableStateOf(false) }

            val isBrowserCastActiveRef = remember { java.util.concurrent.atomic.AtomicBoolean(false) }
            val activeRelayViewerRef = remember { java.util.concurrent.atomic.AtomicReference<RelayViewerClient?>(null) }
            var relayBridgeStatus by remember { mutableStateOf("Connecting any-network relay...") }

            var activeRelayViewer by remember { mutableStateOf<RelayViewerClient?>(null) }
            val isRecordingVnRef = remember { java.util.concurrent.atomic.AtomicBoolean(false) }
            SideEffect {
                isBrowserCastActiveRef.set(isBrowserCasting && isCasting)
                activeRelayViewerRef.set(activeRelayViewer)
                isRecordingVnRef.set(isRecordingVoiceNote)
            }
            val voiceMicRouted = remember {
                VoiceMicHelper(
                    onPcmChunk = { pcm ->
                        if (isRecordingVnRef.get()) {
                            synchronized(voiceNoteBuffer) {
                                if (voiceNoteBuffer.size() < 320_000) voiceNoteBuffer.write(pcm)
                            }
                            return@VoiceMicHelper
                        }
                        if (isBrowserCastActiveRef.get()) relayPublisher.sendVoicePcm16(pcm)
                        activeRelayViewerRef.get()?.sendVoicePcm16(pcm)
                        signalingClient?.sendEncryptedVoiceFrame(pcm, VoiceMicHelper.SAMPLE_RATE, VoiceMicHelper.CHANNELS)
                        signalingServer?.sendEncryptedVoiceToPeer(pcm, VoiceMicHelper.SAMPLE_RATE, VoiceMicHelper.CHANNELS)
                        activeBridgeRxRef.get()?.sendEncryptedVoiceToPeer(pcm, VoiceMicHelper.SAMPLE_RATE, VoiceMicHelper.CHANNELS)
                    },
                    onError = { err -> runOnUiThread { isTalkMicOn = false; isRecordingVoiceNote = false; statusMessage = err } }
                )
            }
            SideEffect {
                stopTalkMicActionRef.set { voiceMicRouted.stop() }
            }

            val micPermissionLauncher = rememberLauncherForActivityResult(
                ActivityResultContracts.RequestPermission()
            ) { granted ->
                if (pendingMicForCastAudio) {
                    pendingMicForCastAudio = false
                    if (granted) {
                        if (isCasting) {
                            try {
                                startService(Intent(this@MainActivity, ScreenCaptureService::class.java).setAction(ScreenCaptureService.ACTION_START_AUDIO))
                                statusMessage = "Phone audio capture started live!"
                            } catch (_: Exception) {
                                statusMessage = "Audio permission granted — restart cast to stream phone audio!"
                            }
                        } else {
                            statusMessage = "Audio permission granted — phone audio will stream when you cast!"
                        }
                    } else {
                        if (isBrowserCasting) relayPublisher.sendAudioState("permission_missing", "Microphone permission denied on sender.")
                        statusMessage = "Audio permission denied — phone media audio won't stream."
                    }
                    return@rememberLauncherForActivityResult
                }
                if (granted) {
                    if (voiceMicRouted.start()) {
                        isTalkMicOn = true
                        statusMessage = "Talk Mic ON — you can speak now!"
                    }
                } else {
                    statusMessage = "Microphone permission denied."
                }
            }

            fun toggleVoiceNoteRecording() {
                if (isRecordingVoiceNote) {
                    isRecordingVoiceNote = false
                    isRecordingVnRef.set(false)
                    if (!isTalkMicOn) voiceMicRouted.stop()
                    val pcm = synchronized(voiceNoteBuffer) { voiceNoteBuffer.toByteArray().also { voiceNoteBuffer.reset() } }
                    if (pcm.size < 3200) {
                        statusMessage = "Voice note too short — hold/speak at least 1 second."
                        return
                    }
                    val durSec = maxOf(1, ((System.currentTimeMillis() - voiceNoteStartMs) / 1000L).toInt())
                    val b64 = Base64.getEncoder().encodeToString(pcm)
                    if (isBrowserCasting && isCasting) relayPublisher.sendVoiceNote(settings.deviceName, b64, durSec, VoiceMicHelper.SAMPLE_RATE)
                    activeRelayViewer?.let { if (it.isConnected) it.sendVoiceNote(settings.deviceName, b64, durSec, VoiceMicHelper.SAMPLE_RATE) }
                    if (signalingClient?.isConnected == true) {
                        signalingClient?.sendChatMessage(settings.deviceName, "", "sender", b64, durSec, VoiceMicHelper.SAMPLE_RATE)
                    }
                    signalingServer?.sendChatMessage(settings.deviceName, "", "receiver", b64, durSec, VoiceMicHelper.SAMPLE_RATE)
                    activeBridgeRxRef.get()?.sendChatMessage(settings.deviceName, "", "receiver", b64, durSec, VoiceMicHelper.SAMPLE_RATE)
                    // Always echo sent voice note immediately ONCE on sender's screen
                    pushChat(settings.deviceName, "", true, b64, durSec, VoiceMicHelper.SAMPLE_RATE)
                    statusMessage = "Voice note (${durSec}s) sent!"
                } else {
                    if (ContextCompat.checkSelfPermission(this@MainActivity, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                        micPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
                        return
                    }
                    synchronized(voiceNoteBuffer) { voiceNoteBuffer.reset() }
                    voiceNoteStartMs = System.currentTimeMillis()
                    isRecordingVoiceNote = true
                    isRecordingVnRef.set(true)
                    if (!voiceMicRouted.start()) {
                        isRecordingVoiceNote = false
                        isRecordingVnRef.set(false)
                    } else {
                        statusMessage = "Recording voice note... tap Stop & Send when done."
                    }
                }
            }
            fun toggleTalkMic() {
                if (!settings.allowMutualComm && !relayViewerActive) {
                    statusMessage = "Enable 'Two-Way Voice & Chat' in Settings first."
                    return
                }
                if (relayViewerActive && !relayCommAllowed) {
                    statusMessage = "Sender turned OFF two-way voice & chat in Settings."
                    return
                }
                if (isTalkMicOn) {
                    voiceMicRouted.stop()
                    isTalkMicOn = false
                    statusMessage = "Talk Mic muted."
                } else if (ContextCompat.checkSelfPermission(this@MainActivity, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
                    if (voiceMicRouted.start()) {
                        isTalkMicOn = true
                        statusMessage = "Talk Mic ON — speaking live!"
                    }
                } else {
                    micPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
                }
            }

            fun sendLiveChat(rawText: String) {
                val txt = rawText.trim()
                if (txt.isBlank()) return
                if (!settings.allowMutualComm && !relayViewerActive) {
                    statusMessage = "Enable 'Two-Way Voice & Chat' in Settings first."
                    return
                }
                if (isBrowserCasting && isCasting) {
                    relayPublisher.sendChat(settings.deviceName, txt)
                }
                activeRelayViewer?.let { rv ->
                    if (rv.isConnected) rv.sendChat(settings.deviceName, txt)
                }
                if (signalingClient?.isConnected == true) {
                    signalingClient?.sendChatMessage(settings.deviceName, txt, "sender")
                }
                signalingServer?.sendChatMessage(settings.deviceName, txt, "receiver")
                activeBridgeRxRef.get()?.sendChatMessage(settings.deviceName, txt, "receiver")
                // Always display sender's own sent message immediately ONCE!
                pushChat(settings.deviceName, txt, true)
                chatDraft = ""
            }

            fun stopRelayViewer() {
                activeRelayViewer?.disconnect()
                activeRelayViewer = null
                relayViewerActive = false
                if (isTalkMicOn && !isCasting) {
                    voiceMicRouted.stop()
                    isTalkMicOn = false
                }
            }

            fun startRelayViewer(roomRaw: String) {
                val room = roomRaw.trim().uppercase()
                if (room.isBlank()) return
                stopRelayViewer()
                val pub = settings.publicShareBaseUrl.trim().trimEnd('/').ifBlank {
                    org.universalcast.app.storage.AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL
                }
                val viewer = RelayViewerClient(
                    onStatus = { msg -> runOnUiThread { rxSessionText = msg; statusMessage = msg } },
                    onVideoFrame = { jpeg ->
                        if (!rxDecodeBusy.compareAndSet(false, true)) return@RelayViewerClient
                        try {
                            val opts = BitmapFactory.Options().apply { inPreferredConfig = Bitmap.Config.RGB_565 }
                            val bmp = BitmapFactory.decodeByteArray(jpeg, 0, jpeg.size, opts)
                            if (bmp != null) {
                                runOnUiThread {
                                    rxFrameCount++
                                    receivedBitmap = bmp
                                    rxSessionText = "RELAY LIVE ${bmp.width}×${bmp.height} · #${rxFrameCount}"
                                }
                            }
                        } catch (_: OutOfMemoryError) {
                            fileLogger.warn("RelayViewer", "Dropped oversized frame")
                        } finally {
                            rxDecodeBusy.set(false)
                        }
                    },
                    onVoiceFrame = { pcm ->
                        if (!isRxAudioMuted && relayCommAllowed) {
                            audioPlayer.playPcm16(pcm, VoiceMicHelper.SAMPLE_RATE, VoiceMicHelper.CHANNELS)
                        }
                    },
                    onChatMessage = { from, _, text, _, self ->
                        runOnUiThread { pushChat(from, text, self) }
                    },
                    onVoiceNoteReceived = { from, b64, dur, sr, self ->
                        runOnUiThread { pushChat(from, "", self, b64, dur, sr) }
                    },
                    onCommStateChanged = { enabled ->
                        runOnUiThread {
                            relayCommAllowed = enabled
                            if (!enabled && isTalkMicOn) {
                                voiceMicRouted.stop()
                                isTalkMicOn = false
                            }
                        }
                    },
                    onClosed = { reason ->
                        runOnUiThread {
                            relayViewerActive = false
                            rxSessionText = "Room ended ($reason)"
                            statusMessage = "Room ended: $reason"
                        }
                    }
                )
                activeRelayViewer = viewer
                relayViewerActive = true
                viewer.connect(pub, room, relayViewerQuality)
                activeTab = "Receive"
            }

            fun buildWatchUrl(): String {
                return "${org.universalcast.app.storage.AndroidAppSettings.DEFAULT_WEB_APP_URL}/?room=$watchToken"
            }

            fun copyToClipboard(label: String, text: String) {
                val cm = getSystemService(Context.CLIPBOARD_SERVICE) as? android.content.ClipboardManager ?: return
                cm.setPrimaryClip(android.content.ClipData.newPlainText(label, text))
                statusMessage = "Copied: $text"
            }

            fun sharePlainText(subject: String, text: String) {
                val sendIntent = Intent(Intent.ACTION_SEND).apply {
                    type = "text/plain"
                    putExtra(Intent.EXTRA_SUBJECT, subject)
                    putExtra(Intent.EXTRA_TEXT, text)
                }
                startActivity(Intent.createChooser(sendIntent, subject))
            }

            fun shareAppLinks(mode: String) {
                val ver = UpdateChecker.CURRENT_VERSION
                val apkUrl = "https://github.com/pankaj26-cmd/UniversalCast/releases/download/v$ver/UniversalCast-v$ver-android-release.apk"
                val exeUrl = "https://github.com/pankaj26-cmd/UniversalCast/releases/download/v$ver/UniversalCast-v$ver-win-x64.exe"
                val repoUrl = "https://github.com/pankaj26-cmd/UniversalCast/releases/latest"
                val msg = when (mode) {
                    "apk" -> "Download UniversalCast v$ver for Android (APK):\n$apkUrl\n\nAll releases: $repoUrl"
                    "exe" -> "Download UniversalCast v$ver for Windows PC (EXE):\n$exeUrl\n\nAll releases: $repoUrl"
                    else -> "UniversalCast v$ver — Free, Ad-Free, Offline Screen Mirroring!\n\nAndroid Phone (APK):\n$apkUrl\n\nWindows PC (EXE):\n$exeUrl\n\nGitHub: $repoUrl"
                }
                sharePlainText("Share UniversalCast v$ver", msg)
            }

            fun shareInstalledApkFile() {
                try {
                    val srcApk = java.io.File(applicationInfo.sourceDir)
                    val outDir = java.io.File(cacheDir, "updates").apply { mkdirs() }
                    val outApk = java.io.File(outDir, "UniversalCast-v${UpdateChecker.CURRENT_VERSION}.apk")
                    srcApk.copyTo(outApk, overwrite = true)
                    val uri = androidx.core.content.FileProvider.getUriForFile(this@MainActivity, "${packageName}.fileprovider", outApk)
                    val intent = Intent(Intent.ACTION_SEND).apply {
                        type = "application/vnd.android.package-archive"
                        putExtra(Intent.EXTRA_STREAM, uri)
                        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    }
                    startActivity(Intent.createChooser(intent, "Send UniversalCast APK"))
                } catch (e: Exception) {
                    statusMessage = "Could not share APK file: ${e.message}"
                }
            }

            fun buildShareLink(): String {
                val base = settingsPublicUrl.trim().trimEnd('/').ifBlank {
                    "http://${localIps.firstOrNull() ?: "127.0.0.1"}:$serverPort"
                }
                val code = activeInviteCode.replace(" ", "").trim()
                return if (code.isNotBlank()) "$base/cast?code=$code" else "$base/cast"
            }

            fun shareLinkExternally(link: String) {
                val sendIntent = Intent(Intent.ACTION_SEND).apply {
                    type = "text/plain"
                    putExtra(Intent.EXTRA_SUBJECT, "UniversalCast Screen Share Link")
                    putExtra(Intent.EXTRA_TEXT, "Open this link in your browser to cast your screen to ${settings.deviceName} (no app install needed): $link")
                }
                startActivity(Intent.createChooser(sendIntent, "Share Cast Link"))
            }

            fun stopCasting() {
                try { signalingClient?.stopSession() } catch (_: Exception) {}
                signalingClient?.disconnect()
                signalingClient = null
                relayPublisher.disconnect()
                if (!relayViewerActive) {
                    voiceMicRouted.stop()
                    isTalkMicOn = false
                }
                ScreenCaptureService.frameListener = null
                ScreenCaptureService.audioListener = null
                ScreenCaptureService.onAudioStateChanged = null
                startService(Intent(this@MainActivity, ScreenCaptureService::class.java).setAction(ScreenCaptureService.ACTION_STOP))
                isCasting = false
                isBrowserCasting = false
                isConnecting = false
                canReconnect = lastEndpoint != null
                statusMessage = if (canReconnect) "Casting stopped — tap Reconnect to resume" else "Casting stopped"
            }

            // OS MediaProjection screen-capture consent launcher
            val mediaProjectionLauncher = rememberLauncherForActivityResult(
                ActivityResultContracts.StartActivityForResult()
            ) { result ->
                if (result.resultCode == Activity.RESULT_OK && result.data != null) {
                    val fastBrowserMode = isBrowserCasting
                    ScreenCaptureService.frameListener = { jpeg, w, h ->
                        signalingClient?.sendEncryptedVideoFrame(jpeg, w, h)
                        if (isBrowserCasting) {
                            signalingServer?.broadcastMjpegFrame(jpeg)
                            relayPublisher.sendJpegFrame(jpeg)
                        }
                    }
                    ScreenCaptureService.audioListener = { pcm, sr, ch ->
                        signalingClient?.sendEncryptedAudioFrame(pcm, sr, ch)
                        if (isBrowserCasting) {
                            relayPublisher.sendVoicePcm16(pcm)
                        }
                    }
                    ScreenCaptureService.onStoppedBySystem = {
                        runOnUiThread { stopCasting() }
                    }
                    ScreenCaptureService.onCaptureError = { err ->
                        fileLogger.error("Capture", err)
                        runOnUiThread { statusMessage = err }
                    }
                    ScreenCaptureService.onStatusChanged = { msg ->
                        runOnUiThread { statusMessage = msg }
                    }
                    ScreenCaptureService.onAudioStateChanged = { st, detail ->
                        if (isBrowserCasting) {
                            relayPublisher.sendAudioState(st, detail)
                        }
                        runOnUiThread {
                            if (st == "permission_missing" || st == "error") {
                                statusMessage = detail
                            }
                        }
                    }
                    val targetRelay = settingsPublicUrl.trim().ifBlank {
                        org.universalcast.app.storage.AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL
                    }
                    val liveSettings = settingsRepo.load()
                    if (fastBrowserMode) {
                        relayPublisher.sendAudioState(
                            if (liveSettings.audioEnabled) "active" else "disabled_by_sender",
                            if (liveSettings.audioEnabled) "Initializing phone audio capture..." else "Send Phone Audio is OFF on sender."
                        )
                    }
                    if (liveSettings.audioEnabled && ContextCompat.checkSelfPermission(this@MainActivity, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                        pendingMicForCastAudio = true
                        micPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
                        statusMessage = "Grant Microphone permission to send phone audio when casting."
                    }
                    ScreenCaptureService.isMicMuted = false
                    val svcIntent = Intent(this@MainActivity, ScreenCaptureService::class.java)
                        .putExtra(ScreenCaptureService.EXTRA_RESULT_CODE, result.resultCode)
                        .putExtra(ScreenCaptureService.EXTRA_RESULT_DATA, result.data)
                        .putExtra(ScreenCaptureService.EXTRA_NATIVE_RES, if (fastBrowserMode) false else liveSettings.preserveNativeResolution)
                        .putExtra(ScreenCaptureService.EXTRA_BROWSER_FAST, fastBrowserMode)
                        .putExtra(ScreenCaptureService.EXTRA_AUDIO_ENABLED, liveSettings.audioEnabled)
                    if (fastBrowserMode) {
                        svcIntent.putExtra(ScreenCaptureService.EXTRA_WEBRTC_RELAY, targetRelay)
                        svcIntent.putExtra(ScreenCaptureService.EXTRA_WEBRTC_ROOM, watchToken)
                    }
                    ContextCompat.startForegroundService(this@MainActivity, svcIntent)
                    isCasting = true
                    val resMode = if (liveSettings.preserveNativeResolution) "NATIVE 1:1" else "1280p"
                    val audMode = if (liveSettings.audioEnabled) " + Audio" else ""
                    statusMessage = if (isBrowserCasting) {
                        "WEBRTC P2P HD LIVE (30 FPS · Direct) — open link!"
                    } else {
                        "CASTING LIVE ($resMode$audMode · AES-256-GCM)!"
                    }
                    fileLogger.info("Cast", statusMessage)
                } else {
                    statusMessage = "Screen capture permission denied."
                    stopCasting()
                }
            }

            // Camera permission launcher for QR scanner
            val cameraPermissionLauncher = rememberLauncherForActivityResult(
                ActivityResultContracts.RequestPermission()
            ) { granted ->
                if (granted) {
                    showQrScanner = true
                } else {
                    statusMessage = "Camera permission denied. Paste QR URI or enter Invitation Code/IP."
                }
            }

            fun toWsBase(baseUrl: String): String {
                val trimmed = baseUrl.trim().trimEnd('/').ifBlank {
                    org.universalcast.app.storage.AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL
                }
                return when {
                    trimmed.startsWith("https://", ignoreCase = true) -> "wss://" + trimmed.substring(8)
                    trimmed.startsWith("http://", ignoreCase = true) -> "ws://" + trimmed.substring(7)
                    trimmed.startsWith("wss://", ignoreCase = true) || trimmed.startsWith("ws://", ignoreCase = true) -> trimmed
                    else -> "wss://$trimmed"
                }
            }

            fun connectViaBridge(
                relayBaseUrl: String,
                bridgeCode: String,
                method: PairingMethod,
                qrToken: String? = null,
                inviteCode: String? = null
            ) {
                val normCode = PairingManager.normalizeInviteCode(bridgeCode)
                if (normCode.isBlank()) {
                    statusMessage = "Missing relay room/invite code."
                    return
                }
                stopCasting()
                isConnecting = true
                var selfClient: LocalSignalingClient? = null
                val wsUrl = "${toWsBase(relayBaseUrl)}/ws/bridge?role=sender&code=$normCode"
                val client = LocalSignalingClient(
                    trustStore = trustStore,
                    displayName = settings.deviceName,
                    onStatus = { msg -> runOnUiThread { statusMessage = msg } },
                    onPairApproved = {
                        runOnUiThread {
                            signalingClient?.startSession(settings.defaultWidth, settings.defaultHeight, settings.defaultFps)
                        }
                    },
                    onPairRejected = { reason ->
                        runOnUiThread {
                            if (signalingClient !== selfClient) return@runOnUiThread
                            signalingClient = null
                            isConnecting = false
                            statusMessage = "Pairing rejected: $reason"
                        }
                    },
                    onSessionReady = {
                        runOnUiThread {
                            if (signalingClient !== selfClient) return@runOnUiThread
                            isConnecting = false
                            canReconnect = false
                            val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
                            mediaProjectionLauncher.launch(mpm.createScreenCaptureIntent())
                        }
                    },
                    onRemoteMediaControl = { action -> handleRemoteMediaAction(action) },
                    onRemoteFileListRequested = { path ->
                        if (!settingsRepo.load().allowRemoteFileAccess) {
                            signalingClient?.sendRemoteFileListResponse(
                                JSONObject().put("path", path).put("parentPath", "").put("allowed", false)
                                    .put("error", "Remote file access disabled in Settings.").put("items", org.json.JSONArray())
                            )
                        } else {
                            signalingClient?.sendRemoteFileListResponse(RemoteFileHelper.toJson(RemoteFileHelper.listDirectory(path, this@MainActivity)))
                        }
                    },
                    onRemoteFileListReceived = { obj -> runOnUiThread { applyRemoteFiles(obj) } },
                    onRemoteFileOpenRequested = { path ->
                        if (settingsRepo.load().allowRemoteFileAccess) {
                            val (ok, msg) = RemoteFileHelper.openFile(this@MainActivity, path)
                            signalingClient?.sendRemoteFileOpenResult(ok, path, msg)
                        }
                    },
                    onRemoteFileOpenResultReceived = { _, _, msg -> runOnUiThread { remoteFilesStatus = msg; statusMessage = msg } },
                    onRemoteFileDownloadRequested = { path ->
                        if (settingsRepo.load().allowRemoteFileAccess) {
                            RemoteFileHelper.sendFileInBackground(
                                requestedPath = path,
                                sendStart = { st -> signalingClient?.sendRemoteFileTransferStart(st) },
                                sendChunk = { ck -> signalingClient?.sendRemoteFileTransferChunk(ck) },
                                sendError = { er -> signalingClient?.sendRemoteFileTransferError(er) }
                            )
                        }
                    },
                    onRemoteFileTransferStart = { st -> handleTransferStart(st) },
                    onRemoteFileTransferChunk = { ck -> handleTransferChunk(ck) },
                    onRemoteFileTransferError = { er -> handleTransferError(er) },
                    onVideoFrameReceived = { frame ->
                        if (frame.flags == SessionFrameCipher.FLAG_PCM_AUDIO || frame.flags == SessionFrameCipher.FLAG_VOICE_AUDIO) {
                            val allowed = frame.flags != SessionFrameCipher.FLAG_VOICE_AUDIO || settingsRepo.load().allowMutualComm
                            if (allowed && !isRxAudioMuted) audioPlayer.playPcm16(frame.payload, frame.width, frame.height)
                        }
                    },
                    onChatMessageReceived = { sender, _, text, _ ->
                        if (settingsRepo.load().allowMutualComm) runOnUiThread { pushChat(sender, text, false) }
                    },
                    onVoiceNoteReceived = { sender, b64, dur, sr ->
                        if (settingsRepo.load().allowMutualComm) runOnUiThread { pushChat(sender, "", false, b64, dur, sr) }
                    },
                    onClosed = { reason ->
                        runOnUiThread {
                            if (signalingClient !== selfClient) return@runOnUiThread
                            signalingClient = null
                            isConnecting = false
                            isCasting = false
                            ScreenCaptureService.frameListener = null
                            statusMessage = "Relay session ended: $reason"
                        }
                    }
                )
                selfClient = client
                signalingClient = client
                client.connectUrlAndPair(wsUrl, method, qrToken, inviteCode, connectTimeoutSeconds = 10L)
            }

            fun connectToEndpoint(
                host: String,
                port: Int,
                method: PairingMethod,
                qrToken: String? = null,
                inviteCode: String? = null,
                fallbackHosts: List<String> = emptyList(),
                relayUrlFallback: String = "",
                bridgeCodeFallback: String = ""
            ) {
                stopCasting()
                isConnecting = true
                var reachedSession = false
                var selfClient: LocalSignalingClient? = null
                val client = LocalSignalingClient(
                    trustStore = trustStore,
                    displayName = settings.deviceName,
                    onStatus = { msg -> runOnUiThread { statusMessage = msg } },
                    onPairApproved = {
                        runOnUiThread {
                            signalingClient?.startSession(settings.defaultWidth, settings.defaultHeight, settings.defaultFps)
                        }
                    },
                    onPairRejected = { reason ->
                        runOnUiThread {
                            if (signalingClient !== selfClient) return@runOnUiThread
                            signalingClient = null
                            isConnecting = false
                            statusMessage = "Pairing rejected: $reason"
                        }
                    },
                    onSessionReady = {
                        runOnUiThread {
                            if (signalingClient !== selfClient) return@runOnUiThread
                            reachedSession = true
                            isConnecting = false
                            canReconnect = false
                            lastEndpoint = Triple(host, port, signalingClient?.remotePeerName ?: "$host:$port")
                            val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
                            mediaProjectionLauncher.launch(mpm.createScreenCaptureIntent())
                        }
                    },
                    onRemoteMediaControl = { action -> handleRemoteMediaAction(action) },
                    onRemoteFileListRequested = { path ->
                        if (!settingsRepo.load().allowRemoteFileAccess) {
                            val denied = JSONObject()
                                .put("path", path)
                                .put("parentPath", "")
                                .put("allowed", false)
                                .put("error", "Remote file access is disabled on this phone. Enable it in Settings.")
                                .put("items", org.json.JSONArray())
                            signalingClient?.sendRemoteFileListResponse(denied)
                        } else {
                            val res = RemoteFileHelper.listDirectory(path, this@MainActivity)
                            signalingClient?.sendRemoteFileListResponse(RemoteFileHelper.toJson(res))
                        }
                    },
                    onRemoteFileListReceived = { obj ->
                        runOnUiThread { applyRemoteFiles(obj) }
                    },
                    onRemoteFileOpenRequested = { path ->
                        if (!settingsRepo.load().allowRemoteFileAccess) {
                            signalingClient?.sendRemoteFileOpenResult(false, path, "Remote file access is disabled on this phone.")
                        } else {
                            val (ok, msg) = RemoteFileHelper.openFile(this@MainActivity, path)
                            fileLogger.info("RemoteFiles", msg)
                            signalingClient?.sendRemoteFileOpenResult(ok, path, msg)
                        }
                    },
                    onRemoteFileOpenResultReceived = { _, _, msg ->
                        runOnUiThread {
                            remoteFilesStatus = msg
                            statusMessage = msg
                        }
                    },
                    onRemoteFileDownloadRequested = { path ->
                        if (!settingsRepo.load().allowRemoteFileAccess) {
                            signalingClient?.sendRemoteFileTransferError(JSONObject().put("transferId", "denied").put("message", "Remote file access is disabled on this phone."))
                        } else {
                            RemoteFileHelper.sendFileInBackground(
                                requestedPath = path,
                                sendStart = { st -> signalingClient?.sendRemoteFileTransferStart(st) },
                                sendChunk = { ck -> signalingClient?.sendRemoteFileTransferChunk(ck) },
                                sendError = { er -> signalingClient?.sendRemoteFileTransferError(er) }
                            )
                        }
                    },
                    onRemoteFileTransferStart = { st -> handleTransferStart(st) },
                    onRemoteFileTransferChunk = { ck -> handleTransferChunk(ck) },
                    onRemoteFileTransferError = { er -> handleTransferError(er) },
                    onVideoFrameReceived = { frame ->
                        if (frame.flags == SessionFrameCipher.FLAG_PCM_AUDIO || frame.flags == SessionFrameCipher.FLAG_VOICE_AUDIO) {
                            val allowed = frame.flags != SessionFrameCipher.FLAG_VOICE_AUDIO || settingsRepo.load().allowMutualComm
                            if (allowed && !isRxAudioMuted) audioPlayer.playPcm16(frame.payload, frame.width, frame.height)
                            return@LocalSignalingClient
                        }
                    },
                    onChatMessageReceived = { sender, _, text, _ ->
                        if (settingsRepo.load().allowMutualComm) runOnUiThread { pushChat(sender, text, false) }
                    },
                    onClosed = { reason ->
                        runOnUiThread {
                            if (signalingClient !== selfClient) return@runOnUiThread
                            if (!reachedSession && fallbackHosts.isNotEmpty()) {
                                val nextHost = fallbackHosts.first()
                                statusMessage = "Retrying receiver at $nextHost:$port..."
                                connectToEndpoint(nextHost, port, method, qrToken, inviteCode, fallbackHosts.drop(1), relayUrlFallback, bridgeCodeFallback)
                                return@runOnUiThread
                            }
                            if (!reachedSession && bridgeCodeFallback.isNotBlank()) {
                                val rUrl = relayUrlFallback.ifBlank { settingsPublicUrl.ifBlank { org.universalcast.app.storage.AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL } }
                                statusMessage = "LAN blocked — connecting via Encrypted Any-Network Relay..."
                                connectViaBridge(rUrl, bridgeCodeFallback, method, qrToken, inviteCode)
                                return@runOnUiThread
                            }
                            signalingClient = null
                            isConnecting = false
                            isCasting = false
                            canReconnect = lastEndpoint != null
                            ScreenCaptureService.frameListener = null
                            statusMessage = if (canReconnect) "Session ended ($reason) — tap Reconnect" else "Could not reach $host:$port — $reason"
                        }
                    }
                )
                selfClient = client
                signalingClient = client
                client.connectAndPair(
                    host, port, method, qrToken, inviteCode,
                    connectTimeoutSeconds = if (bridgeCodeFallback.isNotBlank()) 3L else 8L
                )
            }

            fun initiateCastFromInputs(overrideQr: String? = null) {
                val qrText = (overrideQr ?: qrInput).trim()
                val invText = inviteInput.trim()
                val ipText = manualIp.trim()
                val defaultRelay = settingsPublicUrl.trim().ifBlank {
                    org.universalcast.app.storage.AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL
                }

                if (qrText.isNotBlank()) {
                    when (val res = PairingManager.parseQrUri(qrText)) {
                        is ValidationResult.Ok -> {
                            val host = res.value.hostAddresses.firstOrNull()
                            val rUrl = res.value.relayUrl.ifBlank { defaultRelay }
                            val bCode = res.value.bridgeCode
                            if (host.isNullOrBlank()) {
                                if (bCode.isNotBlank()) {
                                    connectViaBridge(rUrl, bCode, PairingMethod.QR_CODE, qrToken = res.value.token)
                                } else {
                                    statusMessage = "QR code contains no reachable IP address."
                                }
                            } else {
                                connectToEndpoint(
                                    host = host,
                                    port = res.value.port,
                                    method = PairingMethod.QR_CODE,
                                    qrToken = res.value.token,
                                    fallbackHosts = res.value.hostAddresses.drop(1),
                                    relayUrlFallback = rUrl,
                                    bridgeCodeFallback = bCode
                                )
                            }
                        }
                        is ValidationResult.Err -> statusMessage = res.message
                    }
                    return
                }

                // Helpful UX: if user accidentally typed an 8-char Invite Code into the IP box, use it!
                if (ipText.isNotBlank() && PairingManager.isValidInviteFormat(ipText) && invText.isBlank()) {
                    connectViaBridge(defaultRelay, ipText, PairingMethod.INVITATION_CODE, inviteCode = ipText)
                    return
                }

                if (ipText.isNotBlank()) {
                    when (val res = PairingManager.parseManualEndpoint(ipText)) {
                        is ValidationResult.Ok -> {
                            val method = if (invText.isNotBlank()) PairingMethod.INVITATION_CODE else PairingMethod.MANUAL_IP
                            if (method == PairingMethod.INVITATION_CODE && !PairingManager.isValidInviteFormat(invText)) {
                                statusMessage = "Invalid invitation code format (expected XXXX-XXXX)."
                                return
                            }
                            connectToEndpoint(
                                res.value.first, res.value.second, method,
                                inviteCode = invText.ifBlank { null },
                                relayUrlFallback = if (invText.isNotBlank()) defaultRelay else "",
                                bridgeCodeFallback = if (invText.isNotBlank()) invText else ""
                            )
                        }
                        is ValidationResult.Err -> statusMessage = res.message
                    }
                    return
                }

                if (invText.isNotBlank()) {
                    if (!PairingManager.isValidInviteFormat(invText)) {
                        statusMessage = "Invalid invitation code format (expected XXXX-XXXX)."
                        return
                    }
                    // Try local LAN device first (fast), automatically fall back to Global Encrypted Relay Bridge!
                    val target = devices.firstOrNull { it.availability == DeviceAvailability.ONLINE && it.primaryHost.isNotBlank() }
                    if (target != null) {
                        connectToEndpoint(
                            target.primaryHost, target.signalingPort, PairingMethod.INVITATION_CODE,
                            inviteCode = invText,
                            relayUrlFallback = defaultRelay,
                            bridgeCodeFallback = invText
                        )
                    } else {
                        statusMessage = "Connecting via Global Encrypted Relay with code $invText..."
                        connectViaBridge(defaultRelay, invText, PairingMethod.INVITATION_CODE, inviteCode = invText)
                    }
                    return
                }

                statusMessage = "Select a device, scan a QR code, enter an Invite Code, or enter IP:Port."
            }

            fun regenerateQr() {
                val nowSec = System.currentTimeMillis() / 1000L
                val pubRelay = settingsPublicUrl.trim().trimEnd('/').ifBlank {
                    org.universalcast.app.storage.AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL
                }
                // Always keep embedded relay invite code fresh & registered on the global relay!
                if (activeInviteNormalized.isBlank() || activeInviteConsumed || nowSec >= activeInviteExpSec - 15L) {
                    val code = PairingManager.generateInvitationCode()
                    activeInviteCode = code
                    activeInviteNormalized = PairingManager.normalizeInviteCode(code)
                    activeInviteExpSec = nowSec + settings.pairingTimeoutSeconds
                    activeInviteConsumed = false
                }
                activeBridgeRxRef.get()?.register(pubRelay, activeInviteNormalized)

                val tokenBytes = ByteArray(16).also { SecureRandom().nextBytes(it) }
                val token = Base64.getUrlEncoder().withoutPadding().encodeToString(tokenBytes)
                val exp = activeInviteExpSec
                activeQrToken = token
                activeQrExpSec = exp
                activeQrConsumed = false
                val hosts = localIps.take(3).joinToString(",").ifBlank { "127.0.0.1" }
                val codeParam = "&relay=${URLEncoder.encode(pubRelay, "UTF-8")}&code=$activeInviteNormalized"
                val uri = "universalcast://pair?v=1" +
                    "&id=${URLEncoder.encode(trustStore.deviceId, "UTF-8")}" +
                    "&name=${URLEncoder.encode(settings.deviceName, "UTF-8")}" +
                    "&hosts=${URLEncoder.encode(hosts, "UTF-8")}" +
                    "&port=$serverPort" +
                    "&tok=$token&exp=$exp&fp=${trustStore.fingerprintPreview}$codeParam"
                qrBitmap = QrBitmapGenerator.render(uri, 420)
            }

            fun regenerateInviteCode() {
                val code = PairingManager.generateInvitationCode()
                activeInviteCode = code
                activeInviteNormalized = PairingManager.normalizeInviteCode(code)
                activeInviteExpSec = (System.currentTimeMillis() / 1000L) + settings.pairingTimeoutSeconds
                activeInviteConsumed = false
                val pubRelay = settingsPublicUrl.trim().trimEnd('/').ifBlank {
                    org.universalcast.app.storage.AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL
                }
                activeBridgeRxRef.get()?.register(pubRelay, activeInviteNormalized)
                if (qrBitmap != null) regenerateQr()
            }

            // Refresh Wi-Fi/Hotspot IP, regenerate expired QR/Invite code & poll owner bug inbox
            LaunchedEffect(activeTab) {
                val refreshed = getLocalIpv4Addresses()
                val ipChanged = refreshed.firstOrNull() != localIps.firstOrNull()
                localIps = refreshed
                isCellularOnly = isOnlyCellularIp()
                val nowSec = System.currentTimeMillis() / 1000L
                val expired = activeInviteNormalized.isBlank() || activeInviteConsumed || nowSec >= activeInviteExpSec - 15L
                if (activeTab == "Receive" && (ipChanged || qrBitmap == null || expired)) {
                    regenerateQr()
                }
            }

            // Silent non-blocking update check on launch (notifies via Android notification + respects Remind Me Later snooze)
            LaunchedEffect(Unit) {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                    settings.updateNotificationsEnabled &&
                    ContextCompat.checkSelfPermission(this@MainActivity, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
                ) {
                    notifPermLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                }
                while (true) {
                    UpdateChecker.checkInBackground { info ->
                        runOnUiThread {
                            if (info.isUpdateAvailable) {
                                availableUpdate = info
                                UpdateNotificationHelper.maybeNotifyForUpdate(this@MainActivity, info)
                                if (openUpdateFromNotif.value) {
                                    openUpdateFromNotif.value = false
                                    showUpdateDialog = true
                                    if (autoStartUpdateFromNotif.value) {
                                        autoStartUpdateFromNotif.value = false
                                        startInAppUpdate(info)
                                    }
                                }
                            }
                            updateCheckStatus = info.statusMessage
                        }
                    }
                    delay(6 * 60 * 60 * 1000L) // Re-check every 6 hours while app stays open
                }
            }

            // Open Update Details dialog immediately when user taps an update notification while app is already open
            LaunchedEffect(openUpdateFromNotif.value, availableUpdate) {
                if (openUpdateFromNotif.value) {
                    val upd = availableUpdate
                    if (upd != null) {
                        openUpdateFromNotif.value = false
                        showUpdateDialog = true
                        if (autoStartUpdateFromNotif.value) {
                            autoStartUpdateFromNotif.value = false
                            startInAppUpdate(upd)
                        }
                    } else {
                        UpdateChecker.checkInBackground { info ->
                            runOnUiThread {
                                if (info.isUpdateAvailable) {
                                    availableUpdate = info
                                    openUpdateFromNotif.value = false
                                    showUpdateDialog = true
                                    if (autoStartUpdateFromNotif.value) {
                                        autoStartUpdateFromNotif.value = false
                                        startInAppUpdate(info)
                                    }
                                } else {
                                    openUpdateFromNotif.value = false
                                    updateCheckStatus = info.statusMessage
                                }
                            }
                        }
                    }
                }
            }

            // Countdown timer for QR & Invitation Code
            LaunchedEffect(Unit) {
                while (true) {
                    val nowSec = System.currentTimeMillis() / 1000L
                    val qLeft = activeQrExpSec - nowSec
                    qrCountdown = if (activeQrConsumed) "Used — regenerate" else if (qLeft > 0) "Expires in ${qLeft}s" else "Expired — regenerate"
                    val iLeft = activeInviteExpSec - nowSec
                    inviteCountdown = if (activeInviteConsumed) "Used — regenerate" else if (iLeft > 0) "Expires in ${iLeft}s" else "Expired — regenerate"
                    delay(1000L)
                }
            }

            // Start Receiver WebSocket Server & UDP LAN Discovery automatically
            DisposableEffect(Unit) {
                val server = LocalSignalingServer(
                    trustStore = trustStore,
                    displayNameProvider = { settings.deviceName },
                    qrTokenValidator = { tok ->
                        val nowSec = System.currentTimeMillis() / 1000L
                        when {
                            activeQrConsumed -> false to "QR code already used."
                            nowSec >= activeQrExpSec -> false to "QR code expired."
                            tok != activeQrToken -> false to "Invalid QR token."
                            else -> { activeQrConsumed = true; true to "" }
                        }
                    },
                    inviteCodeValidator = { raw ->
                        val nowMs = System.currentTimeMillis()
                        val nowSec = nowMs / 1000L
                        if (nowMs < inviteLockoutUntilMs) {
                            false to "Too many failed attempts. Wait ${((inviteLockoutUntilMs - nowMs) / 1000) + 1}s."
                        } else if (activeInviteConsumed) {
                            failedInviteAttempts.incrementAndGet()
                            false to "Invitation code already used."
                        } else if (nowSec >= activeInviteExpSec) {
                            false to "Invitation code expired."
                        } else if (PairingManager.normalizeInviteCode(raw) != activeInviteNormalized) {
                            if (failedInviteAttempts.incrementAndGet() >= 5) {
                                inviteLockoutUntilMs = nowMs + 60_000L
                                failedInviteAttempts.set(0)
                            }
                            false to "Invalid invitation code."
                        } else {
                            activeInviteConsumed = true
                            failedInviteAttempts.set(0)
                            true to ""
                        }
                    },
                    onApprovalNeeded = { req, reply ->
                        runOnUiThread {
                            pendingApproval = req to reply
                        }
                    },
                    onSessionStarted = { peerName, w, h, fps ->
                        runOnUiThread {
                            activeTab = "Receive"
                            rxSessionText = "LIVE encrypted stream from $peerName (${w}×$h @ ${fps} FPS)"
                            statusMessage = "Receiving LIVE from $peerName"
                        }
                    },
                    onVideoFrameReceived = { frame ->
                        if (frame.flags == SessionFrameCipher.FLAG_PCM_AUDIO || frame.flags == SessionFrameCipher.FLAG_VOICE_AUDIO) {
                            val allowed = frame.flags != SessionFrameCipher.FLAG_VOICE_AUDIO || settings.allowMutualComm
                            if (allowed && !isRxAudioMuted) audioPlayer.playPcm16(frame.payload, frame.width, frame.height)
                            return@LocalSignalingServer
                        }
                        // Drop frame if previous frame is still decoding (prevents OOM/freeze on mobile-to-mobile!)
                        if (!rxDecodeBusy.compareAndSet(false, true)) return@LocalSignalingServer
                        try {
                            val opts = BitmapFactory.Options().apply {
                                inPreferredConfig = Bitmap.Config.RGB_565 // 2x faster & half RAM on Android!
                            }
                            val bmp = BitmapFactory.decodeByteArray(frame.payload, 0, frame.payload.size, opts)
                            if (bmp != null) {
                                runOnUiThread {
                                    rxFrameCount++
                                    receivedBitmap = bmp
                                    rxSessionText = "LIVE ${frame.width}×${frame.height} · Frame #$rxFrameCount"
                                }
                            } else {
                                runOnUiThread {
                                    statusMessage = "Received frame but JPEG decode failed (${frame.payload.size} B)"
                                }
                            }
                        } catch (_: OutOfMemoryError) {
                            fileLogger.warn("Receive", "Dropped oversized frame (OOM guard)")
                        } finally {
                            rxDecodeBusy.set(false)
                        }
                    },
                    onSessionStopped = { reason ->
                        runOnUiThread {
                            receivedBitmap = null
                            rxFrameCount = 0L
                            isRxFullScreen = false
                            rxSessionText = "Session ended ($reason) — ready on :$serverPort"
                            statusMessage = "Receiver idle: $reason"
                        }
                    },
                    onDiagnostic = { diag ->
                        fileLogger.info("Server", diag)
                        runOnUiThread {
                            statusMessage = diag
                            rxSessionText = diag
                        }
                    },
                    onRemoteMediaControl = { action -> handleRemoteMediaAction(action) },
                    onRemoteFileListRequested = { path, reply ->
                        if (!settingsRepo.load().allowRemoteFileAccess) {
                            reply(
                                JSONObject()
                                    .put("path", path)
                                    .put("parentPath", "")
                                    .put("allowed", false)
                                    .put("error", "Remote file access is disabled on this phone. Enable it in Settings.")
                                    .put("items", org.json.JSONArray())
                            )
                        } else {
                            val res = RemoteFileHelper.listDirectory(path, this@MainActivity)
                            reply(RemoteFileHelper.toJson(res))
                        }
                    },
                    onRemoteFileListReceived = { obj ->
                        runOnUiThread { applyRemoteFiles(obj) }
                    },
                    onRemoteFileOpenRequested = { path, reply ->
                        if (!settingsRepo.load().allowRemoteFileAccess) {
                            reply(false, path, "Remote file access is disabled on this phone.")
                        } else {
                            val (ok, msg) = RemoteFileHelper.openFile(this@MainActivity, path)
                            fileLogger.info("RemoteFiles", msg)
                            reply(ok, path, msg)
                        }
                    },
                    onRemoteFileOpenResultReceived = { _, _, msg ->
                        runOnUiThread {
                            remoteFilesStatus = msg
                            statusMessage = msg
                        }
                    },
                    onRemoteFileDownloadRequested = { path, replyStart, replyChunk, replyError ->
                        if (!settingsRepo.load().allowRemoteFileAccess) {
                            replyError(JSONObject().put("transferId", "denied").put("message", "Remote file access is disabled on this phone."))
                        } else {
                            RemoteFileHelper.sendFileInBackground(path, replyStart, replyChunk, replyError)
                        }
                    },
                    onRemoteFileTransferStart = { st -> handleTransferStart(st) },
                    onRemoteFileTransferChunk = { ck -> handleTransferChunk(ck) },
                    onRemoteFileTransferError = { er -> handleTransferError(er) },
                    browserCastHtmlProvider = {
                        try { assets.open("browser_cast.html").bufferedReader().use { it.readText() } }
                        catch (_: Exception) { "<html><body>UniversalCast Web Sender unavailable</body></html>" }
                    },
                    browserWatchHtmlProvider = {
                        try { assets.open("browser_watch.html").bufferedReader().use { it.readText() } }
                        catch (_: Exception) { "<html><body>UniversalCast Browser Display unavailable</body></html>" }
                    },
                    watchTokenProvider = { watchToken },
                    autoAcceptTrustedProvider = { settingsRepo.load().autoAcceptTrusted },
                    onChatMessageReceived = { sender, _, text, _ ->
                        if (settingsRepo.load().allowMutualComm) runOnUiThread { pushChat(sender, text, false) }
                    },
                    onVoiceNoteReceived = { sender, b64, dur, sr ->
                        if (settingsRepo.load().allowMutualComm) runOnUiThread { pushChat(sender, "", false, b64, dur, sr) }
                    }
                )
                val boundPort = server.start(settings.signalingPort)
                signalingServer = server
                serverPort = boundPort

                val mgr = LanDiscoveryManager(
                    context = this@MainActivity,
                    selfDeviceId = trustStore.deviceId,
                    displayNameProvider = { settings.deviceName },
                    signalingPortProvider = { boundPort },
                    fingerprintPreview = trustStore.fingerprintPreview
                ) { updated ->
                    runOnUiThread { devices = updated }
                }
                discoveryManager = mgr
                mgr.startDiscovery()

                val bridgeRx = BridgeReceiverClient(
                    trustStore = trustStore,
                    displayNameProvider = { settings.deviceName },
                    qrTokenValidator = { tok ->
                        val nowSec = System.currentTimeMillis() / 1000L
                        when {
                            activeQrConsumed -> false to "QR code already used."
                            nowSec >= activeQrExpSec -> false to "QR code expired."
                            tok != activeQrToken -> false to "Invalid QR token."
                            else -> { activeQrConsumed = true; true to "" }
                        }
                    },
                    inviteCodeValidator = { raw ->
                        val nowMs = System.currentTimeMillis()
                        val nowSec = nowMs / 1000L
                        if (nowMs < inviteLockoutUntilMs) {
                            false to "Too many failed attempts. Wait ${((inviteLockoutUntilMs - nowMs) / 1000) + 1}s."
                        } else if (activeInviteConsumed) {
                            failedInviteAttempts.incrementAndGet()
                            false to "Invitation code already used."
                        } else if (nowSec >= activeInviteExpSec) {
                            false to "Invitation code expired."
                        } else if (PairingManager.normalizeInviteCode(raw) != activeInviteNormalized) {
                            if (failedInviteAttempts.incrementAndGet() >= 5) {
                                inviteLockoutUntilMs = nowMs + 60_000L
                                failedInviteAttempts.set(0)
                            }
                            false to "Invalid invitation code."
                        } else {
                            activeInviteConsumed = true
                            failedInviteAttempts.set(0)
                            true to ""
                        }
                    },
                    autoAcceptTrustedProvider = { settings.autoAcceptTrusted },
                    onStatus = { msg -> runOnUiThread { relayBridgeStatus = msg; fileLogger.info("BridgeRx", msg) } },
                    onApprovalNeeded = { req, reply -> runOnUiThread { pendingApproval = req to reply } },
                    onSessionStarted = { peerName, w, h, fps ->
                        runOnUiThread {
                            activeTab = "Receive"
                            rxSessionText = "ANY-NETWORK LIVE from $peerName (${w}×$h @ ${fps} FPS)"
                            statusMessage = "Receiving E2EE stream from $peerName (Any Network)"
                        }
                    },
                    onVideoFrameReceived = { frame ->
                        if (frame.flags == SessionFrameCipher.FLAG_PCM_AUDIO || frame.flags == SessionFrameCipher.FLAG_VOICE_AUDIO) {
                            val allowed = frame.flags != SessionFrameCipher.FLAG_VOICE_AUDIO || settings.allowMutualComm
                            if (allowed && !isRxAudioMuted) audioPlayer.playPcm16(frame.payload, frame.width, frame.height)
                            return@BridgeReceiverClient
                        }
                        if (!rxDecodeBusy.compareAndSet(false, true)) return@BridgeReceiverClient
                        try {
                            val opts = BitmapFactory.Options().apply { inPreferredConfig = Bitmap.Config.RGB_565 }
                            val bmp = BitmapFactory.decodeByteArray(frame.payload, 0, frame.payload.size, opts)
                            if (bmp != null) {
                                runOnUiThread {
                                    rxFrameCount++
                                    receivedBitmap = bmp
                                    rxSessionText = "ANY-NETWORK LIVE ${frame.width}×${frame.height} · #$rxFrameCount"
                                }
                            }
                        } catch (_: OutOfMemoryError) {
                            fileLogger.warn("BridgeRx", "Dropped oversized frame")
                        } finally {
                            rxDecodeBusy.set(false)
                        }
                    },
                    onSessionStopped = { reason ->
                        runOnUiThread {
                            receivedBitmap = null
                            rxFrameCount = 0L
                            isRxFullScreen = false
                            rxSessionText = "Relay session ended ($reason)"
                        }
                    },
                    onRemoteMediaControl = { action -> handleRemoteMediaAction(action) },
                    onRemoteFileListRequested = { path, reply ->
                        if (!settingsRepo.load().allowRemoteFileAccess) {
                            reply(JSONObject().put("path", path).put("parentPath", "").put("allowed", false).put("error", "Remote file access disabled in Settings.").put("items", org.json.JSONArray()))
                        } else {
                            reply(RemoteFileHelper.toJson(RemoteFileHelper.listDirectory(path, this@MainActivity)))
                        }
                    },
                    onRemoteFileOpenRequested = { path, reply ->
                        if (settingsRepo.load().allowRemoteFileAccess) {
                            val (ok, msg) = RemoteFileHelper.openFile(this@MainActivity, path)
                            reply(ok, path, msg)
                        } else reply(false, path, "Remote file access disabled in Settings.")
                    },
                    onRemoteFileDownloadRequested = { path, replyStart, replyChunk, replyError ->
                        if (settingsRepo.load().allowRemoteFileAccess) {
                            RemoteFileHelper.sendFileInBackground(path, replyStart, replyChunk, replyError)
                        } else replyError(JSONObject().put("transferId", "denied").put("message", "Remote file access disabled in Settings."))
                    },
                    onChatMessageReceived = { sender, _, text, _ ->
                        if (settingsRepo.load().allowMutualComm) runOnUiThread { pushChat(sender, text, false) }
                    },
                    onVoiceNoteReceived = { sender, b64, dur, sr ->
                        if (settingsRepo.load().allowMutualComm) runOnUiThread { pushChat(sender, "", false, b64, dur, sr) }
                    }
                )
                activeBridgeRxRef.set(bridgeRx)

                // Generate Invite Code FIRST so QR embeds the live relay bridge code!
                regenerateInviteCode()
                regenerateQr()
                val primaryIp = localIps.firstOrNull() ?: "No Wi-Fi IP"
                statusMessage = "Ready at $primaryIp:$boundPort · Any-Network Relay active"

                onDispose {
                    stopCasting()
                    stopRelayViewer()
                    bridgeRx.dispose()
                    activeBridgeRxRef.set(null)
                    voiceMicRouted.stop()
                    audioPlayer.release()
                    mgr.stopDiscovery()
                    server.stop()
                }
            }

            val uiColorScheme = when (settings.uiTheme) {
                AppUiTheme.DAYLIGHT_CRISP -> lightColorScheme(
                    primary = Color(0xFF2563EB),
                    secondary = Color(0xFF0F766E),
                    background = Color(0xFFEFF4F9),
                    surface = Color(0xFFFFFFFF),
                    surfaceVariant = Color(0xFFFFFFFF),
                    onPrimary = Color.White,
                    onBackground = Color(0xFF0F172A),
                    onSurface = Color(0xFF0F172A),
                    onSurfaceVariant = Color(0xFF334155)
                )
                AppUiTheme.STAGE_FOCUS -> darkColorScheme(
                    primary = Color(0xFF2DD4BF),
                    secondary = Color(0xFF0D9488),
                    background = Color(0xFF000000),
                    surface = Color(0xFF0B1110),
                    surfaceVariant = Color(0xFF0B1110),
                    onPrimary = Color(0xFF042F2E),
                    onBackground = Color(0xFFECFEFF),
                    onSurface = Color(0xFFECFEFF),
                    onSurfaceVariant = Color(0xFF99F6E4)
                )
                AppUiTheme.SPATIAL_GLASS -> darkColorScheme(
                    primary = Color(0xFF38BDF8),
                    secondary = Color(0xFF6366F1),
                    background = Color(0xFF12102C),
                    surface = Color(0xFF231D57),
                    surfaceVariant = Color(0xFF231D57),
                    onPrimary = Color(0xFF0C1425),
                    onBackground = Color(0xFFF8FAFC),
                    onSurface = Color(0xFFF8FAFC),
                    onSurfaceVariant = Color(0xFFC4B5FD)
                )
            }
            val bgColor = uiColorScheme.background
            val barColor = when (settings.uiTheme) {
                AppUiTheme.DAYLIGHT_CRISP -> Color(0xFFFFFFFF)
                AppUiTheme.STAGE_FOCUS -> Color(0xFF060909)
                AppUiTheme.SPATIAL_GLASS -> Color(0xFF191540)
            }
            val primaryTextColor = uiColorScheme.onBackground
            val mutedTextColor = uiColorScheme.onSurfaceVariant
            val accentColor = uiColorScheme.primary

            MaterialTheme(colorScheme = uiColorScheme) {
                Box(modifier = Modifier.fillMaxSize()) {
                    Scaffold(
                        containerColor = bgColor,
                        bottomBar = {
                            NavigationBar(containerColor = barColor) {
                                listOf("Dashboard", "Cast", "Receive", "Settings").forEach { tab ->
                                    NavigationBarItem(
                                        selected = activeTab == tab,
                                        onClick = { activeTab = tab },
                                        icon = {},
                                        label = { Text(tab) }
                                    )
                                }
                            }
                        }
                    ) { padding ->
                        LazyColumn(
                            modifier = Modifier.fillMaxSize().padding(padding).padding(16.dp),
                            verticalArrangement = Arrangement.spacedBy(12.dp)
                        ) {
                            item {
                                Text("UniversalCast", style = MaterialTheme.typography.headlineMedium, fontWeight = FontWeight.Bold, color = primaryTextColor)
                                Text("${settings.deviceName} · ${localIps.firstOrNull() ?: "No IP"}:$serverPort", color = mutedTextColor, fontSize = 12.sp)
                                Spacer(modifier = Modifier.height(4.dp))
                                Text(statusMessage, color = accentColor, fontSize = 13.sp, fontWeight = FontWeight.Medium)
                                availableUpdate?.let { upd ->
                                    Spacer(modifier = Modifier.height(6.dp))
                                    Card(
                                        modifier = Modifier.fillMaxWidth(),
                                        colors = CardDefaults.cardColors(containerColor = Color(0xFF0C4A6E))
                                    ) {
                                        Row(
                                            modifier = Modifier.fillMaxWidth().padding(12.dp),
                                            horizontalArrangement = Arrangement.SpaceBetween,
                                            verticalAlignment = Alignment.CenterVertically
                                        ) {
                                            Column(modifier = Modifier.weight(1f)) {
                                                Text("Update v${upd.latestVersion} available", fontWeight = FontWeight.Bold, color = Color.White, fontSize = 13.sp)
                                                Text("Installed: v${upd.currentVersion} — reminder stays until updated", color = Color(0xFFE0F2FE), fontSize = 11.sp)
                                            }
                                            Button(
                                                enabled = !isDownloadingUpdate,
                                                onClick = { startInAppUpdate(upd) }
                                            ) { Text(if (isDownloadingUpdate) "Updating..." else "Update") }
                                        }
                                    }
                                }
                            }

                            when (activeTab) {
                                "Dashboard" -> {
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                                                Text("Quick Actions", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                                    Button(onClick = { activeTab = "Cast" }) { Text("Cast My Screen") }
                                                    OutlinedButton(onClick = { activeTab = "Receive" }) { Text("Receive a Screen") }
                                                }
                                                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                                    OutlinedButton(onClick = {
                                                        if (ContextCompat.checkSelfPermission(this@MainActivity, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
                                                            showQrScanner = true
                                                        } else {
                                                            cameraPermissionLauncher.launch(Manifest.permission.CAMERA)
                                                        }
                                                    }) { Text("Scan QR Code") }
                                                    OutlinedButton(onClick = {
                                                        discoveryManager?.announceNow()
                                                        statusMessage = "Refreshing LAN discovery..."
                                                    }) { Text("Refresh LAN") }
                                                }
                                                Text(btStatus.message, style = MaterialTheme.typography.bodySmall, color = mutedTextColor)
                                            }
                                        }
                                    }
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Text("Share App (PC EXE & Mobile APK)", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Text("Send UniversalCast to friends via WhatsApp, Telegram, SMS, or Quick Share.", fontSize = 11.sp, color = mutedTextColor)
                                                Row(modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                                    Button(onClick = { shareAppLinks("both") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("Share Both") }
                                                    OutlinedButton(onClick = { shareAppLinks("apk") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("APK Link") }
                                                    OutlinedButton(onClick = { shareAppLinks("exe") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("EXE Link") }
                                                    OutlinedButton(onClick = { shareInstalledApkFile() }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("Send APK File") }
                                                }
                                            }
                                        }
                                    }
                                    item {
                                        Text("Discovered Local Devices (${devices.size})", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                    }
                                    items(devices, key = { it.deviceId }) { dev ->
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Row(
                                                modifier = Modifier.fillMaxWidth().padding(14.dp),
                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                verticalAlignment = Alignment.CenterVertically
                                            ) {
                                                Column {
                                                    Text(dev.displayName, fontWeight = FontWeight.Bold, color = primaryTextColor)
                                                    Text("${dev.platform} · ${dev.primaryHost}:${dev.signalingPort}", color = mutedTextColor, fontSize = 12.sp)
                                                }
                                                Button(onClick = {
                                                    manualIp = "${dev.primaryHost}:${dev.signalingPort}"
                                                    activeTab = "Cast"
                                                    connectToEndpoint(dev.primaryHost, dev.signalingPort, PairingMethod.LAN)
                                                }) { Text("Cast") }
                                            }
                                        }
                                    }
                                }

                                "Cast" -> {
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Text("Guest Browser Cast (Only when receiver has no app)", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Text(
                                                    if (settingsPublicUrl.isNotBlank())
                                                        "Relay Mode active — works on ANY network (4G/5G/Wi-Fi). Includes EXE/APK download links."
                                                    else
                                                        "Same Wi-Fi ready now. To work on ANY network (4G/5G/different Wi-Fi), set your free Relay URL in Settings (see relay/README.md).",
                                                    fontSize = 11.sp,
                                                    color = mutedTextColor
                                                )
                                                val watchUrl = buildWatchUrl()
                                                Text(watchUrl, fontFamily = FontFamily.Monospace, fontSize = 12.sp, fontWeight = FontWeight.Bold, color = accentColor)
                                                if (settingsPublicUrl.isBlank() && isCellularOnly) {
                                                    Text(
                                                        "⚠ You are on Mobile Data (4G/5G carrier IP). Direct links get ERR_CONNECTION_ABORTED on mobile data. Turn ON Wi-Fi / Hotspot, OR paste your free HTTPS Relay URL in Settings (relay/README.md).",
                                                        fontSize = 11.sp,
                                                        color = Color(0xFFF59E0B)
                                                    )
                                                }
                                                FlowRow(
                                                    modifier = Modifier.fillMaxWidth(),
                                                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                                                    verticalArrangement = Arrangement.spacedBy(6.dp)
                                                ) {
                                                    Button(
                                                        onClick = {
                                                            if (isBrowserCasting && isCasting) {
                                                                stopCasting()
                                                            } else {
                                                                localIps = getLocalIpv4Addresses()
                                                                isCellularOnly = isOnlyCellularIp()
                                                                isBrowserCasting = true
                                                                val targetRelay = settingsPublicUrl.trim().ifBlank {
                                                                    org.universalcast.app.storage.AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL
                                                                }
                                                                relayPublisher.connect(targetRelay, watchToken, settings.allowMutualComm, settings.deviceName)
                                                                val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
                                                                mediaProjectionLauncher.launch(mpm.createScreenCaptureIntent())
                                                            }
                                                        },
                                                        contentPadding = PaddingValues(horizontal = 12.dp, vertical = 6.dp)
                                                    ) { Text(if (isBrowserCasting && isCasting) "Stop Browser Cast" else "Start Browser Cast") }
                                                    OutlinedButton(onClick = { toggleTalkMic() }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp)) {
                                                        Text(if (isTalkMicOn) "🎤 Talk ON" else "🔇 Talk Off")
                                                    }
                                                    OutlinedButton(onClick = {
                                                        val next = settings.copy(audioEnabled = !settings.audioEnabled)
                                                        settingsRepo.save(next); settings = next
                                                        if (next.audioEnabled) {
                                                            if (ContextCompat.checkSelfPermission(this@MainActivity, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                                                                pendingMicForCastAudio = true
                                                                micPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
                                                            } else if (isCasting) {
                                                                startService(Intent(this@MainActivity, ScreenCaptureService::class.java).setAction(ScreenCaptureService.ACTION_START_AUDIO))
                                                            }
                                                            relayPublisher.sendAudioState("active", "Phone audio enabled by sender.")
                                                            statusMessage = "Phone Audio ON for Browser Cast!"
                                                        } else {
                                                            relayPublisher.sendAudioState("disabled_by_sender", "Send Phone Audio is OFF on sender.")
                                                            statusMessage = "Phone Audio OFF for Browser Cast."
                                                        }
                                                    }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp)) {
                                                        Text(if (settings.audioEnabled) "🔊 Audio ON" else "🔇 Audio OFF")
                                                    }
                                                    OutlinedButton(onClick = { showChatDialog = true; unreadChatCount = 0 }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp)) {
                                                        Text(if (unreadChatCount > 0) "💬 Chat ($unreadChatCount)" else "💬 Chat")
                                                    }
                                                    OutlinedButton(onClick = { copyToClipboard("UniversalCast Watch Link", watchUrl) }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp)) { Text("Copy Link") }
                                                    OutlinedButton(onClick = {
                                                        startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("http://127.0.0.1:$serverPort/watch?t=$watchToken")))
                                                    }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp)) { Text("Test Local") }
                                                    OutlinedButton(onClick = {
                                                        sharePlainText("Watch My Screen Live", "Open this link in your browser to see my phone screen live (no app needed): $watchUrl")
                                                    }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp)) { Text("Share Link") }
                                                }
                                            }
                                        }
                                    }
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                                                Text("Cast My Screen (AES-256-GCM)", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Button(
                                                    modifier = Modifier.fillMaxWidth(),
                                                    onClick = {
                                                        if (ContextCompat.checkSelfPermission(this@MainActivity, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
                                                            showQrScanner = true
                                                        } else {
                                                            cameraPermissionLauncher.launch(Manifest.permission.CAMERA)
                                                        }
                                                    }
                                                ) { Text("Scan Receiver QR with Camera") }

                                                OutlinedTextField(
                                                    value = manualIp, onValueChange = { manualIp = it },
                                                    label = { Text("Manual IP:Port (e.g. 10.62.173.64:48210)") },
                                                    modifier = Modifier.fillMaxWidth(), singleLine = true
                                                )
                                                OutlinedTextField(
                                                    value = inviteInput, onValueChange = { inviteInput = it },
                                                    label = { Text("Invitation Code (optional, XXXX-XXXX)") },
                                                    modifier = Modifier.fillMaxWidth(), singleLine = true
                                                )
                                                OutlinedTextField(
                                                    value = qrInput, onValueChange = { qrInput = it },
                                                    label = { Text("Or Paste QR Pairing URI") },
                                                    modifier = Modifier.fillMaxWidth(), singleLine = true
                                                )
                                                FlowRow(
                                                    modifier = Modifier.fillMaxWidth(),
                                                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                                                    verticalArrangement = Arrangement.spacedBy(8.dp)
                                                ) {
                                                    Button(
                                                        enabled = !isConnecting && !isCasting,
                                                        onClick = { initiateCastFromInputs() }
                                                    ) { Text(if (isConnecting) "Connecting..." else "Connect & Cast") }
                                                    if (canReconnect && !isCasting && !isConnecting) {
                                                        val ep = lastEndpoint
                                                        if (ep != null) {
                                                            OutlinedButton(onClick = {
                                                                statusMessage = "Reconnecting to ${ep.third}..."
                                                                // Never replay expired single-use QR/invite tokens on reconnect
                                                                connectToEndpoint(ep.first, ep.second, PairingMethod.MANUAL_IP)
                                                            }) { Text("Reconnect") }
                                                        }
                                                    }
                                                    if (isCasting || isConnecting) {
                                                        OutlinedButton(onClick = { toggleTalkMic() }) { Text(if (isTalkMicOn) "🎤 Talk ON" else "🔇 Talk Off") }
                                                        OutlinedButton(onClick = { showChatDialog = true; unreadChatCount = 0 }) { Text(if (unreadChatCount > 0) "💬 ($unreadChatCount)" else "💬 Chat") }
                                                        Button(onClick = { stopCasting() }, colors = ButtonDefaults.buttonColors(containerColor = Color(0xFFDC2626))) { Text("Stop", color = Color.White) }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(14.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Text("💬 Chat, Voice Notes & Live Mic (Sender)", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Text("Type a message, send a voice note, or turn ON Live Mic to talk with the receiver.", fontSize = 11.sp, color = mutedTextColor)
                                                Row(modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                                    OutlinedButton(onClick = { toggleTalkMic() }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) {
                                                        Text(if (isTalkMicOn) "🎤 Live Mic ON" else "🔇 Live Mic Off", fontSize = 12.sp)
                                                    }
                                                    Button(onClick = { toggleVoiceNoteRecording() }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) {
                                                        Text(if (isRecordingVoiceNote) "⏹ Stop & Send" else "🎙 Voice Note", fontSize = 12.sp)
                                                    }
                                                }
                                                if (chatMessages.isNotEmpty()) {
                                                    val inlineChatState = androidx.compose.foundation.lazy.rememberLazyListState()
                                                    LaunchedEffect(chatMessages.size) {
                                                        if (chatMessages.isNotEmpty()) inlineChatState.animateScrollToItem(chatMessages.lastIndex)
                                                    }
                                                    LazyColumn(
                                                        state = inlineChatState,
                                                        modifier = Modifier.fillMaxWidth().height(220.dp),
                                                        verticalArrangement = Arrangement.spacedBy(6.dp)
                                                    ) {
                                                        items(chatMessages.size) { realIdx ->
                                                            val (hdr, txt, mine) = chatMessages[realIdx]
                                                            Row(
                                                                modifier = Modifier.fillMaxWidth().background(if (mine) Color(0x334F46E5) else Color(0x22FFFFFF), RoundedCornerShape(8.dp)).padding(8.dp),
                                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                                verticalAlignment = Alignment.CenterVertically
                                                            ) {
                                                                Column(modifier = Modifier.weight(1f).padding(end = 6.dp)) {
                                                                    Text(hdr, fontSize = 10.sp, color = mutedTextColor)
                                                                    Text(txt, fontSize = 12.sp, color = primaryTextColor)
                                                                }
                                                                if (voiceNotePayloads.containsKey(realIdx)) {
                                                                    OutlinedButton(onClick = { playVoiceNoteAt(realIdx) }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("▶ Play", fontSize = 11.sp) }
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
                                                    OutlinedTextField(
                                                        value = chatDraft,
                                                        onValueChange = { chatDraft = it },
                                                        placeholder = { Text("Type message...") },
                                                        modifier = Modifier.weight(1f),
                                                        singleLine = true
                                                    )
                                                    Button(onClick = { sendLiveChat(chatDraft) }) { Text("Send") }
                                                }
                                            }
                                        }
                                    }
                                }

                                "Receive" -> {
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(
                                                modifier = Modifier.fillMaxWidth().padding(16.dp),
                                                horizontalAlignment = Alignment.CenterHorizontally,
                                                verticalArrangement = Arrangement.spacedBy(8.dp)
                                            ) {
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                                    Text("Live Screen Viewport", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                    Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                                        OutlinedButton(onClick = { fitMode = !fitMode }) { Text(if (fitMode) "Fit" else "Fill") }
                                                        OutlinedButton(onClick = { isRxFullScreen = true }) { Text("Full") }
                                                        if (receivedBitmap != null || relayViewerActive) {
                                                            OutlinedButton(onClick = {
                                                                if (relayViewerActive) stopRelayViewer()
                                                                else {
                                                                    signalingServer?.stopAllSessions("Disconnected by receiver")
                                                                    activeBridgeRxRef.get()?.stopActiveSession("Disconnected by receiver")
                                                                }
                                                            }) { Text("Stop") }
                                                        }
                                                    }
                                                }
                                                Box(
                                                    modifier = Modifier
                                                        .fillMaxWidth()
                                                        .height(220.dp)
                                                        .background(Color(0xFF020617), RoundedCornerShape(8.dp))
                                                        .pointerInput(Unit) {
                                                            detectTapGestures(onDoubleTap = { isRxFullScreen = !isRxFullScreen })
                                                        },
                                                    contentAlignment = Alignment.Center
                                                ) {
                                                    val bmp = receivedBitmap
                                                    if (bmp != null) {
                                                        Image(
                                                            bitmap = bmp.asImageBitmap(),
                                                            contentDescription = "Live mirrored screen",
                                                            modifier = Modifier.fillMaxSize(),
                                                            contentScale = if (fitMode) ContentScale.Fit else ContentScale.Crop
                                                        )
                                                    } else {
                                                        Text(rxSessionText, color = Color(0xFF94A3B8), fontSize = 12.sp)
                                                    }
                                                }
                                                Row(
                                                    modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                                                    horizontalArrangement = Arrangement.spacedBy(6.dp)
                                                ) {
                                                    OutlinedButton(onClick = { sendMediaOrVolume("prev") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("⏮") }
                                                    OutlinedButton(onClick = { sendMediaOrVolume("play_pause") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("⏯") }
                                                    OutlinedButton(onClick = { sendMediaOrVolume("next") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("⏭") }
                                                    OutlinedButton(onClick = { sendMediaOrVolume("vol_down") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("🔉-") }
                                                    OutlinedButton(onClick = { sendMediaOrVolume("vol_up") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("🔊+") }
                                                    OutlinedButton(onClick = { sendMediaOrVolume("mute") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("🔇") }
                                                    OutlinedButton(onClick = { toggleTalkMic() }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text(if (isTalkMicOn) "🎤 Talk ON" else "🔇 Talk Off") }
                                                    OutlinedButton(onClick = { showChatDialog = true; unreadChatCount = 0 }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text(if (unreadChatCount > 0) "💬 ($unreadChatCount)" else "💬 Chat") }
                                                    OutlinedButton(onClick = {
                                                        isRxAudioMuted = !isRxAudioMuted
                                                        audioPlayer.isMuted = isRxAudioMuted
                                                    }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text(if (isRxAudioMuted) "🔇 Rx" else "🔊 Rx") }
                                                    Button(onClick = {
                                                        showRemoteFiles = true
                                                        requestSenderFiles(remoteFilesPath)
                                                    }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("📁 Files") }
                                                }
                                                HorizontalDivider()
                                                Text("QR Code · ${localIps.firstOrNull() ?: "No IP"}:$serverPort", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                qrBitmap?.let { bmp ->
                                                    Box(modifier = Modifier.background(Color.White, RoundedCornerShape(8.dp)).padding(8.dp)) {
                                                        Image(bitmap = bmp.asImageBitmap(), contentDescription = "Pairing QR", modifier = Modifier.size(180.dp))
                                                    }
                                                }
                                                Text(qrCountdown, fontSize = 12.sp, color = mutedTextColor)
                                                Button(onClick = { regenerateQr() }) { Text("Regenerate QR") }
                                                HorizontalDivider()
                                                Text("Invitation Code", color = mutedTextColor, fontSize = 12.sp)
                                                Text(activeInviteCode, fontFamily = FontFamily.Monospace, fontSize = 28.sp, fontWeight = FontWeight.Bold, color = accentColor)
                                                Text(inviteCountdown, fontSize = 12.sp, color = mutedTextColor)
                                                Text(relayBridgeStatus, fontSize = 11.sp, color = Color(0xFF10B981))
                                                OutlinedButton(onClick = { regenerateInviteCode() }) { Text("Regenerate Code") }
                                                HorizontalDivider()
                                                Text("Watch Another Phone Anywhere (Room Code)", fontSize = 12.sp, fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                OutlinedTextField(
                                                    value = watchRoomInput,
                                                    onValueChange = { watchRoomInput = it.uppercase().take(16) },
                                                    label = { Text("Enter sender's 8-char Room Code") },
                                                    modifier = Modifier.fillMaxWidth(),
                                                    singleLine = true
                                                )
                                                FlowRow(
                                                    modifier = Modifier.fillMaxWidth(),
                                                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                                                    verticalArrangement = Arrangement.spacedBy(6.dp)
                                                ) {
                                                    Button(
                                                        enabled = watchRoomInput.trim().isNotBlank(),
                                                        onClick = { startRelayViewer(watchRoomInput) }
                                                    ) { Text("Watch Live In-App") }
                                                    OutlinedButton(
                                                        enabled = watchRoomInput.trim().isNotBlank(),
                                                        onClick = {
                                                            val pub = settingsPublicUrl.trim().trimEnd('/').ifBlank {
                                                                org.universalcast.app.storage.AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL
                                                            }
                                                            val url = "$pub/watch?room=${watchRoomInput.trim()}"
                                                            startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)))
                                                        }
                                                    ) { Text("Open in Browser") }
                                                }
                                                if (relayViewerActive) {
                                                    Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                                        listOf("hd" to "HD Instant", "ultra" to "Ultra Crisp", "fast" to "Fast").forEach { (m, label) ->
                                                            if (relayViewerQuality == m) {
                                                                Button(onClick = {}, contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)) { Text(label, fontSize = 11.sp) }
                                                            } else {
                                                                OutlinedButton(onClick = {
                                                                    relayViewerQuality = m
                                                                    activeRelayViewer?.sendQuality(m)
                                                                }, contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)) { Text(label, fontSize = 11.sp) }
                                                            }
                                                        }
                                                    }
                                                }
                                                HorizontalDivider()
                                                Text("Shareable Browser Cast Link (No App Needed)", fontSize = 12.sp, fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Text(buildShareLink(), fontFamily = FontFamily.Monospace, fontSize = 11.sp, color = accentColor)
                                                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                                    Button(onClick = { shareLinkExternally(buildShareLink()) }) { Text("Share Link") }
                                                }
                                            }
                                        }
                                    }
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(14.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Text("💬 Chat, Voice Notes & Live Mic (Receiver)", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Text("Talk live, send a voice note, or chat directly with the sender.", fontSize = 11.sp, color = mutedTextColor)
                                                Row(modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                                    OutlinedButton(onClick = { toggleTalkMic() }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) {
                                                        Text(if (isTalkMicOn) "🎤 Live Mic ON" else "🔇 Live Mic Off", fontSize = 12.sp)
                                                    }
                                                    Button(onClick = { toggleVoiceNoteRecording() }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) {
                                                        Text(if (isRecordingVoiceNote) "⏹ Stop & Send" else "🎙 Voice Note", fontSize = 12.sp)
                                                    }
                                                }
                                                if (chatMessages.isNotEmpty()) {
                                                    val inlineChatState = androidx.compose.foundation.lazy.rememberLazyListState()
                                                    LaunchedEffect(chatMessages.size) {
                                                        if (chatMessages.isNotEmpty()) inlineChatState.animateScrollToItem(chatMessages.lastIndex)
                                                    }
                                                    LazyColumn(
                                                        state = inlineChatState,
                                                        modifier = Modifier.fillMaxWidth().height(220.dp),
                                                        verticalArrangement = Arrangement.spacedBy(6.dp)
                                                    ) {
                                                        items(chatMessages.size) { realIdx ->
                                                            val (hdr, txt, mine) = chatMessages[realIdx]
                                                            Row(
                                                                modifier = Modifier.fillMaxWidth().background(if (mine) Color(0x334F46E5) else Color(0x22FFFFFF), RoundedCornerShape(8.dp)).padding(8.dp),
                                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                                verticalAlignment = Alignment.CenterVertically
                                                            ) {
                                                                Column(modifier = Modifier.weight(1f).padding(end = 6.dp)) {
                                                                    Text(hdr, fontSize = 10.sp, color = mutedTextColor)
                                                                    Text(txt, fontSize = 12.sp, color = primaryTextColor)
                                                                }
                                                                if (voiceNotePayloads.containsKey(realIdx)) {
                                                                    OutlinedButton(onClick = { playVoiceNoteAt(realIdx) }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("▶ Play", fontSize = 11.sp) }
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
                                                    OutlinedTextField(
                                                        value = chatDraft,
                                                        onValueChange = { chatDraft = it },
                                                        placeholder = { Text("Type message...") },
                                                        modifier = Modifier.weight(1f),
                                                        singleLine = true
                                                    )
                                                    Button(onClick = { sendLiveChat(chatDraft) }) { Text("Send") }
                                                }
                                            }
                                        }
                                    }
                                }

                                "Settings" -> {
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Text("Quality, Remote Control & Hub", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                                    Text("Full Native Mobile Resolution (1:1)", fontSize = 12.sp, color = primaryTextColor)
                                                    Switch(checked = settings.preserveNativeResolution, onCheckedChange = {
                                                        val next = settings.copy(preserveNativeResolution = it); settingsRepo.save(next); settings = next
                                                    })
                                                }
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                                    Text("Allow Media Play/Pause & Volume", fontSize = 12.sp, color = primaryTextColor)
                                                    Switch(checked = settings.allowRemoteMediaControl, onCheckedChange = {
                                                        val next = settings.copy(allowRemoteMediaControl = it); settingsRepo.save(next); settings = next
                                                    })
                                                }
                                                val seekGranted = org.universalcast.app.media.MediaSeekService.isEnabled(this@MainActivity)
                                                OutlinedButton(
                                                    modifier = Modifier.fillMaxWidth(),
                                                    onClick = {
                                                        try {
                                                            startActivity(Intent(android.provider.Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS))
                                                        } catch (_: Exception) {}
                                                    }
                                                ) {
                                                    Text(if (seekGranted) "✓ Media Seek (±${settings.seekIntervalSeconds}s) Active" else "Enable Media Seek (±${settings.seekIntervalSeconds}s for YouTube/VLC)")
                                                }
                                                Row(
                                                    modifier = Modifier.fillMaxWidth(),
                                                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                                                    verticalAlignment = Alignment.CenterVertically
                                                ) {
                                                    Text("Seek Step:", fontSize = 11.sp, color = mutedTextColor)
                                                    listOf(3, 5, 10, 15).forEach { sec ->
                                                        val active = settings.seekIntervalSeconds == sec
                                                        if (active) {
                                                            Button(
                                                                onClick = {},
                                                                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)
                                                            ) { Text("${sec}s", fontSize = 11.sp) }
                                                        } else {
                                                            OutlinedButton(
                                                                onClick = {
                                                                    val next = settings.copy(seekIntervalSeconds = sec)
                                                                    settingsRepo.save(next); settings = next
                                                                    statusMessage = "Seek interval set to ±${sec}s"
                                                                },
                                                                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)
                                                            ) { Text("${sec}s", fontSize = 11.sp) }
                                                        }
                                                    }
                                                }
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                                    Text("Allow Browse, Play & Transfer Files", fontSize = 12.sp, color = primaryTextColor)
                                                    Switch(checked = settings.allowRemoteFileAccess, onCheckedChange = {
                                                        val next = settings.copy(allowRemoteFileAccess = it); settingsRepo.save(next); settings = next
                                                        if (it && !RemoteFileHelper.hasAllFilesAccess()) {
                                                            openAllFilesAccessSettings()
                                                        }
                                                    })
                                                }
                                                if (settings.allowRemoteFileAccess && Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                                                    val granted = RemoteFileHelper.hasAllFilesAccess()
                                                    Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                                        Text(
                                                            if (granted) "✓ All Files Access granted (all folders visible)" else "⚠ Required so Android shows Download/Movies files",
                                                            fontSize = 11.sp,
                                                            color = if (granted) Color(0xFF16A34A) else Color(0xFFF59E0B),
                                                            modifier = Modifier.weight(1f)
                                                        )
                                                        if (!granted) {
                                                            OutlinedButton(onClick = { openAllFilesAccessSettings() }, contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)) {
                                                                Text("Grant", fontSize = 11.sp)
                                                            }
                                                        }
                                                    }
                                                }
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                                    Text("Allow Remote Device Control (opt-in)", fontSize = 12.sp, color = primaryTextColor)
                                                    Switch(checked = settings.allowRemoteDeviceControl, onCheckedChange = {
                                                        val next = settings.copy(allowRemoteDeviceControl = it); settingsRepo.save(next); settings = next
                                                    })
                                                }
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                                    Text("Enable Hub Server Mode", fontSize = 12.sp, color = primaryTextColor)
                                                    Switch(checked = settings.hubServerModeEnabled, onCheckedChange = {
                                                        val next = settings.copy(hubServerModeEnabled = it); settingsRepo.save(next); settings = next
                                                    })
                                                }
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                                    Text("Allow Two-Way Voice Mic & Live Chat", fontSize = 12.sp, color = primaryTextColor)
                                                    Switch(checked = settings.allowMutualComm, onCheckedChange = {
                                                        val next = settings.copy(allowMutualComm = it); settingsRepo.save(next); settings = next
                                                        relayPublisher.sendCommState(it, settings.deviceName)
                                                        if (!it && isTalkMicOn) { voiceMicRouted.stop(); isTalkMicOn = false }
                                                    })
                                                }
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                                    Text("Send Phone Audio when Casting", fontSize = 12.sp, color = primaryTextColor)
                                                    Switch(checked = settings.audioEnabled, onCheckedChange = {
                                                        val next = settings.copy(audioEnabled = it); settingsRepo.save(next); settings = next
                                                        if (it && ContextCompat.checkSelfPermission(this@MainActivity, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                                                            pendingMicForCastAudio = true
                                                            micPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
                                                            statusMessage = "Grant Microphone permission so phone media audio can stream to PC."
                                                        }
                                                    })
                                                }
                                                Text("Log file: ${fileLogger.currentLogPath}", fontFamily = FontFamily.Monospace, fontSize = 10.sp, color = mutedTextColor)
                                            }
                                        }
                                    }
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Text("Appearance — UI Theme", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Text("Active: ${settings.uiTheme.label}", fontSize = 12.sp, color = accentColor)
                                                Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                                    AppUiTheme.entries.forEach { t ->
                                                        if (settings.uiTheme == t) {
                                                            Button(onClick = {
                                                                val next = settings.copy(uiTheme = t)
                                                                settingsRepo.save(next)
                                                                settings = next
                                                            }) { Text(t.label.substringBefore(" "), fontSize = 12.sp) }
                                                        } else {
                                                            OutlinedButton(onClick = {
                                                                val next = settings.copy(uiTheme = t)
                                                                settingsRepo.save(next)
                                                                settings = next
                                                            }) { Text(t.label.substringBefore(" "), fontSize = 12.sp) }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Text("Help & Guided Tour", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Text("See a quick step-by-step walkthrough of casting, two-way voice mic, chat, and themes.", fontSize = 12.sp, color = mutedTextColor)
                                                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                                    Button(onClick = { tourStep = 0; showGuidedTour = true }) { Text("Start Guided Tour") }
                                                    OutlinedButton(onClick = {
                                                        val pub = settingsPublicUrl.trim().trimEnd('/').ifBlank {
                                                            org.universalcast.app.storage.AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL
                                                        }
                                                        startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("$pub/owner/reports")))
                                                    }) { Text("Owner Bug Inbox") }
                                                }
                                            }
                                        }
                                    }
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Text("🐛 Report a Bug / Send Screenshot", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Text(bugReportStatus, fontSize = 12.sp, color = mutedTextColor)
                                                OutlinedTextField(
                                                    value = bugReportText,
                                                    onValueChange = { bugReportText = it },
                                                    label = { Text("Describe the issue") },
                                                    modifier = Modifier.fillMaxWidth(),
                                                    minLines = 2
                                                )
                                                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                                    OutlinedButton(onClick = { bugImagePicker.launch("image/*") }) { Text("📎 Attach Screenshot") }
                                                    Button(enabled = !isSubmittingBug, onClick = { submitBugReport() }) {
                                                        Text(if (isSubmittingBug) "Sending..." else "Send Bug Report")
                                                    }
                                                }
                                                Text(bugScreenshotLabel, fontSize = 11.sp, color = accentColor)
                                            }
                                        }
                                    }
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Text("App Updates", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                Text(updateCheckStatus, fontSize = 12.sp, color = mutedTextColor)
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                                    Text("Update Notifications", fontSize = 12.sp, color = primaryTextColor)
                                                    Switch(checked = settings.updateNotificationsEnabled, onCheckedChange = {
                                                        val next = settings.copy(updateNotificationsEnabled = it)
                                                        settingsRepo.save(next); settings = next
                                                        if (it && Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                                                            ContextCompat.checkSelfPermission(this@MainActivity, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
                                                        ) {
                                                            notifPermLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                                                        }
                                                    })
                                                }
                                                Row(
                                                    modifier = Modifier.fillMaxWidth(),
                                                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                                                    verticalAlignment = Alignment.CenterVertically
                                                ) {
                                                    Text("Remind:", fontSize = 11.sp, color = mutedTextColor)
                                                    listOf(6, 12, 24, 72).forEach { hrs ->
                                                        val active = settings.updateRemindIntervalHours == hrs
                                                        if (active) {
                                                            Button(onClick = {}, contentPadding = PaddingValues(horizontal = 9.dp, vertical = 4.dp)) {
                                                                Text("${hrs}h", fontSize = 11.sp)
                                                            }
                                                        } else {
                                                            OutlinedButton(onClick = {
                                                                val next = settings.copy(updateRemindIntervalHours = hrs)
                                                                settingsRepo.save(next); settings = next
                                                                statusMessage = "Update reminder interval set to ${hrs}h"
                                                            }, contentPadding = PaddingValues(horizontal = 9.dp, vertical = 4.dp)) {
                                                                Text("${hrs}h", fontSize = 11.sp)
                                                            }
                                                        }
                                                    }
                                                }
                                                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                                    Button(onClick = {
                                                        updateCheckStatus = "Checking for updates..."
                                                        UpdateChecker.checkInBackground { info ->
                                                            runOnUiThread {
                                                                availableUpdate = if (info.isUpdateAvailable) info else null
                                                                updateCheckStatus = info.statusMessage
                                                                if (info.isUpdateAvailable) {
                                                                    UpdateNotificationHelper.maybeNotifyForUpdate(this@MainActivity, info)
                                                                    showUpdateDialog = true
                                                                }
                                                            }
                                                        }
                                                    }) { Text("Check for Updates") }
                                                    availableUpdate?.let { upd ->
                                                        OutlinedButton(
                                                            enabled = !isDownloadingUpdate,
                                                            onClick = { showUpdateDialog = true }
                                                        ) { Text(if (isDownloadingUpdate) "Downloading..." else "View v${upd.latestVersion}") }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                                                Text("Preferences (Offline Local Storage)", fontWeight = FontWeight.SemiBold, color = primaryTextColor)
                                                OutlinedTextField(value = settingsName, onValueChange = { settingsName = it }, label = { Text("Device Name") }, modifier = Modifier.fillMaxWidth(), singleLine = true)
                                                OutlinedTextField(value = settingsPort, onValueChange = { settingsPort = it }, label = { Text("Signaling Port") }, modifier = Modifier.fillMaxWidth(), singleLine = true)
                                                OutlinedTextField(value = settingsPublicUrl, onValueChange = { settingsPublicUrl = it }, label = { Text("Public Share URL (optional https:// tunnel)") }, modifier = Modifier.fillMaxWidth(), singleLine = true)
                                                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                                    Button(onClick = {
                                                        val parsedPort = settingsPort.toIntOrNull() ?: -1
                                                        val next = settings.copy(deviceName = settingsName, signalingPort = parsedPort, publicShareBaseUrl = settingsPublicUrl.trim())
                                                        val saved = settingsRepo.save(next)
                                                        statusMessage = if (saved.isSuccess) {
                                                            settings = next
                                                            "Settings saved locally."
                                                        } else saved.exceptionOrNull()?.message ?: "Invalid settings."
                                                    }) { Text("Save") }
                                                    OutlinedButton(onClick = {
                                                        val def = settingsRepo.restoreSafeDefaults()
                                                        settings = def
                                                        settingsName = def.deviceName
                                                        settingsPort = def.signalingPort.toString()
                                                        statusMessage = "Safe defaults restored."
                                                    }) { Text("Defaults") }
                                                }
                                            }
                                        }
                                    }
                                    item { Text("Trusted Devices (${trustedDevices.size})", fontWeight = FontWeight.SemiBold, color = primaryTextColor) }
                                    items(trustedDevices, key = { it.deviceId }) { td: TrustedDevice ->
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Row(modifier = Modifier.fillMaxWidth().padding(12.dp), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                                Column {
                                                    Text(td.displayName, fontWeight = FontWeight.Bold, color = primaryTextColor)
                                                    Text(td.fingerprintHex.take(16), fontFamily = FontFamily.Monospace, fontSize = 11.sp, color = mutedTextColor)
                                                }
                                                OutlinedButton(onClick = {
                                                    trustStore.revokeTrustedDevice(td.deviceId)
                                                    trustedDevices = trustStore.getTrustedDevices()
                                                    statusMessage = "Revoked trust for ${td.displayName}"
                                                }) { Text("Revoke") }
                                            }
                                        }
                                    }
                                    item {
                                        Card(modifier = Modifier.fillMaxWidth()) {
                                            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Text("About UniversalCast", fontWeight = FontWeight.Bold, color = primaryTextColor, fontSize = 16.sp)
                                                Text("© 2026 Pankaj (pankaj26-cmd) · MIT License", color = accentColor, fontSize = 12.sp, fontWeight = FontWeight.SemiBold)
                                                Text("Version v${UpdateChecker.CURRENT_VERSION} · Free & Open Source", color = accentColor, fontSize = 12.sp)
                                                Text("Offline-first screen mirroring for Windows and Android. No accounts, no cloud relays, no ads, no watermarks. Encrypted locally with ECDH P-256 + AES-256-GCM.", color = mutedTextColor, fontSize = 12.sp)
                                                Text("github.com/pankaj26-cmd/UniversalCast", fontFamily = FontFamily.Monospace, color = primaryTextColor, fontSize = 12.sp)
                                                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                                    Button(onClick = {
                                                        startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://github.com/pankaj26-cmd/UniversalCast")))
                                                    }) { Text("Open GitHub") }
                                                    OutlinedButton(onClick = {
                                                        startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://github.com/pankaj26-cmd/UniversalCast/releases/latest")))
                                                    }) { Text("Releases") }
                                                }
                                                HorizontalDivider()
                                                Text("Share App (PC EXE & Mobile APK)", fontWeight = FontWeight.SemiBold, color = primaryTextColor, fontSize = 13.sp)
                                                Row(modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                                    Button(onClick = { shareAppLinks("both") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("Share Both") }
                                                    OutlinedButton(onClick = { shareAppLinks("apk") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("APK Link") }
                                                    OutlinedButton(onClick = { shareAppLinks("exe") }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("EXE Link") }
                                                    OutlinedButton(onClick = { shareInstalledApkFile() }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("Send APK File") }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    // True Full-Screen Receiver Video Overlay (thumb-friendly dark bottom pill dock, tap to toggle, double-tap to exit!)
                    if (isRxFullScreen) {
                        var showFsControls by remember { mutableStateOf(true) }
                        Box(
                            modifier = Modifier
                                .fillMaxSize()
                                .background(Color.Black)
                                .pointerInput(Unit) {
                                    detectTapGestures(
                                        onTap = { showFsControls = !showFsControls },
                                        onDoubleTap = { isRxFullScreen = false }
                                    )
                                }
                        ) {
                            val bmp = receivedBitmap
                            if (bmp != null) {
                                Image(
                                    bitmap = bmp.asImageBitmap(),
                                    contentDescription = "Fullscreen mirrored screen",
                                    modifier = Modifier.fillMaxSize(),
                                    contentScale = if (fitMode) ContentScale.Fit else ContentScale.Crop
                                )
                            } else {
                                Text(rxSessionText, color = Color(0xFF94A3B8), modifier = Modifier.align(Alignment.Center))
                            }

                            if (showFsControls) {
                                // Compact bottom thumb-friendly dock (never collides with notch/status bar, high contrast on light or dark screens!)
                                Column(
                                    modifier = Modifier
                                        .align(Alignment.BottomCenter)
                                        .padding(horizontal = 12.dp, vertical = 20.dp)
                                        .fillMaxWidth()
                                        .background(Color(0xE00F172A), RoundedCornerShape(20.dp))
                                        .border(1.dp, Color(0x44FFFFFF), RoundedCornerShape(20.dp))
                                        .padding(horizontal = 10.dp, vertical = 10.dp),
                                    verticalArrangement = Arrangement.spacedBy(8.dp)
                                ) {
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.SpaceBetween,
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        Text(
                                            if (rxFrameCount > 0) "● LIVE · #$rxFrameCount  (tap video to hide)" else "Waiting for frames...",
                                            color = Color(0xFF4ADE80),
                                            fontSize = 11.sp,
                                            fontWeight = FontWeight.SemiBold
                                        )
                                        Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                            Button(
                                                onClick = { fitMode = !fitMode },
                                                contentPadding = PaddingValues(horizontal = 12.dp, vertical = 4.dp),
                                                colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF334155))
                                            ) { Text(if (fitMode) "Fit" else "Fill", color = Color.White, fontSize = 12.sp) }
                                            Button(
                                                onClick = { isRxFullScreen = false },
                                                contentPadding = PaddingValues(horizontal = 14.dp, vertical = 4.dp),
                                                colors = ButtonDefaults.buttonColors(containerColor = Color(0xFFDC2626))
                                            ) { Text("Exit", color = Color.White, fontSize = 12.sp, fontWeight = FontWeight.Bold) }
                                        }
                                    }
                                    Row(
                                        modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        Button(
                                            onClick = { sendMediaOrVolume("play_pause") },
                                            contentPadding = PaddingValues(horizontal = 12.dp, vertical = 8.dp),
                                            colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF1E293B))
                                        ) { Text("⏯ Play", color = Color.White, fontSize = 12.sp) }
                                        Button(
                                            onClick = { sendMediaOrVolume("vol_down") },
                                            contentPadding = PaddingValues(horizontal = 12.dp, vertical = 8.dp),
                                            colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF1E293B))
                                        ) { Text("🔉 Vol -", color = Color.White, fontSize = 12.sp) }
                                        Button(
                                            onClick = { sendMediaOrVolume("vol_up") },
                                            contentPadding = PaddingValues(horizontal = 12.dp, vertical = 8.dp),
                                            colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF1E293B))
                                        ) { Text("🔊 Vol +", color = Color.White, fontSize = 12.sp) }
                                        Button(
                                            onClick = { sendMediaOrVolume("mute") },
                                            contentPadding = PaddingValues(horizontal = 12.dp, vertical = 8.dp),
                                            colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF1E293B))
                                        ) { Text("🔇 Mute", color = Color.White, fontSize = 12.sp) }
                                        Button(
                                            onClick = { toggleTalkMic() },
                                            contentPadding = PaddingValues(horizontal = 12.dp, vertical = 8.dp),
                                            colors = ButtonDefaults.buttonColors(containerColor = if (isTalkMicOn) Color(0xFF0D9488) else Color(0xFF1E293B))
                                        ) { Text(if (isTalkMicOn) "🎤 Mic ON" else "🔇 Mic Off", color = Color.White, fontSize = 12.sp) }
                                        Button(
                                            onClick = { showChatDialog = true; unreadChatCount = 0 },
                                            contentPadding = PaddingValues(horizontal = 12.dp, vertical = 8.dp),
                                            colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF4F46E5))
                                        ) { Text(if (unreadChatCount > 0) "💬 Chat ($unreadChatCount)" else "💬 Chat", color = Color.White, fontSize = 12.sp) }
                                        Button(
                                            onClick = {
                                                isRxAudioMuted = !isRxAudioMuted
                                                audioPlayer.isMuted = isRxAudioMuted
                                            },
                                            contentPadding = PaddingValues(horizontal = 12.dp, vertical = 8.dp),
                                            colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF1E293B))
                                        ) { Text(if (isRxAudioMuted) "🔇 Audio Off" else "🔊 Audio ON", color = Color.White, fontSize = 12.sp) }
                                        Button(
                                            onClick = {
                                                showRemoteFiles = true
                                                requestSenderFiles(remoteFilesPath)
                                            },
                                            contentPadding = PaddingValues(horizontal = 12.dp, vertical = 8.dp),
                                            colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF1E293B))
                                        ) { Text("📁 Files", color = Color.White, fontSize = 12.sp) }
                                    }
                                }
                            }
                        }
                    }

                    // Live Chat Overlay Dialog (available across Cast, Receive, Browser Cast & Fullscreen)
                    if (showChatDialog) {
                        AlertDialog(
                            onDismissRequest = { showChatDialog = false },
                            title = { Text("Live Chat & Voice") },
                            text = {
                                Column(modifier = Modifier.fillMaxWidth().heightIn(max = 400.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                    FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                        OutlinedButton(onClick = { toggleTalkMic() }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) {
                                            Text(if (isTalkMicOn) "🎤 Live Mic ON" else "🔇 Live Mic Off", fontSize = 11.sp)
                                        }
                                        Button(onClick = { toggleVoiceNoteRecording() }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) {
                                            Text(if (isRecordingVoiceNote) "⏹ Stop & Send" else "🎙 Voice Note", fontSize = 11.sp)
                                        }
                                        if (!settings.allowMutualComm && !relayViewerActive) {
                                            Button(onClick = {
                                                val next = settings.copy(allowMutualComm = true); settingsRepo.save(next); settings = next
                                                relayPublisher.sendCommState(true, settings.deviceName)
                                            }, contentPadding = PaddingValues(horizontal = 8.dp, vertical = 4.dp)) { Text("Enable Comm", fontSize = 11.sp) }
                                        }
                                    }
                                    val dialogListState = androidx.compose.foundation.lazy.rememberLazyListState()
                                    LaunchedEffect(chatMessages.size) {
                                        if (chatMessages.isNotEmpty()) dialogListState.animateScrollToItem(chatMessages.lastIndex)
                                    }
                                    LazyColumn(state = dialogListState, modifier = Modifier.fillMaxWidth().weight(1f, fill = false).heightIn(min = 160.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                        if (chatMessages.isEmpty()) {
                                            item { Text("No messages yet. Say hello!", fontSize = 12.sp, color = Color(0xFF94A3B8)) }
                                        }
                                        items(chatMessages.size) { idx ->
                                            val (hdr, msg, mine) = chatMessages[idx]
                                            Row(
                                                modifier = Modifier.fillMaxWidth().background(
                                                    if (mine) Color(0x444F46E5) else Color(0x28FFFFFF),
                                                    RoundedCornerShape(10.dp)
                                                ).padding(8.dp),
                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                verticalAlignment = Alignment.CenterVertically
                                            ) {
                                                Column(modifier = Modifier.weight(1f).padding(end = 6.dp)) {
                                                    Text(hdr, fontSize = 10.sp, color = Color(0xFF94A3B8), fontWeight = FontWeight.SemiBold)
                                                    Text(msg, fontSize = 13.sp, color = Color.White)
                                                }
                                                if (voiceNotePayloads.containsKey(idx)) {
                                                    Button(onClick = { playVoiceNoteAt(idx) }, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)) { Text("▶ Play", fontSize = 11.sp) }
                                                }
                                            }
                                        }
                                    }
                                    Row(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
                                        OutlinedTextField(
                                            value = chatDraft,
                                            onValueChange = { chatDraft = it },
                                            placeholder = { Text("Type message...") },
                                            modifier = Modifier.weight(1f),
                                            singleLine = true
                                        )
                                        Button(onClick = { sendLiveChat(chatDraft) }) { Text("Send") }
                                    }
                                }
                            },
                            confirmButton = {
                                TextButton(onClick = { showChatDialog = false }) { Text("Close") }
                            }
                        )
                    }

                    // Session-Scoped Bug Submission Confirmation (shown ONLY to the user who raised the bug)
                    submittedBugConfirmId?.let { refId ->
                        AlertDialog(
                            onDismissRequest = { submittedBugConfirmId = null },
                            title = { Text("✅ Bug Report Raised") },
                            text = { Text("Your bug report (Ref #$refId) was sent from this session for owner review. Other users do not receive this popup.") },
                            confirmButton = {
                                Button(onClick = { submittedBugConfirmId = null }) { Text("OK") }
                            }
                        )
                    }

                    // Update Available Details Dialog (opened from notification tap or Settings)
                    if (showUpdateDialog) {
                        availableUpdate?.let { upd ->
                            AlertDialog(
                                onDismissRequest = { showUpdateDialog = false },
                                title = { Text("UniversalCast Update Available") },
                                text = {
                                    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                        Text("Version v${upd.latestVersion} is ready (installed: v${upd.currentVersion}).", fontWeight = FontWeight.SemiBold)
                                        if (upd.releaseNotes.isNotBlank()) {
                                            Text(upd.releaseNotes, fontSize = 12.sp, color = mutedTextColor)
                                        }
                                        Text("Your existing settings and history are preserved during update.", fontSize = 11.sp, color = accentColor)
                                        Text(updateCheckStatus, fontSize = 11.sp, color = mutedTextColor)
                                    }
                                },
                                confirmButton = {
                                    Button(enabled = !isDownloadingUpdate, onClick = {
                                        UpdateNotificationHelper.cancelNotification(this@MainActivity)
                                        startInAppUpdate(upd)
                                    }) { Text(if (isDownloadingUpdate) "Downloading..." else "Update Now") }
                                },
                                dismissButton = {
                                    TextButton(onClick = {
                                        UpdateNotificationHelper.scheduleReminder(
                                            this@MainActivity,
                                            upd.latestVersion,
                                            settings.updateRemindIntervalHours
                                        )
                                        settings = settingsRepo.load()
                                        showUpdateDialog = false
                                        statusMessage = "We'll remind you about v${upd.latestVersion} in ${settings.updateRemindIntervalHours}h."
                                    }) { Text("Remind Me Later (${settings.updateRemindIntervalHours}h)") }
                                }
                            )
                        }
                    }

                    // First-Time After Update & Replayable Guided Tour Overlay
                    if (showGuidedTour) {
                        val steps = listOf(
                            "Welcome to UniversalCast v${UpdateChecker.CURRENT_VERSION}!" to "This quick tour shows what's new: sharper instant HD streaming, two-way voice talkback, live chat everywhere, and reliable mobile-to-mobile casting.",
                            "Cast Tab — Share Anywhere" to "Scan a receiver QR, tap a LAN device, or press 'Start Browser Cast' to get a Room Code link that works on ANY network (4G/5G/Wi-Fi) worldwide.",
                            "Receive Tab — Watch In-App" to "Share your QR/Invite Code for same Wi-Fi casting, OR enter another phone's 8-char Room Code and tap 'Watch Live In-App' for zero-setup global mirroring.",
                            "Two-Way Voice Mic & Live Chat" to "Turn ON 'Allow Two-Way Voice Mic & Live Chat' in Settings (or tap Enable Comm inside Chat). Then use Talk Mic and Chat on Cast, Receive, Browser, and Fullscreen!",
                            "Themes, Files & In-App Updates" to "Switch Spatial Glass / Daylight Crisp / Stage Focus themes, browse/save sender files, and install updates right inside the app without opening a browser.",
                            "You're All Set!" to "You can replay this Guided Tour anytime from Settings → Help & Guided Tour. © 2026 Pankaj (pankaj26-cmd)."
                        )
                        val (tTitle, tBody) = steps[tourStep.coerceIn(0, steps.lastIndex)]
                        AlertDialog(
                            onDismissRequest = { finishGuidedTour() },
                            title = { Text("${tourStep + 1}/${steps.size} · $tTitle") },
                            text = { Text(tBody, fontSize = 14.sp, lineHeight = 20.sp) },
                            confirmButton = {
                                Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                    if (tourStep > 0) {
                                        TextButton(onClick = { tourStep-- }) { Text("Back") }
                                    }
                                    if (tourStep < steps.lastIndex) {
                                        Button(onClick = { tourStep++ }) { Text("Next") }
                                    } else {
                                        Button(onClick = { finishGuidedTour() }) { Text("Done") }
                                    }
                                }
                            },
                            dismissButton = {
                                TextButton(onClick = { finishGuidedTour() }) { Text("Skip") }
                            }
                        )
                    }

                    // Remote Sender Files Browser Dialog
                    if (showRemoteFiles) {
                        AlertDialog(
                            onDismissRequest = { showRemoteFiles = false },
                            title = { Text("Sender Device Files") },
                            text = {
                                Column(modifier = Modifier.fillMaxWidth().heightIn(max = 360.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                    Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                        OutlinedButton(onClick = { requestSenderFiles("") }, contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)) { Text("Home") }
                                        OutlinedButton(onClick = { requestSenderFiles(remoteFilesParent) }, contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)) { Text("Up") }
                                        OutlinedButton(onClick = { requestSenderFiles(remoteFilesPath) }, contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)) { Text("Refresh") }
                                    }
                                    Text(remoteFilesStatus, fontSize = 11.sp, color = Color(0xFF0D9488))
                                    LazyColumn(modifier = Modifier.fillMaxWidth().weight(1f, fill = false), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                        items(remoteFileItems) { entry ->
                                            Row(
                                                modifier = Modifier.fillMaxWidth().background(Color(0x18FFFFFF), RoundedCornerShape(8.dp)).padding(8.dp),
                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                verticalAlignment = Alignment.CenterVertically
                                            ) {
                                                Column(modifier = Modifier.weight(1f).padding(end = 6.dp)) {
                                                    Text("${if (entry.isDirectory) "📁" else "📄"} ${entry.name}", fontSize = 12.sp, fontWeight = FontWeight.SemiBold, maxLines = 1)
                                                    Text(entry.sizeLabel, fontSize = 10.sp, color = Color(0xFF94A3B8))
                                                }
                                                Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                                                    if (!entry.isDirectory) {
                                                        OutlinedButton(
                                                            onClick = { requestDownloadSenderFile(entry.path, entry.name) },
                                                            contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)
                                                        ) { Text("Save", fontSize = 11.sp) }
                                                    }
                                                    Button(
                                                        onClick = {
                                                            if (entry.isDirectory) requestSenderFiles(entry.path)
                                                            else requestOpenSenderFile(entry.path)
                                                        },
                                                        contentPadding = PaddingValues(horizontal = 9.dp, vertical = 2.dp)
                                                    ) { Text(if (entry.isDirectory) "Open" else "Play", fontSize = 11.sp) }
                                                }
                                            }
                                        }
                                    }
                                }
                            },
                            confirmButton = {
                                TextButton(onClick = { showRemoteFiles = false }) { Text("Close") }
                            }
                        )
                    }

                    // Full-screen CameraX QR Scanner Overlay
                    if (showQrScanner) {
                        QrScannerOverlay(
                            onQrScanned = { scanned ->
                                showQrScanner = false
                                qrInput = scanned
                                activeTab = "Cast"
                                initiateCastFromInputs(overrideQr = scanned)
                            },
                            onClose = { showQrScanner = false }
                        )
                    }

                    // Explicit Incoming Pairing Approval Dialog (US-15)
                    pendingApproval?.let { (req, reply) ->
                        AlertDialog(
                            onDismissRequest = {
                                reply(PairingDecision(false, false, "Dismissed"))
                                pendingApproval = null
                            },
                            title = { Text("Incoming Pairing Request") },
                            text = {
                                Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                    Text("${req.peerName} (${req.peerPlatform})", fontWeight = FontWeight.Bold)
                                    Text("Method: ${req.method}")
                                    Text("Key Fingerprint: ${req.peerFingerprintHex.take(16)}", fontFamily = FontFamily.Monospace, fontSize = 12.sp)
                                    Text("Approve only if you initiated this connection.", fontSize = 12.sp)
                                }
                            },
                            confirmButton = {
                                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                    TextButton(onClick = {
                                        reply(PairingDecision(true, false, "Approved once"))
                                        pendingApproval = null
                                        rxSessionText = "Approved! Waiting for ${req.peerName} to tap 'Start now'..."
                                        statusMessage = "Approved ${req.peerName} — waiting for video frames..."
                                        activeTab = "Receive"
                                    }) { Text("Once") }
                                    Button(onClick = {
                                        reply(PairingDecision(true, true, "Approved & trusted"))
                                        pendingApproval = null
                                        trustedDevices = trustStore.getTrustedDevices()
                                        rxSessionText = "Approved! Waiting for ${req.peerName} to tap 'Start now'..."
                                        statusMessage = "Approved ${req.peerName} — waiting for video frames..."
                                        activeTab = "Receive"
                                    }) { Text("Approve & Trust") }
                                }
                            },
                            dismissButton = {
                                TextButton(onClick = {
                                    reply(PairingDecision(false, false, "Rejected"))
                                    pendingApproval = null
                                }) { Text("Reject") }
                            }
                        )
                    }
                    // Short 2.3-second launch splash animation
                    AnimatedVisibility(
                        visible = showSplash,
                        enter = fadeIn(tween(350)) + scaleIn(tween(500), initialScale = 0.85f),
                        exit = fadeOut(tween(450))
                    ) {
                        Box(
                            modifier = Modifier.fillMaxSize().background(Color(0xFF0B1120)),
                            contentAlignment = Alignment.Center
                        ) {
                            Column(
                                horizontalAlignment = Alignment.CenterHorizontally,
                                verticalArrangement = Arrangement.spacedBy(14.dp)
                            ) {
                                Image(
                                    painter = painterResource(id = R.drawable.castpulse_logo),
                                    contentDescription = "UniversalCast Icon",
                                    modifier = Modifier.size(96.dp)
                                )
                                Text("UniversalCast", color = Color.White, fontSize = 32.sp, fontWeight = FontWeight.Bold)
                                Text("Free · Offline-First · Open Source", color = Color(0xFF94A3B8), fontSize = 14.sp)
                                Spacer(modifier = Modifier.height(6.dp))
                                LinearProgressIndicator(
                                    modifier = Modifier.width(200.dp),
                                    color = Color(0xFF2DD4BF),
                                    trackColor = Color(0xFF1E293B)
                                )
                                Text("v${UpdateChecker.CURRENT_VERSION}", color = Color(0xFF64748B), fontSize = 12.sp)
                            }
                        }
                    }
                }
            }
        }
    }

    override fun onDestroy() {
        signalingClient?.disconnect()
        discoveryManager?.stopDiscovery()
        signalingServer?.stop()
        super.onDestroy()
    }

    private fun isOnlyCellularIp(): Boolean = try {
        val ifaces = NetworkInterface.getNetworkInterfaces().toList().filter { it.isUp && !it.isLoopback }
        val hasWifiOrHotspot = ifaces.any { iface ->
            val n = iface.name.lowercase()
            (n.startsWith("wlan") || n.startsWith("ap") || n.startsWith("swlan") || n.startsWith("softap") || n.startsWith("rndis") || n.startsWith("eth")) &&
                iface.inetAddresses.toList().any { it is Inet4Address }
        }
        !hasWifiOrHotspot
    } catch (_: Exception) {
        false
    }

    private fun getLocalIpv4Addresses(): List<String> = try {
        val ifaces = NetworkInterface.getNetworkInterfaces().toList().filter { it.isUp && !it.isLoopback }
        fun rank(name: String): Int {
            val n = name.lowercase()
            return when {
                n.startsWith("wlan") -> 0
                n.startsWith("ap") || n.startsWith("swlan") || n.startsWith("softap") || n.startsWith("tether") || n.startsWith("bridge") -> 1
                n.startsWith("rndis") || n.startsWith("eth") -> 2
                n.startsWith("tun") || n.startsWith("ppp") -> 7
                n.startsWith("rmnet") || n.startsWith("ccmni") || n.startsWith("pdp") -> 9
                else -> 5
            }
        }
        ifaces.sortedBy { rank(it.name) }
            .flatMap { it.inetAddresses.toList() }
            .filterIsInstance<Inet4Address>()
            .mapNotNull { it.hostAddress }
            .filterNot { it.startsWith("169.254.") }
    } catch (_: Exception) {
        emptyList()
    }
}
