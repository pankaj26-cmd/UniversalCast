package org.universalcast.app.discovery

import android.content.Context
import android.net.wifi.WifiManager
import org.json.JSONArray
import org.json.JSONObject
import org.universalcast.app.model.DeviceAvailability
import org.universalcast.app.model.DiscoveredDevice
import org.universalcast.app.model.PairingMethod
import org.universalcast.app.model.PlatformKind
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Offline-first LAN discovery speaking the EXACT same UDP port 48211 JSON beacon
 * as Windows LanDiscoveryService.cs (US-02, US-13).
 * Acquires a WifiManager.MulticastLock so Android Wi-Fi receives LAN broadcasts.
 */
class LanDiscoveryManager(
    context: Context,
    private val selfDeviceId: String,
    private val displayNameProvider: () -> String,
    private val signalingPortProvider: () -> Int,
    private val fingerprintPreview: String,
    private val onDevicesUpdated: (List<DiscoveredDevice>) -> Unit
) {
    private val wifiManager = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
    private var multicastLock: WifiManager.MulticastLock? = null
    private val devices = ConcurrentHashMap<String, DiscoveredDevice>()
    private val running = AtomicBoolean(false)
    private var listenSocket: DatagramSocket? = null
    private var listenThread: Thread? = null
    private var broadcastThread: Thread? = null

    fun startDiscovery() {
        if (running.getAndSet(true)) return

        try {
            multicastLock = wifiManager?.createMulticastLock("universalcast-lan")?.apply {
                setReferenceCounted(false)
                acquire()
            }
        } catch (_: Exception) {}

        listenThread = Thread({ listenLoop() }, "uc-lan-listen").apply { isDaemon = true; start() }
        broadcastThread = Thread({ broadcastLoop() }, "uc-lan-beacon").apply { isDaemon = true; start() }
    }

    fun announceNow() {
        Thread({ sendBeaconOnce() }, "uc-lan-announce").apply { isDaemon = true; start() }
    }

    fun getDevices(): List<DiscoveredDevice> {
        val now = System.currentTimeMillis()
        return devices.values
            .map { if (now - it.lastSeenMs > 15_000L) it.copy(availability = DeviceAvailability.OFFLINE) else it }
            .sortedBy { it.displayName.lowercase() }
    }

    private fun listenLoop() {
        try {
            val socket = DatagramSocket(null).apply {
                reuseAddress = true
                broadcast = true
                bind(InetSocketAddress(BEACON_PORT))
            }
            listenSocket = socket
            val buf = ByteArray(4096)
            while (running.get()) {
                val pkt = DatagramPacket(buf, buf.size)
                socket.receive(pkt)
                val text = String(pkt.data, pkt.offset, pkt.length, Charsets.UTF_8)
                val json = try { JSONObject(text) } catch (_: Exception) { continue }
                if (json.optString("svc") != SERVICE_TYPE || json.optInt("v", 0) != 1) continue
                val id = json.optString("id")
                if (id.isBlank() || id == selfDeviceId) continue

                val senderIp = pkt.address.hostAddress ?: continue
                val port = json.optInt("port", 48210).takeIf { it in 1..65535 } ?: 48210
                val name = json.optString("name", "Device").take(64)
                val plat = when (json.optString("platform").lowercase()) {
                    "windows" -> PlatformKind.WINDOWS
                    "android" -> PlatformKind.ANDROID
                    else -> PlatformKind.UNKNOWN
                }
                val fp = json.optString("fp")
                devices[id] = DiscoveredDevice(
                    deviceId = id,
                    displayName = name,
                    platform = plat,
                    hostAddresses = listOf(senderIp),
                    signalingPort = port,
                    fingerprintPreview = fp,
                    availability = DeviceAvailability.ONLINE,
                    discoverySource = PairingMethod.LAN,
                    lastSeenMs = System.currentTimeMillis()
                )
                onDevicesUpdated(getDevices())
            }
        } catch (_: Exception) {
            // Closed cleanly or blocked on restricted AP
        }
    }

    private fun broadcastLoop() {
        while (running.get()) {
            sendBeaconOnce()
            try { Thread.sleep(3000L) } catch (_: InterruptedException) { break }
        }
    }

    private fun sendBeaconOnce() {
        try {
            val payload = JSONObject()
                .put("svc", SERVICE_TYPE)
                .put("v", 1)
                .put("id", selfDeviceId)
                .put("name", displayNameProvider())
                .put("platform", "Android")
                .put("port", signalingPortProvider())
                .put("fp", fingerprintPreview)
                .put("caps", JSONArray().put("video"))
                .put("avail", "Online")
                .toString()
                .toByteArray(Charsets.UTF_8)

            DatagramSocket().use { sock ->
                sock.broadcast = true
                // Directed subnet broadcast + global broadcast
                val targets = mutableSetOf(InetAddress.getByName("255.255.255.255"))
                NetworkInterface.getNetworkInterfaces()?.toList()?.forEach { ni ->
                    if (!ni.isUp || ni.isLoopback) return@forEach
                    ni.interfaceAddresses.forEach { ia ->
                        if (ia.address is Inet4Address && ia.broadcast != null) {
                            targets.add(ia.broadcast)
                        }
                    }
                }
                for (target in targets) {
                    try {
                        sock.send(DatagramPacket(payload, payload.size, target, BEACON_PORT))
                    } catch (_: Exception) {}
                }
            }
        } catch (_: Exception) {}
    }

    fun stopDiscovery() {
        running.set(false)
        try { listenSocket?.close() } catch (_: Exception) {}
        listenSocket = null
        try { multicastLock?.let { if (it.isHeld) it.release() } } catch (_: Exception) {}
        multicastLock = null
    }

    companion object {
        const val SERVICE_TYPE = "_universalcast._tcp.local."
        const val BEACON_PORT = 48211
    }
}
