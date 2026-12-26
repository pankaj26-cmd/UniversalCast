package org.universalcast.app.updates

import android.content.Context
import android.content.Intent
import androidx.core.content.FileProvider
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.util.concurrent.TimeUnit

data class UpdateInfo(
    val currentVersion: String,
    val latestVersion: String,
    val releaseUrl: String,
    val releaseNotes: String,
    val isUpdateAvailable: Boolean,
    val statusMessage: String = "",
    val androidAssetUrl: String = ""
)

/**
 * Optional, non-blocking update checker & in-app APK downloader + installer.
 * Never blocks offline LAN casting.
 */
object UpdateChecker {
    const val CURRENT_VERSION = "0.9.0"
    const val DEFAULT_FEED_URL = "https://api.github.com/repos/pankaj26-cmd/UniversalCast/releases/latest"
    private const val HTML_LATEST_URL = "https://github.com/pankaj26-cmd/UniversalCast/releases/latest"
    private const val DOWNLOAD_BASE = "https://github.com/pankaj26-cmd/UniversalCast/releases/download"

    private val checkClient = OkHttpClient.Builder()
        .connectTimeout(10, TimeUnit.SECONDS)
        .readTimeout(12, TimeUnit.SECONDS)
        .followRedirects(true)
        .build()

    private val redirectProbeClient = OkHttpClient.Builder()
        .connectTimeout(10, TimeUnit.SECONDS)
        .readTimeout(10, TimeUnit.SECONDS)
        .followRedirects(false)
        .build()

    private val client = OkHttpClient.Builder()
        .connectTimeout(10, TimeUnit.SECONDS)
        .readTimeout(120, TimeUnit.SECONDS)
        .followRedirects(true)
        .build()

    fun checkInBackground(onResult: (UpdateInfo) -> Unit) {
        Thread({
            val info = try {
                val req = Request.Builder()
                    .url(DEFAULT_FEED_URL)
                    .header("User-Agent", "UniversalCast-Android/$CURRENT_VERSION")
                    .header("Accept", "application/vnd.github+json")
                    .header("Cache-Control", "no-cache")
                    .build()
                checkClient.newCall(req).execute().use { resp ->
                    when (resp.code) {
                        404 -> UpdateInfo(
                            CURRENT_VERSION, CURRENT_VERSION, "", "", false,
                            "Installed v$CURRENT_VERSION. No public GitHub Release published yet."
                        )
                        401, 403, 429 -> fallbackViaHtmlRedirect()
                            ?: UpdateInfo(
                                CURRENT_VERSION, CURRENT_VERSION, "", "", false,
                                "Installed v$CURRENT_VERSION. Update feed rate-limited (HTTP ${resp.code}). Try again shortly."
                            )
                        in 200..299 -> parseReleaseJson(resp.body?.string().orEmpty(), CURRENT_VERSION)
                            ?: UpdateInfo(CURRENT_VERSION, CURRENT_VERSION, "", "", false, "Installed v$CURRENT_VERSION. Invalid update response.")
                        else -> fallbackViaHtmlRedirect()
                            ?: UpdateInfo(CURRENT_VERSION, CURRENT_VERSION, "", "", false, "Installed v$CURRENT_VERSION. Update server HTTP ${resp.code}.")
                    }
                }
            } catch (_: Exception) {
                fallbackViaHtmlRedirect()
                    ?: UpdateInfo(
                        CURRENT_VERSION, CURRENT_VERSION, "", "", false,
                        "Offline — cannot reach update server (installed v$CURRENT_VERSION). LAN casting still works."
                    )
            }
            onResult(info)
        }, "uc-update-check").apply { isDaemon = true; start() }
    }

