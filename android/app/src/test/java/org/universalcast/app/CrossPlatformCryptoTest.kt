package org.universalcast.app

import org.junit.Assert.*
import org.junit.Test
import org.universalcast.app.security.SessionFrameCipher
import org.universalcast.app.security.TrustStore
import java.util.Base64

class CrossPlatformCryptoTest {

    @Test
    fun ecdhAndAes256Gcm_roundTripsLarge120KbFrame() {
        val (txKp, txPub) = SessionFrameCipher.createEphemeralKeyPair()
        val (rxKp, rxPub) = SessionFrameCipher.createEphemeralKeyPair()
        val challenge = "test-challenge-nonce-1234"
        val tx = SessionFrameCipher.deriveFromEcdh(txKp, rxPub, challenge)
        val rx = SessionFrameCipher.deriveFromEcdh(rxKp, txPub, challenge)

        val large = ByteArray(120_000) { (it * 31).toByte() }
        val wire = tx.encryptFrame(large, 1280, 720)
        assertEquals(SessionFrameCipher.OVERHEAD_SIZE + large.size, wire.size)

        val decoded = rx.decryptFrame(wire)
        assertNotNull(decoded)
        assertEquals(1280, decoded!!.width)
        assertEquals(720, decoded.height)
        assertArrayEquals(large, decoded.payload)
    }

    @Test
    fun ecdsaDerSignature_verifiesCleanly() {
        val (kp, pub) = SessionFrameCipher.createEphemeralKeyPair()
        val sig = java.security.Signature.getInstance("SHA256withECDSA")
        sig.initSign(kp.private)
        sig.update("hello-world".toByteArray(Charsets.UTF_8))
        val sigB64 = Base64.getEncoder().encodeToString(sig.sign())
        assertTrue(TrustStore.verifySignature(pub, "hello-world", sigB64))
        assertFalse(TrustStore.verifySignature(pub, "tampered", sigB64))
    }
}
