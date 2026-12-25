# UniversalCast Architecture

## Design Principles

1. **Offline-first:** All discovery, signaling, authentication, settings, and media stay strictly on the local IP network. No accounts, cloud relays, or external APIs.
2. **Security by default:** Explicit receiver consent, per-device ECDSA P-256 identity keys, expiring single-use QR/invitation tokens, replay protection, rate limiting, and DTLS-SRTP media encryption.
3. **Zero additional cost:** MIT-licensed codebase using free toolchains (.NET 10, Avalonia UI, Kotlin, Jetpack Compose) and royalty-free/OS codecs.
4. **Shared wire protocol:** Windows and Android share [PROTOCOL.md](PROTOCOL.md) so all four casting directions (Android↔Windows, Android↔Android, Windows↔Windows) use the same state machine.

## Component Map

```text
┌─────────────────────────────────────────────────────────────────────────┐
│                         UniversalCast Endpoint                          │
├─────────────────────────────────────────────────────────────────────────┤
│  UI Layer                                                               │
│  • Windows: Avalonia UI (MVVM)   • Android: Jetpack Compose (Material3) │
├─────────────────────────────────────────────────────────────────────────┤
│  Pairing & Discovery                                                    │
│  • mDNS/DNS-SD (_universalcast._tcp.) + UDP LAN beacon + Manual IP      │
│  • QR Code (2-min single-use URI)  • Invitation Code (rate-limited)     │
│  • Bluetooth-assisted peer discovery & signed network detail exchange   │
├─────────────────────────────────────────────────────────────────────────┤
│  Security & Persistence                                                 │
│  • DeviceIdentity (ECDSA P-256, SHA-256 fingerprint)                    │
│  • PairingService (consent gate, nonce replay cache, rate limiter)      │
│  • TrustedDeviceStore & LocalSettingsStore (SQLite / platform prefs)    │
│  • SafeLogger (secret & frame redaction)                                │
├─────────────────────────────────────────────────────────────────────────┤
│  Signaling & Media                                                      │
│  • Local WebSocket signaling server/client (/ws/v1)                     │
│  • WebRTC session layer (DTLS-SRTP, adaptive bitrate, stats)            │
│  • Capture: Windows Graphics Capture / Android MediaProjection          │
│  • Audio: OS-supported capture → Opus (mute/volume)                     │
└─────────────────────────────────────────────────────────────────────────┘
```

## Repository Structure

- `windows/UniversalCast.Core/` — Platform-agnostic .NET 10 domain library (discovery, pairing, crypto, WebSocket signaling, SQLite settings, session orchestration, diagnostics).
- `windows/UniversalCast.Platform.Windows/` — Windows 10/11 integrations (network adapter diagnostics, Windows Graphics Capture source enumeration/capability check, Bluetooth adapter capability check).
- `windows/UniversalCast.Desktop/` — Avalonia UI desktop application implementing US-01 through US-16 & US-20 UX flows (Dashboard, Cast My Screen, Receive a Screen, QR & Invitation Code pairing, Manual IP, Approval prompt, Active Session controls/stats, Settings & Trusted Devices, Diagnostics).
- `windows/UniversalCast.Core.Tests/` — xUnit test suite verifying acceptance criteria with real loopback WebSocket signaling, SQLite persistence, crypto signatures, expiration, replay rejection, and rate limiting.
- `android/` — Complete Kotlin + Jetpack Compose Android project mirroring the same protocol and flows (`MainActivity`, `LanDiscoveryManager`, `BluetoothDiscoveryManager`, `PairingManager`, `TrustStore`, `LocalSignalingClient`, `ScreenCaptureService`, Compose screens, JUnit tests).

## Milestone Status (Honest Tracking)

| Milestone | Status |
|---|---|
| 1. Repo, architecture, UI shells, LAN discovery, Manual IP | In progress (Windows + Android scaffolded) |
| 2. Local signaling, consent, trusted devices, QR & invite pairing, SQLite settings | In progress (core + unit/integration tests) |
| 3. Bluetooth-assisted discovery/pairing | Capability/permission flow & exchange model implemented; requires real paired hardware testing |
| 4. Hardware WebRTC video (Android↔Windows, same-platform) | Session & SDP/ICE signaling pipeline implemented; hardware media codec bridge next |
| 5. Audio sharing (Opus) | Config/controls wired; OS capture pipeline next |
| 6. Direct installers, device matrix, 60-min soak | Pending physical Windows + Android test devices |
