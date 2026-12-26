// UniversalCast Free (₹0 forever) Cloudflare Workers + Durable Objects WebSocket Relay
// © 2026 Pankaj (pankaj26-cmd) · MIT License
//
// Features:
//  - 100% strongly consistent single Durable Object per room code (ZERO split-brain!)
//  - WebSocket Hibernation API (idle rooms consume 0 GB-seconds)
//  - /ws/publish?room=CODE     -> Android/Windows live publisher (binary JPEG + "UA" voice + chat + voice_note + comm_state)
//  - /ws/watch?room=CODE       -> Browser/Android/Windows viewer (instant frames + chat history + voice + quality)
//  - /ws/bridge?role=...&code= -> Any-network E2EE relay bridge for native Android <-> Windows <-> Android pairing
//  - /ws/signal?room=...&role= -> Browser <-> Browser WebRTC P2P SDP/ICE + always-on room chat/voice-note signaling
//  - /api/report & /api/reports -> SQLite-persisted Owner Bug Reports Inbox
//  - /owner/reports            -> Built-in HTML Owner Bug Reports viewer

const CORS_HEADERS = {
  'Access-Control-Allow-Origin': '*',
  'Access-Control-Allow-Methods': 'GET,POST,OPTIONS',
  'Access-Control-Allow-Headers': 'Content-Type',
  'Cache-Control': 'no-store'
};

function sanitizeCode(raw) {
  return String(raw || '').toUpperCase().replace(/[^A-Z0-9]/g, '').slice(0, 16);
}

function jsonResponse(obj, status = 200) {
  return new Response(JSON.stringify(obj), {
    status,
    headers: { 'Content-Type': 'application/json; charset=utf-8', ...CORS_HEADERS }
  });
}

export default {
  async fetch(request, env) {
    if (request.method === 'OPTIONS') {
      return new Response(null, { status: 204, headers: CORS_HEADERS });
    }

    const url = new URL(request.url);
    const path = url.pathname;

    if (path === '/health' || path === '/') {
      return jsonResponse({
        ok: true,
        service: 'universalcast-relay',
        version: '2.1.0',
        backend: 'cloudflare-durable-objects',
        cost: '₹0 free tier'
      });
    }

    // Owner Bug Reports (SQLite-persisted inside single global ReportsHub DO)
    if (path === '/api/report' || path === '/api/reports' || path === '/owner/reports') {
      const id = env.REPORTS.idFromName('global-reports');
      return env.REPORTS.get(id).fetch(request);
    }

    // WebSocket room endpoints
    if (path.startsWith('/ws/')) {
      const room = sanitizeCode(url.searchParams.get('room') || url.searchParams.get('code'));
      if (!room) {
        return jsonResponse({ ok: false, error: 'Missing room or code parameter' }, 400);
      }
      const upgrade = request.headers.get('Upgrade') || '';
      if (upgrade.toLowerCase() !== 'websocket') {
        return jsonResponse({ ok: false, error: 'Expected WebSocket Upgrade' }, 426);
      }
      const id = env.ROOMS.idFromName(room);
      return env.ROOMS.get(id).fetch(request);
    }

    return jsonResponse({ ok: false, error: 'Not found' }, 404);
  }
};

/**
 * Strongly consistent single-instance room coordinator with WebSocket Hibernation.
 * Supports publish/watch streams, WebRTC P2P signaling, E2EE bridge, and live chat/voice notes.
 */
export class RoomHub {
  constructor(ctx, env) {
    this.ctx = ctx;
    this.env = env;
    this.lastCommEnabled = true;
    this.lastSenderName = 'Sender';
    this.lastAudioState = { state: 'unknown', detail: '' };
    this.lastOffer = null;
    this.lastAnswer = null;
    this.lastVideoFrame = null;
    this.senderIce = [];
    this.chatHistory = [];
    this.maxChatHistory = 60;
    this.ctx.blockConcurrencyWhile(async () => {
      this.chatHistory = (await this.ctx.storage.get('chatHistory')) || [];
      this.lastOffer = (await this.ctx.storage.get('lastOffer')) || null;
      this.senderIce = (await this.ctx.storage.get('senderIce')) || [];
      this.lastSenderName = (await this.ctx.storage.get('lastSenderName')) || 'Sender';
    });
  }

