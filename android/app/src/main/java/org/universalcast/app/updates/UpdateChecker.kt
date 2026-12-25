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
    val isUpdateAvailable: Boolean,
    val statusMessage: String = ""
)

/**
 * Optional, non-blocking update checker (never blocks offline LAN casting).
 * Distinguishes UpToDate, UpdateAvailable, 404 (no public release yet), 401/403 (private/rate-limit), and offline.
 */
object UpdateChecker {
    const val CURRENT_VERSION = "0.2.5"
    const val DEFAULT_FEED_URL = "https://api.github.com/repos/pankaj26-cmd/UniversalCast/releases/latest"

    private val client = OkHttpClient.Builder()
        .connectTimeout(6, TimeUnit.SECONDS)
        .readTimeout(6, TimeUnit.SECONDS)
        .build()

    fun checkInBackground(onResult: (UpdateInfo) -> Unit) {
        Thread({
            val info = try {
                val req = Request.Builder()
                    .url(DEFAULT_FEED_URL)
                    .header("User-Agent", "UniversalCast-Android/$CURRENT_VERSION")
                    .header("Accept", "application/vnd.github+json")
                    .build()
                client.newCall(req).execute().use { resp ->
                    when (resp.code) {
                        404 -> UpdateInfo(
                            CURRENT_VERSION, CURRENT_VERSION, "", "", false,
                            "Installed v$CURRENT_VERSION. No public GitHub Release published yet (make repo public or publish a release tag)."
                        )
                        401, 403 -> UpdateInfo(
                            CURRENT_VERSION, CURRENT_VERSION, "", "", false,
                            "Installed v$CURRENT_VERSION. Update feed returned HTTP ${resp.code} (private repo or rate-limited)."
                        )
                        in 200..299 -> parseReleaseJson(resp.body?.string().orEmpty(), CURRENT_VERSION)
                            ?: UpdateInfo(CURRENT_VERSION, CURRENT_VERSION, "", "", false, "Installed v$CURRENT_VERSION. Invalid update response.")
                        else -> UpdateInfo(CURRENT_VERSION, CURRENT_VERSION, "", "", false, "Installed v$CURRENT_VERSION. Update server HTTP ${resp.code}.")
                    }
                }
            } catch (_: Exception) {
                UpdateInfo(
                    CURRENT_VERSION, CURRENT_VERSION, "", "", false,
                    "Offline — cannot reach update server (installed v$CURRENT_VERSION). LAN casting still works."
                )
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
            val latestStr = latestParts.joinToString(".")
            val curStr = currentParts.joinToString(".")
            UpdateInfo(
                currentVersion = curStr,
                latestVersion = latestStr,
                releaseUrl = obj.optString("html_url"),
                releaseNotes = obj.optString("body").take(240),
                isUpdateAvailable = isNewer,
                statusMessage = if (isNewer) "Update available: v$latestStr (installed: v$curStr)." else "You are up to date (v$curStr)."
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
