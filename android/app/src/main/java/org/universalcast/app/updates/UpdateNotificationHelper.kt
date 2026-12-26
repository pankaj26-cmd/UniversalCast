package org.universalcast.app.updates

import android.Manifest
import android.app.AlarmManager
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import androidx.core.content.ContextCompat
import org.universalcast.app.MainActivity
import org.universalcast.app.storage.SettingsRepository

/**
 * Zero-dependency Android update notification scheduler with:
 *  - Periodic background check (~6h via inexact AlarmManager)
 *  - Notification actions: "Update Now" (in-app) and "Remind Me Later" (configurable snooze)
 *  - Strict duplicate suppression: notifies once per version unless snooze timer elapsed
 */
object UpdateNotificationHelper {
    const val CHANNEL_ID = "universalcast_updates"
    const val NOTIFICATION_ID = 4899
    const val ACTION_CHECK_UPDATE = "org.universalcast.app.ACTION_CHECK_UPDATE"
    const val ACTION_REMIND_LATER = "org.universalcast.app.ACTION_REMIND_LATER"
    const val EXTRA_OPEN_UPDATE = "uc_open_update"
    const val EXTRA_AUTO_START_UPDATE = "uc_auto_start_update"
    const val EXTRA_LATEST_VERSION = "uc_latest_version"

    private const val REQ_CHECK = 9101
    private const val REQ_REMIND_ALARM = 9102
    private const val REQ_OPEN_APP = 9103
    private const val REQ_UPDATE_NOW = 9104
    private const val REQ_REMIND_BTN = 9105
    private const val CHECK_INTERVAL_MS = 6L * 60L * 60L * 1000L

    fun ensureChannel(context: Context) {
        val manager = context.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        val channel = NotificationChannel(
            CHANNEL_ID,
            "App Updates",
            NotificationManager.IMPORTANCE_DEFAULT
        ).apply {
            description = "Notifies you when a new version of UniversalCast is released."
        }
        manager.createNotificationChannel(channel)
    }

