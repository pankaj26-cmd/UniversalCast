package org.universalcast.app.media

import android.content.ComponentName
import android.content.Context
import android.media.session.MediaController
import android.media.session.MediaSessionManager
import android.media.session.PlaybackState
import android.os.SystemClock
import android.provider.Settings
import android.service.notification.NotificationListenerService

/**
 * Lightweight NotificationListenerService used strictly locally to obtain active
 * MediaSession controllers for real ±10s seeking (YouTube, VLC, Spotify, Chrome, MX Player, etc.).
 * Never reads, stores, or transmits any notification text.
 * © 2026 Pankaj (pankaj26-cmd) · MIT License
 */
class MediaSeekService : NotificationListenerService() {
    companion object {
        fun isEnabled(context: Context): Boolean {
            val flat = Settings.Secure.getString(context.contentResolver, "enabled_notification_listeners")
                ?: return false
            val cn = ComponentName(context, MediaSeekService::class.java).flattenToString()
            return flat.contains(cn, ignoreCase = true)
        }

        private fun getActiveController(context: Context): MediaController? {
            if (!isEnabled(context)) return null
            return try {
                val msm = context.getSystemService(Context.MEDIA_SESSION_SERVICE) as? MediaSessionManager
                    ?: return null
                val sessions = msm.getActiveSessions(ComponentName(context, MediaSeekService::class.java))
                if (sessions.isEmpty()) return null
                // Prefer actively PLAYING session; otherwise pick first session with a PlaybackState
                sessions.firstOrNull {
                    it.playbackState?.state == PlaybackState.STATE_PLAYING
                } ?: sessions.firstOrNull {
                    it.playbackState?.state == PlaybackState.STATE_PAUSED ||
                        it.playbackState?.state == PlaybackState.STATE_BUFFERING
                } ?: sessions.firstOrNull { it.playbackState != null } ?: sessions.first()
            } catch (_: SecurityException) {
                null
            } catch (_: Exception) {
                null
            }
        }

        /**
         * Controls the active MediaSession directly (works in YouTube, VLC, MX Player, Gallery/Photos, Spotify, Chrome).
         * Returns true if a live session handled the action.
         */
        fun controlMedia(context: Context, action: String, defaultSeekSeconds: Int = 10): Boolean {
            val parts = action.lowercase().split(":", limit = 2)
            val base = parts[0]
            val sec = parts.getOrNull(1)?.toIntOrNull()?.takeIf { it in listOf(3, 5, 10, 15) }
                ?: defaultSeekSeconds.takeIf { it in listOf(3, 5, 10, 15) }
                ?: 10
            return when (base) {
                "seek_back", "rewind" -> seekBy(context, -sec * 1000L)
                "seek_forward", "fast_forward" -> seekBy(context, sec * 1000L)
                "play_pause" -> {
                    val controller = getActiveController(context) ?: return false
                    try {
                        val state = controller.playbackState?.state
                        if (state == PlaybackState.STATE_PLAYING || state == PlaybackState.STATE_BUFFERING) {
                            controller.transportControls.pause()
                        } else {
                            controller.transportControls.play()
                        }
                        true
                    } catch (_: Exception) { false }
                }
                "play" -> {
                    val controller = getActiveController(context) ?: return false
                    try { controller.transportControls.play(); true } catch (_: Exception) { false }
                }
                "pause" -> {
                    val controller = getActiveController(context) ?: return false
                    try { controller.transportControls.pause(); true } catch (_: Exception) { false }
                }
                "next" -> {
                    val controller = getActiveController(context) ?: return false
                    try { controller.transportControls.skipToNext(); true } catch (_: Exception) { false }
                }
                "prev", "previous" -> {
                    val controller = getActiveController(context) ?: return false
                    try { controller.transportControls.skipToPrevious(); true } catch (_: Exception) { false }
                }
                else -> false
            }
        }

        /**
         * Seeks the currently playing or most recent active MediaSession by deltaMs (e.g. +10_000L / -10_000L).
         * Returns true if a live session handled seekTo().
         */
        fun seekBy(context: Context, deltaMs: Long): Boolean {
            val controller = getActiveController(context) ?: return false
            return try {
                val pb = controller.playbackState ?: return false
                var currentPos = pb.position
                if (pb.state == PlaybackState.STATE_PLAYING && pb.lastPositionUpdateTime > 0L) {
                    val elapsed = (SystemClock.elapsedRealtime() - pb.lastPositionUpdateTime).coerceAtLeast(0L)
                    currentPos += (elapsed * pb.playbackSpeed).toLong()
                }
                val duration = controller.metadata?.getLong(android.media.MediaMetadata.METADATA_KEY_DURATION) ?: 0L
                val rawTarget = (currentPos + deltaMs).coerceAtLeast(0L)
                val target = if (duration > 0L) rawTarget.coerceAtMost(duration) else rawTarget
                controller.transportControls.seekTo(target)
                true
            } catch (_: SecurityException) {
                false
            } catch (_: Exception) {
                false
            }
        }
    }
}
