package org.universalcast.app.model

enum class PlatformKind { WINDOWS, ANDROID, UNKNOWN }
enum class PairingMethod { LAN, BLUETOOTH, QR_CODE, INVITATION_CODE, MANUAL_IP }
enum class DeviceAvailability { ONLINE, BUSY, OFFLINE }

data class DiscoveredDevice(
    val deviceId: String,
    val displayName: String,
    val platform: PlatformKind = PlatformKind.UNKNOWN,
    val hostAddresses: List<String> = emptyList(),
    val signalingPort: Int = 48210,
    val fingerprintPreview: String = "",
    val availability: DeviceAvailability = DeviceAvailability.ONLINE,
    val discoverySource: PairingMethod = PairingMethod.LAN,
    val lastSeenMs: Long = System.currentTimeMillis()
) {
    val primaryHost: String get() = hostAddresses.firstOrNull().orEmpty()
}

data class QrPairingPayload(
    val version: Int,
    val deviceId: String,
    val displayName: String,
    val hostAddresses: List<String>,
    val port: Int,
    val token: String,
    val expiresAtEpochSeconds: Long,
    val fingerprintHex: String,
    val relayUrl: String = "",
    val bridgeCode: String = ""
)

data class BluetoothStatus(
    val isSupported: Boolean,
    val isEnabled: Boolean,
    val hasPermission: Boolean,
    val message: String
)

data class StreamConfig(
    val width: Int = 1280,
    val height: Int = 720,
    val targetFps: Int = 30,
    val audioEnabled: Boolean = false
)
