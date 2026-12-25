# UniversalCast

> Free, offline-first, cross-platform screen mirroring for Windows and Android.

**Status:** Proposed | **Version:** 1.0 | **Cost target:** ₹0 additional software/service spending

## Overview

UniversalCast enables authorized screen sharing over a reachable local network. Devices can discover and pair using Wi-Fi/LAN discovery, Bluetooth assistance, QR codes, temporary invitation codes, or a manual IP address. Internet, accounts, subscriptions, ads and cloud services are not required for core casting.

## Quick navigation

- [Scope and limitations](#scope-and-limitations)
- [Technology and architecture](#technology-and-architecture)
- [User workflow](#user-workflow)
- [User stories and acceptance criteria](#user-stories-and-acceptance-criteria)
- [MVP definition of done](#mvp-definition-of-done)
- [Test matrix](#test-matrix)
- [Implementation order](#implementation-order)
- [Team handoff](#team-handoff)

## Scope and limitations

The initial release targets Windows 10/11 and supported Android devices in four directions: Android → Windows, Windows → Android, Android → Android, and Windows → Windows. A reachable local IP network is required for screen video. Bluetooth is for discovery/pairing, not high-resolution streaming. QR and invitation codes are pairing methods, not network transports. DRM-protected content and some audio sources may be unavailable due to operating-system restrictions.

## Zero-cost commitment

Use free development tools, appropriately licensed dependencies, local signaling and direct installation packages. ₹0 is an **additional software/service cost target**, assuming existing devices and network. Hardware, electricity, developer time, optional signing, and app-store publishing are not included. Review codec licensing and third-party redistribution requirements before release.

## Technology and architecture

| Layer | Proposed implementation |
|---|---|
| Windows UI | C# / .NET / Avalonia UI |
| Android UI | Kotlin / Jetpack Compose |
| Capture | Windows Graphics Capture / Android MediaProjection |
| Media | WebRTC, Opus, H.264 where supported and appropriately licensed |
| Discovery | mDNS/DNS-SD, manual IP |
| Pairing | Authenticated local signaling, QR/invitation codes, Bluetooth APIs |
| Storage | SQLite or platform preferences |
| Testing | xUnit, JUnit, Android UI tests, device testing |

## User workflow

1. Install and open UniversalCast on both devices.
2. Select **Cast My Screen** or **Receive a Screen**.
3. Discover or identify the peer using LAN, Bluetooth-assisted discovery, QR, invitation code, or IP.
4. Approve and authenticate the connection.
5. Grant OS screen-capture permission on the sender.
6. Stream encrypted media over the reachable local IP network.
7. Stop or disconnect from either device; release resources.

## User stories and acceptance criteria

### US-01 - OPEN APP AND VIEW DASHBOARD [P0, MVP]

**User story:** As a user, I want a simple home screen so I can start casting or receiving immediately.

**Development instructions:** Responsive Windows/Android dashboard; Cast My Screen, Receive a Screen, available devices, settings, device name, network/Bluetooth state.

**Acceptance criteria:**

- App installs and launches on documented supported devices without login or internet.
- Both primary actions and Settings are visible and usable.
- Device identity and connectivity status are accurate.
- Layout works on phone, tablet and desktop reference sizes without clipped controls.
- Missing permissions produce actionable messages rather than crashes.

### US-02 - AUTOMATIC LAN DISCOVERY [P0, MVP]

**User story:** As a user, I want compatible local devices to appear automatically.

**Development instructions:** mDNS/DNS-SD advertisement, discovery, refresh, deduplication, availability changes, manual IP fallback.

**Acceptance criteria:**

- Two running instances on a discoverable LAN find one another without internet.
- List shows correct name, platform and availability; no duplicate entries.
- Refresh updates list; unavailable devices disappear or show offline.
- On isolated networks, app explains discovery/reachability failure.
- Discovery never authorizes casting by itself.

### US-03 - BLUETOOTH DISCOVERY AND PAIRING [P0, MVP]

**User story:** As a user, I want to find and pair nearby compatible devices using Bluetooth.

**Development instructions:** Platform Bluetooth permission and capability checks; discover UniversalCast peers; pairing approval; secure exchange of local connection details.

**Acceptance criteria:**

- Supported nearby devices appear when Bluetooth and permissions are enabled.
- Disabled/denied/unsupported Bluetooth gives clear guidance.
- Rejected pairing does not establish trust; approved pairing stores trust securely.
- Bluetooth disconnect is handled without crashing.
- If no suitable IP network exists, app explains that video cannot begin.
- Bluetooth pairing does not grant screen-capture permission.

### US-04 - QR PAIRING [P0, MVP]

**User story:** As a user, I want to scan a QR code to initiate secure pairing.

**Development instructions:** Receiver displays temporary QR, sender scans via camera, validates nonce/session, requests approval; default expiration 2 minutes.

**Acceptance criteria:**

- Valid, unexpired QR starts pairing with a reachable receiver, without internet.
- Invalid, expired and consumed QR codes are rejected with clear messages.
- Receiver can regenerate code and approve/reject request.
- QR never contains permanent reusable credentials.
- Scanning alone does not start capture or bypass OS permissions.

### US-05 - INVITATION CODE PAIRING [P0, MVP]

**User story:** As a user, I want to type a temporary code to pair without a camera.

**Development instructions:** Securely generated short-lived code; entry field; local receiver lookup; rate limiting; authenticated pairing protocol; receiver approval.

**Acceptance criteria:**

- Valid code with a reachable receiver starts pairing without internet.
- Invalid, expired and used codes are rejected; repeated guesses are limited.
- Receiver approval is required for unknown devices.
- App explains when the code is valid but the receiver cannot be located.
- Codes are not treated as permanent passwords or logged in plaintext.

### US-06 - MANUAL IP CONNECTION [P0, MVP]

**User story:** As a user, I want to connect by IP if discovery fails.

**Development instructions:** Show local addresses; IP input, validation, reachability check, authenticated handshake, cancel and retry.

**Acceptance criteria:**

- Valid reachable compatible address reaches pairing flow without internet.
- Invalid format and unreachable endpoint show different clear errors.
- Wrong authentication blocks connection.
- Cancel stops the attempt without freezing the UI.

### US-07 - ANDROID TO WINDOWS CASTING [P0, MVP]

**User story:** As an Android user, I want my permitted phone screen shown on Windows.

**Development instructions:** MediaProjection permission/capture, encode, WebRTC sender, Windows decoder/player, orientation handling, stop.

**Acceptance criteria:**

- With authorization and OS permission, live Android screen appears on Windows.
- UI changes and portrait/landscape rotation render correctly with aspect ratio.
- Denied/revoked capture permission prevents or stops streaming.
- Stop ends transmission and releases capture resources.
- OS-protected content is not bypassed; casting works offline on LAN.

### US-08 - WINDOWS TO ANDROID CASTING [P0, MVP]

**User story:** As a Windows user, I want to view my desktop on an Android phone/tablet.

**Development instructions:** Windows Graphics Capture source picker, encoder/WebRTC sender, Android decoder/player, fit/fullscreen, disconnect.

**Acceptance criteria:**

- Authorized selected display/window is shown live on Android.
- Receiver rotation and full-screen preserve aspect ratio.
- Unsupported/denied capture shows an explanation.
- Either device can stop and all resources are cleaned up.
- Works without internet on a reachable LAN.

### US-09 - SAME-PLATFORM CASTING [P0, MVP]

**User story:** As a user, I want Android-to-Android and Windows-to-Windows mirroring.

**Development instructions:** Reuse capture, receiver, signaling and pairing modules for both same-platform directions.

**Acceptance criteria:**

- Android->Android and Windows->Windows streams display live content.
- Each endpoint can act as sender or receiver and switch roles between sessions.
- Authorization and encryption apply identically.
- Either endpoint can end the session cleanly, offline.

### US-10 - LOW-LATENCY VIDEO [P0, MVP]

**User story:** As a user, I want clear, smooth screen video that adapts to my network.

**Development instructions:** WebRTC video, configurable 720p/1080p and FPS, adaptive bitrate, hardware acceleration where available, stats.

**Acceptance criteria:**

- Baseline 720p at 30 FPS passes on documented reference devices.
- 1080p/30 FPS is available and tested on capable hardware; optional 60 FPS is capability-gated.
- Quality adapts when bandwidth drops; unsupported modes are disabled.
- Target glass-to-glass latency is under 200 ms on suitable test LAN, measured and reported rather than assumed.
- Stream maintains aspect ratio; actual FPS/resolution are visible.

### US-11 - AUDIO SHARING [P1, MVP ENHANCEMENT]

**User story:** As a user, I want permitted audio to play on the receiver.

**Development instructions:** OS-supported system/microphone capture, Opus, synchronization, mute and volume.

**Acceptance criteria:**

- Supported authorized audio plays on receiver and remains synchronized within documented tolerance.
- Mute/unmute and volume controls work without stopping video.
- Unsupported or protected audio is explained, not bypassed.
- Audio stops when the session ends; works offline.

### US-12 - SESSION CONTROLS [P0, MVP]

**User story:** As a user, I want to control and end my casting session.

**Development instructions:** Start, Stop, screen/window selection, resolution/FPS/quality, audio toggle, fullscreen/fit, disconnect.

**Acceptance criteria:**

- Start requires pairing and applicable capture permission.
- Stop/disconnect works from either endpoint and releases resources.
- Supported settings take effect or explain why a restart/reconnect is needed.
- Unsupported controls are visibly disabled; aspect ratio is maintained.

### US-13 - FULL OFFLINE OPERATION [P0, MVP]

**User story:** As a user, I want to cast on a LAN even with no internet service.

**Development instructions:** Local discovery, local signaling, direct local media, local authentication/settings, no cloud calls required.

**Acceptance criteria:**

- With router WAN unplugged but LAN active, discovery, pairing and casting work.
- Losing only internet does not stop an active LAN session.
- No account, external API, online license check or cloud relay is mandatory.
- Media stays within the local network.

### US-14 - CONNECTION RECOVERY [P1, MVP ENHANCEMENT]

**User story:** As a user, I want interruptions handled safely and understandably.

**Development instructions:** Detect loss, reconnect state, bounded retries, secure renegotiation, manual retry, cleanup.

**Acceptance criteria:**

- Network loss shows Reconnecting; user can cancel.
- Restored connectivity resumes only when authentication and OS permissions permit.
- Failed retries show an actionable message and manual retry option.
- App does not crash or leave abandoned capture/stream processes.

### US-15 - PRIVACY AND SECURITY [P0, MVP]

**User story:** As a user, I want only approved devices to see my screen.

**Development instructions:** Receiver consent, authenticated signaling, DTLS-SRTP, trusted-device management/revocation, replay protection, visible capture indicator, secure logs.

**Acceptance criteria:**

- Unknown peers require approval and rejected peers receive no stream.
- Network media is encrypted and signaling authenticated.
- Revoked trust requires new pairing; expired credentials cannot be replayed.
- Active casting is visible; ending session stops capture and transport.
- No screen contents or pairing secrets are uploaded or logged.
- Malformed/unauthenticated local requests cannot start a session.

### US-16 - SAVE SETTINGS [P1, MVP ENHANCEMENT]

**User story:** As a user, I want my preferences remembered locally.

**Development instructions:** Device name, preferred pairing method, video/audio defaults, trusted devices, timeout, safe reset.

**Acceptance criteria:**

- Valid changes persist after app restart without internet.
- Invalid values are rejected; unsupported features are marked unavailable.
- Restore defaults works without silently weakening security.
- Removing a trusted device requires fresh approval next time.

### US-17 - MULTIPLE RECEIVERS [P2, FUTURE]

**User story:** As a user, I want one sender to stream to multiple devices.

**Development instructions:** Independent authorized receiver sessions, bandwidth/CPU monitoring, per-receiver disconnect.

**Acceptance criteria:**

- On suitable hardware, at least two approved receivers display the stream.
- Disconnecting one does not interrupt the other.
- Sender can stop all; unauthorized peers cannot join.
- Quality adapts or limitations are explained; no internet required.

### US-18 - REMOTE CONTROL [P3, FUTURE]

**User story:** As a user, I want to request control of a supported sending device.

**Development instructions:** Separate explicit permission, OS-permitted mouse/keyboard/touch input, revoke, visible indicator.

**Acceptance criteria:**

- No input control occurs before separate approval.
- Supported input works only on permitted platforms.
- Revoke/disconnect immediately blocks further input.
- Unsupported OS capabilities show a clear limitation.

### US-19 - FREE INSTALLATION AND DISTRIBUTION [P0, MVP]

**User story:** As a user, I want to install and use the app without payment.

**Development instructions:** Direct APK and Windows package, install docs, open-source repo/license, dependency notices.

**Acceptance criteria:**

- Both packages install and launch on documented supported devices.
- Core functions require no account, subscription, ads, watermark or paid API.
- Direct distribution works without app-store publication.
- License notices, third-party obligations and setup steps are documented.

### US-20 - ERRORS AND DIAGNOSTICS [P1, MVP ENHANCEMENT]

**User story:** As a user, I want understandable failures and useful performance details.

**Development instructions:** Contextual errors for discovery, permissions, pairing, reachability, stream; retry; local logs and metrics.

**Acceptance criteria:**

- Invalid/expired codes, denied permission, offline receiver and Bluetooth-disabled cases show distinct helpful messages.
- Retry/cancel controls work where appropriate.
- Session details show actual FPS, resolution, bitrate and duration when available.
- Expected failures do not crash app; logs omit screen data and secrets.

## MVP definition of done

- Windows and Android installers available with installation instructions.
- All P0 stories (US-01 through US-10, US-12, US-13, US-15 and US-19) pass documented functional tests on reference devices.
- All four MVP casting directions work without internet over suitable LAN.
- LAN discovery, Bluetooth-assisted pairing, QR, invitation code and manual IP paths are verified on supported hardware.
- All sessions require authorization and encrypted media; permissions respected.
- 720p/30 FPS baseline passes; 1080p/30 FPS and <200 ms latency are measured against supported-device targets.
- 60-minute continuous streaming stability test passes with no unacceptable resource growth.
- No mandatory software/service charges; dependency license review complete.
- P1 enhancements (audio, recovery, settings, diagnostics) should be completed before declaring a feature-complete release; they are not blockers for the earliest video-only MVP.
- P2/P3 features are explicitly NOT MVP blockers.

## Test matrix

- **Devices:** Windows 10/11 desktops/laptops, Android phones/tablets across documented supported OS versions.
- **Directions:** Android->Windows, Windows->Android, Android->Android, Windows->Windows.
- **Pairing:** LAN, Bluetooth-assisted, QR valid/invalid/expired/used, invitation valid/invalid/expired/guessed, manual IP.
- **Network:** 2.4 GHz, 5 GHz, Ethernet/Wi-Fi, router without WAN, client isolation, packet loss, disconnect/reconnect.
- **Security:** rejected request, revoked trust, capture denial, malformed signaling, replayed code, unauthorized receiver.
- **Quality:** 720p/30, 1080p/30 where supported, rotation, audio if enabled, CPU/memory, battery, 60-minute soak.

## Implementation order

1. Repo, UI shell, LAN discovery and manual IP.
2. Secure signaling/consent/trusted devices, QR and invitation pairing.
3. Bluetooth-assisted discovery/pairing.
4. WebRTC prototype and Android->Windows screen video.
5. Windows->Android and same-platform video.
6. Controls, offline validation, quality tuning and security testing.
7. Audio, recovery, settings, diagnostics.
8. Packaging, installation docs, regression and release.
9. Later: multi-receiver, Wi-Fi Direct, additional OS support, remote control.

## Team handoff

For every story, implement the described behavior, write unit/integration/manual test cases from each acceptance bullet, record platform-specific restrictions, and attach actual test evidence. Do not mark a story complete based only on a UI mockup or an untested assumption.

## Current project status

This README describes **planned requirements**, not implemented or tested functionality. Update this section as milestones are delivered.
