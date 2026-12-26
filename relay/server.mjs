// Zero-dependency UniversalCast Any-Network Browser Relay Server
// © 2026 Pankaj (pankaj26-cmd) · MIT License
// Supports:
//   - Instant WebSocket live video (/ws/watch) with zero proxy buffering
//   - MJPEG HTTP fallback (/stream.mjpeg) for Smart TVs & legacy browsers
//   - Two-way live voice mic audio ("UA" binary frames: [0x55, 0x41, role, ...PCM16LE@16kHz])
//   - Two-way live chat & quality control JSON text messages
import http from 'node:http';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const PORT = Number(process.env.PORT || 8080);
const __dirname = path.dirname(fileURLToPath(import.meta.url));
const REPO_URL = 'https://github.com/pankaj26-cmd/UniversalCast';
const LATEST_RELEASE_URL = `${REPO_URL}/releases/latest`;
const WS_GUID = '258EAFA5-E914-47DA-95CA-C5AB0DC85B11';
const MAX_CHAT_HISTORY = 50;

const watchHtmlPath = path.join(__dirname, 'browser_watch.html');
const watchHtml = fs.existsSync(watchHtmlPath)
  ? fs.readFileSync(watchHtmlPath, 'utf8')
  : '<html><body><h1>UniversalCast Relay</h1></body></html>';

const mjpegViewers = new Map(); // roomId -> Set<ServerResponse>
const wsViewers = new Map();    // roomId -> Set<net.Socket>
const wsPublishers = new Map(); // roomId -> Set<net.Socket>
const bridgePairs = new Map();  // code -> { receiver: net.Socket|null, sender: net.Socket|null, ts: number }
const lastFrames = new Map();   // roomId -> Buffer
const chatHistory = new Map();  // roomId -> Array<object>
const commEnabled = new Map();  // roomId -> boolean
const activeRooms = new Map();  // roomId -> timestamp
const bugReports = [];          // latest 50 owner-reviewable bug reports (with screenshots)
const MAX_BUG_REPORTS = 50;

function sanitizeRoom(urlObj) {
  const raw = urlObj.searchParams.get('room') || urlObj.searchParams.get('t') || '';
  return raw.toUpperCase().replace(/[^A-Z0-9_-]/g, '').slice(0, 32);
}

function encodeWsFrame(opcode, payloadBuf) {
  const len = payloadBuf.length;
  let header;
  if (len < 126) {
    header = Buffer.allocUnsafe(2);
    header[0] = 0x80 | opcode;
    header[1] = len;
  } else if (len < 65536) {
    header = Buffer.allocUnsafe(4);
    header[0] = 0x80 | opcode;
    header[1] = 126;
    header.writeUInt16BE(len, 2);
  } else {
    header = Buffer.allocUnsafe(10);
    header[0] = 0x80 | opcode;
    header[1] = 127;
    header.writeBigUInt64BE(BigInt(len), 2);
  }
  return Buffer.concat([header, payloadBuf]);
}

function safeWrite(sock, set, packet, maxQueueBytes = 0) {
  if (sock.destroyed || !sock.writable) {
    if (set) set.delete(sock);
    return false;
  }
  if (maxQueueBytes > 0 && sock.writableLength > maxQueueBytes) return false;
  try {
    sock.write(packet);
    return true;
  } catch {
    if (set) set.delete(sock);
    return false;
  }
}

function broadcastJson(room, obj, excludeSock = null) {
  const textBuf = Buffer.from(JSON.stringify(obj), 'utf8');
  const packet = encodeWsFrame(0x1, textBuf);
  const vset = wsViewers.get(room);
  if (vset) {
    for (const sock of vset) {
      if (sock !== excludeSock) safeWrite(sock, vset, packet, 512 * 1024);
    }
  }
  const pset = wsPublishers.get(room);
  if (pset) {
    for (const sock of pset) {
      if (sock !== excludeSock) safeWrite(sock, pset, packet, 512 * 1024);
    }
  }
}

