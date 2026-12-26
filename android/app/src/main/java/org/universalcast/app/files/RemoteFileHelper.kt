package org.universalcast.app.files

import android.content.Context
import android.content.Intent
import android.os.Build
import android.os.Environment
import android.webkit.MimeTypeMap
import androidx.core.content.FileProvider
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileInputStream
import java.util.Base64
import java.util.UUID

data class RemoteFileItem(
    val name: String,
    val path: String,
    val isDirectory: Boolean,
    val sizeBytes: Long
) {
    val sizeLabel: String
        get() = if (isDirectory) "Folder" else when {
            sizeBytes < 1024L -> "$sizeBytes B"
            sizeBytes < 1024L * 1024L -> String.format("%.1f KB", sizeBytes / 1024.0)
            sizeBytes < 1024L * 1024L * 1024L -> String.format("%.1f MB", sizeBytes / (1024.0 * 1024.0))
            else -> String.format("%.2f GB", sizeBytes / (1024.0 * 1024.0 * 1024.0))
        }
}

data class RemoteFileListResult(
    val path: String,
    val parentPath: String,
    val allowed: Boolean,
    val error: String,
    val items: List<RemoteFileItem>
)

/**
 * Opt-in helper for browsing and opening/playing files on the Android sender device.
 * Always gated by AndroidAppSettings.allowRemoteFileAccess (OFF by default).
 */
object RemoteFileHelper {
    private const val MAX_ENTRIES = 200
    private const val TRANSFER_CHUNK_BYTES = 96 * 1024

    fun hasAllFilesAccess(): Boolean =
        Build.VERSION.SDK_INT < Build.VERSION_CODES.R || Environment.isExternalStorageManager()

