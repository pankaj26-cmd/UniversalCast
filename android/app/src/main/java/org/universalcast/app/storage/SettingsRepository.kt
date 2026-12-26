package org.universalcast.app.storage

import android.content.Context
import android.os.Build

enum class AppUiTheme(val label: String) {
    SPATIAL_GLASS("Spatial Glass"),
    DAYLIGHT_CRISP("Daylight Crisp"),
    STAGE_FOCUS("Stage Focus")
}

data class AndroidAppSettings(
    val deviceName: String = "${Build.MANUFACTURER} ${Build.MODEL}",
    val signalingPort: Int = 48210,
    val defaultWidth: Int = 1920,
    val defaultHeight: Int = 1080,
    val defaultFps: Int = 30,
    val audioEnabled: Boolean = true,
    val pairingTimeoutSeconds: Int = 120,
    val requireApprovalForUnknown: Boolean = true,
    val autoAcceptTrusted: Boolean = false,
    val uiTheme: AppUiTheme = AppUiTheme.SPATIAL_GLASS,
    val preserveNativeResolution: Boolean = true,
    val allowRemoteMediaControl: Boolean = false,
    val seekIntervalSeconds: Int = 10, // Supported: 3, 5, 10, 15
    val allowRemoteDeviceControl: Boolean = false,
    val allowRemoteFileAccess: Boolean = false,
    val allowMutualComm: Boolean = true,
    val lastSeenTourVersion: String = "",
    val updateNotificationsEnabled: Boolean = true,
    val updateRemindIntervalHours: Int = 24,
    val updateRemindAtEpochMs: Long = 0L,
    val updateSnoozeVersion: String = "",
    val updateLastNotifiedVersion: String = "",
    val hubServerModeEnabled: Boolean = false,
    val remoteRelayUrl: String = "",
    val publicShareBaseUrl: String = DEFAULT_PUBLIC_RELAY_URL
) {
    companion object {
        const val DEFAULT_PUBLIC_RELAY_URL = "https://universalcast-relay.universalcast-relay.workers.dev"
        const val DEFAULT_WEB_APP_URL = "https://universalcast-p2p.vercel.app"
        const val LEGACY_RAILWAY_URL = "https://relay-production-3e213119.up.railway.app"
        val ALLOWED_SEEK_INTERVALS = listOf(3, 5, 10, 15)

        fun normalizeSeekInterval(seconds: Int): Int = when (seconds) {
            3, 5, 10, 15 -> seconds
            else -> 10
        }
    }
}

/**
 * Local offline settings persistence with validation and safe defaults reset (US-16).
 */
class SettingsRepository(context: Context) {
    private val prefs = context.getSharedPreferences("universalcast_settings", Context.MODE_PRIVATE)