function broadcastFrame(room, jpegBuf) {
  lastFrames.set(room, jpegBuf);
  activeRooms.set(room, Date.now());

  // 1. WebSocket viewers (zero proxy buffering, lowest latency globally)
  const wset = wsViewers.get(room);
  if (wset && wset.size > 0) {
    const wsPacket = encodeWsFrame(0x2, jpegBuf);
    for (const sock of wset) {
      // Allow crisp HD frames (up to ~120 KB) through cleanly while still dropping stale backlog
      safeWrite(sock, wset, wsPacket, 384 * 1024);
    }
  }

  // 2. MJPEG HTTP viewers (universal fallback for Smart TVs & legacy browsers)
  const mset = mjpegViewers.get(room);
  if (mset && mset.size > 0) {
    const hdr = Buffer.from(`--ucframe\r\nContent-Type: image/jpeg\r\nContent-Length: ${jpegBuf.length}\r\n\r\n`, 'ascii');
    const tail = Buffer.from('\r\n', 'ascii');
    for (const res of mset) {
      if (res.writableEnded || res.destroyed) { mset.delete(res); continue; }
      try {
        res.write(hdr);
        res.write(jpegBuf);
        res.write(tail);
      } catch {
        mset.delete(res);
      }
    }
  }
}

function broadcastVoice(room, voiceBuf, senderSock, fromPublisher) {
  // Always gate relay voice if sender explicitly disabled comm
  if (commEnabled.get(room) === false) return;
  const packet = encodeWsFrame(0x2, voiceBuf);

  if (fromPublisher) {
    // Publisher voice -> all viewers
    const vset = wsViewers.get(room);
    if (vset) {
      for (const sock of vset) {
        if (sock !== senderSock) safeWrite(sock, vset, packet, 64 * 1024);
      }
    }
  } else {
    // Viewer voice -> publisher(s) + other viewers
    const pset = wsPublishers.get(room);
    if (pset) {
      for (const sock of pset) {
        if (sock !== senderSock) safeWrite(sock, pset, packet, 64 * 1024);
      }
    }
    const vset = wsViewers.get(room);
    if (vset) {
      for (const sock of vset) {
        if (sock !== senderSock) safeWrite(sock, vset, packet, 64 * 1024);
      }
    }
  }
}

function sendViewerCount(room) {
  const count = wsViewers.get(room)?.size || 0;
  broadcastJson(room, { type: 'viewer_count', count });
}

function handleTextMessage(room, rawText, socket, isPublisher) {
  let msg;
  try { msg = JSON.parse(rawText); } catch { return; }
  if (!msg || typeof msg !== 'object') return;
  activeRooms.set(room, Date.now());

  if (msg.type === 'comm_state' && isPublisher) {
    const enabled = Boolean(msg.enabled);
    commEnabled.set(room, enabled);
    broadcastJson(room, { type: 'comm_state', enabled, senderName: String(msg.senderName || 'Sender').slice(0, 48) });
    return;
  }

  if (msg.type === 'quality' && !isPublisher) {
    const mode = ['ultra', 'hd', 'fast'].includes(msg.mode) ? msg.mode : 'hd';
    const packet = encodeWsFrame(0x1, Buffer.from(JSON.stringify({ type: 'quality', mode }), 'utf8'));
    const pset = wsPublishers.get(room);
    if (pset) {
      for (const ps of pset) safeWrite(ps, pset, packet, 128 * 1024);
    }
    return;
  }

  if (msg.type === 'chat') {
    if (commEnabled.get(room) === false) {
      try {
        socket.write(encodeWsFrame(0x1, Buffer.from(JSON.stringify({
          type: 'system',
          text: 'Mutual communication & chat is disabled by the sender (Settings → Allow Two-Way Voice & Chat).'
        }), 'utf8')));
      } catch {}
      return;
    }
    const text = String(msg.text || '').trim().slice(0, 500);
    if (!text) return;
    const chatObj = {
      type: 'chat',
      id: String(msg.id || crypto.randomUUID()),
      from: String(msg.from || (isPublisher ? 'Sender' : 'Viewer')).trim().slice(0, 40) || (isPublisher ? 'Sender' : 'Viewer'),
      role: isPublisher ? 'sender' : 'viewer',
      text,
      ts: Date.now()
    };
    let hist = chatHistory.get(room);
    if (!hist) { hist = []; chatHistory.set(room, hist); }
    hist.push(chatObj);
    if (hist.length > MAX_CHAT_HISTORY) hist.shift();
    broadcastJson(room, chatObj, socket);
    // Echo back normalized message so sender confirms delivery
    safeWrite(socket, isPublisher ? wsPublishers.get(room) : wsViewers.get(room), encodeWsFrame(0x1, Buffer.from(JSON.stringify({ ...chatObj, self: true }), 'utf8')));
    return;
  }

  if (msg.type === 'voice_note') {
    if (commEnabled.get(room) === false) return;
    const audioB64 = String(msg.audioBase64 || '');
    if (!audioB64 || audioB64.length > 600_000) return;
    const noteObj = {
      type: 'voice_note',
      id: String(msg.id || crypto.randomUUID()),
      from: String(msg.from || (isPublisher ? 'Sender' : 'Viewer')).trim().slice(0, 40) || (isPublisher ? 'Sender' : 'Viewer'),
      role: isPublisher ? 'sender' : 'viewer',
      audioBase64: audioB64,
      durationSec: Math.min(30, Math.max(1, Number(msg.durationSec || 1))),
      sampleRate: Number(msg.sampleRate || 16000),
      ts: Date.now()
    };
    let hist = chatHistory.get(room);
    if (!hist) { hist = []; chatHistory.set(room, hist); }
    hist.push(noteObj);
    if (hist.length > MAX_CHAT_HISTORY) hist.shift();
    broadcastJson(room, noteObj, socket);
    safeWrite(socket, isPublisher ? wsPublishers.get(room) : wsViewers.get(room), encodeWsFrame(0x1, Buffer.from(JSON.stringify({ ...noteObj, self: true }), 'utf8')));
  }
}

