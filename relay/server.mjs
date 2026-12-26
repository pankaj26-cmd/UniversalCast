// Zero-dependency UniversalCast Any-Network Browser Relay Server
// © 2026 Pankaj (pankaj26-cmd) · MIT License
// Allows an Android phone on ANY network (4G/5G/Wi-Fi) to stream live to ANY browser on ANY network.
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

const watchHtmlPath = path.join(__dirname, 'browser_watch.html');
const watchHtml = fs.existsSync(watchHtmlPath)
  ? fs.readFileSync(watchHtmlPath, 'utf8')
  : '<html><body><h1>UniversalCast Relay</h1></body></html>';

// roomId -> Set<http.ServerResponse>
const viewers = new Map();
// roomId -> Buffer (latest JPEG frame for instant display on new viewers)
const lastFrames = new Map();
// roomId -> timestamp of last publisher activity
const activeRooms = new Map();

function sanitizeRoom(urlObj) {
  const raw = urlObj.searchParams.get('room') || urlObj.searchParams.get('t') || '';
  return raw.toUpperCase().replace(/[^A-Z0-9_-]/g, '').slice(0, 32);
}

function broadcastFrame(room, jpegBuf) {
  lastFrames.set(room, jpegBuf);
  activeRooms.set(room, Date.now());
  const set = viewers.get(room);
  if (!set || set.size === 0) return;

  const hdr = Buffer.from(`--ucframe\r\nContent-Type: image/jpeg\r\nContent-Length: ${jpegBuf.length}\r\n\r\n`, 'ascii');
  const tail = Buffer.from('\r\n', 'ascii');
  for (const res of set) {
    if (res.writableEnded || res.destroyed) {
      set.delete(res);
      continue;
    }
    try {
      res.write(hdr);
      res.write(jpegBuf);
      res.write(tail);
    } catch {
      set.delete(res);
    }
  }
}

async function resolveLatestAsset(ext) {
  try {
    const r = await fetch('https://api.github.com/repos/pankaj26-cmd/UniversalCast/releases/latest', {
      headers: { 'User-Agent': 'UniversalCast-Relay/1.0', Accept: 'application/vnd.github+json' }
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

  if (pathname === '/health') {
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ ok: true, rooms: activeRooms.size, author: 'Pankaj (pankaj26-cmd)' }));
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
      Pragma: 'no-cache',
      Connection: 'close',
      'Access-Control-Allow-Origin': '*'
    });
    if (!viewers.has(room)) viewers.set(room, new Set());
    viewers.get(room).add(res);

    const last = lastFrames.get(room);
    if (last) {
      res.write(Buffer.from(`--ucframe\r\nContent-Type: image/jpeg\r\nContent-Length: ${last.length}\r\n\r\n`, 'ascii'));
      res.write(last);
      res.write(Buffer.from('\r\n', 'ascii'));
    }

    req.on('close', () => {
      const set = viewers.get(room);
      if (set) {
        set.delete(res);
        if (set.size === 0) viewers.delete(room);
      }
    });
    return;
  }

  if (pathname === '/' || pathname === '/watch') {
    res.writeHead(200, {
      'Content-Type': 'text/html; charset=utf-8',
      'Cache-Control': 'no-store'
    });
    res.end(watchHtml);
    return;
  }

  res.writeHead(404, { 'Content-Type': 'text/plain' });
  res.end('Not Found');
});

// Minimal RFC 6455 WebSocket server for outbound binary JPEG publishing (/ws/publish?room=TOKEN)
server.on('upgrade', (req, socket) => {
  const urlObj = new URL(req.url || '/', `http://${req.headers.host || 'localhost'}`);
  if (!urlObj.pathname.startsWith('/ws/publish')) {
    socket.destroy();
    return;
  }
  const room = sanitizeRoom(urlObj);
  const wsKey = req.headers['sec-websocket-key'];
  if (!room || !wsKey) {
    socket.destroy();
    return;
  }

  const accept = crypto.createHash('sha1').update(String(wsKey).trim() + WS_GUID).digest('base64');
  socket.write(
    'HTTP/1.1 101 Switching Protocols\r\n' +
    'Upgrade: websocket\r\n' +
    'Connection: Upgrade\r\n' +
    `Sec-WebSocket-Accept: ${accept}\r\n\r\n`
  );
  socket.setNoDelay(true);
  activeRooms.set(room, Date.now());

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

      if (opcode === 0x8) { socket.end(); return; } // Close
      if (opcode === 0x9) { // Ping -> Pong
        const pong = Buffer.alloc(2 + payload.length);
        pong[0] = 0x8a; pong[1] = payload.length;
        payload.copy(pong, 2);
        socket.write(pong);
        continue;
      }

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

      if (effOpcode === 0x2 && fullPayload.length > 0) {
        broadcastFrame(room, fullPayload);
      }
    }
  });

  socket.on('close', () => {
    activeRooms.delete(room);
  });
  socket.on('error', () => {
    activeRooms.delete(room);
  });
});

// Clean stale rooms older than 10 minutes
setInterval(() => {
  const cutoff = Date.now() - 10 * 60 * 1000;
  for (const [room, ts] of activeRooms.entries()) {
    if (ts < cutoff) {
      activeRooms.delete(room);
      lastFrames.delete(room);
    }
  }
}, 60_000).unref();

server.listen(PORT, '0.0.0.0', () => {
  console.log(`UniversalCast Relay running on :${PORT} — © 2026 Pankaj (pankaj26-cmd)`);
});
