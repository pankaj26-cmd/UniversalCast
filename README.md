# UniversalCast

> Free, open-source, offline-first screen mirroring for **Windows 10/11** and **Android** over a reachable local IP network.

**License:** MIT | **Cost target:** ₹0 additional software/service spending | **No accounts · No cloud · No ads · No watermarks**

## Quick Links

- [Original Requirements](UniversalCast_Project_Requirements.txt)
- [Original Requirements README](UniversalCast%20README.md)
- [How to Use (Super Simple Guide)](docs/HOW_TO_USE.md)
- [Interactive v0.4.0 Simulated Preview](docs/preview/universalcast_live_simulator.html)
- [Installation Guide (Windows & Android)](docs/INSTALL.md)
- [Architecture Overview](docs/ARCHITECTURE.md)
- [Shared Wire Protocol (Windows ↔ Android)](docs/PROTOCOL.md)
- [Test Matrix & Evidence Tracker](docs/TEST_MATRIX.md)
- [Third-Party Notices & Codec Licensing](NOTICE.md)

## What's Included

### Windows (`windows/`)
- **`UniversalCast.Core`** (.NET 10) — Shared domain library:
  - Device identity (ECDSA P-256 keypair, SHA-256 fingerprint)
  - Automatic LAN discovery (UDP beacon + mDNS-ready service records, deduplication, staleness pruning, offline/isolated diagnostics)
  - Pairing engine: 2-minute single-use QR URI generator/parser, Crockford Base32 invitation codes with SHA-256 hashing & rate limiting (5 fails → 60s lockout), strict manual IP validator
  - Local WebSocket signaling server & client (`/ws/v1`) with nonce replay protection, explicit receiver approval gate, trusted-device revocation, malformed/oversized message rejection
  - Local SQLite persistence (`Microsoft.Data.Sqlite`) for settings & trusted devices (validated ranges, safe default reset preserving security)
  - Streaming abstractions (`IScreenCaptureSource`, `IBluetoothDiscoveryProvider`, `StreamConfig`, `SessionStats`, bounded connection recovery)
  - `SafeLogger` (redacts pairing codes, nonces, tokens, signatures) & structured `ErrorCatalog`
- **`UniversalCast.Platform.Windows`** — Windows adapter layer for local network enumeration, Bluetooth capability checks, and Windows Graphics Capture source enumeration/capability probes.
- **`UniversalCast.Desktop`** — Responsive **Avalonia UI** desktop app (Dashboard, Cast My Screen, Receive a Screen, QR Display, Invitation Code, Manual IP, Bluetooth Discovery, Receiver Approve/Reject Dialog, Active Session Controls & Stats, Settings & Trusted Devices, Diagnostics).
- **`UniversalCast.Core.Tests`** — Automated **xUnit** unit & integration test suite (including live loopback WebSocket signaling tests).

### Android (`android/`)
- Complete **Kotlin + Jetpack Compose (Material 3)** project targeting API 29–36:
  - `LanDiscoveryManager` (`NsdManager` for `_universalcast._tcp.`)
  - `BluetoothDiscoveryManager` (capability & permission checks, peer metadata exchange)
  - `PairingManager` (QR payload validation/expiry, invitation code formatting, manual IP validation)
  - `TrustStore` & `SettingsRepository` (local persistence & revocation)
  - `LocalSignalingClient` (OkHttp WebSocket implementing `PROTOCOL.md`)
  - `ScreenCaptureService` (`MediaProjection` foreground service flow)
  - Responsive Compose screens matching Windows UX
  - JUnit tests (`PairingManagerTest.kt`)

## Build & Run

### Windows (.NET 10 SDK)

```powershell
dotnet build UniversalCast.sln
dotnet test UniversalCast.sln
dotnet run --project windows/UniversalCast.Desktop/UniversalCast.Desktop.csproj
```

Publish a standalone Windows package (US-19):

```powershell
dotnet publish windows/UniversalCast.Desktop/UniversalCast.Desktop.csproj -c Release -r win-x64 --self-contained true -o publish/win-x64
```

### Android (JDK 17+ & Android SDK)

```powershell
cd android
# Set JAVA_HOME to your JDK 17+ install and ANDROID_HOME to your Android SDK
gradle assembleDebug
gradle testDebugUnitTest
```

## Security Model (US-15)

- **Explicit consent:** Unknown peers always require receiver approval before any stream starts.
- **No permanent secrets in QR/codes:** QR payloads and invitation codes expire after 120 seconds and are single-use.
- **Replay protection:** Signaling enforces a bounded nonce replay cache and rate limits failed invitation-code attempts.
- **Trusted-device revocation:** Removing a trusted device immediately invalidates trust and forces fresh pairing.
- **Safe logs:** Pairing codes, nonces, tokens, signatures, and screen frame bytes are never logged.

## Honest Implementation Status

This repository provides a working **Windows MVP foundation + desktop UI + automated tests** and the **Android Kotlin/Compose project scaffold** implementing the shared protocol and UX flows. Full hardware-accelerated WebRTC video/audio encoding (Windows Graphics Capture → DTLS-SRTP ↔ Android MediaProjection/MediaCodec), live paired Bluetooth RFCOMM/BLE transport testing, signed installers, and 60-minute soak benchmarks require physical Windows and Android test devices on a LAN (see [docs/TEST_MATRIX.md](docs/TEST_MATRIX.md)).
