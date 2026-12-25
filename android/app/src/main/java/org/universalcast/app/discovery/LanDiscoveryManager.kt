package org.universalcast.app.discovery

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import org.universalcast.app.model.DeviceAvailability
import org.universalcast.app.model.DiscoveredDevice
import org.universalcast.app.model.PairingMethod
import org.universalcast.app.model.PlatformKind
import java.util.concurrent.ConcurrentHashMap

/**
 * Offline-first mDNS / DNS-SD LAN discovery via Android NsdManager (US-02, US-13).
 * Service type matches docs/PROTOCOL.md: _universalcast._tcp.
 */
class LanDiscoveryManager(
    context: Context,
    private val selfDeviceId: String,
    private val onDevicesUpdated: (List<DiscoveredDevice>) -> Unit
) {
    private val nsdManager = context.getSystemService(Context.NSD_SERVICE) as NsdManager
    private val devices = ConcurrentHashMap<String, DiscoveredDevice>()
    private var discoveryListener: NsdManager.DiscoveryListener? = null

    fun startDiscovery() {
        stopDiscovery()
        val listener = object : NsdManager.DiscoveryListener {
            override fun onDiscoveryStarted(regType: String) {}
            override fun onServiceFound(service: NsdServiceInfo) {
                if (service.serviceType.contains("_universalcast._tcp")) {
                    resolveService(service)
                }
            }
            override fun onServiceLost(service: NsdServiceInfo) {
                devices.values.firstOrNull { it.displayName == service.serviceName }?.let {
                    devices[it.deviceId] = it.copy(availability = DeviceAvailability.OFFLINE)
                    emit()
                }
            }
            override fun onDiscoveryStopped(serviceType: String) {}
            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {}
            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {}
        }
        discoveryListener = listener
        try {
            nsdManager.discoverServices(SERVICE_TYPE, NsdManager.PROTOCOL_DNS_SD, listener)
        } catch (_: Exception) {
            // Isolated/restricted network handled gracefully via Manual IP fallback
        }
    }

    private fun resolveService(service: NsdServiceInfo) {
        try {
            @Suppress("DEPRECATION")
            nsdManager.resolveService(service, object : NsdManager.ResolveListener {
                override fun onResolveFailed(serviceInfo: NsdServiceInfo, errorCode: Int) {}
                override fun onServiceResolved(info: NsdServiceInfo) {
                    val attrs = info.attributes
                    val id = attrs["id"]?.decodeToString() ?: info.serviceName
                    if (id == selfDeviceId) return

                    val name = attrs["name"]?.decodeToString() ?: info.serviceName
                    val platRaw = attrs["platform"]?.decodeToString()?.lowercase()
                    val platform = when (platRaw) {
                        "windows" -> PlatformKind.WINDOWS
                        "android" -> PlatformKind.ANDROID
                        else -> PlatformKind.UNKNOWN
                    }
                    val fp = attrs["fp"]?.decodeToString().orEmpty()
                    val host = info.host?.hostAddress ?: return

                    devices[id] = DiscoveredDevice(
                        deviceId = id,
                        displayName = name.take(64),
                        platform = platform,
                        hostAddresses = listOf(host),
                        signalingPort = info.port.takeIf { it in 1..65535 } ?: 48210,
                        fingerprintPreview = fp,
                        availability = DeviceAvailability.ONLINE,
                        discoverySource = PairingMethod.LAN,
                        lastSeenMs = System.currentTimeMillis()
                    )
                    emit()
                }
            })
        } catch (_: Exception) {}
    }

    fun stopDiscovery() {
        discoveryListener?.let {
            try { nsdManager.stopServiceDiscovery(it) } catch (_: Exception) {}
        }
        discoveryListener = null
    }

    private fun emit() {
        onDevicesUpdated(devices.values.sortedBy { it.displayName.lowercase() })
    }

    companion object {
        const val SERVICE_TYPE = "_universalcast._tcp."
    }
}