  async fetch(request) {
    const url = new URL(request.url);
    const path = url.pathname;
    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);

    let role = 'watch';
    let clientId = url.searchParams.get('clientId') || crypto.randomUUID().slice(0, 12);
    if (path === '/ws/publish') role = 'publish';
    else if (path === '/ws/watch') role = 'watch';
    else if (path === '/ws/bridge') {
      role = url.searchParams.get('role') === 'sender' ? 'bridge_sender' : 'bridge_receiver';
    } else if (path === '/ws/signal') {
      role = url.searchParams.get('role') === 'sender' ? 'sig_sender' : 'sig_viewer';
    }

    this.ctx.acceptWebSocket(server, [role]);
    server.serializeAttachment({ role, clientId, ts: Date.now() });

    // Send immediate welcome state for zero-wait UX
    try {
      if (role === 'watch') {
        if (this.chatHistory.length > 0) {
          server.send(JSON.stringify({ type: 'chat_history', items: this.chatHistory }));
        }
        server.send(JSON.stringify({ type: 'comm_state', enabled: this.lastCommEnabled, senderName: this.lastSenderName }));
        if (this.lastAudioState && this.lastAudioState.state !== 'unknown') {
          server.send(JSON.stringify({ type: 'audio_state', ...this.lastAudioState }));
        }
        const hasPub = this.getSocketsByRole('publish').length > 0;
        if (this.lastVideoFrame) {
          server.send(this.lastVideoFrame);
        } else if (hasPub) {
          server.send(JSON.stringify({ type: 'system', text: `Sender ${this.lastSenderName} is LIVE — waiting for next frame...` }));
        }
        this.broadcastViewerCount();
      } else if (role === 'publish') {
        this.broadcastToRoles(['watch'], JSON.stringify({ type: 'system', text: 'Sender connected — loading live stream...' }));
        this.broadcastViewerCount();
      } else if (role === 'sig_viewer') {
        if (this.chatHistory.length > 0) {
          server.send(JSON.stringify({ type: 'chat_history', items: this.chatHistory }));
        }
        if (this.lastAudioState && this.lastAudioState.state !== 'unknown') {
          server.send(JSON.stringify({ type: 'audio_state', ...this.lastAudioState }));
        }
        if (this.lastOffer) {
          server.send(JSON.stringify({ type: 'offer', data: this.lastOffer }));
          for (const c of this.senderIce) {
            server.send(JSON.stringify({ type: 'ice', data: c }));
          }
        }
        this.broadcastToRoles(['sig_sender'], JSON.stringify({ type: 'viewer_joined', clientId }));
      } else if (role === 'sig_sender') {
        if (this.chatHistory.length > 0) {
          server.send(JSON.stringify({ type: 'chat_history', items: this.chatHistory }));
        }
        if (this.lastAnswer) {
          server.send(JSON.stringify({ type: 'answer', data: this.lastAnswer }));
        }
      } else if (role === 'bridge_sender') {
        const receivers = this.getSocketsByRole('bridge_receiver');
        if (receivers.length === 0) {
          server.send(JSON.stringify({
            v: 1, type: 'error', id: crypto.randomUUID(), ts: Date.now(), nonce: '',
            payload: { code: 'INVITE_NOT_FOUND', title: 'Receiver not ready', message: 'No receiver registered for this code yet. Open Receive tab on the target device.', retryable: true }
          }));
        } else {
          server.send(JSON.stringify({ type: 'bridge_peer_ready', role: 'receiver' }));
        }
      } else if (role === 'bridge_receiver') {
        server.send(JSON.stringify({ type: 'bridge_registered', ok: true }));
        this.broadcastToRoles(['bridge_sender'], JSON.stringify({ type: 'bridge_peer_ready', role: 'receiver' }));
      }
    } catch {}

