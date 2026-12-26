package org.universalcast.app.security

import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.spec.ECGenParameterSpec
import java.security.spec.X509EncodedKeySpec
import java.util.Base64
import java.util.concurrent.atomic.AtomicInteger
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

data class EncryptedVideoFrame(
    val frameId: Int,
    val width: Int,
    val height: Int,
    val flags: Byte,
    val payload: ByteArray
)

/**
 * Byte-for-byte interoperable with Windows SessionFrameCipher.cs:
 * [0..1]   Magic 'U','E' (0x55, 0x45)
 * [2..5]   FrameId (uint32 LE)
 * [6..7]   Width (uint16 LE)
 * [8..9]   Height (uint16 LE)
 * [10]     Flags (1=JPEG video, 2=Opus audio)
 * [11..22] Nonce (12 bytes random IV)
 * [23..38] Auth Tag (16 bytes GCM tag)
 * [39..]   Ciphertext (AES-256-GCM, AAD = bytes[0..11])
 */
class SessionFrameCipher(key32Bytes: ByteArray) {
    private val secretKey = SecretKeySpec(key32Bytes.copyOf(32), "AES")
    private val rng = SecureRandom()
    private val nextFrameId = AtomicInteger(0)

    fun encryptFrame(payload: ByteArray, width: Int, height: Int, flags: Byte = FLAG_JPEG_VIDEO): ByteArray {
        val frameId = nextFrameId.incrementAndGet()
        val header = ByteArray(HEADER_SIZE)
        header[0] = MAGIC_0
        header[1] = MAGIC_1
        ByteBuffer.wrap(header, 2, 4).order(ByteOrder.LITTLE_ENDIAN).putInt(frameId)
        ByteBuffer.wrap(header, 6, 2).order(ByteOrder.LITTLE_ENDIAN).putShort(width.coerceIn(0, 65535).toShort())
        ByteBuffer.wrap(header, 8, 2).order(ByteOrder.LITTLE_ENDIAN).putShort(height.coerceIn(0, 65535).toShort())
        header[10] = flags

        val nonce = ByteArray(NONCE_SIZE).also { rng.nextBytes(it) }
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, secretKey, GCMParameterSpec(TAG_SIZE * 8, nonce))
        cipher.updateAAD(header)
        val cipherAndTag = cipher.doFinal(payload)
        val cipherLen = cipherAndTag.size - TAG_SIZE

        val out = ByteArray(OVERHEAD_SIZE + cipherLen)
        System.arraycopy(header, 0, out, 0, HEADER_SIZE)
        System.arraycopy(nonce, 0, out, HEADER_SIZE, NONCE_SIZE)
        // Windows .NET layout places Tag BEFORE Ciphertext
        System.arraycopy(cipherAndTag, cipherLen, out, HEADER_SIZE + NONCE_SIZE, TAG_SIZE)
        System.arraycopy(cipherAndTag, 0, out, OVERHEAD_SIZE, cipherLen)
        return out
    }

    fun decryptFrame(packet: ByteArray): EncryptedVideoFrame? {
        if (packet.size < OVERHEAD_SIZE || packet[0] != MAGIC_0 || packet[1] != MAGIC_1) return null
        return try {
            val frameId = ByteBuffer.wrap(packet, 2, 4).order(ByteOrder.LITTLE_ENDIAN).int
            val width = ByteBuffer.wrap(packet, 6, 2).order(ByteOrder.LITTLE_ENDIAN).short.toInt() and 0xFFFF
            val height = ByteBuffer.wrap(packet, 8, 2).order(ByteOrder.LITTLE_ENDIAN).short.toInt() and 0xFFFF
            val flags = packet[10]

            val aad = packet.copyOfRange(0, HEADER_SIZE)
            val nonce = packet.copyOfRange(HEADER_SIZE, HEADER_SIZE + NONCE_SIZE)
            val tag = packet.copyOfRange(HEADER_SIZE + NONCE_SIZE, OVERHEAD_SIZE)
            val cipherLen = packet.size - OVERHEAD_SIZE
            val cipherAndTag = ByteArray(cipherLen + TAG_SIZE)
            System.arraycopy(packet, OVERHEAD_SIZE, cipherAndTag, 0, cipherLen)
            System.arraycopy(tag, 0, cipherAndTag, cipherLen, TAG_SIZE)

            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, secretKey, GCMParameterSpec(TAG_SIZE * 8, nonce))
            cipher.updateAAD(aad)
            val plaintext = cipher.doFinal(cipherAndTag)
            EncryptedVideoFrame(frameId, width, height, flags, plaintext)
        } catch (_: Exception) {
            null
        }
    }

    companion object {
        const val MAGIC_0: Byte = 0x55
        const val MAGIC_1: Byte = 0x45
        const val HEADER_SIZE = 11
        const val NONCE_SIZE = 12
        const val TAG_SIZE = 16
        const val OVERHEAD_SIZE = HEADER_SIZE + NONCE_SIZE + TAG_SIZE // 39 bytes
        const val FLAG_JPEG_VIDEO: Byte = 1
        const val FLAG_OPUS_AUDIO: Byte = 2
        const val FLAG_PCM_AUDIO: Byte = 3 // Raw 16-bit LE PCM (width=sampleRate, height=channels)
        const val FLAG_VOICE_AUDIO: Byte = 4 // Two-way voice mic PCM16 LE (width=sampleRate, height=channels)

        fun createEphemeralKeyPair(): Pair<KeyPair, String> {
            val kpg = KeyPairGenerator.getInstance("EC")
            kpg.initialize(ECGenParameterSpec("secp256r1"))
            val kp = kpg.generateKeyPair()
            return kp to Base64.getEncoder().encodeToString(kp.public.encoded)
        }

        fun deriveFromEcdh(localKeyPair: KeyPair, remoteSpkiBase64: String, challengeNonce: String): SessionFrameCipher {
            val remotePub = KeyFactory.getInstance("EC")
                .generatePublic(X509EncodedKeySpec(Base64.getDecoder().decode(remoteSpkiBase64)))
            val ka = KeyAgreement.getInstance("ECDH")
            ka.init(localKeyPair.private)
            ka.doPhase(remotePub, true)
            val sharedSecret = ka.generateSecret()

            val digest = MessageDigest.getInstance("SHA-256")
            digest.update("universalcast-aes256gcm-v1".toByteArray(Charsets.UTF_8))
            digest.update(sharedSecret)
            digest.update(challengeNonce.toByteArray(Charsets.UTF_8))
            val key = digest.digest()
            sharedSecret.fill(0)
            return SessionFrameCipher(key)
        }
    }
}