    fun load(): AndroidAppSettings {
        val rawPubUrl = prefs.getString("public_share_url", null)?.trim().orEmpty()
        val migratedPubUrl = if (
            rawPubUrl.isBlank() ||
            rawPubUrl.contains("relay-production-3e213119.up.railway.app", ignoreCase = true) ||
            rawPubUrl.contains("universalcast-p2p.vercel.app", ignoreCase = true)
        ) {
            AndroidAppSettings.DEFAULT_PUBLIC_RELAY_URL
        } else {
            rawPubUrl
        }
        return AndroidAppSettings(
        deviceName = prefs.getString("device_name", null)?.takeIf { it.isNotBlank() } ?: "${Build.MANUFACTURER} ${Build.MODEL}",
        signalingPort = prefs.getInt("signaling_port", 48210).takeIf { it in 1024..65535 } ?: 48210,
        defaultWidth = prefs.getInt("width", 1280),
        defaultHeight = prefs.getInt("height", 720),
        defaultFps = prefs.getInt("fps", 30),
        audioEnabled = prefs.getBoolean("audio_enabled", true),
        pairingTimeoutSeconds = prefs.getInt("pairing_timeout", 120).coerceIn(30, 600),
        requireApprovalForUnknown = prefs.getBoolean("require_approval", true),
        autoAcceptTrusted = prefs.getBoolean("auto_accept_trusted", false),
        uiTheme = runCatching { AppUiTheme.valueOf(prefs.getString("ui_theme", AppUiTheme.SPATIAL_GLASS.name)!!) }.getOrDefault(AppUiTheme.SPATIAL_GLASS),
        preserveNativeResolution = prefs.getBoolean("preserve_native_res", true),
        allowRemoteMediaControl = prefs.getBoolean("allow_media_ctrl", false),
        seekIntervalSeconds = AndroidAppSettings.normalizeSeekInterval(prefs.getInt("seek_interval_sec", 10)),
        allowRemoteDeviceControl = prefs.getBoolean("allow_device_ctrl", false),
        allowRemoteFileAccess = prefs.getBoolean("allow_remote_files", false),
        allowMutualComm = prefs.getBoolean("allow_mutual_comm_v2", true),
        lastSeenTourVersion = prefs.getString("last_seen_tour_version", "") ?: "",
        updateNotificationsEnabled = prefs.getBoolean("update_notif_enabled", true),
        updateRemindIntervalHours = prefs.getInt("update_remind_hours", 24).takeIf { it in listOf(6, 12, 24, 72) } ?: 24,
        updateRemindAtEpochMs = prefs.getLong("update_remind_at_ms", 0L),
        updateSnoozeVersion = prefs.getString("update_snooze_ver", "") ?: "",
        updateLastNotifiedVersion = prefs.getString("update_last_notified_ver", "") ?: "",
        hubServerModeEnabled = prefs.getBoolean("hub_server_mode", false),
        remoteRelayUrl = prefs.getString("remote_relay_url", "") ?: "",
        publicShareBaseUrl = migratedPubUrl
    )
    }

    fun save(settings: AndroidAppSettings): Result<Unit> {
        if (settings.deviceName.isBlank() || settings.deviceName.length > 64) {
            return Result.failure(IllegalArgumentException("Device name must be 1–64 characters."))
        }
        if (settings.signalingPort !in 1024..65535) {
            return Result.failure(IllegalArgumentException("Signaling port must be 1024–65535."))
        }
        prefs.edit()
            .putString("device_name", settings.deviceName.trim())
            .putInt("signaling_port", settings.signalingPort)
            .putInt("width", settings.defaultWidth)
            .putInt("height", settings.defaultHeight)
            .putInt("fps", settings.defaultFps)
            .putBoolean("audio_enabled", settings.audioEnabled)
            .putInt("pairing_timeout", settings.pairingTimeoutSeconds.coerceIn(30, 600))
            .putBoolean("require_approval", settings.requireApprovalForUnknown)
            .putBoolean("auto_accept_trusted", settings.autoAcceptTrusted)
            .putString("ui_theme", settings.uiTheme.name)
            .putBoolean("preserve_native_res", settings.preserveNativeResolution)
            .putBoolean("allow_media_ctrl", settings.allowRemoteMediaControl)
            .putInt("seek_interval_sec", AndroidAppSettings.normalizeSeekInterval(settings.seekIntervalSeconds))
            .putBoolean("allow_device_ctrl", settings.allowRemoteDeviceControl)
            .putBoolean("allow_remote_files", settings.allowRemoteFileAccess)
            .putBoolean("allow_mutual_comm_v2", settings.allowMutualComm)
            .putString("last_seen_tour_version", settings.lastSeenTourVersion)
            .putBoolean("update_notif_enabled", settings.updateNotificationsEnabled)
            .putInt("update_remind_hours", settings.updateRemindIntervalHours.takeIf { it in listOf(6, 12, 24, 72) } ?: 24)
            .putLong("update_remind_at_ms", settings.updateRemindAtEpochMs)
            .putString("update_snooze_ver", settings.updateSnoozeVersion)
            .putString("update_last_notified_ver", settings.updateLastNotifiedVersion)
            .putBoolean("hub_server_mode", settings.hubServerModeEnabled)
            .putString("remote_relay_url", settings.remoteRelayUrl.trim())
            .putString("public_share_url", settings.publicShareBaseUrl.trim())
            .apply()
        return Result.success(Unit)
    }

    fun restoreSafeDefaults(): AndroidAppSettings {
        val defaults = AndroidAppSettings()
        save(defaults)
        return defaults
    }
}
