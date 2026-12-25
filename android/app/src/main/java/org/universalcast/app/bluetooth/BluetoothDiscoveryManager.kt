package org.universalcast.app.bluetooth

import android.Manifest
import android.bluetooth.BluetoothManager
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.content.ContextCompat
import org.universalcast.app.model.BluetoothStatus

/**
 * Capability and runtime permission checks for Bluetooth-assisted discovery (US-03).
 * Bluetooth is used only for discovery/pairing metadata — never high-resolution video transport.
 */
class BluetoothDiscoveryManager(private val context: Context) {

    fun getStatus(): BluetoothStatus {
        val btManager = context.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager
        val adapter = btManager?.adapter
            ?: return BluetoothStatus(
                isSupported = false,
                isEnabled = false,
                hasPermission = false,
                message = "Bluetooth is not supported on this device. Use LAN, QR, Invitation Code, or Manual IP."
            )

        val hasPermission = hasRequiredPermissions()
        if (!hasPermission) {
            return BluetoothStatus(
                isSupported = true,
                isEnabled = false,
                hasPermission = false,
                message = "Nearby Devices / Bluetooth permission is required for Bluetooth-assisted discovery."
            )
        }

        return if (adapter.isEnabled) {
            BluetoothStatus(
                isSupported = true,
                isEnabled = true,
                hasPermission = true,
                message = "Bluetooth ready for discovery & pairing only. Screen video uses local Wi-Fi/LAN."
            )
        } else {
            BluetoothStatus(
                isSupported = true,
                isEnabled = false,
                hasPermission = true,
                message = "Bluetooth is turned off. Enable it to discover nearby devices or use LAN/QR/IP."
            )
        }
    }

    fun hasRequiredPermissions(): Boolean {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            ContextCompat.checkSelfPermission(context, Manifest.permission.BLUETOOTH_SCAN) == PackageManager.PERMISSION_GRANTED &&
                ContextCompat.checkSelfPermission(context, Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED
        } else {
            ContextCompat.checkSelfPermission(context, Manifest.permission.BLUETOOTH) == PackageManager.PERMISSION_GRANTED
        }
    }
}
