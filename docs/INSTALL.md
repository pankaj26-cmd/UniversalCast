# UniversalCast Installation Guide (US-19)

UniversalCast is **100% free and open-source (MIT)**. No account, app store, subscription, or internet service is required.

## Windows 10 / 11

### Option A: Run standalone build (no .NET install required)
1. Copy the contents of `publish/win-x64/` (or download the release zip).
2. Run `UniversalCast.Desktop.exe`.
3. When prompted by **Windows Defender Firewall**, allow access on **Private networks** so LAN discovery (UDP `48211`), local signaling (TCP `48210`), and encrypted WebRTC media (UDP ephemeral ports) can communicate on your Wi-Fi/Ethernet.

### Option B: Build from source (.NET 10 SDK)
```powershell
dotnet build UniversalCast.slnx
dotnet test UniversalCast.slnx
dotnet run --project windows/UniversalCast.Desktop/UniversalCast.Desktop.csproj
```

Publish a self-contained single folder package:
```powershell
dotnet publish windows/UniversalCast.Desktop/UniversalCast.Desktop.csproj -c Release -r win-x64 --self-contained true -o publish/win-x64
```

## Android (Android 10+ / API 29+)

1. Build the APK from `android/`:
   ```powershell
   gradle assembleDebug
   ```
   Output: `android/app/build/outputs/apk/debug/app-debug.apk`
2. Transfer `app-debug.apk` to your Android phone/tablet (USB or local LAN) and enable **Install unknown apps** for your file manager.
3. Launch **UniversalCast** — no login or internet required.
4. Optional permissions:
   - **Nearby Devices / Bluetooth** — only needed for Bluetooth-assisted discovery (video still uses local Wi-Fi/LAN).
   - **Screen capture prompt (`MediaProjection`)** — only requested when you tap Cast My Screen.
   - **Camera** — only needed for scanning a receiver's QR code.

## Network Checklist (Offline LAN)

- Connect both devices to the **same Wi-Fi or Ethernet LAN**.
- Internet (WAN) is **not** required.
- Guest/public Wi-Fi with **AP / client isolation** blocks device-to-device traffic — switch to a private router or use a local hotspot.
