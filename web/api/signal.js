// Zero-cost Vercel Hobby serverless WebRTC signaling endpoint (SDP + ICE + chat fallback).
// © 2026 Pankaj (pankaj26-cmd) · MIT License
// Stores only tiny ephemeral (<16 KB) handshake envelopes in warm runtime memory;
// video, audio, chat, voice notes & files flow directly peer-to-peer over WebRTC DTLS-SRTP.
const rooms = globalThis.__ucRooms || (globalThis.__ucRooms = new Map());
const TTL_MS = 10 * 60 * 1000;

function prune() {
  const now = Date.now();
  for (const [code, room] of rooms.entries()) {
    if (now - room.ts > TTL_MS) rooms.delete(code);
  }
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

  let room = rooms.get(code);
  if (!room) {
    room = { ts: Date.now(), offer: null, answer: null, senderIce: [], viewerIce: [], messages: [] };
    rooms.set(code, room);
  }
  room.ts = Date.now();

  if (req.method === 'POST') {
    const body = typeof req.body === 'string' ? JSON.parse(req.body || '{}') : (req.body || {});
    const type = String(body.type || '');
    if (type === 'offer') {
      room.offer = body.data;
      room.answer = null;
      room.senderIce = [];
      room.viewerIce = [];
    } else if (type === 'answer') {
      room.answer = body.data;
    } else if (type === 'ice') {
      const target = body.role === 'viewer' ? room.viewerIce : room.senderIce;
      if (target.length < 40 && body.data) target.push(body.data);
    } else if (type === 'chat' && body.text) {
      room.messages.push({
        from: String(body.from || 'Peer').slice(0, 40),
        role: body.role === 'viewer' ? 'viewer' : 'sender',
        text: String(body.text).slice(0, 500),
        ts: Date.now()
      });
      if (room.messages.length > 50) room.messages.shift();
    }
    return res.status(200).json({ ok: true, code });
  }

  if (req.method === 'GET') {
    const role = String(req.query?.role || 'viewer');
    return res.status(200).json({
      ok: true,
      code,
      offer: room.offer,
      answer: room.answer,
      ice: role === 'viewer' ? room.senderIce : room.viewerIce,
      messages: room.messages
    });
  }

  return res.status(405).json({ ok: false, error: 'Method not allowed' });
}