    return new Response(null, { status: 101, webSocket: client });
  }

  getSocketsByRole(role) {
    return this.ctx.getWebSockets(role);
  }

  broadcastToRoles(roles, payload, excludeWs = null) {
    for (const r of roles) {
      for (const sock of this.ctx.getWebSockets(r)) {
        if (sock === excludeWs) continue;
        try {
          sock.send(payload);
        } catch {}
      }
    }
  }

  broadcastViewerCount() {
    const count = this.getSocketsByRole('watch').length;
    const msg = JSON.stringify({ type: 'viewer_count', count });
    this.broadcastToRoles(['publish', 'watch'], msg);
  }

  async persistChat(entry) {
    this.chatHistory.push(entry);
    if (this.chatHistory.length > this.maxChatHistory) {
      this.chatHistory = this.chatHistory.slice(-this.maxChatHistory);
    }
    try {
      await this.ctx.storage.put('chatHistory', this.chatHistory);
    } catch {}
  }

  async webSocketMessage(ws, message) {
    const meta = ws.deserializeAttachment() || { role: 'watch', clientId: 'anon' };
    const role = meta.role;

    // Binary frames (video JPEG or "UA" live voice PCM16)
    if (message instanceof ArrayBuffer || ArrayBuffer.isView(message)) {
      const bytes = message instanceof ArrayBuffer ? new Uint8Array(message) : new Uint8Array(message.buffer, message.byteOffset, message.byteLength);
      if (bytes.byteLength > 2 * 1024 * 1024) return;
      const isVoice = bytes.byteLength >= 5 && bytes[0] === 0x55 && bytes[1] === 0x41;

      if (role === 'publish') {
        if (!isVoice) {
          // Cache latest JPEG frame in RAM so newly-joined browsers render instantaneously (<50ms)!
          this.lastVideoFrame = bytes.slice();
        }
        this.broadcastToRoles(['watch'], bytes, ws);
      } else if (role === 'watch' && isVoice) {
        this.broadcastToRoles(['publish'], bytes, ws);
      } else if (role === 'bridge_sender') {
        this.broadcastToRoles(['bridge_receiver'], bytes, ws);
      } else if (role === 'bridge_receiver') {
        this.broadcastToRoles(['bridge_sender'], bytes, ws);
      }
      return;
    }

    // Text JSON messages
    if (typeof message !== 'string' || message.length > 1_600_000) return;

    // Native E2EE bridge passes opaque JSON envelopes directly between sender <-> receiver
    if (role === 'bridge_sender') {
      this.broadcastToRoles(['bridge_receiver'], message, ws);
      return;
    }
    if (role === 'bridge_receiver') {
      this.broadcastToRoles(['bridge_sender'], message, ws);
      return;
    }

    let json;
    try { json = JSON.parse(message); } catch { return; }
    const type = String(json.type || '');

    if (type === 'comm_state' && role === 'publish') {
      this.lastCommEnabled = Boolean(json.enabled);
      this.lastSenderName = String(json.senderName || 'Sender').slice(0, 64);
      await this.ctx.storage.put('lastSenderName', this.lastSenderName).catch(() => {});
      this.broadcastToRoles(['watch', 'sig_viewer'], JSON.stringify({ type: 'comm_state', enabled: this.lastCommEnabled, senderName: this.lastSenderName }));
      return;
    }

    if (type === 'audio_state' && (role === 'publish' || role === 'sig_sender')) {
      this.lastAudioState = {
        state: String(json.state || 'unknown').slice(0, 32),
        detail: String(json.detail || '').slice(0, 200)
      };
      this.broadcastToRoles(['watch', 'sig_viewer'], JSON.stringify({ type: 'audio_state', ...this.lastAudioState }));
      return;
    }

    if (type === 'quality' && (role === 'watch' || role === 'sig_viewer')) {
      this.broadcastToRoles(['publish', 'sig_sender'], JSON.stringify({ type: 'quality', mode: String(json.mode || 'hd') }));
      return;
    }

    if (type === 'audio_mode' && (role === 'watch' || role === 'sig_viewer')) {
      this.broadcastToRoles(['publish', 'sig_sender'], JSON.stringify({ type: 'audio_mode', mode: String(json.mode || 'both') }));
      return;
    }

    if (type === 'request_offer' && (role === 'watch' || role === 'sig_viewer')) {
      this.broadcastToRoles(['sig_sender', 'publish'], JSON.stringify({ type: 'request_offer', clientId: meta.clientId }));
      return;
    }

    if (type === 'p2p_video_playing' && (role === 'watch' || role === 'sig_viewer')) {
      this.broadcastToRoles(['sig_sender', 'publish'], JSON.stringify({
        type: 'p2p_video_playing',
        active: Boolean(json.active),
        w: Number(json.w) || 0,
        h: Number(json.h) || 0,
        clientId: meta.clientId
      }));
      return;
    }

    // WebRTC SDP / ICE signaling (Browser <-> Browser & Android -> Browser)
    if (type === 'offer') {
      this.lastOffer = json.data || null;
      this.lastAnswer = null;
      this.senderIce = [];
      await this.ctx.storage.put('lastOffer', this.lastOffer).catch(() => {});
      await this.ctx.storage.put('senderIce', []).catch(() => {});
      this.broadcastToRoles(['sig_viewer', 'watch'], JSON.stringify({ type: 'offer', data: this.lastOffer }), ws);
      return;
    }
    if (type === 'answer') {
      this.lastAnswer = json.data || null;
      this.broadcastToRoles(['sig_sender', 'publish'], JSON.stringify({ type: 'answer', data: this.lastAnswer }), ws);
      return;
    }
    if (type === 'ice') {
      const isFromViewer = role === 'sig_viewer' || role === 'watch';
      if (!isFromViewer && json.data && this.senderIce.length < 50) {
        this.senderIce.push(json.data);
        await this.ctx.storage.put('senderIce', this.senderIce).catch(() => {});
      }
      const targetRoles = isFromViewer ? ['sig_sender', 'publish'] : ['sig_viewer', 'watch'];
      this.broadcastToRoles(targetRoles, JSON.stringify({ type: 'ice', data: json.data }), ws);
      return;
    }

    // Unified Live Chat & Voice Notes across ALL roles (publish, watch, sig_sender, sig_viewer!)
    if (type === 'chat') {
      const text = String(json.text || '').trim().slice(0, 600);
      if (!text) return;
      const entry = {
        type: 'chat',
        id: String(json.id || crypto.randomUUID().slice(0, 12)),
        clientId: meta.clientId,
        from: String(json.from || (role === 'publish' || role === 'sig_sender' ? this.lastSenderName : 'Viewer')).slice(0, 64),
        role: (role === 'publish' || role === 'sig_sender') ? 'sender' : 'viewer',
        text,
        ts: Date.now()
      };
      await this.persistChat(entry);
      this.broadcastToRoles(['publish', 'watch', 'sig_sender', 'sig_viewer'], JSON.stringify(entry), ws);
      return;
    }

    if (type === 'voice_note') {
      const audioBase64 = String(json.audioBase64 || '').slice(0, 1_200_000);
      if (!audioBase64) return;
      const entry = {
        type: 'voice_note',
        id: String(json.id || crypto.randomUUID().slice(0, 12)),
        clientId: meta.clientId,
        from: String(json.from || 'Peer').slice(0, 64),
        role: (role === 'publish' || role === 'sig_sender') ? 'sender' : 'viewer',
        audioBase64,
        mime: String(json.mime || 'audio/wav').slice(0, 40),
        durationSec: Math.min(30, Math.max(1, Number(json.durationSec) || 1)),
        sampleRate: Number(json.sampleRate) || 16000,
        ts: Date.now()
      };
      // Don't bloat SQLite with huge audio payloads; broadcast live immediately
      this.broadcastToRoles(['publish', 'watch', 'sig_sender', 'sig_viewer'], JSON.stringify(entry), ws);
    }
  }

  async webSocketClose(ws) {
    const meta = ws.deserializeAttachment() || {};
    if (meta.role === 'publish') {
      this.lastVideoFrame = null;
      this.lastAudioState = { state: 'unknown', detail: '' };
      this.broadcastToRoles(['watch', 'sig_viewer'], JSON.stringify({ type: 'sender_stopped', text: 'Sender stopped casting.' }));
    } else if (meta.role === 'watch') {
      this.broadcastViewerCount();
    } else if (meta.role === 'sig_sender') {
      this.lastOffer = null;
      await this.ctx.storage.delete('lastOffer').catch(() => {});
    }
  }

  async webSocketError() {}
}