    fun getReceiveDownloadsDir(): File {
        val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "UniversalCast")
        dir.mkdirs()
        return dir
    }

    fun getUniqueDestinationFile(dir: File, rawName: String): File {
        val clean = File(rawName.replace('\\', '/')).name.ifBlank { "transferred-file.bin" }
            .replace(Regex("[\\\\/:*?\"<>|]"), "_")
        dir.mkdirs()
        var candidate = File(dir, clean)
        if (!candidate.exists()) return candidate
        val dot = clean.lastIndexOf('.')
        val stem = if (dot > 0) clean.substring(0, dot) else clean
        val ext = if (dot > 0) clean.substring(dot) else ""
        for (i in 1 until 10000) {
            candidate = File(dir, "$stem ($i)$ext")
            if (!candidate.exists()) return candidate
        }
        return File(dir, "${stem}-${UUID.randomUUID()}$ext")
    }

    fun sendFileInBackground(
        requestedPath: String,
        sendStart: (JSONObject) -> Unit,
        sendChunk: (JSONObject) -> Unit,
        sendError: (JSONObject) -> Unit
    ) {
        Thread({
            val transferId = UUID.randomUUID().toString().replace("-", "").take(12)
            try {
                if (requestedPath.isBlank() || requestedPath.contains('\u0000')) {
                    sendError(JSONObject().put("transferId", transferId).put("message", "Invalid file path."))
                    return@Thread
                }
                val file = File(requestedPath).canonicalFile
                if (!file.exists() || !file.isFile) {
                    val hint = if (!hasAllFilesAccess()) " Grant 'All Files Access' on phone in UniversalCast Settings." else ""
                    sendError(JSONObject().put("transferId", transferId).put("message", "File not found or blocked by Android.$hint"))
                    return@Thread
                }
                val totalSize = file.length()
                sendStart(
                    JSONObject()
                        .put("transferId", transferId)
                        .put("fileName", file.name)
                        .put("sizeBytes", totalSize)
                )
                if (totalSize == 0L) {
                    sendChunk(
                        JSONObject()
                            .put("transferId", transferId)
                            .put("index", 0)
                            .put("dataBase64", "")
                            .put("isLast", true)
                    )
                    return@Thread
                }
                FileInputStream(file).use { fis ->
                    val buf = ByteArray(TRANSFER_CHUNK_BYTES)
                    var remaining = totalSize
                    var idx = 0
                    while (true) {
                        val r = fis.read(buf)
                        if (r <= 0) break
                        remaining -= r
                        val isLast = remaining <= 0
                        val b64 = Base64.getEncoder().encodeToString(buf.copyOf(r))
                        sendChunk(
                            JSONObject()
                                .put("transferId", transferId)
                                .put("index", idx++)
                                .put("dataBase64", b64)
                                .put("isLast", isLast)
                        )
                        if (isLast) break
                    }
                }
            } catch (e: Exception) {
                sendError(JSONObject().put("transferId", transferId).put("message", "Transfer failed: ${e.message}"))
            }
        }, "uc-file-send").apply { isDaemon = true; start() }
    }

    fun listDirectory(requestedPath: String): RemoteFileListResult {
        return try {
            if (requestedPath.isBlank()) {
                return buildRoots()
            }
            if (requestedPath.contains('\u0000')) {
                return RemoteFileListResult(requestedPath, "", true, "Invalid file path.", emptyList())
            }
            val dir = File(requestedPath).canonicalFile
            if (!dir.exists() || !dir.isDirectory) {
                return RemoteFileListResult(dir.path, "", true, "Folder does not exist or cannot be accessed.", emptyList())
            }
            val children = dir.listFiles()?.toList()
                ?: return RemoteFileListResult(
                    dir.path,
                    dir.parent ?: "",
                    true,
                    "Permission denied. On the phone, open UniversalCast Settings and tap 'Grant All Files Access'.",
                    emptyList()
                )

            if (children.isEmpty() && !hasAllFilesAccess()) {
                return RemoteFileListResult(
                    dir.absolutePath,
                    dir.parent ?: "",
                    true,
                    "Android hid files in this folder (0 visible). On the phone, open UniversalCast Settings and tap 'Grant All Files Access'.",
                    emptyList()
                )
            }

            val sorted = children.sortedWith(
                compareBy<File>({ !it.isDirectory }, { it.name.lowercase() })
            ).take(MAX_ENTRIES)

            val items = sorted.map {
                RemoteFileItem(
                    name = it.name,
                    path = it.absolutePath,
                    isDirectory = it.isDirectory,
                    sizeBytes = if (it.isFile) it.length() else 0L
                )
            }
            RemoteFileListResult(dir.absolutePath, dir.parent ?: "", true, "", items)
        } catch (e: Exception) {
            RemoteFileListResult(requestedPath, "", true, e.message ?: "Failed to read folder.", emptyList())
        }
    }

    fun openFile(context: Context, requestedPath: String): Pair<Boolean, String> {
        if (requestedPath.isBlank() || requestedPath.contains('\u0000')) {
            return false to "Invalid file path."
        }
        return try {
            val file = File(requestedPath).canonicalFile
            if (!file.exists() || !file.isFile) {
                return false to "File not found on phone."
            }
            val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", file)
            val ext = file.extension.lowercase()
            val mime = MimeTypeMap.getSingleton().getMimeTypeFromExtension(ext) ?: "*/*"
            val intent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(uri, mime)
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            context.startActivity(Intent.createChooser(intent, "Open ${file.name}").addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            true to "Opened ${file.name} on phone."
        } catch (e: Exception) {
            false to "Could not open file: ${e.message}"
        }
    }

    fun toJson(result: RemoteFileListResult): JSONObject {
        val arr = JSONArray()
        for (item in result.items) {
            arr.put(
                JSONObject()
                    .put("name", item.name)
                    .put("path", item.path)
                    .put("isDirectory", item.isDirectory)
                    .put("sizeBytes", item.sizeBytes)
            )
        }
        return JSONObject()
            .put("path", result.path)
            .put("parentPath", result.parentPath)
            .put("allowed", result.allowed)
            .put("error", result.error)
            .put("items", arr)
    }

    fun fromJson(obj: JSONObject): RemoteFileListResult {
        val items = mutableListOf<RemoteFileItem>()
        val arr = obj.optJSONArray("items") ?: JSONArray()
        for (i in 0 until arr.length()) {
            val it = arr.optJSONObject(i) ?: continue
            items.add(
                RemoteFileItem(
                    name = it.optString("name"),
                    path = it.optString("path"),
                    isDirectory = it.optBoolean("isDirectory", false),
                    sizeBytes = it.optLong("sizeBytes", 0L)
                )
            )
        }
        return RemoteFileListResult(
            path = obj.optString("path", ""),
            parentPath = obj.optString("parentPath", ""),
            allowed = obj.optBoolean("allowed", true),
            error = obj.optString("error", ""),
            items = items
        )
    }

    private fun buildRoots(): RemoteFileListResult {
        val candidates = listOf(
            "Downloads" to Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS),
            "Movies" to Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_MOVIES),
            "Music" to Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_MUSIC),
            "Pictures" to Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_PICTURES),
            "DCIM" to Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DCIM),
            "Documents" to Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOCUMENTS),
            "Phone Storage" to Environment.getExternalStorageDirectory()
        )
        val seen = mutableSetOf<String>()
        val items = mutableListOf<RemoteFileItem>()
        for ((label, f) in candidates) {
            if (f != null && f.exists() && seen.add(f.absolutePath)) {
                items.add(RemoteFileItem(label, f.absolutePath, true, 0L))
            }
        }
        return RemoteFileListResult("", "", true, "", items)
    }
}
