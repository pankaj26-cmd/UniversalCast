# How to Use UniversalCast (Super Simple Guide!)

> Think of **UniversalCast** like a **magic wireless cable**!
> It lets you show your **phone screen on your computer**, OR your **computer screen on your phone** — **for free**, with **no ads**, **no login**, and **no cloud spying**.

---

## 1. Before You Start (Only 2 Things!)

1. **Install the app** on both devices:
   - **Windows PC / Laptop:** Open `UniversalCast-v0.6.0-win-x64.exe`
   - **Android Phone:** Install `UniversalCast-v0.6.0-android-release.apk`
   *(If Windows asks "Allow UniversalCast on your network?", click **Allow**! That's like opening the front door so your phone can say hello.)*
2. **Connect both to the same Wi-Fi** (like your home Wi-Fi or a phone hotspot).
   - *(Want to connect from a **different** Wi-Fi or far away? Jump to Section 7!)*

When you open the app, you will see the **Cast Pulse** logo animation for about **2 seconds** — then you are ready!

---

## 2. Show Your Phone Screen on Your Computer (Most Popular!)

### On your **Computer (Windows)**:
1. Click **Receive a Screen** on the left side.
2. You will see a **black-and-white square picture (QR Code)** and a **short code** like `PVW8-TMVW`.

### On your **Phone (Android)**:
1. Tap **Scan QR Code** (or **Cast My Screen** → **Scan Receiver QR with Camera**).
2. Point your phone camera at the square QR code on the computer.
   *(Tip: If the room is dark, turn on the **Flash** button inside the scanner!)*
3. If your phone asks *"Start recording or casting?"*, tap **Start now** / **Allow**.

### Back on your **Computer**:
1. A popup box called **Incoming Pairing Request** will appear.
2. Check that the name matches your phone, then click:
   - **Approve & Trust** *(best choice — remembers your phone next time!)*
   - or **Approve Once** *(only for this one time)*
   - or **Reject** *(say NO if you don't know that device)*

**Boom! Your phone screen is now on your computer!**

- Want it **BIG**? Click **Full Screen (F11)** (or **double-click** the video).
- Press **Esc** on your keyboard (or click **Exit Full Screen (Esc)**) to make it small again.
- Video looks stretched or cut off? Click **Fit / Fill**.
- Finished? Click **Stop** (or **Stop Receiver**).

---

## 3. Show Your Computer Screen on Your Phone

1. On your **Phone**, tap **Receive a Screen**. It shows a **QR code** and a **short code**.
2. On your **Computer**, click **Cast My Screen**:
   - **Easy way:** On the **Dashboard**, find your phone under **Discovered Local Devices** and click **Cast**.
   - **Code way:** Type the phone's 8-letter code into **Invitation Code**, then click **Connect & Cast Screen**.
3. On your **Phone**, tap **Approve & Trust** (or **Once**).

**Done! Your computer screen is now on your phone!**
- Double-tap the phone screen (or tap **Full**) to go full screen.
- Tap **Stop** when you are done.

---

## 4. What If the Camera Can't Scan the QR Code?

No problem! You have **2 backup ways**:

- **Way A — Short Code (like a secret password):**
  1. Look at the **8-letter code** on the receiver screen (example: `PVW8-TMVW`).
  2. Type that code into the **Invitation Code** box on the sender device.
  3. Click **Connect & Cast Screen**.
  *(Note: Each code works only **1 time** and expires after **2 minutes** so strangers can't sneak in!)*
- **Way B — House Number (Manual IP):**
  1. Look at the numbers shown on the receiver (example: `10.62.173.64:48210`).
  2. Type those exact numbers into the **Manual IP** box on the sender.
  3. Connect and tap **Approve**!

---

## 5. Change How the App Looks (3 Cool Themes!)

1. Go to **Settings & Trust**.
2. Under **Appearance — Choose UI Theme**, pick any style you like:
   - **Spatial Glass** — Dark blue & teal glowing look (modern default).
   - **Daylight Crisp (Light)** — Bright white clean look (great in sunny rooms!).
   - **Stage Focus** — Deep black screen (best for watching movies or videos).

It changes **instantly** — no need to close or restart the app!

---

## 6. Extra Cool Buttons in Settings

Go to **Settings & Trust** to turn these ON or OFF anytime:

| Setting | What it does in simple words |
|---|---|
| **Preserve full native sender resolution** | Keeps your phone picture **super sharp** on a big monitor instead of blurry! (Leave this **ON**.) |
| **Allow receiver to Play/Pause media & adjust volume** | Lets the viewer press **⏮ Back / ⏯ Play-Pause / ⏭ Next / 🔉- / 🔊+ / 🔇 Mute** to control songs, videos, and sound volume on the sender! |
| **Allow receiver to browse & open/play any file** | Lets the viewer click **📁 Sender Files** to look through folders on the sender device and **open or play** any video, song, photo, or document right on the sender! *(Keep **OFF** unless you trust the viewer!)* |
| **Allow receiver to control mouse/keyboard** | Lets the viewer tap or click to control the sender's device. *(Keep **OFF** unless you really want someone controlling your PC!)* |
| **Trusted Devices → Revoke** | Forgot or lent a device? Click **Revoke** so it must ask permission again next time. |

> **Remember:** Always click **Save Settings** (Windows) or **Save** (Android) after changing switches!

---

## 7. Share a Link (Friend Does NOT Have the App!)

1. Open **Receive a Screen** on your Windows PC or Android phone.
2. Under **Shareable Browser Link**, click **Copy Share Link** (Windows) or **Share Link** (Android — sends straight to WhatsApp/Telegram/SMS!).
3. Your friend opens the link in **Chrome, Edge, or Firefox** on their computer and clicks **Share My Screen**.
4. You click **Approve & Trust** (or **Approve Once**) on your screen — **done!**

> **Important tip:** On plain `http://` Wi-Fi links, Chrome/Edge sometimes blocks screen sharing unless it is `https://`. To share over the internet across *any* Wi-Fi with zero warnings, paste your free HTTPS tunnel URL (like Cloudflare Tunnel) into **Public Shareable Browser Link URL** in Settings!

---

## 8. Connect Many Devices or Use Different Wi-Fi (Hub & Relay)

Normally, both devices just need the **same Wi-Fi**. If you want more:

- **Hub Server Mode** *(party / classroom mode)*:
  1. Turn **ON** `Enable Hub Server Mode` in **Settings & Trust** and click **Save Settings**.
  2. Now **anyone who connects** to your server can join the room and cast or watch screens!
- **Different Wi-Fi / Far Away** *(Any-Network Relay)*:
  1. Paste your relay server address (starting with `ws://` or `wss://`) into **Any-Network Relay Server URL**.
  2. Click **Save Settings**.

---

## 9. How to Update the App

1. Open **Settings & Trust**.
2. Click **Check for Updates**.
3. If a newer version is ready, click **Download Update**.
   - UniversalCast downloads and updates **right inside the app** (it will **not** kick you out to a browser!).

---

## 10. When Something Goes Wrong (Quick Fixes!)

- **"I can't find my phone/PC!"**
  - Make sure both are on the **same Wi-Fi** (not one on mobile data and one on Wi-Fi).
  - Click **Refresh LAN**.
  - Check that **Windows Firewall** allowed UniversalCast.
- **"The QR code or code stopped working!"**
  - Codes expire after **2 minutes** for safety. Click **Regenerate QR** or **Regenerate Code** to get a fresh one.
- **"The screen froze or disconnected!"**
  - Click **Reconnect** / **Reconnect Last** — no need to type everything again!
- **"Someone wants me to send them logs to fix a bug."**
  - Open **Diagnostics** → click **Open Logs Folder**.
  - Don't worry! Your secret codes, tokens, and screen pictures are **automatically hidden** (`[REDACTED]`) before saving.

---

## 11. Need the Links?

- **Project Home (GitHub):** https://github.com/pankaj26-cmd/UniversalCast
- **Latest Downloads (Releases):** https://github.com/pankaj26-cmd/UniversalCast/releases/latest
- **Try the Fake Interactive Demo:** [docs/preview/universalcast_live_simulator.html](preview/universalcast_live_simulator.html)

*(This app is 100% free and open source under the MIT License.)*
