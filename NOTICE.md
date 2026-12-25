# Third-Party Notices & Codec Licensing

UniversalCast targets **INR 0 additional software/service cost** using open-source components and platform-provided APIs. Before distributing signed binaries or installers, review the obligations below.

## Windows Dependencies (.NET 10 / NuGet)

| Package | License | Purpose |
|---|---|---|
| Avalonia UI (`Avalonia`, `Avalonia.Desktop`, `Avalonia.Themes.Fluent`) | MIT | Cross-platform desktop UI shell |
| CommunityToolkit.Mvvm | MIT | MVVM helpers and observable commands |
| Microsoft.Data.Sqlite | MIT | Local offline settings and trusted-device persistence |
| QRCoder | MIT | Local offline QR code matrix generation |
| SIPSorcery | BSD-3-Clause | Pure C# WebRTC (DTLS 1.2 + SCTP/SRTP, ICE, SDP) |
| Concentus (transitive via SIPSorcery) | BSD-3-Clause | Royalty-free Opus audio codec |
| BouncyCastle.Cryptography (transitive via SIPSorcery) | MIT | DTLS cryptographic primitives |
| xUnit / Microsoft.NET.Test.Sdk | Apache-2.0 / MIT | Automated unit & integration tests |

*Optional future native acceleration:*
| Package | License | Notes |
|---|---|---|
| SharpDX / Vortice.Windows / Windows.Graphics.Capture | MIT / OS API | GPU-accelerated Windows 10/11 window capture |

## Android Dependencies (Gradle / Maven)

| Library | License | Purpose |
|---|---|---|
| AndroidX Core / Lifecycle / Activity Compose | Apache-2.0 | Android platform lifecycle |
| Jetpack Compose Material 3 | Apache-2.0 | Declarative mobile/tablet UI |
| Kotlin Coroutines | Apache-2.0 | Async networking and discovery |
| ZXing Core / CameraX (planned scanner integration) | Apache-2.0 | Local offline QR encoding & scanning |
| OkHttp (WebSocket client) | Apache-2.0 | Local WebSocket signaling |
| JUnit 4 | EPL-1.0 | Unit testing |

## Codec & Patent Redistribution Notice

- **VP8 / VP9 / AV1:** Royalty-free WebRTC video codecs; prefer VP8/VP9 when hardware H.264 licensing is uncertain.
- **H.264:** May carry patent pool obligations depending on redistribution volume and platform encoder usage (using OS-provided encoders such as Android `MediaCodec` or Windows Media Foundation is distinct from bundling a software H.264 encoder). Review before shipping public installers.
- **Opus:** Royalty-free open audio codec (BSD-3-Clause).
- **No Cloud / No Paid APIs:** UniversalCast requires zero external STUN/TURN servers, accounts, telemetry endpoints, or license verification servers.
