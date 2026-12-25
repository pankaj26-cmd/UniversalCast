package org.universalcast.app

import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import org.universalcast.app.bluetooth.BluetoothDiscoveryManager
import org.universalcast.app.discovery.LanDiscoveryManager
import org.universalcast.app.model.DiscoveredDevice
import org.universalcast.app.pairing.PairingManager
import org.universalcast.app.pairing.ValidationResult
import java.util.UUID

class MainActivity : ComponentActivity() {
    private var discoveryManager: LanDiscoveryManager? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val deviceId = UUID.randomUUID().toString().replace("-", "")
        val deviceName = "${Build.MANUFACTURER} ${Build.MODEL}"
        val btManager = BluetoothDiscoveryManager(this)

        setContent {
            var devices by remember { mutableStateOf<List<DiscoveredDevice>>(emptyList()) }
            var manualIp by remember { mutableStateOf("") }
            var inviteCode by remember { mutableStateOf(PairingManager.generateInvitationCode()) }
            var statusMessage by remember { mutableStateOf("Ready — offline LAN mode (no cloud)") }
            val btStatus = remember { btManager.getStatus() }

            DisposableEffect(Unit) {
                val mgr = LanDiscoveryManager(this@MainActivity, deviceId) { updated ->
                    devices = updated
                }
                discoveryManager = mgr
                mgr.startDiscovery()
                onDispose { mgr.stopDiscovery() }
            }

            MaterialTheme(colorScheme = darkColorScheme(primary = Color(0xFF38BDF8), background = Color(0xFF0F172A))) {
                Surface(modifier = Modifier.fillMaxSize()) {
                    LazyColumn(
                        modifier = Modifier.fillMaxSize().padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(12.dp)
                    ) {
                        item {
                            Text("UniversalCast", style = MaterialTheme.typography.headlineMedium, fontWeight = FontWeight.Bold)
                            Text("$deviceName · Offline LAN · No Account", color = Color(0xFF94A3B8))
                        }
                        item {
                            Card(modifier = Modifier.fillMaxWidth()) {
                                Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                    Text("Quick Status", fontWeight = FontWeight.SemiBold)
                                    Text(statusMessage, color = Color(0xFF38BDF8))
                                    Text(btStatus.message, style = MaterialTheme.typography.bodySmall, color = Color(0xFFCBD5E1))
                                }
                            }
                        }
                        item {
                            Card(modifier = Modifier.fillMaxWidth()) {
                                Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                    Text("Connect via Manual IP", fontWeight = FontWeight.SemiBold)
                                    OutlinedTextField(
                                        value = manualIp,
                                        onValueChange = { manualIp = it },
                                        label = { Text("192.168.1.42:48210") },
                                        modifier = Modifier.fillMaxWidth(),
                                        singleLine = true
                                    )
                                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                        Button(onClick = {
                                            when (val res = PairingManager.parseManualEndpoint(manualIp)) {
                                                is ValidationResult.Ok -> statusMessage = "Valid endpoint ${res.value.first}:${res.value.second}"
                                                is ValidationResult.Err -> statusMessage = res.message
                                            }
                                        }) {
                                            Text("Validate & Connect")
                                        }
                                        OutlinedButton(onClick = { inviteCode = PairingManager.generateInvitationCode() }) {
                                            Text("New Code: $inviteCode")
                                        }
                                    }
                                }
                            }
                        }
                        item {
                            Text("Discovered Local Devices (${devices.size})", fontWeight = FontWeight.SemiBold)
                        }
                        items(devices, key = { it.deviceId }) { dev ->
                            Card(modifier = Modifier.fillMaxWidth()) {
                                Column(modifier = Modifier.padding(14.dp)) {
                                    Text(dev.displayName, fontWeight = FontWeight.Bold)
                                    Text("${dev.platform} · ${dev.primaryHost}:${dev.signalingPort}", color = Color(0xFF94A3B8))
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    override fun onDestroy() {
        discoveryManager?.stopDiscovery()
        super.onDestroy()
    }
}
