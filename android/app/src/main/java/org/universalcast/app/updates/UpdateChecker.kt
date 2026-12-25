package org.universalcast.app.updates

import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.util.concurrent.TimeUnit

data class UpdateInfo(
    val currentVersion: String,
    val latestVersion: String,
    val releaseUrl: String,
    val releaseNotes: String,
    val isUpdateAvailable: Boolean
)

/**
 * Optional, non-blocking update checker (never blocks offline LAN casting).
 * Checks GitHub Releases periodically and keeps showing an update banner until installed.
 */
object UpdateChecker {
    const val CURRENT_VERSION = "0.2.0"
    const val DEFAULT_FEED_URL = "https://api.github.com/repos/pankaj26-cmd/UniversalCast/releases/latest"

    private val client = OkHttpClient.Builder()
        .connectTimeout(5, TimeUnit.SECONDS)
        .readTimeout(5, TimeUnit.SECONDS)
        .build()

    fun checkInBackground(onResult: (UpdateInfo?) -> Unit) {
        Thread({
            val info = try {
                val req = Request.Builder()
                    .url(DEFAULT_FEED_URL)
                    .header("User-Agent", "UniversalCast-Android/$CURRENT_VERSION")
                    .build()
                client.newCall(req).execute().use { resp ->
                    if (!resp.isSuccessful) null
                    else parseReleaseJson(resp.body?.string().orEmpty(), CURRENT_VERSION)
                }
            } catch (_: Exception) {
                null // Offline LAN — stay completely silent
            }
            onResult(info)
        }, "uc-update-check").apply { isDaemon = true; start() }
    }

    fun parseReleaseJson(json: String, currentVersion: String = CURRENT_VERSION): UpdateInfo? = try {
        val obj = JSONObject(json)
        val rawTag = obj.optString("tag_name")
        if (rawTag.isBlank()) null
        else {
            val latestParts = normalizeVersion(rawTag)
            val currentParts = normalizeVersion(currentVersion)
            val isNewer = compareVersions(latestParts, currentParts) > 0
            UpdateInfo(
                currentVersion = currentParts.joinToString("."),
                latestVersion = latestParts.joinToString("."),
                releaseUrl = obj.optString("html_url"),
                releaseNotes = obj.optString("body").take(240),
                isUpdateAvailable = isNewer
            )
        }
    } catch (_: Exception) {
        null
    }

    private fun normalizeVersion(raw: String): List<Int> =
        raw.trim().removePrefix("v").removePrefix("V")
            .substringBefore("-")
            .split(".")
            .mapNotNull { it.toIntOrNull() }
            .ifEmpty { listOf(0, 0, 0) }

    private fun compareVersions(a: List<Int>, b: List<Int>): Int {
        val max = maxOf(a.size, b.size)
        for (i in 0 until max) {
            val av = a.getOrElse(i) { 0 }
            val bv = b.getOrElse(i) { 0 }
            if (av != bv) return av.compareTo(bv)
        }
        return 0
    }
}
