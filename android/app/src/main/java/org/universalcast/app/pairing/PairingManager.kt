package org.universalcast.app.pairing

import org.universalcast.app.model.QrPairingPayload
import java.net.InetAddress
import java.net.URI
import java.net.URLDecoder
import java.security.SecureRandom

sealed class ValidationResult<out T> {
    data class Ok<T>(val value: T) : ValidationResult<T>()
    data class Err(val code: String, val message: String) : ValidationResult<Nothing>()
}

/**
 * Shared QR pairing URI & Invitation Code validation logic matching docs/PROTOCOL.md (US-04, US-05, US-06).
 */
object PairingManager {
    private const val SCHEME = "universalcast"
    private const val HOST = "pair"
    private const val INVITE_ALPHABET = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"
    private val rng = SecureRandom()

    fun generateInvitationCode(): String {
        val chars = CharArray(8) { INVITE_ALPHABET[rng.nextInt(INVITE_ALPHABET.length)] }
        return "${String(chars, 0, 4)}-${String(chars, 4, 4)}"
    }

    fun normalizeInviteCode(raw: String): String =
        raw.trim().uppercase().replace("-", "").replace(" ", "")

    fun isValidInviteFormat(raw: String): Boolean {
        val normalized = normalizeInviteCode(raw)
        return normalized.length == 8 && normalized.all { it in INVITE_ALPHABET }
    }

    fun parseQrUri(rawUri: String, nowEpochSeconds: Long = System.currentTimeMillis() / 1000L): ValidationResult<QrPairingPayload> {
        val uri = try {
            URI(rawUri.trim())
        } catch (_: Exception) {
            return ValidationResult.Err("QR_INVALID", "Invalid QR code format.")
        }

        if (!SCHEME.equals(uri.scheme, ignoreCase = true) || !HOST.equals(uri.host, ignoreCase = true)) {
            return ValidationResult.Err("QR_INVALID", "This QR code is not a UniversalCast pairing code.")
        }

        val params = parseQuery(uri.rawQuery.orEmpty())
        val version = params["v"]?.toIntOrNull()
        val id = params["id"].orEmpty()
        val name = params["name"].orEmpty()
        val port = params["port"]?.toIntOrNull()
        val token = params["tok"].orEmpty()
        val exp = params["exp"]?.toLongOrNull()
        val fp = params["fp"].orEmpty()

        if (version != 1 || id.isBlank() || name.isBlank() || port == null || port !in 1..65535 ||
            token.length < 16 || exp == null || fp.length < 16
        ) {
            return ValidationResult.Err("QR_INVALID", "QR pairing code is missing required fields.")
        }

        if (nowEpochSeconds >= exp) {
            return ValidationResult.Err("QR_EXPIRED", "This QR code has expired (2-minute limit). Regenerate on receiver.")
        }

        val hosts = params["hosts"].orEmpty()
            .split(",")
            .map { it.trim() }
            .filter { it.isNotEmpty() }

        val relayUrl = params["relay"].orEmpty().trim()
        val bridgeCode = params["code"].orEmpty().trim()

        return ValidationResult.Ok(
            QrPairingPayload(version, id, name, hosts, port, token, exp, fp.lowercase(), relayUrl, bridgeCode)
        )
    }

    fun parseManualEndpoint(raw: String, defaultPort: Int = 48210): ValidationResult<Pair<String, Int>> {
        var cleaned = raw.trim()
        if (cleaned.startsWith("ws://", ignoreCase = true)) cleaned = cleaned.drop(5)
        if (cleaned.contains("/")) cleaned = cleaned.substringBefore("/")
        if (cleaned.isEmpty()) {
            return ValidationResult.Err("IP_INVALID_FORMAT", "Enter an IPv4 or IPv6 address.")
        }

        val hostPart: String
        var port = defaultPort

        if (cleaned.startsWith("[")) {
            val end = cleaned.indexOf(']')
            if (end <= 1) return ValidationResult.Err("IP_INVALID_FORMAT", "Invalid IPv6 bracket format.")
            hostPart = cleaned.substring(1, end)
            val rest = cleaned.substring(end + 1)
            if (rest.isNotEmpty()) {
                if (!rest.startsWith(":")) return ValidationResult.Err("IP_INVALID_FORMAT", "Invalid port syntax.")
                port = rest.drop(1).toIntOrNull() ?: return ValidationResult.Err("IP_INVALID_FORMAT", "Invalid port number.")
            }
        } else if (cleaned.count { it == ':' } == 1) {
            hostPart = cleaned.substringBefore(':')
            port = cleaned.substringAfter(':').toIntOrNull() ?: return ValidationResult.Err("IP_INVALID_FORMAT", "Invalid port number.")
        } else {
            hostPart = cleaned
        }

        if (port !in 1..65535) {
            return ValidationResult.Err("IP_INVALID_FORMAT", "Port must be between 1 and 65535.")
        }

        val isIpLiteral = hostPart.matches(Regex("^\\d{1,3}(\\.\\d{1,3}){3}$")) || hostPart.contains(":")
        if (!isIpLiteral) {
            return ValidationResult.Err("IP_INVALID_FORMAT", "\"$raw\" is not a valid IP address.")
        }

        return try {
            val parsed = InetAddress.getByName(hostPart)
            ValidationResult.Ok(parsed.hostAddress.orEmpty() to port)
        } catch (_: Exception) {
            ValidationResult.Err("IP_INVALID_FORMAT", "\"$raw\" is not a valid IP address.")
        }
    }

    private fun parseQuery(rawQuery: String): Map<String, String> {
        if (rawQuery.isBlank()) return emptyMap()
        return rawQuery.split("&").mapNotNull { part ->
            val idx = part.indexOf('=')
            if (idx <= 0) null
            else URLDecoder.decode(part.substring(0, idx), "UTF-8") to
                URLDecoder.decode(part.substring(idx + 1), "UTF-8")
        }.toMap()
    }
}