    fun schedulePeriodicCheck(context: Context) {
        ensureChannel(context)
        val alarm = context.getSystemService(Context.ALARM_SERVICE) as? AlarmManager ?: return
        val pi = PendingIntent.getBroadcast(
            context,
            REQ_CHECK,
            Intent(context, UpdateCheckReceiver::class.java).setAction(ACTION_CHECK_UPDATE),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val firstTrigger = System.currentTimeMillis() + 15L * 60L * 1000L
        alarm.setInexactRepeating(
            AlarmManager.RTC_WAKEUP,
            firstTrigger,
            CHECK_INTERVAL_MS,
            pi
        )
    }

    fun scheduleReminder(context: Context, latestVersion: String, hours: Int) {
        val safeHours = hours.takeIf { it in listOf(6, 12, 24, 72) } ?: 24
        val remindAt = System.currentTimeMillis() + safeHours * 3600_000L
        val repo = SettingsRepository(context)
        val cur = repo.load()
        repo.save(
            cur.copy(
                updateSnoozeVersion = latestVersion,
                updateRemindAtEpochMs = remindAt
            )
        )
        val alarm = context.getSystemService(Context.ALARM_SERVICE) as? AlarmManager ?: return
        val pi = PendingIntent.getBroadcast(
            context,
            REQ_REMIND_ALARM,
            Intent(context, UpdateCheckReceiver::class.java)
                .setAction(ACTION_CHECK_UPDATE)
                .putExtra(EXTRA_LATEST_VERSION, latestVersion),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        alarm.setAndAllowWhileIdle(AlarmManager.RTC_WAKEUP, remindAt, pi)
        cancelNotification(context)
    }

    fun cancelNotification(context: Context) {
        NotificationManagerCompat.from(context).cancel(NOTIFICATION_ID)
    }

    fun maybeNotifyForUpdate(context: Context, info: UpdateInfo, forceReminder: Boolean = false): Boolean {
        if (!info.isUpdateAvailable) return false
        val repo = SettingsRepository(context)
        val settings = repo.load()
        if (!settings.updateNotificationsEnabled) return false

        val now = System.currentTimeMillis()
        val isNewVersion = info.latestVersion != settings.updateLastNotifiedVersion
        val snoozeElapsed = info.latestVersion == settings.updateSnoozeVersion &&
            settings.updateRemindAtEpochMs > 0L &&
            now >= settings.updateRemindAtEpochMs

        if (!isNewVersion && !snoozeElapsed && !forceReminder) return false

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            return false
        }

        ensureChannel(context)

        val openIntent = Intent(context, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP
            putExtra(EXTRA_OPEN_UPDATE, true)
            putExtra(EXTRA_LATEST_VERSION, info.latestVersion)
        }
        val openPi = PendingIntent.getActivity(
            context,
            REQ_OPEN_APP,
            openIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val updateNowIntent = Intent(context, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP
            putExtra(EXTRA_OPEN_UPDATE, true)
            putExtra(EXTRA_AUTO_START_UPDATE, true)
            putExtra(EXTRA_LATEST_VERSION, info.latestVersion)
        }
        val updateNowPi = PendingIntent.getActivity(
            context,
            REQ_UPDATE_NOW,
            updateNowIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val remindIntent = Intent(context, UpdateActionReceiver::class.java).apply {
            action = ACTION_REMIND_LATER
            putExtra(EXTRA_LATEST_VERSION, info.latestVersion)
        }
        val remindPi = PendingIntent.getBroadcast(
            context,
            REQ_REMIND_BTN,
            remindIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val body = "A new version of UniversalCast (v${info.latestVersion}) is available!\n" +
            "Update now to get the latest features, improvements, and bug fixes."

        val notif = NotificationCompat.Builder(context, CHANNEL_ID)
            .setSmallIcon(android.R.drawable.stat_sys_download_done)
            .setContentTitle("UniversalCast Update Available")
            .setContentText("Version v${info.latestVersion} is ready — tap to update in-app.")
            .setStyle(NotificationCompat.BigTextStyle().bigText(body))
            .setPriority(NotificationCompat.PRIORITY_DEFAULT)
            .setAutoCancel(true)
            .setContentIntent(openPi)
            .addAction(0, "Update Now", updateNowPi)
            .addAction(0, "Remind Me Later (${settings.updateRemindIntervalHours}h)", remindPi)
            .build()

        return try {
            NotificationManagerCompat.from(context).notify(NOTIFICATION_ID, notif)
            repo.save(
                settings.copy(
                    updateLastNotifiedVersion = info.latestVersion,
                    updateRemindAtEpochMs = if (snoozeElapsed) 0L else settings.updateRemindAtEpochMs
                )
            )
            true
        } catch (_: SecurityException) {
            false
        }
    }
}

class UpdateCheckReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent?) {
        val pending = goAsync()
        UpdateChecker.checkInBackground { info ->
            try {
                if (info.isUpdateAvailable) {
                    UpdateNotificationHelper.maybeNotifyForUpdate(context.applicationContext, info)
                }
            } finally {
                pending.finish()
            }
        }
    }
}

class UpdateActionReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent?) {
        if (intent?.action == UpdateNotificationHelper.ACTION_REMIND_LATER) {
            val latest = intent.getStringExtra(UpdateNotificationHelper.EXTRA_LATEST_VERSION).orEmpty()
            val hours = SettingsRepository(context).load().updateRemindIntervalHours
            if (latest.isNotBlank()) {
                UpdateNotificationHelper.scheduleReminder(context.applicationContext, latest, hours)
            } else {
                UpdateNotificationHelper.cancelNotification(context.applicationContext)
            }
        }
    }
}

class UpdateBootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent?) {
        if (intent?.action == Intent.ACTION_BOOT_COMPLETED) {
            UpdateNotificationHelper.schedulePeriodicCheck(context.applicationContext)
        }
    }
}
