namespace UniversalCast.Core.Web;

/// <summary>
/// Self-contained, offline-first HTML5 screen sender page served at GET / and GET /cast.
/// Lets anyone WITHOUT installing UniversalCast cast their browser screen directly into
/// Windows or Android using Web Crypto API (ECDSA P-256 + ECDH P-256 + AES-256-GCM),
/// with two-way voice mic (FlagVoiceAudio=4) and live chat (chat_message).
/// </summary>
public static class BrowserCastPage
{
    public const string Html = """
<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="UTF-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>UniversalCast — Browser Screen Cast</title>
  <style>
    * { box-sizing: border-box; margin: 0; padding: 0; }
    body {
      font-family: system-ui, -apple-system, Segoe UI, Roboto, sans-serif;
      background: radial-gradient(circle at 15% 15%, rgba(99,102,241,0.36), transparent 48%),
                  radial-gradient(circle at 85% 85%, rgba(13,148,136,0.34), transparent 48%),
                  #0d0b22;
      color: #f8fafc;
      min-height: 100vh;
      display: flex;
      align-items: center;
      justify-content: center;
      padding: 18px;
    }
    .card {
      width: 100%;
      max-width: 540px;
      background: rgba(25, 21, 64, 0.90);
      border: 1px solid rgba(129, 140, 248, 0.35);
      border-radius: 22px;
      padding: 24px;
      box-shadow: 0 24px 60px rgba(0, 0, 0, 0.45);
    }
    .hdr { display: flex; align-items: center; gap: 12px; margin-bottom: 16px; }
    .logo { width: 46px; height: 46px; border-radius: 14px; overflow: hidden; flex-shrink: 0; }
    h1 { font-size: 20px; font-weight: 800; }
    .sub { font-size: 13px; color: #cbd5e1; margin-top: 2px; }
    label { display: block; font-size: 12px; color: #cbd5e1; margin: 12px 0 5px; font-weight: 600; }
    input, select {
      width: 100%;
      padding: 10px 13px;
      border-radius: 12px;
      border: 1px solid rgba(148, 163, 184, 0.35);
      background: rgba(10, 15, 28, 0.65);
      color: #f8fafc;
      font-size: 14px;
      outline: none;
    }
    input:focus, select:focus { border-color: #2dd4bf; }
    .row { display: flex; gap: 8px; margin-top: 12px; flex-wrap: wrap; }
    button {
      flex: 1;
      min-width: 110px;
      padding: 10px 14px;
      border-radius: 12px;
      border: 1px solid rgba(255,255,255,0.18);
      background: rgba(255,255,255,0.1);
      color: #f8fafc;
      font-size: 13px;
      font-weight: 700;
      cursor: pointer;
    }
    .btn-primary { background: linear-gradient(135deg, #4f46e5, #0d9488); border: none; color: #fff; }
    .btn-active { background: rgba(13, 148, 136, 0.42); border-color: #2dd4bf; color: #ccfbf1; }
    .btn-stop { background: #dc2626; border: none; color: #fff; }
    button:disabled { opacity: 0.45; cursor: not-allowed; }
    .status {
      margin-top: 12px;
      padding: 10px 13px;
      border-radius: 12px;
      background: rgba(15, 23, 42, 0.72);
      border: 1px solid rgba(148, 163, 184, 0.25);
      font-size: 13px;
      line-height: 1.45;
      color: #e2e8f0;
    }
    .chat-box {
      margin-top: 12px;
      padding: 10px;
      border-radius: 14px;
      background: rgba(10, 15, 28, 0.68);
      border: 1px solid rgba(99, 102, 241, 0.35);
      display: none;
    }
    .chat-box.open { display: block; }
    .chat-list {
      max-height: 150px;
      overflow-y: auto;
      display: flex;
      flex-direction: column;
      gap: 6px;
      margin-bottom: 8px;
    }
    .bubble {
      padding: 6px 9px;
      border-radius: 10px;
      font-size: 12px;
      background: rgba(30, 41, 59, 0.85);
      align-self: flex-start;
      max-width: 90%;
      word-break: break-word;
    }
    .bubble.mine { background: rgba(79, 70, 229, 0.42); align-self: flex-end; }
    .warn {
      margin-top: 12px;
      padding: 10px 12px;
      border-radius: 12px;
      background: rgba(120, 53, 15, 0.45);
      border: 1px solid rgba(251, 191, 36, 0.45);
      color: #fef3c7;
      font-size: 12px;
      line-height: 1.45;
      display: none;
    }
    video { width: 100%; border-radius: 12px; margin-top: 12px; background: #020617; max-height: 220px; display: none; }
    .foot { margin-top: 14px; font-size: 12px; color: #94a3b8; text-align: center; }
    code { color: #5eead4; font-family: ui-monospace, monospace; font-size: 11.5px; }
  </style>
</head>
<body>
  <div class="card">
    <div class="hdr">
      <div class="logo">
        <svg width="46" height="46" viewBox="0 0 100 100">
          <defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0%" stop-color="#312e81"/><stop offset="100%" stop-color="#0d9488"/></linearGradient></defs>
          <rect width="100" height="100" fill="url(#g)"/>
          <circle cx="28" cy="72" r="9" fill="#f8fafc"/>
          <path d="M28 50 A22 22 0 0 1 50 72" fill="none" stroke="#f8fafc" stroke-width="7" stroke-linecap="round"/>
          <path d="M28 30 A42 42 0 0 1 70 72" fill="none" stroke="#a5f3fc" stroke-width="7" stroke-linecap="round"/>
          <circle cx="72" cy="28" r="7" fill="#5eead4"/>
        </svg>
      </div>
      <div>
        <h1>UniversalCast Web Sender</h1>
        <div class="sub">Instant HD · Two-way Mic &amp; Chat · AES-256-GCM Encrypted</div>
      </div>
    </div>

    <label for="displayName">Your Name (shown on receiver)</label>
    <input id="displayName" placeholder="e.g. Friend's Laptop" value="Browser Sender" />

    <label for="inviteCode">Invite Code (optional if receiver approves popup)</label>
    <input id="inviteCode" placeholder="XXXX-XXXX" style="text-transform:uppercase;letter-spacing:2px;font-family:monospace;" />

    <label for="quality">Picture Quality</label>
    <select id="quality">
      <option value="native">Full Sharp Native Resolution (Best)</option>
      <option value="1280" selected>Instant Crisp HD (1280px wide)</option>
    </select>

    <div id="httpWarn" class="warn"></div>

    <div class="row">
      <button id="btnStart" class="btn-primary">Share My Screen</button>
      <button id="btnStop" class="btn-stop" disabled>Stop Casting</button>
    </div>
    <div class="row">
      <button id="btnMic" disabled>🔇 Mic Muted</button>
      <button id="btnChat" disabled>💬 Live Chat</button>
    </div>

    <video id="preview" autoplay muted playsinline></video>
    <div id="status" class="status">Ready. Click <strong>Share My Screen</strong> to connect to the receiver.</div>

    <div id="chatBox" class="chat-box">
      <div class="chat-list" id="chatList"></div>
      <form class="row" id="chatForm" style="margin-top:0;">
        <input id="chatInput" placeholder="Type a message..." maxlength="500" style="flex:1;" autocomplete="off" />
        <button type="submit" class="btn-primary" style="flex:0 0 auto;min-width:74px;">Send</button>
      </form>
    </div>

    <div class="row" style="margin-top:12px;">
      <a href="https://github.com/pankaj26-cmd/UniversalCast/releases/latest" target="_blank" rel="noopener noreferrer" style="flex:1;min-width:130px;padding:9px 12px;border-radius:10px;background:rgba(79,70,229,0.28);border:1px solid #6366f1;color:#e0e7ff;font-size:12px;font-weight:700;text-align:center;text-decoration:none;">Download PC (.exe) / Android (.apk)</a>
    </div>
    <div class="foot">Owner: <strong>Pankaj (@pankaj26-cmd)</strong> · © 2026 Pankaj (pankaj26-cmd) · UniversalCast · MIT Open Source · <a href="https://github.com/pankaj26-cmd/UniversalCast" target="_blank" rel="noopener noreferrer" style="color:#5eead4;">GitHub</a></div>
  </div>

  <script>
    const statusEl = document.getElementById('status');
    const warnEl = document.getElementById('httpWarn');
    const btnStart = document.getElementById('btnStart');
    const btnStop = document.getElementById('btnStop');
    const btnMic = document.getElementById('btnMic');
    const btnChat = document.getElementById('btnChat');
    const chatBox = document.getElementById('chatBox');
    const chatList = document.getElementById('chatList');
    const chatForm = document.getElementById('chatForm');
    const chatInput = document.getElementById('chatInput');
    const previewEl = document.getElementById('preview');
    const inviteEl = document.getElementById('inviteCode');
    const nameEl = document.getElementById('displayName');
    const qualityEl = document.getElementById('quality');

    const params = new URLSearchParams(location.search);
    if (params.get('code')) inviteEl.value = params.get('code').toUpperCase();

    function setStatus(msg) { statusEl.innerHTML = msg; }
    function addChat(from, text, mine) {
      const d = document.createElement('div');
      d.className = 'bubble' + (mine ? ' mine' : '');
      d.textContent = `${mine ? 'You' : from}: ${text}`;
      chatList.appendChild(d);
      chatList.scrollTop = chatList.scrollHeight;
    }

    const isSecure = window.isSecureContext || location.hostname === 'localhost' || location.hostname === '127.0.0.1';
    if (!navigator.mediaDevices || !navigator.mediaDevices.getDisplayMedia || !window.crypto || !window.crypto.subtle) {
      warnEl.style.display = 'block';
      warnEl.innerHTML = !isSecure
        ? '<strong>Browser notice:</strong> Screen capture &amp; mic require <code>https://</code> or <code>localhost</code>. Open via an HTTPS link or enable <code>chrome://flags/#unsafely-treat-insecure-origin-as-secure</code>.'
        : '<strong>Browser notice:</strong> This browser does not support screen capture (<code>getDisplayMedia</code>). Use desktop Chrome, Edge, or Firefox.';
    }

    function bufToB64(buf) {
      const b = new Uint8Array(buf);
      let s = '';
      for (let i = 0; i < b.length; i++) s += String.fromCharCode(b[i]);
      return btoa(s);
    }
    function b64ToBuf(b64) {
      const s = atob(b64);
      const out = new Uint8Array(s.length);
      for (let i = 0; i < s.length; i++) out[i] = s.charCodeAt(i);
      return out.buffer;
    }
    function hex(buf) {
      return [...new Uint8Array(buf)].map(x => x.toString(16).padStart(2, '0')).join('').toUpperCase();
    }
    function p1363ToDer(sigBuf) {
      const raw = new Uint8Array(sigBuf);
      const trim = arr => {
        let i = 0;
        while (i < arr.length - 1 && arr[i] === 0 && (arr[i + 1] & 0x80) === 0) i++;
        const sliced = arr.slice(i);
        if (sliced[0] & 0x80) { const p = new Uint8Array(sliced.length + 1); p[0] = 0; p.set(sliced, 1); return p; }
        return sliced;
      };
      const r = trim(raw.slice(0, 32));
      const s = trim(raw.slice(32, 64));
      const out = new Uint8Array(2 + 2 + r.length + 2 + s.length);
      out[0] = 0x30; out[1] = 2 + r.length + 2 + s.length;
      out[2] = 0x02; out[3] = r.length; out.set(r, 4);
      out[4 + r.length] = 0x02; out[5 + r.length] = s.length; out.set(s, 6 + r.length);
      return out.buffer;
    }

    let ws = null, stream = null, timer = null, aesKey = null, frameId = 0;
    let micOn = false, audioCtx = null, micStream = null, micProc = null, micSrc = null, nextPlayTime = 0;

    async function deriveSessionKey(localEcdhPriv, remoteSpkiB64, challenge) {
      const remoteKey = await crypto.subtle.importKey('spki', b64ToBuf(remoteSpkiB64), { name: 'ECDH', namedCurve: 'P-256' }, false, []);
      const shared = new Uint8Array(await crypto.subtle.deriveBits({ name: 'ECDH', public: remoteKey }, localEcdhPriv, 256));
      const enc = new TextEncoder();
      const prefix = enc.encode('universalcast-aes256gcm-v1');
      const ch = enc.encode(challenge);
      const combined = new Uint8Array(prefix.length + shared.length + ch.length);
      combined.set(prefix, 0); combined.set(shared, prefix.length); combined.set(ch, prefix.length + shared.length);
      const digest = await crypto.subtle.digest('SHA-256', combined);
      return crypto.subtle.importKey('raw', digest, { name: 'AES-GCM' }, false, ['encrypt', 'decrypt']);
    }

    async function sendEncrypted(bytes, width, height, flag) {
      if (!ws || ws.readyState !== 1 || !aesKey) return;
      frameId = (frameId + 1) >>> 0;
      const header = new Uint8Array(11);
      header[0] = 0x55; header[1] = 0x45;
      const dv = new DataView(header.buffer);
      dv.setUint32(2, frameId, true);
      dv.setUint16(6, Math.min(65535, width), true);
      dv.setUint16(8, Math.min(65535, height), true);
      header[10] = flag;
      const nonce = crypto.getRandomValues(new Uint8Array(12));
      const ctAndTag = new Uint8Array(await crypto.subtle.encrypt({ name: 'AES-GCM', iv: nonce, additionalData: header, tagLength: 128 }, aesKey, bytes));
      const ctLen = ctAndTag.length - 16;
      const packet = new Uint8Array(39 + ctLen);
      packet.set(header, 0);
      packet.set(nonce, 11);
      packet.set(ctAndTag.subarray(ctLen), 23);
      packet.set(ctAndTag.subarray(0, ctLen), 39);
      ws.send(packet.buffer);
    }

    async function decryptAndPlayAudio(buf) {
      if (!aesKey || buf.byteLength < 41) return;
      const u8 = new Uint8Array(buf);
      if (u8[0] !== 0x55 || u8[1] !== 0x45 || (u8[10] !== 3 && u8[10] !== 4)) return;
      try {
        const header = u8.subarray(0, 11);
        const nonce = u8.subarray(11, 23);
        const tag = u8.subarray(23, 39);
        const ct = u8.subarray(39);
        const combined = new Uint8Array(ct.length + tag.length);
        combined.set(ct, 0); combined.set(tag, ct.length);
        const plain = new Uint8Array(await crypto.subtle.decrypt({ name: 'AES-GCM', iv: nonce, additionalData: header, tagLength: 128 }, aesKey, combined));
        const AC = window.AudioContext || window.webkitAudioContext;
        if (!audioCtx && AC) audioCtx = new AC({ sampleRate: 16000 });
        if (!audioCtx) return;
        const samples = Math.floor(plain.length / 2);
        const ab = audioCtx.createBuffer(1, samples, 16000);
        const ch = ab.getChannelData(0);
        const dv = new DataView(plain.buffer, plain.byteOffset, samples * 2);
        for (let i = 0; i < samples; i++) ch[i] = dv.getInt16(i * 2, true) / 32768.0;
        const src = audioCtx.createBufferSource();
        src.buffer = ab; src.connect(audioCtx.destination);
        const now = audioCtx.currentTime;
        if (nextPlayTime < now || nextPlayTime > now + 0.35) nextPlayTime = now + 0.03;
        src.start(nextPlayTime); nextPlayTime += ab.duration;
      } catch {}
    }

    function sendMsg(type, payload) {
      if (!ws || ws.readyState !== 1) return;
      const nonce = bufToB64(crypto.getRandomValues(new Uint8Array(16)));
      ws.send(JSON.stringify({ v: 1, type, id: Math.random().toString(16).slice(2), ts: Date.now(), nonce, payload }));
    }

    function stopMic() {
      micOn = false;
      try { micProc?.disconnect(); } catch {}
      try { micSrc?.disconnect(); } catch {}
      try { micStream?.getTracks().forEach(t => t.stop()); } catch {}
      micProc = null; micSrc = null; micStream = null;
      btnMic.textContent = '🔇 Mic Muted';
      btnMic.classList.remove('btn-active');
    }

    btnMic.onclick = async () => {
      if (micOn) { stopMic(); return; }
      try {
        const AC = window.AudioContext || window.webkitAudioContext;
        if (!audioCtx && AC) audioCtx = new AC({ sampleRate: 16000 });
        if (audioCtx?.state === 'suspended') await audioCtx.resume();
        micStream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true } });
        micSrc = audioCtx.createMediaStreamSource(micStream);
        micProc = audioCtx.createScriptProcessor(2048, 1, 1);
        micProc.onaudioprocess = (ev) => {
          if (!micOn || !ws || ws.readyState !== 1) return;
          const inp = ev.inputBuffer.getChannelData(0);
          const ratio = audioCtx.sampleRate / 16000;
          const n = Math.floor(inp.length / ratio);
          const pcm = new Uint8Array(n * 2);
          const dv = new DataView(pcm.buffer);
          for (let i = 0; i < n; i++) {
            const s = Math.max(-1, Math.min(1, inp[Math.floor(i * ratio)] || 0));
            dv.setInt16(i * 2, s < 0 ? s * 32768 : s * 32767, true);
          }
          sendEncrypted(pcm, 16000, 1, 4); // FlagVoiceAudio = 4
        };
        micSrc.connect(micProc); micProc.connect(audioCtx.destination);
        micOn = true;
        btnMic.textContent = '🎤 Mic ON';
        btnMic.classList.add('btn-active');
      } catch (e) { setStatus('Mic error: ' + e.message); }
    };

    btnChat.onclick = () => chatBox.classList.toggle('open');
    chatForm.onsubmit = (e) => {
      e.preventDefault();
      const text = chatInput.value.trim();
      if (!text) return;
      const from = (nameEl.value || 'Browser Sender').trim();
      sendMsg('chat_message', { sender: from, role: 'sender', text, ts: Date.now() });
      addChat(from, text, true);
      chatInput.value = '';
    };

    async function stopAll(msg) {
      stopMic();
      if (timer) { clearInterval(timer); timer = null; }
      if (stream) { stream.getTracks().forEach(t => t.stop()); stream = null; }
      if (ws) { try { sendMsg('session_stop', { reason: 'Stopped by browser sender' }); ws.close(); } catch {} ws = null; }
      aesKey = null;
      previewEl.style.display = 'none';
      btnStart.disabled = false; btnStop.disabled = true; btnMic.disabled = true; btnChat.disabled = true;
      if (msg) setStatus(msg);
    }

    btnStop.onclick = () => stopAll('Stopped casting.');

    btnStart.onclick = async () => {
      if (!navigator.mediaDevices || !navigator.mediaDevices.getDisplayMedia || !window.crypto || !window.crypto.subtle) {
        setStatus('Cannot capture screen in this browser context. Open via <code>https://</code> or <code>localhost</code>.');
        return;
      }
      btnStart.disabled = true;
      try {
        setStatus('Pick the screen, window, or tab you want to share...');
        stream = await navigator.mediaDevices.getDisplayMedia({ video: { frameRate: { ideal: 18, max: 24 } }, audio: false });
        previewEl.srcObject = stream;
        previewEl.style.display = 'block';
        stream.getVideoTracks()[0].onended = () => stopAll('Screen share ended.');

        const idKeys = await crypto.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, true, ['sign', 'verify']);
        const spki = await crypto.subtle.exportKey('spki', idKeys.publicKey);
        const fpHex = hex(await crypto.subtle.digest('SHA-256', spki));
        const ecdhKeys = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits']);
        const ecdhPub = bufToB64(await crypto.subtle.exportKey('spki', ecdhKeys.publicKey));
        const deviceId = 'web-' + fpHex.slice(0, 12).toLowerCase();

        const wsProto = location.protocol === 'https:' ? 'wss:' : 'ws:';
        ws = new WebSocket(`${wsProto}//${location.host}/ws/v1`);
        ws.binaryType = 'arraybuffer';

        ws.onopen = () => {
          setStatus('Connected to receiver — waiting for approval...');
          sendMsg('hello', {
            deviceId,
            name: (nameEl.value || 'Browser Sender').trim(),
            platform: 'unknown',
            publicKeySpki: bufToB64(spki),
            fingerprint: fpHex,
            protocolVersion: 1
          });
        };

        ws.onmessage = async (ev) => {
          if (ev.data instanceof ArrayBuffer) { decryptAndPlayAudio(ev.data); return; }
          if (typeof ev.data !== 'string') return;
          const msg = JSON.parse(ev.data);
          if (msg.type === 'pair_challenge') {
            const challenge = msg.payload.challenge;
            if (msg.payload.ecdhPub) aesKey = await deriveSessionKey(ecdhKeys.privateKey, msg.payload.ecdhPub, challenge);
            const sigP1363 = await crypto.subtle.sign({ name: 'ECDSA', hash: 'SHA-256' }, idKeys.privateKey, new TextEncoder().encode(challenge));
            const code = inviteEl.value.trim();
            sendMsg('pair_request', {
              method: code ? 'InvitationCode' : 'Lan',
              signature: bufToB64(p1363ToDer(sigP1363)),
              inviteCode: code || null,
              qrToken: null,
              ecdhPub
            });
          } else if (msg.type === 'pair_decision') {
            if (!msg.payload.approved) { await stopAll('Receiver rejected: ' + (msg.payload.reason || 'Denied')); return; }
            setStatus('Approved! Starting live encrypted stream...');
            const track = stream.getVideoTracks()[0];
            const s = track.getSettings();
            sendMsg('session_start', { Width: s.width || 1280, Height: s.height || 720, TargetFps: 18, AudioEnabled: true, VideoCodec: 'JPEG-AESGCM' });
          } else if (msg.type === 'session_ready') {
            btnStop.disabled = false; btnMic.disabled = false; btnChat.disabled = false;
            const canvas = document.createElement('canvas');
            const ctx = canvas.getContext('2d');
            let sent = 0, busy = false;
            timer = setInterval(() => {
              if (busy || !previewEl.videoWidth || !ws || ws.readyState !== 1 || ws.bufferedAmount > 256 * 1024) return;
              busy = true;
              const maxW = qualityEl.value === '1280' ? 1280 : previewEl.videoWidth;
              const scale = Math.min(1, maxW / previewEl.videoWidth);
              canvas.width = Math.max(2, Math.round(previewEl.videoWidth * scale));
              canvas.height = Math.max(2, Math.round(previewEl.videoHeight * scale));
              ctx.drawImage(previewEl, 0, 0, canvas.width, canvas.height);
              canvas.toBlob(async (blob) => {
                try {
                  if (blob) {
                    await sendEncrypted(await blob.arrayBuffer(), canvas.width, canvas.height, 1);
                    sent++;
                    setStatus(`<strong>LIVE!</strong> Casting ${canvas.width}×${canvas.height} · Frame #${sent} (AES-256-GCM)`);
                  }
                } finally { busy = false; }
              }, 'image/jpeg', 0.78);
            }, 65);
          } else if (msg.type === 'chat_message') {
            if (msg.payload?.text) {
              addChat(msg.payload.sender || 'Receiver', msg.payload.text, false);
              chatBox.classList.add('open');
            }
          } else if (msg.type === 'error') {
            setStatus('Receiver message: ' + (msg.payload.message || msg.payload.title || 'Error'));
          } else if (msg.type === 'session_stop') {
            stopAll('Session stopped by receiver.');
          }
        };

        ws.onerror = () => stopAll('Could not connect to receiver WebSocket.');
        ws.onclose = () => { if (stream) stopAll('Disconnected from receiver.'); };
      } catch (err) {
        stopAll('Could not start cast: ' + err.message);
      }
    };
  </script>
</body>
</html>

""";
}