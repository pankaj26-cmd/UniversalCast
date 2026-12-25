package org.universalcast.app

import android.graphics.Bitmap
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import org.universalcast.app.bluetooth.BluetoothDiscoveryManager
import org.universalcast.app.discovery.LanDiscoveryManager
import org.universalcast.app.model.DiscoveredDevice
import org.universalcast.app.pairing.PairingManager
import org.universalcast.app.pairing.QrBitmapGenerator
import org.universalcast.app.pairing.ValidationResult
import org.universalcast.app.security.TrustStore
import org.universalcast.app.security.TrustedDevice
import org.universalcast.app.storage.SettingsRepository
import java.net.Inet4Address
import java.net.NetworkInterface
import java.net.URLEncoder
import java.security.SecureRandom
import java.util.Base64

class MainActivity : ComponentActivity() {
    private var discoveryManager: LanDiscoveryManager? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val trustStore = TrustStore(this)
        val settingsRepo = SettingsRepository(this)
        val btManager = BluetoothDiscoveryManager(this)

        setContent {
            var activeTab by remember { mutableStateOf("Dashboard") }
            var settings by remember { mutableStateOf(settingsRepo.load()) }
            var devices by remember { mutableStateOf<List<DiscoveredDevice>>(emptyList()) }
            var trustedDevices by remember { mutableStateOf(trustStore.getTrustedDevices()) }
            var manualIp by remember { mutableStateOf("") }
            var qrInput by remember { mutableStateOf("") }
            var inviteInput by remember { mutableStateOf("") }
            var activeInviteCode by remember { mutableStateOf(PairingManager.generateInvitationCode()) }
            var qrBitmap by remember { mutableStateOf<Bitmap?>(null) }
            var statusMessage by remember { mutableStateOf("Ready — 100% offline LAN mode (no cloud)") }
            var settingsName by remember { mutableStateOf(settings.deviceName) }
            var settingsPort by remember { mutableStateOf(settings.signalingPort.toString()) }
            val btStatus = remember { btManager.getStatus() }
            val localIps = remember { getLocalIpv4Addresses() }

            fun regenerateQr() {
                val tokenBytes = ByteArray(16).also { SecureRandom().nextBytes(it) }
                val token = Base64.getUrlEncoder().withoutPadding().encodeToString(tokenBytes)
                val exp = (System.currentTimeMillis() / 1000L) + settings.pairingTimeoutSeconds
                val hosts = localIps.ifEmpty { listOf("127.0.0.1") }.joinToString(",")
                val uri = "universalcast://pair?v=1" +
                    "&id=${URLEncoder.encode(trustStore.deviceId, "UTF-8")}" +
                    "&name=${URLEncoder.encode(settings.deviceName, "UTF-8")}" +
                    "&hosts=${URLEncoder.encode(hosts, "UTF-8")}" +
                    "&port=${settings.signalingPort}" +
                    "&tok=$token&exp=$exp&fp=${trustStore.fingerprintHex}"
                qrBitmap = QrBitmapGenerator.render(uri, 420)
                statusMessage = "Generated fresh single-use QR code (${settings.pairingTimeoutSeconds}s expiry)"
            }

            DisposableEffect(Unit) {
                val mgr = LanDiscoveryManager(this@MainActivity, trustStore.deviceId) { updated ->
                    devices = updated
                }
                discoveryManager = mgr
                mgr.startDiscovery()
                regenerateQr()
                onDispose { mgr.stopDiscovery() }
            }

            MaterialTheme(
                colorScheme = darkColorScheme(
                    primary = Color(0xFF38BDF8),
                    background = Color(0xFF0F172A),
                    surface = Color(0xFF1E293B)
                )
            ) {
                Scaffold(
                    containerColor = Color(0xFF0F172A),
                    bottomBar = {
                        NavigationBar(containerColor = Color(0xFF0B1120)) {
                            listOf("Dashboard", "Cast", "Receive", "Settings").forEach { tab ->
                                NavigationBarItem(
                                    selected = activeTab == tab,
                                    onClick = { activeTab = tab },
                                    icon = {},
                                    label = { Text(tab) }
                                )
                            }
                        }
                    }
                ) { padding ->
                    LazyColumn(
                        modifier = Modifier.fillMaxSize().padding(padding).padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(12.dp)
                    ) {
                        item {
                            Text("UniversalCast", style = MaterialTheme.typography.headlineMedium, fontWeight = FontWeight.Bold, color = Color.White)
                            Text("${settings.deviceName} · FP: ${trustStore.fingerprintPreview} · Offline LAN", color = Color(0xFF94A3B8), fontSize = 12.sp)
                            Spacer(modifier = Modifier.height(4.dp))
                            Text(statusMessage, color = Color(0xFF38BDF8), fontSize = 13.sp)
                        }

                        when (activeTab) {
                            "Dashboard" -> {
                                item {
                                    Card(modifier = Modifier.fillMaxWidth()) {
                                        Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                            Text("Quick Actions", fontWeight = FontWeight.SemiBold, color = Color.White)
                                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Button(onClick = { activeTab = "Cast" }) { Text("Cast My Screen") }
                                                OutlinedButton(onClick = { activeTab = "Receive" }) { Text("Receive a Screen") }
                                            }
                                            Text(btStatus.message, style = MaterialTheme.typography.bodySmall, color = Color(0xFFCBD5E1))
                                            Text("Local IP(s): ${if (localIps.isEmpty()) "None detected" else localIps.joinToString(", ")}", fontSize = 12.sp, color = Color(0xFF4ADE80))
                                        }
                                    }
                                }
                                item {
                                    Text("Discovered Local Devices (${devices.size})", fontWeight = FontWeight.SemiBold, color = Color.White)
                                }
                                items(devices, key = { it.deviceId }) { dev ->
                                    Card(modifier = Modifier.fillMaxWidth()) {
                                        Column(modifier = Modifier.padding(14.dp)) {
                                            Text(dev.displayName, fontWeight = FontWeight.Bold, color = Color.White)
                                            Text("${dev.platform} · ${dev.primaryHost}:${dev.signalingPort}", color = Color(0xFF94A3B8), fontSize = 12.sp)
                                        }
                                    }
                                }
                            }

                            "Cast" -> {
                                item {
                                    Card(modifier = Modifier.fillMaxWidth()) {
                                        Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                                            Text("Manual IP / Invitation / QR", fontWeight = FontWeight.SemiBold, color = Color.White)
                                            OutlinedTextField(
                                                value = manualIp, onValueChange = { manualIp = it },
                                                label = { Text("IP:Port (e.g. 192.168.1.42:48210)") },
                                                modifier = Modifier.fillMaxWidth(), singleLine = true
                                            )
                                            OutlinedTextField(
                                                value = inviteInput, onValueChange = { inviteInput = it },
                                                label = { Text("Invitation Code (optional, XXXX-XXXX)") },
                                                modifier = Modifier.fillMaxWidth(), singleLine = true
                                            )
                                            OutlinedTextField(
                                                value = qrInput, onValueChange = { qrInput = it },
                                                label = { Text("Paste QR Pairing URI (optional)") },
                                                modifier = Modifier.fillMaxWidth(), singleLine = true
                                            )
                                            Button(onClick = {
                                                if (qrInput.isNotBlank()) {
                                                    when (val res = PairingManager.parseQrUri(qrInput)) {
                                                        is ValidationResult.Ok -> statusMessage = "Valid QR for ${res.value.displayName} (${res.value.port})"
                                                        is ValidationResult.Err -> statusMessage = res.message
                                                    }
                                                } else if (inviteInput.isNotBlank() && !PairingManager.isValidInviteFormat(inviteInput)) {
                                                    statusMessage = "Invalid invitation code format (expected XXXX-XXXX)."
                                                } else {
                                                    when (val res = PairingManager.parseManualEndpoint(manualIp)) {
                                                        is ValidationResult.Ok -> statusMessage = "Ready to pair with ${res.value.first}:${res.value.second}"
                                                        is ValidationResult.Err -> statusMessage = res.message
                                                    }
                                                }
                                            }) {
                                                Text("Validate & Connect")
                                            }
                                        }
                                    }
                                }
                            }

                            "Receive" -> {
                                item {
                                    Card(modifier = Modifier.fillMaxWidth()) {
                                        Column(
                                            modifier = Modifier.fillMaxWidth().padding(16.dp),
                                            horizontalAlignment = Alignment.CenterHorizontally,
                                            verticalArrangement = Arrangement.spacedBy(10.dp)
                                        ) {
                                            Text("Temporary QR Code (${settings.pairingTimeoutSeconds}s)", fontWeight = FontWeight.SemiBold, color = Color.White)
                                            qrBitmap?.let { bmp ->
                                                Box(modifier = Modifier.background(Color.White, RoundedCornerShape(8.dp)).padding(8.dp)) {
                                                    Image(bitmap = bmp.asImageBitmap(), contentDescription = "Pairing QR", modifier = Modifier.size(210.dp))
                                                }
                                            }
                                            Button(onClick = { regenerateQr() }) { Text("Regenerate QR") }
                                            HorizontalDivider()
                                            Text("Invitation Code", color = Color(0xFF94A3B8), fontSize = 12.sp)
                                            Text(activeInviteCode, fontFamily = FontFamily.Monospace, fontSize = 28.sp, fontWeight = FontWeight.Bold, color = Color(0xFF38BDF8))
                                            OutlinedButton(onClick = { activeInviteCode = PairingManager.generateInvitationCode() }) { Text("Regenerate Code") }
                                        }
                                    }
                                }
                            }

                            "Settings" -> {
                                item {
                                    Card(modifier = Modifier.fillMaxWidth()) {
                                        Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                                            Text("Preferences (Offline Local Storage)", fontWeight = FontWeight.SemiBold, color = Color.White)
                                            OutlinedTextField(value = settingsName, onValueChange = { settingsName = it }, label = { Text("Device Name") }, modifier = Modifier.fillMaxWidth(), singleLine = true)
                                            OutlinedTextField(value = settingsPort, onValueChange = { settingsPort = it }, label = { Text("Signaling Port") }, modifier = Modifier.fillMaxWidth(), singleLine = true)
                                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Button(onClick = {
                                                    val parsedPort = settingsPort.toIntOrNull() ?: -1
                                                    val next = settings.copy(deviceName = settingsName, signalingPort = parsedPort)
                                                    val saved = settingsRepo.save(next)
                                                    statusMessage = if (saved.isSuccess) {
                                                        settings = next
                                                        "Settings saved locally."
                                                    } else saved.exceptionOrNull()?.message ?: "Invalid settings."
                                                }) { Text("Save") }
                                                OutlinedButton(onClick = {
                                                    val def = settingsRepo.restoreSafeDefaults()
                                                    settings = def
                                                    settingsName = def.deviceName
                                                    settingsPort = def.signalingPort.toString()
                                                    statusMessage = "Safe defaults restored."
                                                }) { Text("Defaults") }
                                            }
                                        }
                                    }
                                }
                                item { Text("Trusted Devices (${trustedDevices.size})", fontWeight = FontWeight.SemiBold, color = Color.White) }
                                items(trustedDevices, key = { it.deviceId }) { td: TrustedDevice ->
                                    Card(modifier = Modifier.fillMaxWidth()) {
                                        Row(modifier = Modifier.fillMaxWidth().padding(12.dp), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                                            Column {
                                                Text(td.displayName, fontWeight = FontWeight.Bold, color = Color.White)
                                                Text(td.fingerprintHex.take(16), fontFamily = FontFamily.Monospace, fontSize = 11.sp, color = Color(0xFF64748B))
                                            }
                                            OutlinedButton(onClick = {
                                                trustStore.revokeTrustedDevice(td.deviceId)
                                                trustedDevices = trustStore.getTrustedDevices()
                                                statusMessage = "Revoked trust for ${td.displayName}"
                                            }) { Text("Revoke") }
                                        }
                                    }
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

    private fun getLocalIpv4Addresses(): List<String> = try {
        NetworkInterface.getNetworkInterfaces().toList()
            .filter { it.isUp && !it.isLoopback }
            .flatMap { it.inetAddresses.toList() }
            .filterIsInstance<Inet4Address>()
            .mapNotNull { it.hostAddress }
            .filterNot { it.startsWith("169.254.") }
    } catch (_: Exception) {
        emptyList()
    }
}
