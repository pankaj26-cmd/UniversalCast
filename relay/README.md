# UniversalCast Free Any-Network Browser Relay

> © 2026 Pankaj (`pankaj26-cmd`) · MIT License · Zero dependencies · Works on **any network** (4G/5G/Wi-Fi/different cities)

## Why This Is Needed
Phones on mobile data (Jio/Airtel CGNAT) or behind a home Wi-Fi router have **private IP addresses** that cannot be reached directly from a browser on a different network. Running this tiny free relay lets your phone push frames **outbound** so **any browser anywhere** can open your link and watch live — plus download the latest Windows `.exe` and Android `.apk`.

## Quick Deploy Options (₹0 Free Tier)

### Option A — Run on Your Own PC + Free Cloudflare Tunnel (Fastest!)
```powershell
cd relay
node server.mjs
```
In a second terminal:
```powershell
cloudflared tunnel --url http://localhost:8080
```
Copy the `https://xxxx.trycloudflare.com` URL Cloudflare prints!

### Option B — Deploy Free on Railway / Render / Fly.io
- Root directory: `relay/`
- Build command: *(none — zero dependencies!)*
- Start command: `node server.mjs`
- Health check path: `/health`

## How to Use in UniversalCast Android
1. Open **Settings** → **Public Share URL (optional https:// tunnel)**.
2. Paste your relay URL (e.g. `https://your-relay.up.railway.app` or `https://xxxx.trycloudflare.com`) and tap **Save**.
3. Open **Cast** tab → tap **Start Browser Cast**.
4. Share the generated **`https://<your-relay>/watch?t=<TOKEN>`** link on WhatsApp/Telegram — anyone on **any network** can watch live AND download the PC `.exe` / Android `.apk` right from that page!