/**
 * Persistent SQLite-backed Owner Bug Reports Inbox (free tier Durable Object).
 */
export class ReportsHub {
  constructor(ctx) {
    this.ctx = ctx;
    this.ctx.blockConcurrencyWhile(async () => {
      this.ctx.storage.sql.exec(`
        CREATE TABLE IF NOT EXISTS reports (
          id TEXT PRIMARY KEY,
          ts INTEGER NOT NULL,
          app_version TEXT NOT NULL,
          platform TEXT NOT NULL,
          device_name TEXT NOT NULL,
          description TEXT NOT NULL,
          mime_type TEXT NOT NULL,
          screenshot_base64 TEXT NOT NULL
        );
      `);
    });
  }

  async fetch(request) {
    const url = new URL(request.url);
    if (request.method === 'POST') {
      const body = await request.json().catch(() => ({}));
      const desc = String(body.description || '').trim().slice(0, 2000);
      if (!desc) return jsonResponse({ ok: false, error: 'Description required' }, 400);
      const id = crypto.randomUUID().slice(0, 8);
      this.ctx.storage.sql.exec(
        `INSERT INTO reports (id, ts, app_version, platform, device_name, description, mime_type, screenshot_base64)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?)`,
        id,
        Date.now(),
        String(body.appVersion || '2.1.0').slice(0, 24),
        String(body.platform || 'Unknown').slice(0, 24),
        String(body.deviceName || 'Device').slice(0, 64),
        desc,
        String(body.mimeType || 'image/png').slice(0, 40),
        String(body.screenshotBase64 || '').slice(0, 2_500_000)
      );
      // Keep latest 50 reports to stay well within free storage
      this.ctx.storage.sql.exec(
        `DELETE FROM reports WHERE id NOT IN (SELECT id FROM reports ORDER BY ts DESC LIMIT 50)`
      );
      return jsonResponse({ ok: true, id });
    }

    if (request.method === 'GET') {
      const slim = url.searchParams.get('slim') === '1';
      const rows = [...this.ctx.storage.sql.exec(
        `SELECT id, ts, app_version, platform, device_name, description, mime_type, ${slim ? "'' AS screenshot_base64, length(screenshot_base64) AS ss_len" : 'screenshot_base64, length(screenshot_base64) AS ss_len'}
         FROM reports ORDER BY ts DESC LIMIT 50`
      )];
      const items = rows.map(r => ({
        id: r.id,
        ts: r.ts,
        appVersion: r.app_version,
        platform: r.platform,
        deviceName: r.device_name,
        description: r.description,
        mimeType: r.mime_type,
        hasScreenshot: Number(r.ss_len) > 0,
        ...(slim ? {} : { screenshotBase64: r.screenshot_base64 })
      }));
      return jsonResponse({ count: items.length, items });
    }

    return jsonResponse({ ok: false, error: 'Method not allowed' }, 405);
  }
}
