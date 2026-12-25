# UniversalCast Test Matrix & Evidence Tracker

Tracks acceptance criteria verification against [UniversalCast_Project_Requirements.txt](../UniversalCast_Project_Requirements.txt).

## Automated Tests (Run via `dotnet test UniversalCast.sln` — 28/28 Passing)

| Story | Area | Automated Coverage |
|---|---|---|
| US-02 | LAN Discovery | Deduplication by device ID, updates on re-announce, TTL staleness eviction, offline/no-LAN explanation |
| US-04 | QR Pairing | Valid URI generation/parse, 2-min expiry rejection, single-use replay rejection, malformed URI rejection, no permanent secrets |
| US-05 | Invitation Code Pairing | Crockford Base32 format, SHA-256 verification, expiry rejection, single-use enforcement, 5-attempt rate limit & lockout, secret redaction in logs |
| US-06 | Manual IP Connection | Valid IPv4/IPv6 + port parsing, invalid format vs unreachable error distinction, cancel support |
| US-10 | Encrypted WebRTC Media | `FramePacketCodec` chunking & reassembly, bounded stale-frame eviction, live loopback `SIPSorcery` DTLS 1.2 + SCTP frame streaming over `LocalSignalingServer` |
| US-13 | Offline Operation | Full loopback discovery + signaling + pairing + WebRTC + SQLite persistence with zero external/internet calls |
| US-15 | Privacy & Security | ECDSA P-256 signing/verification, nonce replay rejection, malformed JSON / unsupported version / oversized frame rejection, unauthenticated `session_start` block, trusted-device persistence & revocation |
| US-16 | Save Settings | SQLite persistence across restarts, invalid value rejection, safe defaults reset preserving security settings |
| US-20 | Errors & Diagnostics | Distinct error codes for invalid/expired code, denied permission, offline receiver, Bluetooth disabled, plus `SafeLogger` secret redaction |

## Manual Hardware Verification Matrix (Requires Physical Devices)

| Direction / Scenario | Network | Status | Notes |
|---|---|---|---|
| Android → Windows live screen video | 5 GHz Wi-Fi / LAN | Pending hardware | Requires JDK + Android APK + physical phone |
| Windows → Android live screen video | 5 GHz Wi-Fi / LAN | Pending hardware | Requires WGC WebRTC bridge + physical phone |
| Android → Android live screen video | 5 GHz Wi-Fi / LAN | Pending hardware | Requires two Android devices |
| Windows → Windows live screen video | Ethernet / Wi-Fi | Pending hardware | Requires two Windows PCs or VM |
| Router WAN unplugged (LAN only) | Offline LAN | Pending hardware | Core protocol verified offline via loopback |
| Client-isolated Wi-Fi guest network | Isolated AP | Pending hardware | Error guidance implemented |
| Bluetooth-assisted discovery & pairing | BLE / RFCOMM | Pending hardware | Requires two BT-capable devices |
| 720p/30 FPS baseline & 1080p/30 FPS | 5 GHz / Ethernet | Pending hardware | Measure & record actual glass-to-glass latency (<200 ms target) |
| 60-minute continuous soak test | LAN | Pending hardware | Monitor memory, CPU, battery, frame drops |
