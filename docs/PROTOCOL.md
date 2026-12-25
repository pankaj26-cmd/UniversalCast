# UniversalCast Local Wire Protocol (v1)

This specification guarantees interoperability between **Windows (.NET / Avalonia)** and **Android (Kotlin / Jetpack Compose)** over a reachable local IP network with **zero internet requirement**.

## 1. Service Discovery (mDNS / DNS-SD)

- **Service Type:** `_universalcast._tcp.local.` (Android `NsdManager`: `_universalcast._tcp.`)
- **Default Signaling Port:** `48210` (configurable, binds local interfaces only)
- **TXT Records:**
  | Key | Example | Description |
  |---|---|---|
  | `v` | `1` | Protocol version |
  | `id` | `9f4a...` | Stable random device identifier (hex) |
  | `name` | `Desk-PC` | User-editable display name (max 64 chars) |
  | `platform` | `windows` / `android` | Sender/receiver OS |
  | `port` | `48210` | Local WebSocket signaling port |
  | `fp` | `a1b2c3d4e5f67890` | First 16 hex chars of SHA-256 identity key fingerprint |
  | `caps` | `video,audio` | Comma-separated capabilities |

- **Deduplication rule:** Peers are keyed by `id`. Duplicate advertisements update `LastSeenUtc`, addresses, and display name rather than creating new rows.
- **Offline fallback:** Devices also listen on UDP broadcast port `48211` (optional LAN beacon) and always support direct Manual IP entry.
- **Security invariant:** Discovery **never** authorizes casting or reveals pairing secrets.

## 2. Pairing Payloads

### 2.1 QR Code URI (US-04)

```text
universalcast://pair?v=1&id=<deviceId>&name=<urlEncodedName>&hosts=<ip1,ip2>&port=<port>&tok=<base64urlToken>&exp=<unixSeconds>&fp=<sha256Hex>
```

- Default expiration: **120 seconds** (`exp`).
- `tok`: 16-byte CSPRNG single-use nonce. Consumed atomically upon first valid pairing attempt.
- Never contains permanent reusable credentials or private keys.

### 2.2 Invitation Code (US-05)

- Format: `XXXX-XXXX` (8 characters from Crockford Base32 alphabet: `0123456789ABCDEFGHJKMNPQRSTVWXYZ`, excluding ambiguous `I`, `L`, `O`, `U`).
- Default expiration: **120 seconds**.
- Single-use: immediately invalidated after successful verification.
- Rate limiting: maximum **5 failed attempts** within a rolling window triggers a **60-second lockout**.
- Storage & logging: only SHA-256 hash is kept in memory for verification; plaintext codes are **never** written to logs.

### 2.3 Bluetooth-Assisted Discovery (US-03)

- Bluetooth/BLE is strictly for **discovery and exchanging signed local network metadata** (`id`, `name`, `hosts`, `port`, `fp`, ephemeral pairing nonce).
- High-resolution video is **never** transported over Bluetooth.
- If no reachable IP address exists on either device, the UI explains clearly that video streaming cannot start until both devices share a reachable LAN/Wi-Fi path.

## 3. Local WebSocket Signaling

- **URL:** `ws://<host>:<port>/ws/v1`
- **Envelope (JSON, UTF-8):**

```json
{
  "v": 1,
  "type": "hello",
  "id": "msg-uuid",
  "ts": 1735123456789,
  "nonce": "base64-16bytes",
  "payload": {}
}
```

### Message Types

| Type | Direction | Purpose |
|---|---|---|
| `hello` | Both | Exchange `deviceId`, `name`, `platform`, `publicKeySpki`, `fingerprint`, `protocolVersion` |
| `pair_request` | Sender → Receiver | Propose pairing via `method` (`lan`, `bluetooth`, `qr`, `invite`, `manual`), optional `tokenHash` / `codeProof` (HMAC over nonce), and `challenge` |
| `pair_challenge` | Receiver → Sender | Server nonce and ephemeral ECDH parameters |
| `pair_decision` | Receiver → Sender | Explicit user decision: `approved` (`true`/`false`), `reason`, optional trust persistence |
| `pair_revoke` | Either | Immediately terminates trust and active session |
| `session_start` | Sender → Receiver | Request to begin stream with `StreamConfig` (width, height, fps, audioEnabled, codec) |
| `session_ready` | Receiver → Sender | Confirms receiver readiness or rejection |
| `sdp_offer` / `sdp_answer` | Sender ↔ Receiver | WebRTC SDP negotiation (DTLS-SRTP fingerprints) |
| `ice_candidate` | Both | Local LAN host candidates only (no public STUN/TURN required) |
| `stats_report` | Either | Actual FPS, resolution, bitrate (kbps), RTT (ms), duration |
| `session_stop` | Either | Graceful teardown and capture release |
| `ping` / `pong` | Both | Keepalive & RTT measurement |
| `error` | Either | Structured error `{ "code": "...", "message": "...", "retryable": true/false }` |

## 4. Security Invariants (US-15)

1. Unknown peers **always** require explicit receiver approval before any stream starts.
2. Malformed JSON, unsupported `v`, oversized messages (>256 KB), or unauthenticated `session_start`/`sdp_offer` messages are rejected immediately with `error`.
3. Every `nonce` seen on a connection is tracked in a bounded replay window; duplicate nonces are rejected.
4. Revoked peers are removed from the local trust store immediately and must re-pair from scratch.
5. `SafeLogger` redacts tokens, invitation codes, signatures, SDP secrets, and never logs frame bytes.
