package org.universalcast.app.security

import android.content.Context
import org.json.JSONArray
import org.json.JSONObject
import org.universalcast.app.model.PairingMethod
import org.universalcast.app.model.PlatformKind
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.security.spec.PKCS8EncodedKeySpec
import java.security.spec.X509EncodedKeySpec
import java.util.Base64
import java.util.UUID

data class TrustedDevice(
    val deviceId: String,
    val displayName: String,
    val platform: PlatformKind,
    val publicKeySpkiBase64: String,
    val fingerprintHex: String,
    val pairedVia: PairingMethod,
    val pairedAtMs: Long = System.currentTimeMillis()
)

/**
 * Local ECDSA P-256 device identity & trusted-device store with revocation (US-15, US-16).
 * Uses app-private SharedPreferences with zero cloud backup.
 */
class TrustStore(context: Context) {
    private val prefs = context.getSharedPreferences("universalcast_security", Context.MODE_PRIVATE)

    val deviceId: String
    val publicKeySpkiBase64: String
    val fingerprintHex: String
    val fingerprintPreview: String get() = fingerprintHex.take(16)

    private val privateKey by lazy { loadOrCreateKeyPair().private }

    init {
        val kp = loadOrCreateKeyPair()
        val spki = kp.public.encoded
        publicKeySpkiBase64 = Base64.getEncoder().encodeToString(spki)
        fingerprintHex = sha256Hex(spki)
        deviceId = prefs.getString("device_id", null) ?: UUID.randomUUID().toString().replace("-", "").also {
            prefs.edit().putString("device_id", it).apply()
        }
    }

    private fun loadOrCreateKeyPair(): java.security.KeyPair {
        val privB64 = prefs.getString("ec_priv_pkcs8", null)
        val pubB64 = prefs.getString("ec_pub_spki", null)
        if (privB64 != null && pubB64 != null) {
            try {
                val kf = KeyFactory.getInstance("EC")
                val priv = kf.generatePrivate(PKCS8EncodedKeySpec(Base64.getDecoder().decode(privB64)))
                val pub = kf.generatePublic(X509EncodedKeySpec(Base64.getDecoder().decode(pubB64)))
                return java.security.KeyPair(pub, priv)
            } catch (_: Exception) {
                // Regenerate safely if corrupted
            }
        }
        val kpg = KeyPairGenerator.getInstance("EC")
        kpg.initialize(ECGenParameterSpec("secp256r1"))
        val kp = kpg.generateKeyPair()
        prefs.edit()
            .putString("ec_priv_pkcs8", Base64.getEncoder().encodeToString(kp.private.encoded))
            .putString("ec_pub_spki", Base64.getEncoder().encodeToString(kp.public.encoded))
            .apply()
        return kp
    }

    fun signUtf8Base64(text: String): String {
        val sig = Signature.getInstance("SHA256withECDSA")
        sig.initSign(privateKey)
        sig.update(text.toByteArray(Charsets.UTF_8))
        return Base64.getEncoder().encodeToString(sig.sign())
    }

    fun getTrustedDevices(): List<TrustedDevice> {
        val raw = prefs.getString("trusted_devices_json", "[]") ?: "[]"
        val arr = try { JSONArray(raw) } catch (_: Exception) { JSONArray() }
        val result = mutableListOf<TrustedDevice>()
        for (i in 0 until arr.length()) {
            val o = arr.optJSONObject(i) ?: continue
            result.add(
                TrustedDevice(
                    deviceId = o.optString("id"),
                    displayName = o.optString("name"),
                    platform = runCatching { PlatformKind.valueOf(o.optString("platform", "UNKNOWN")) }.getOrDefault(PlatformKind.UNKNOWN),
                    publicKeySpkiBase64 = o.optString("spki"),
                    fingerprintHex = o.optString("fp"),
                    pairedVia = runCatching { PairingMethod.valueOf(o.optString("via", "LAN")) }.getOrDefault(PairingMethod.LAN),
                    pairedAtMs = o.optLong("pairedAt", System.currentTimeMillis())
                )
            )
        }
        return result
    }

    fun saveTrustedDevice(device: TrustedDevice) {
        val list = getTrustedDevices().filterNot { it.deviceId == device.deviceId }.toMutableList()
        list.add(0, device)
        writeTrusted(list)
    }

    fun revokeTrustedDevice(deviceId: String): Boolean {
        val before = getTrustedDevices()
        val after = before.filterNot { it.deviceId == deviceId }
        if (after.size == before.size) return false
        writeTrusted(after)
        return true
    }

    private fun writeTrusted(list: List<TrustedDevice>) {
        val arr = JSONArray()
        for (d in list) {
            arr.put(
                JSONObject()
                    .put("id", d.deviceId)
                    .put("name", d.displayName)
                    .put("platform", d.platform.name)
                    .put("spki", d.publicKeySpkiBase64)
                    .put("fp", d.fingerprintHex)
                    .put("via", d.pairedVia.name)
                    .put("pairedAt", d.pairedAtMs)
            )
        }
        prefs.edit().putString("trusted_devices_json", arr.toString()).apply()
    }

    companion object {
        fun verifySignature(publicKeySpkiBase64: String, text: String, sigBase64: String): Boolean = try {
            val spki = Base64.getDecoder().decode(publicKeySpkiBase64)
            val pub = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(spki))
            val sig = Signature.getInstance("SHA256withECDSA")
            sig.initVerify(pub)
            sig.update(text.toByteArray(Charsets.UTF_8))
            sig.verify(Base64.getDecoder().decode(sigBase64))
        } catch (_: Exception) {
            false
        }

        fun sha256Hex(bytes: ByteArray): String {
            val digest = MessageDigest.getInstance("SHA-256").digest(bytes)
            return digest.joinToString("") { "%02x".format(it) }
        }
    }
}