    private fun fallbackViaHtmlRedirect(): UpdateInfo? {
        return try {
            val req = Request.Builder()
                .url(HTML_LATEST_URL)
                .header("User-Agent", "UniversalCast-Android/$CURRENT_VERSION")
                .build()
            redirectProbeClient.newCall(req).execute().use { resp ->
                val loc = resp.header("Location").orEmpty()
                val idx = loc.lastIndexOf("/tag/", ignoreCase = true)
                if (idx < 0) return@use null
                val tag = loc.substring(idx + 5).trim().trim('/')
                val latest = tag.removePrefix("v").removePrefix("V").substringBefore('-')
                val isNewer = compareVersions(normalizeVersion(latest), normalizeVersion(CURRENT_VERSION)) > 0
                val apkUrl = "$DOWNLOAD_BASE/$tag/UniversalCast-$tag-android-release.apk"
                val hasApk = isNewer && urlExists(apkUrl)
                UpdateInfo(
                    currentVersion = CURRENT_VERSION,
                    latestVersion = latest,
                    releaseUrl = loc,
                    releaseNotes = "",
                    isUpdateAvailable = isNewer,
                    statusMessage = if (isNewer) "Update available: v$latest (installed: v$CURRENT_VERSION)." else "You are up to date (v$CURRENT_VERSION).",
                    androidAssetUrl = if (hasApk) apkUrl else ""
                )
            }
        } catch (_: Exception) {
            null
        }
    }

    private fun urlExists(url: String): Boolean = try {
        val req = Request.Builder().url(url).head().header("User-Agent", "UniversalCast-Android/$CURRENT_VERSION").build()
        redirectProbeClient.newCall(req).execute().use { it.code in 200..399 }
    } catch (_: Exception) {
        false
    }

    fun downloadApkInBackground(
        context: Context,
        downloadUrl: String,
        onProgress: (Int) -> Unit,
        onComplete: (File?) -> Unit
    ) {
        Thread({
            val outFile = try {
                val updatesDir = File(context.cacheDir, "updates").apply { mkdirs() }
                val target = File(updatesDir, "universalcast-update.apk")
                val req = Request.Builder()
                    .url(downloadUrl)
                    .header("User-Agent", "UniversalCast-Android/$CURRENT_VERSION")
                    .build()
                client.newCall(req).execute().use { resp ->
                    if (!resp.isSuccessful) return@use null
                    val body = resp.body ?: return@use null
                    val total = body.contentLength()
                    body.byteStream().use { input ->
                        FileOutputStream(target).use { output ->
                            val buf = ByteArray(64 * 1024)
                            var copied = 0L
                            var lastPct = -1
                            while (true) {
                                val r = input.read(buf)
                                if (r <= 0) break
                                output.write(buf, 0, r)
                                copied += r
                                if (total > 0) {
                                    val pct = ((copied * 100L) / total).toInt().coerceIn(0, 100)
                                    if (pct != lastPct) {
                                        lastPct = pct
                                        onProgress(pct)
                                    }
                                }
                            }
                        }
                    }
                    onProgress(100)
                    target
                }
            } catch (_: Exception) {
                null
            }
            onComplete(outFile)
        }, "uc-apk-dl").apply { isDaemon = true; start() }
    }

    fun installDownloadedApk(context: Context, apkFile: File): Boolean = try {
        val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", apkFile)
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        context.startActivity(intent)
        true
    } catch (_: Exception) {
        false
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

            var apkUrl = ""
            val assets = obj.optJSONArray("assets")
            if (assets != null) {
                for (i in 0 until assets.length()) {
                    val a = assets.optJSONObject(i) ?: continue
                    val name = a.optString("name")
                    val dl = a.optString("browser_download_url")
                    if (name.endsWith(".apk", ignoreCase = true) && dl.isNotBlank()) {
                        apkUrl = dl
                        break
                    }
                }
            }

            UpdateInfo(
                currentVersion = curStr,
                latestVersion = latestStr,
                releaseUrl = obj.optString("html_url"),
                releaseNotes = obj.optString("body").take(240),
                isUpdateAvailable = isNewer,
                statusMessage = if (isNewer) "Update available: v$latestStr (installed: v$curStr)." else "You are up to date (v$curStr).",
                androidAssetUrl = apkUrl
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
