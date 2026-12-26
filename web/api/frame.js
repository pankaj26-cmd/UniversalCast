// Zero-cost Vercel Hobby live HTTP frame + two-way chat + voice-note relay.
// Lets native Android/Windows apps stream live screens & chat directly to any browser
// without needing a persistent WebSocket server (Railway removed, ₹0 forever).
// © 2026 Pankaj (pankaj26-cmd) · MIT License
const rooms = globalThis.__ucFrameRooms || (globalThis.__ucFrameRooms = new Map());
const TTL_MS = 10 * 60 * 1000;

function prune() {
  const now = Date.now();
  for (const [code, room] of rooms.entries()) {
    if (now - room.lastTouch > TTL_MS) rooms.delete(code);
  }
}

function getRoom(code) {
  let room = rooms.get(code);
  if (!room) {
    room = {
      lastTouch: Date.now(),
      senderTs: 0,
      senderName: '',
      frameSeq: 0,
      frame: null,
      w: 0,
      h: 0,
      msgSeq: 0,
      messages: []
    };
    rooms.set(code, room);
  }
  room.lastTouch = Date.now();
  return room;
}

export default async function handler(req, res) {
  res.setHeader('Access-Control-Allow-Origin', '*');
  res.setHeader('Access-Control-Allow-Methods', 'GET,POST,OPTIONS');
  res.setHeader('Access-Control-Allow-Headers', 'Content-Type');
  res.setHeader('Cache-Control', 'no-store');
  if (req.method === 'OPTIONS') return res.status(204).end();

  prune();
  const code = String(req.query?.code || req.body?.code || '')
    .toUpperCase()
    .replace(/[^A-Z0-9]/g, '')
    .slice(0, 16);
  if (!code) return res.status(400).json({ ok: false, error: 'Missing code' });

  const room = getRoom(code);

  if (req.method === 'POST') {
    const body = typeof req.body === 'string' ? JSON.parse(req.body || '{}') : (req.body || {});
    const type = String(body.type || (body.frame ? 'frame' : (body.chat || body.text || body.audioBase64 ? 'chat' : 'ping')));

    if (type === 'frame' && body.frame) {
      const b64 = String(body.frame);
      if (b64.length > 1_600_000) return res.status(413).json({ ok: false, error: 'Frame too large' });
      room.frame = b64;
      room.w = Number(body.w) || 0;
      room.h = Number(body.h) || 0;
      room.senderName = String(body.senderName || body.from || room.senderName || 'Sender').slice(0, 64);
      room.senderTs = Date.now();
      room.frameSeq += 1;
      return res.status(200).json({ ok: true, code, frameSeq: room.frameSeq, msgSeq: room.msgSeq });
    }

    if (type === 'hello') {
      room.senderName = String(body.senderName || body.from || 'Sender').slice(0, 64);
      room.senderTs = Date.now();
      return res.status(200).json({ ok: true, code, frameSeq: room.frameSeq, msgSeq: room.msgSeq });
    }

    if (type === 'stop') {
      room.frame = null;
      room.senderTs = 0;
      return res.status(200).json({ ok: true, code, stopped: true });
    }

    if (type === 'chat') {
      const c = body.chat || body;
      const text = String(c.text || '').trim().slice(0, 600);
      const audioBase64 = String(c.audioBase64 || '').slice(0, 450_000);
      if (!text && !audioBase64) return res.status(400).json({ ok: false, error: 'Empty message' });
      room.msgSeq += 1;
      const entry = {
        seq: room.msgSeq,
        id: String(c.id || `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`).slice(0, 48),
        clientId: String(c.clientId || '').slice(0, 48),
        from: String(c.from || 'Peer').slice(0, 64),
        role: c.role === 'viewer' ? 'viewer' : 'sender',
        text,
        audioBase64,
        mime: String(c.mime || 'audio/webm').slice(0, 40),
        durationSec: Number(c.durationSec) || 0,
        sampleRate: Number(c.sampleRate) || 16000,
        ts: Date.now()
      };
      room.messages.push(entry);
      if (room.messages.length > 80) room.messages.shift();
      return res.status(200).json({ ok: true, code, seq: entry.seq, id: entry.id, msgSeq: room.msgSeq });
    }

    return res.status(200).json({ ok: true, code, frameSeq: room.frameSeq, msgSeq: room.msgSeq });
  }

  if (req.method === 'GET') {
    const afterFrame = Number(req.query?.afterFrame) || 0;
    const afterMsg = Number(req.query?.afterMsg) || 0;
    const hasNewFrame = Boolean(room.frame) && room.frameSeq > afterFrame;
    const newMsgs = room.messages.filter(m => m.seq > afterMsg);
    const senderActive = room.senderTs > 0 && (Date.now() - room.senderTs) < 15_000;
    return res.status(200).json({
      ok: true,
      code,
      senderActive,
      senderName: room.senderName,
      frameSeq: room.frameSeq,
      frame: hasNewFrame ? room.frame : null,
      w: hasNewFrame ? room.w : 0,
      h: hasNewFrame ? room.h : 0,
      msgSeq: room.msgSeq,
      messages: newMsgs
    });
  }

  return res.status(405).json({ ok: false, error: 'Method not allowed' });
}

export const config = {
  api: {
    bodyParser: {
      sizeLimit: '2mb'
    }
  }
};
