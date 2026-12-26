# UniversalCast Optional Self-Hosted Signaling / Relay Server

> © 2026 Pankaj (`pankaj26-cmd`) · MIT License · Zero dependencies · **100% Optional**

## Notice (v2.0.0)
**Railway has been removed** from UniversalCast in `v2.0.0`. The app now uses:
- **Direct WebRTC Peer-to-Peer** (`DTLS-SRTP`) with free public STUN (`stun:stun.l.google.com:19302`)
- **Free Vercel Hobby static + serverless signaling** (`web/` deployed at `https://universalcast-p2p.vercel.app`)
- **Local SQLite** for chat history, transfer history, settings, and trusted devices

You only need `relay/server.mjs` if you want to **self-host** your own local/LAN or Docker relay behind a free Cloudflare Tunnel for strict symmetric/corporate NATs.

## Optional Self-Host (₹0 on Your Own PC)
```powershell
cd relay
node server.mjs
```
Optional free tunnel (no paid hosting):
```powershell
cloudflared tunnel --url http://localhost:8080
```
Paste your `https://xxxx.trycloudflare.com` URL into **Settings → Public Share URL** in UniversalCast.
