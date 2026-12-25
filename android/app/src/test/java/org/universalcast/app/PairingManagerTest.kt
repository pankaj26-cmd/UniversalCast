package org.universalcast.app

import org.junit.Assert.*
import org.junit.Test
import org.universalcast.app.pairing.PairingManager
import org.universalcast.app.pairing.ValidationResult

class PairingManagerTest {

    @Test
    fun generateInvitationCode_hasValidFormat() {
        val code = PairingManager.generateInvitationCode()
        assertEquals(9, code.length)
        assertEquals('-', code[4])
        assertTrue(PairingManager.isValidInviteFormat(code))
    }

    @Test
    fun parseQrUri_acceptsValidUnexpired() {
        val now = 1_700_000_000L
        val uri = "universalcast://pair?v=1&id=abc123&name=Desk-PC&hosts=192.168.1.10&port=48210&tok=abcdefghijklmnop&exp=${now + 120}&fp=0123456789abcdef"
        val res = PairingManager.parseQrUri(uri, now)
        assertTrue(res is ValidationResult.Ok)
        val payload = (res as ValidationResult.Ok).value
        assertEquals("Desk-PC", payload.displayName)
        assertEquals(48210, payload.port)
    }

    @Test
    fun parseQrUri_rejectsExpired() {
        val now = 1_700_000_000L
        val uri = "universalcast://pair?v=1&id=abc123&name=Desk-PC&hosts=192.168.1.10&port=48210&tok=abcdefghijklmnop&exp=${now - 5}&fp=0123456789abcdef"
        val res = PairingManager.parseQrUri(uri, now)
        assertTrue(res is ValidationResult.Err)
        assertEquals("QR_EXPIRED", (res as ValidationResult.Err).code)
    }

    @Test
    fun parseManualEndpoint_distinguishesInvalidFormat() {
        val bad = PairingManager.parseManualEndpoint("not-an-ip")
        assertTrue(bad is ValidationResult.Err)
        assertEquals("IP_INVALID_FORMAT", (bad as ValidationResult.Err).code)

        val good = PairingManager.parseManualEndpoint("192.168.1.50:48210")
        assertTrue(good is ValidationResult.Ok)
        assertEquals(48210, (good as ValidationResult.Ok).value.second)
    }
}