async function resolveLatestAsset(ext) {
  try {
    const r = await fetch('https://api.github.com/repos/pankaj26-cmd/UniversalCast/releases/latest', {
      headers: { 'User-Agent': 'UniversalCast-Relay/1.5', Accept: 'application/vnd.github+json' }
    });
    if (r.ok) {
      const json = await r.json();
      const asset = (json.assets || []).find(a => String(a.name || '').toLowerCase().endsWith(ext));
      if (asset?.browser_download_url) return asset.browser_download_url;
    }
  } catch {}
  return LATEST_RELEASE_URL;
}

const server = http.createServer(async (req, res) => {
  const urlObj = new URL(req.url || '/', `http://${req.headers.host || 'localhost'}`);
  const pathname = urlObj.pathname;

  if (pathname === '/favicon.ico') {
    res.writeHead(204);
    res.end();
    return;
  }

  if (pathname === '/health') {
    res.writeHead(200, { 'Content-Type': 'application/json', 'Access-Control-Allow-Origin': '*' });
    res.end(JSON.stringify({ ok: true, version: '1.7.0', rooms: activeRooms.size, bridges: bridgePairs.size, reports: bugReports.length, author: 'Pankaj (pankaj26-cmd)' }));
    return;
  }

  // CORS preflight for bug reports API
  if (req.method === 'OPTIONS' && pathname.startsWith('/api/')) {
    res.writeHead(204, {
      'Access-Control-Allow-Origin': '*',
      'Access-Control-Allow-Methods': 'GET, POST, OPTIONS',
      'Access-Control-Allow-Headers': 'Content-Type'
    });
    res.end();
    return;
  }

  // Submit in-app Bug Report (description + optional screenshot image)
  if (req.method === 'POST' && pathname === '/api/report') {
    let raw = '';
    let tooLarge = false;
    req.on('data', chunk => {
      raw += chunk.toString('utf8');
      if (raw.length > 5_000_000) { tooLarge = true; req.destroy(); }
    });
    req.on('end', () => {
      if (tooLarge) return;
      try {
        const body = JSON.parse(raw || '{}');
        const desc = String(body.description || '').trim().slice(0, 2000);
        if (!desc) {
          res.writeHead(400, { 'Content-Type': 'application/json', 'Access-Control-Allow-Origin': '*' });
          res.end(JSON.stringify({ ok: false, error: 'Please write a short description of the issue.' }));
          return;
        }
        const report = {
          id: crypto.randomUUID(),
          ts: Date.now(),
          appVersion: String(body.appVersion || 'unknown').slice(0, 24),
          platform: String(body.platform || 'unknown').slice(0, 24),
          deviceName: String(body.deviceName || 'Device').slice(0, 64),
          description: desc,
          mimeType: String(body.mimeType || 'image/png').slice(0, 40),
          screenshotBase64: String(body.screenshotBase64 || '').slice(0, 4_200_000)
        };
        bugReports.unshift(report);
        if (bugReports.length > MAX_BUG_REPORTS) bugReports.pop();
        res.writeHead(200, { 'Content-Type': 'application/json', 'Access-Control-Allow-Origin': '*' });
        res.end(JSON.stringify({ ok: true, id: report.id }));
      } catch {
        res.writeHead(400, { 'Content-Type': 'application/json', 'Access-Control-Allow-Origin': '*' });
        res.end(JSON.stringify({ ok: false, error: 'Invalid JSON report payload.' }));
      }
    });
    return;
  }

  // Owner popup counter & list (used by owner mode inside app + web inbox)
  if (req.method === 'GET' && pathname === '/api/reports') {
    const slim = urlObj.searchParams.get('slim') === '1';
    const items = bugReports.map(r => slim
      ? { id: r.id, ts: r.ts, appVersion: r.appVersion, platform: r.platform, deviceName: r.deviceName, description: r.description, hasScreenshot: Boolean(r.screenshotBase64) }
      : r);
    res.writeHead(200, { 'Content-Type': 'application/json', 'Access-Control-Allow-Origin': '*', 'Cache-Control': 'no-store' });
    res.end(JSON.stringify({ count: bugReports.length, items }));
    return;
  }

  if (req.method === 'GET' && pathname === '/owner/reports') {
    const escapeHtml = s => String(s || '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const cards = bugReports.length === 0
      ? '<p style="color:#94a3b8;">No bug reports yet. Reports submitted from Android/Windows appear here instantly.</p>'
      : bugReports.map(r => `
        <div style="background:#1e1b4b;border:1px solid #4338ca;border-radius:14px;padding:16px;margin-bottom:14px;">
          <div style="display:flex;justify-content:space-between;flex-wrap:wrap;gap:8px;font-size:12px;color:#5eead4;">
            <strong>${escapeHtml(r.platform)} · v${escapeHtml(r.appVersion)} · ${escapeHtml(r.deviceName)}</strong>
            <span>${new Date(r.ts).toLocaleString()}</span>
          </div>
          <p style="margin:10px 0;white-space:pre-wrap;color:#f8fafc;line-height:1.45;">${escapeHtml(r.description)}</p>
          ${r.screenshotBase64 ? `<img src="data:${escapeHtml(r.mimeType || 'image/png')};base64,${escapeHtml(r.screenshotBase64)}" style="max-width:100%;max-height:480px;border-radius:10px;border:1px solid #334155;" />` : '<div style="font-size:12px;color:#94a3b8;">(No screenshot attached)</div>'}
        </div>`).join('');
    const html = `<!DOCTYPE html><html><head><meta charset="utf-8"/><meta name="viewport" content="width=device-width,initial-scale=1"/><title>UniversalCast — Owner Bug Reports</title></head>
      <body style="font-family:system-ui,sans-serif;background:#0f172a;color:#f8fafc;margin:0;padding:20px;max-width:900px;margin-inline:auto;">
        <h1 style="margin:0 0 6px;">UniversalCast — Owner Bug Reports (${bugReports.length})</h1>
        <p style="color:#94a3b8;font-size:13px;margin:0 0 18px;">© 2026 Pankaj (pankaj26-cmd) · Refresh page anytime for new reports.</p>
        ${cards}
      </body></html>`;
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' });
    res.end(html);
    return;
  }

  if (pathname === '/download/windows') {
    const target = await resolveLatestAsset('.exe');
    res.writeHead(302, { Location: target, 'Cache-Control': 'no-store' });
    res.end();
    return;
  }

  if (pathname === '/download/android') {
    const target = await resolveLatestAsset('.apk');
    res.writeHead(302, { Location: target, 'Cache-Control': 'no-store' });
    res.end();
    return;
  }

  if (pathname === '/stream.mjpeg') {
    const room = sanitizeRoom(urlObj);
    if (!room) {
      res.writeHead(400, { 'Content-Type': 'text/plain' });
      res.end('Missing room/token parameter');
      return;
    }
    res.writeHead(200, {
      'Content-Type': 'multipart/x-mixed-replace; boundary=ucframe',
      'Cache-Control': 'no-cache, no-store, must-revalidate',
      'X-Accel-Buffering': 'no',
      Pragma: 'no-cache',
      Connection: 'close',
      'Access-Control-Allow-Origin': '*'
    });
    res.flushHeaders?.();
    if (!mjpegViewers.has(room)) mjpegViewers.set(room, new Set());
    mjpegViewers.get(room).add(res);

    const last = lastFrames.get(room);
    if (last) {
      res.write(Buffer.from(`--ucframe\r\nContent-Type: image/jpeg\r\nContent-Length: ${last.length}\r\n\r\n`, 'ascii'));
      res.write(last);
      res.write(Buffer.from('\r\n', 'ascii'));
    }

    req.on('close', () => {
      const set = mjpegViewers.get(room);
      if (set) { set.delete(res); if (set.size === 0) mjpegViewers.delete(room); }
    });
    return;
  }

  if (pathname === '/' || pathname === '/watch' || pathname === '/cast') {
    res.writeHead(200, {
      'Content-Type': 'text/html; charset=utf-8',
      'Cache-Control': 'no-store',
      'Access-Control-Allow-Origin': '*'
    });
    res.end(watchHtml);
    return;
  }

  res.writeHead(404, { 'Content-Type': 'text/plain' });
  res.end('Not Found');
});

function acceptWebSocket(req, socket) {
  const wsKey = req.headers['sec-websocket-key'];
  if (!wsKey) return false;
  const accept = crypto.createHash('sha1').update(String(wsKey).trim() + WS_GUID).digest('base64');
  socket.write(
    'HTTP/1.1 101 Switching Protocols\r\n' +
    'Upgrade: websocket\r\n' +
    'Connection: Upgrade\r\n' +
    `Sec-WebSocket-Accept: ${accept}\r\n\r\n`
  );
  socket.setNoDelay(true);
  return true;
}

function attachWsReader(socket, onMessage, onClose) {
  let buf = Buffer.alloc(0);
  let fragBuf = [];
  let fragOpcode = 0;

  socket.on('data', chunk => {
    buf = Buffer.concat([buf, chunk]);
    while (buf.length >= 2) {
      const b0 = buf[0];
      const b1 = buf[1];
      const fin = (b0 & 0x80) !== 0;
      const opcode = b0 & 0x0f;
      const masked = (b1 & 0x80) !== 0;
      let len = b1 & 0x7f;
      let offset = 2;

      if (len === 126) {
        if (buf.length < 4) return;
        len = buf.readUInt16BE(2);
        offset = 4;
      } else if (len === 127) {
        if (buf.length < 10) return;
        const big = buf.readBigUInt64BE(2);
        if (big > 8n * 1024n * 1024n) { socket.destroy(); return; }
        len = Number(big);
        offset = 10;
      }
      if (len > 8 * 1024 * 1024) { socket.destroy(); return; }

      const maskLen = masked ? 4 : 0;
      if (buf.length < offset + maskLen + len) return;

      const mask = masked ? buf.subarray(offset, offset + 4) : null;
      offset += maskLen;
      const payload = Buffer.from(buf.subarray(offset, offset + len));
      buf = buf.subarray(offset + len);

      if (mask) {
        for (let i = 0; i < payload.length; i++) payload[i] ^= mask[i & 3];
      }

      if (opcode === 0x8) { socket.end(); return; }
      if (opcode === 0x9) {
        try { socket.write(encodeWsFrame(0xA, payload)); } catch {}
        continue;
      }
      if (opcode === 0xA) continue;

      if (!fin) {
        if (opcode !== 0x0) { fragOpcode = opcode; fragBuf = []; }
        fragBuf.push(payload);
        continue;
      }

      let fullPayload = payload;
      let effOpcode = opcode;
      if (opcode === 0x0 && fragBuf.length > 0) {
        fragBuf.push(payload);
        fullPayload = Buffer.concat(fragBuf);
        fragBuf = [];
        effOpcode = fragOpcode;
        fragOpcode = 0;
      }

      onMessage(effOpcode, fullPayload);
    }
  });

  socket.on('close', onClose);
  socket.on('error', onClose);
}

function isVoicePacket(buf) {
  return buf.length >= 4 && buf[0] === 0x55 && buf[1] === 0x41; // "UA"
}

server.on('upgrade', (req, socket) => {
  const urlObj = new URL(req.url || '/', `http://${req.headers.host || 'localhost'}`);
  const room = sanitizeRoom(urlObj);
  if (!room && !urlObj.pathname.startsWith('/ws/bridge')) { socket.destroy(); return; }

  // App-to-App E2EE Signaling & Media Bridge: /ws/bridge?role=receiver|sender&code=CODE
  // Blindly relays AES-256-GCM encrypted binary frames & JSON signaling between devices on ANY network.
  if (urlObj.pathname.startsWith('/ws/bridge')) {
    const rawCode = urlObj.searchParams.get('code') || urlObj.searchParams.get('room') || '';
    const code = rawCode.toUpperCase().replace(/[^A-Z0-9]/g, '').slice(0, 24);
    const role = (urlObj.searchParams.get('role') || '').toLowerCase();
    if (!code || (role !== 'receiver' && role !== 'sender')) { socket.destroy(); return; }
    if (!acceptWebSocket(req, socket)) { socket.destroy(); return; }

    let pair = bridgePairs.get(code);
    if (!pair) {
      pair = { receiver: null, sender: null, ts: Date.now() };
      bridgePairs.set(code, pair);
    }
    pair.ts = Date.now();

    // Replace stale socket if reconnecting same role
    const prev = pair[role];
    if (prev && prev !== socket && !prev.destroyed) {
      try { prev.end(); } catch {}
    }
    pair[role] = socket;

    const peerRole = role === 'receiver' ? 'sender' : 'receiver';

    // Notify both sides when the pair is matched so receiver immediately sends hello
    if (pair.receiver && !pair.receiver.destroyed && pair.sender && !pair.sender.destroyed) {
      const readyPkt = encodeWsFrame(0x1, Buffer.from(JSON.stringify({ v: 1, type: 'bridge_ready', payload: { code } }), 'utf8'));
      safeWrite(pair.receiver, null, readyPkt);
      safeWrite(pair.sender, null, readyPkt);
    } else if (role === 'sender' && (!pair.receiver || pair.receiver.destroyed)) {
      // Grace wait up to 5s in case receiver is briefly reconnecting on mobile data!
      setTimeout(() => {
        const cur = bridgePairs.get(code);
        if (!cur || cur.sender !== socket || socket.destroyed) return;
        if (cur.receiver && !cur.receiver.destroyed) return;
        const waitPkt = encodeWsFrame(0x1, Buffer.from(JSON.stringify({
          v: 1,
          type: 'error',
          payload: { code: 'PEER_OFFLINE', title: 'Receiver not online', message: 'Receiver code is expired or offline on relay. Tap Regenerate Code on the receiver and retry.', retryable: true }
        }), 'utf8'));
        safeWrite(socket, null, waitPkt);
      }, 5000);
    }

    const pingIv = setInterval(() => {
      if (socket.destroyed || !socket.writable) { clearInterval(pingIv); return; }
      try { socket.write(encodeWsFrame(0x9, Buffer.alloc(0))); } catch { clearInterval(pingIv); }
    }, 20_000);

    const cleanup = () => {
      clearInterval(pingIv);
      const current = bridgePairs.get(code);
      if (current && current[role] === socket) {
        current[role] = null;
        const other = current[peerRole];
        if (other && !other.destroyed && other.writable && role === 'sender') {
          try {
            other.write(encodeWsFrame(0x1, Buffer.from(JSON.stringify({
              v: 1, type: 'session_stop', payload: { reason: 'Sender disconnected' }
            }), 'utf8')));
          } catch {}
        }
        if (!current.receiver && !current.sender) bridgePairs.delete(code);
      }
    };

    attachWsReader(socket, (opcode, payload) => {
      const current = bridgePairs.get(code);
      if (!current) return;
      current.ts = Date.now();
      const target = current[peerRole];
      if (!target || target.destroyed || !target.writable) return;
      if (opcode === 0x2) {
        // Allow crisp HD frames while still preventing multi-second backlog
        safeWrite(target, null, encodeWsFrame(0x2, payload), 1536 * 1024);
      } else if (opcode === 0x1) {
        safeWrite(target, null, encodeWsFrame(0x1, payload));
      }
    }, cleanup);
    socket.resume();
    return;
  }

  // Viewer WebSocket: /ws/watch?room=CODE
  if (urlObj.pathname.startsWith('/ws/watch')) {
    if (!acceptWebSocket(req, socket)) { socket.destroy(); return; }
    if (!wsViewers.has(room)) wsViewers.set(room, new Set());
    const vset = wsViewers.get(room);
    vset.add(socket);

    // Send instant cached frame + current comm state + recent chat history
    const last = lastFrames.get(room);
    if (last) safeWrite(socket, vset, encodeWsFrame(0x2, last));
    const commOn = commEnabled.has(room) ? commEnabled.get(room) : true;
    safeWrite(socket, vset, encodeWsFrame(0x1, Buffer.from(JSON.stringify({ type: 'comm_state', enabled: commOn }), 'utf8')));
    const hist = chatHistory.get(room);
    if (hist && hist.length > 0) {
      safeWrite(socket, vset, encodeWsFrame(0x1, Buffer.from(JSON.stringify({ type: 'chat_history', items: hist }), 'utf8')));
    }
    sendViewerCount(room);

    const pingIv = setInterval(() => {
      if (socket.destroyed || !socket.writable) { clearInterval(pingIv); return; }
      try { socket.write(encodeWsFrame(0x9, Buffer.alloc(0))); } catch { clearInterval(pingIv); }
    }, 20_000);

    const cleanup = () => {
      clearInterval(pingIv);
      const set = wsViewers.get(room);
      if (set) { set.delete(socket); if (set.size === 0) wsViewers.delete(room); }
      sendViewerCount(room);
    };

    attachWsReader(socket, (opcode, payload) => {
      if (opcode === 0x2 && isVoicePacket(payload)) {
        broadcastVoice(room, payload, socket, false);
      } else if (opcode === 0x1 && payload.length > 0) {
        handleTextMessage(room, payload.toString('utf8'), socket, false);
      }
    }, cleanup);
    socket.resume();
    return;
  }

  // Publisher WebSocket: /ws/publish?room=CODE
  if (!urlObj.pathname.startsWith('/ws/publish')) { socket.destroy(); return; }
  if (!acceptWebSocket(req, socket)) { socket.destroy(); return; }

  activeRooms.set(room, Date.now());
  if (!wsPublishers.has(room)) wsPublishers.set(room, new Set());
  wsPublishers.get(room).add(socket);
  if (!commEnabled.has(room)) commEnabled.set(room, true);
  sendViewerCount(room);

  const cleanup = () => {
    const pset = wsPublishers.get(room);
    if (pset) {
      pset.delete(socket);
      if (pset.size === 0) {
        wsPublishers.delete(room);
        activeRooms.delete(room);
      }
    }
  };

  attachWsReader(socket, (opcode, payload) => {
    if (opcode === 0x2 && payload.length > 0) {
      if (isVoicePacket(payload)) broadcastVoice(room, payload, socket, true);
      else broadcastFrame(room, payload);
    } else if (opcode === 0x1 && payload.length > 0) {
      handleTextMessage(room, payload.toString('utf8'), socket, true);
    }
  }, cleanup);
});

setInterval(() => {
  const cutoff = Date.now() - 10 * 60 * 1000;
  for (const [room, ts] of activeRooms.entries()) {
    if (ts < cutoff) {
      activeRooms.delete(room);
      lastFrames.delete(room);
      chatHistory.delete(room);
      commEnabled.delete(room);
    }
  }
  for (const [code, pair] of bridgePairs.entries()) {
    if (pair.ts < cutoff && (!pair.receiver || pair.receiver.destroyed) && (!pair.sender || pair.sender.destroyed)) {
      bridgePairs.delete(code);
    }
  }
}, 60_000).unref();

server.listen(PORT, '0.0.0.0', () => {
  console.log(`UniversalCast Relay v1.7.0 running on :${PORT} — © 2026 Pankaj (pankaj26-cmd)`);
});
