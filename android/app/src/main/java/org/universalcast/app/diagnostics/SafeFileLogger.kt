package org.universalcast.app.diagnostics

import android.content.Context
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.concurrent.Executors

/**
 * Parallel background file logger that writes redacted diagnostic entries to
 * app-private daily log files (never logging pairing codes, tokens, or frame bytes).
 */
class SafeFileLogger(context: Context) {
    private val logsDir = File(context.filesDir, "logs").apply { mkdirs() }
    private val executor = Executors.newSingleThreadExecutor()
    private val dayFmt = SimpleDateFormat("yyyy-MM-dd", Locale.US)
    private val tsFmt = SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss.SSS'Z'", Locale.US)

    val currentLogPath: String
        get() = File(logsDir, "universalcast-${dayFmt.format(Date())}.log").absolutePath

    fun log(level: String, category: String, message: String) {
        val safe = redact(message)
        val line = "[${tsFmt.format(Date())}] [$level] [$category] $safe\n"
        executor.execute {
            try {
                File(logsDir, "universalcast-${dayFmt.format(Date())}.log").appendText(line)
            } catch (_: Exception) {}
        }
    }

    fun info(category: String, message: String) = log("INFO", category, message)
    fun warn(category: String, message: String) = log("WARN", category, message)
    fun error(category: String, message: String) = log("ERROR", category, message)

    private fun redact(input: String): String = input
        .replace(Regex("\\b[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}\\b", RegexOption.IGNORE_CASE), "[REDACTED-CODE]")
        .replace(Regex("(tok|token|nonce|sig|secret)=([^&\\s]+)", RegexOption.IGNORE_CASE), "$1=[REDACTED]")
}
