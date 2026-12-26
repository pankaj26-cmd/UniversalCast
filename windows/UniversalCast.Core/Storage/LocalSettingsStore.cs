using Microsoft.Data.Sqlite;
using UniversalCast.Core.Models;
using UniversalCast.Core.Security;

namespace UniversalCast.Core.Storage;

/// <summary>
/// Offline-first SQLite persistence for local device identity, user preferences (US-16),
/// and trusted-device pinning/revocation (US-15).
/// </summary>
public sealed class LocalSettingsStore : IDisposable
{
    private readonly string _connectionString;
    private readonly object _dbLock = new();

    public string DatabasePath { get; }

    public LocalSettingsStore(string? databasePath = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "UniversalCast");
            Directory.CreateDirectory(dir);
            DatabasePath = Path.Combine(dir, "universalcast.db");
        }
        else
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(databasePath));
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            DatabasePath = databasePath;
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        InitializeSchema();
    }

    private void InitializeSchema()
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS identity (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    device_id TEXT NOT NULL,
                    pkcs8_base64 TEXT NOT NULL,
                    created_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS settings (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS trusted_devices (
                    device_id TEXT PRIMARY KEY,
                    display_name TEXT NOT NULL,
                    platform TEXT NOT NULL,
                    public_key_spki TEXT NOT NULL,
                    fingerprint_hex TEXT NOT NULL,
                    paired_via TEXT NOT NULL,
                    paired_at_utc TEXT NOT NULL,
                    last_connected_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS chat_messages (
                    message_id TEXT PRIMARY KEY,
                    peer_id TEXT NOT NULL,
                    peer_name TEXT NOT NULL,
                    sender TEXT NOT NULL,
                    role TEXT NOT NULL,
                    text TEXT NOT NULL,
                    audio_base64 TEXT NOT NULL,
                    duration_sec INTEGER NOT NULL DEFAULT 0,
                    sample_rate INTEGER NOT NULL DEFAULT 16000,
                    is_mine INTEGER NOT NULL DEFAULT 0,
                    ts_ms INTEGER NOT NULL,
                    is_edited INTEGER NOT NULL DEFAULT 0,
                    is_deleted INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS idx_chat_peer_ts ON chat_messages(peer_id, ts_ms);

                CREATE TABLE IF NOT EXISTS file_transfers (
                    transfer_id TEXT PRIMARY KEY,
                    peer_name TEXT NOT NULL,
                    direction TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    sha256 TEXT NOT NULL,
                    integrity_verified INTEGER NOT NULL DEFAULT 0,
                    status TEXT NOT NULL,
                    local_path TEXT NOT NULL,
                    ts_ms INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_ft_ts ON file_transfers(ts_ms DESC);
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public DeviceIdentity LoadOrCreateIdentity()
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using (var select = conn.CreateCommand())
            {
                select.CommandText = "SELECT device_id, pkcs8_base64 FROM identity WHERE id = 1;";
                using var reader = select.ExecuteReader();
                if (reader.Read())
                {
                    return DeviceIdentity.FromPkcs8Base64(reader.GetString(0), reader.GetString(1));
                }
            }

            var created = DeviceIdentity.CreateNew();
            using var insert = conn.CreateCommand();
            insert.CommandText = """
                INSERT INTO identity (id, device_id, pkcs8_base64, created_utc)
                VALUES (1, $deviceId, $pkcs8, $createdUtc);
                """;
            insert.Parameters.AddWithValue("$deviceId", created.DeviceId);
            insert.Parameters.AddWithValue("$pkcs8", created.ExportPkcs8Base64());
            insert.Parameters.AddWithValue("$createdUtc", DateTimeOffset.UtcNow.ToString("O"));
            insert.ExecuteNonQuery();
            return created;
        }
    }

    public AppSettings LoadSettings()
    {
        var defaults = AppSettings.CreateSafeDefaults();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM settings;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                map[reader.GetString(0)] = reader.GetString(1);
        }

        return new AppSettings
        {
            DeviceName = map.TryGetValue("DeviceName", out var name) && !string.IsNullOrWhiteSpace(name)
                ? name : defaults.DeviceName,
            SignalingPort = map.TryGetValue("SignalingPort", out var p) && int.TryParse(p, out var port) && port is >= 1024 and <= 65535
                ? port : defaults.SignalingPort,
            PreferredPairingMethod = map.TryGetValue("PreferredPairingMethod", out var pm) && Enum.TryParse<PairingMethod>(pm, true, out var parsedPm)
                ? parsedPm : defaults.PreferredPairingMethod,
            DefaultWidth = map.TryGetValue("DefaultWidth", out var w) && int.TryParse(w, out var width) && width is >= 640 and <= 3840
                ? width : defaults.DefaultWidth,
            DefaultHeight = map.TryGetValue("DefaultHeight", out var h) && int.TryParse(h, out var height) && height is >= 360 and <= 2160
                ? height : defaults.DefaultHeight,
            DefaultFps = map.TryGetValue("DefaultFps", out var f) && int.TryParse(f, out var fps) && fps is 15 or 24 or 30 or 60
                ? fps : defaults.DefaultFps,
            DefaultAudioEnabled = map.TryGetValue("DefaultAudioEnabled", out var a) && bool.TryParse(a, out var audio)
                ? audio : defaults.DefaultAudioEnabled,
            PairingCodeTimeoutSeconds = map.TryGetValue("PairingCodeTimeoutSeconds", out var t) && int.TryParse(t, out var timeout) && timeout is >= 30 and <= 600
                ? timeout : defaults.PairingCodeTimeoutSeconds,
            RequireApprovalForUnknownDevices = !map.TryGetValue("RequireApprovalForUnknownDevices", out var req) || !bool.TryParse(req, out var reqVal) || reqVal,
            AutoAcceptTrustedDevices = map.TryGetValue("AutoAcceptTrustedDevices", out var auto) && bool.TryParse(auto, out var autoVal) && autoVal,
            MaxReconnectAttempts = map.TryGetValue("MaxReconnectAttempts", out var r) && int.TryParse(r, out var retries) && retries is >= 0 and <= 10
                ? retries : defaults.MaxReconnectAttempts,
            SelectedTheme = map.TryGetValue("SelectedTheme", out var th) && Enum.TryParse<AppTheme>(th, true, out var parsedTh)
                ? parsedTh : defaults.SelectedTheme,
            HubServerModeEnabled = map.TryGetValue("HubServerModeEnabled", out var hub) && bool.TryParse(hub, out var hubVal) && hubVal,
            RemoteRelayUrl = map.TryGetValue("RemoteRelayUrl", out var relay) ? relay : string.Empty,
            AllowRemoteMediaControl = map.TryGetValue("AllowRemoteMediaControl", out var med) && bool.TryParse(med, out var medVal) && medVal,
            AllowRemoteDeviceControl = map.TryGetValue("AllowRemoteDeviceControl", out var ctrl) && bool.TryParse(ctrl, out var ctrlVal) && ctrlVal,
            AllowRemoteFileAccess = map.TryGetValue("AllowRemoteFileAccess", out var rf) && bool.TryParse(rf, out var rfVal) && rfVal,
            AllowMutualComm = !map.TryGetValue("AllowMutualCommV2", out var mc) || !bool.TryParse(mc, out var mcVal) || mcVal,
            LastSeenTourVersion = map.TryGetValue("LastSeenTourVersion", out var tv) ? tv : string.Empty,
            PreserveNativeResolution = !map.TryGetValue("PreserveNativeResolution", out var nat) || !bool.TryParse(nat, out var natVal) || natVal,
            PublicShareBaseUrl = map.TryGetValue("PublicShareBaseUrl", out var pubUrl) &&
                !string.IsNullOrWhiteSpace(pubUrl) &&
                !pubUrl.Contains("relay-production-3e213119.up.railway.app", StringComparison.OrdinalIgnoreCase) &&
                !pubUrl.Contains("universalcast-p2p.vercel.app", StringComparison.OrdinalIgnoreCase)
                ? pubUrl : AppSettings.DefaultPublicRelayUrl,
            UsePublicStunForWebRtc = !map.TryGetValue("UsePublicStunForWebRtc", out var st) || !bool.TryParse(st, out var stVal) || stVal,
            AdaptiveStreamingMode = map.TryGetValue("AdaptiveStreamingMode", out var am) && (am == "Performance" || am == "Quality")
                ? am : "Quality"
        };
    }

    public static (bool IsValid, string? ErrorMessage) ValidateSettings(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.DeviceName) || settings.DeviceName.Trim().Length > 64)
            return (false, "Device name must be between 1 and 64 characters.");

        if (settings.SignalingPort is < 1024 or > 65535)
            return (false, "Signaling port must be between 1024 and 65535.");

        if (settings.DefaultWidth is < 640 or > 3840 || settings.DefaultHeight is < 360 or > 2160)
            return (false, "Video resolution must be between 640×360 and 3840×2160.");

        if (settings.DefaultFps is not (15 or 24 or 30 or 60))
            return (false, "Frame rate must be 15, 24, 30, or 60 FPS.");

        if (settings.PairingCodeTimeoutSeconds is < 30 or > 600)
            return (false, "Pairing code timeout must be between 30 and 600 seconds.");

        if (settings.MaxReconnectAttempts is < 0 or > 10)
            return (false, "Reconnect attempts must be between 0 and 10.");

        return (true, null);
    }

    public void SaveSettings(AppSettings settings)
    {
        var (isValid, error) = ValidateSettings(settings);
        if (!isValid)
            throw new ArgumentException(error, nameof(settings));

        var entries = new Dictionary<string, string>
        {
            ["DeviceName"] = settings.DeviceName.Trim(),
            ["SignalingPort"] = settings.SignalingPort.ToString(),
            ["PreferredPairingMethod"] = settings.PreferredPairingMethod.ToString(),
            ["DefaultWidth"] = settings.DefaultWidth.ToString(),
            ["DefaultHeight"] = settings.DefaultHeight.ToString(),
            ["DefaultFps"] = settings.DefaultFps.ToString(),
            ["DefaultAudioEnabled"] = settings.DefaultAudioEnabled.ToString(),
            ["PairingCodeTimeoutSeconds"] = settings.PairingCodeTimeoutSeconds.ToString(),
            ["RequireApprovalForUnknownDevices"] = settings.RequireApprovalForUnknownDevices.ToString(),
            ["AutoAcceptTrustedDevices"] = settings.AutoAcceptTrustedDevices.ToString(),
            ["MaxReconnectAttempts"] = settings.MaxReconnectAttempts.ToString(),
            ["SelectedTheme"] = settings.SelectedTheme.ToString(),
            ["HubServerModeEnabled"] = settings.HubServerModeEnabled.ToString(),
            ["RemoteRelayUrl"] = settings.RemoteRelayUrl.Trim(),
            ["AllowRemoteMediaControl"] = settings.AllowRemoteMediaControl.ToString(),
            ["AllowRemoteDeviceControl"] = settings.AllowRemoteDeviceControl.ToString(),
            ["AllowRemoteFileAccess"] = settings.AllowRemoteFileAccess.ToString(),
            ["AllowMutualCommV2"] = settings.AllowMutualComm.ToString(),
            ["LastSeenTourVersion"] = settings.LastSeenTourVersion ?? string.Empty,
            ["PreserveNativeResolution"] = settings.PreserveNativeResolution.ToString(),
            ["PublicShareBaseUrl"] = settings.PublicShareBaseUrl.Trim(),
            ["UsePublicStunForWebRtc"] = settings.UsePublicStunForWebRtc.ToString(),
            ["AdaptiveStreamingMode"] = settings.AdaptiveStreamingMode == "Performance" ? "Performance" : "Quality"
        };

        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO settings (key, value) VALUES ($key, $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            var keyParam = cmd.Parameters.Add("$key", SqliteType.Text);
            var valParam = cmd.Parameters.Add("$value", SqliteType.Text);

            foreach (var (k, v) in entries)
            {
                keyParam.Value = k;
                valParam.Value = v;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    /// <summary>
    /// Resets preferences to safe defaults without weakening security or clearing trusted revocations (US-16).
    /// </summary>
    public AppSettings RestoreSafeDefaults()
    {
        var defaults = AppSettings.CreateSafeDefaults();
        SaveSettings(defaults);
        return defaults;
    }

    public IReadOnlyList<TrustedDevice> GetTrustedDevices()
    {
        var list = new List<TrustedDevice>();
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT device_id, display_name, platform, public_key_spki, fingerprint_hex,
                       paired_via, paired_at_utc, last_connected_utc
                FROM trusted_devices
                ORDER BY last_connected_utc DESC;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new TrustedDevice
                {
                    DeviceId = reader.GetString(0),
                    DisplayName = reader.GetString(1),
                    Platform = Enum.TryParse<PlatformKind>(reader.GetString(2), true, out var plat) ? plat : PlatformKind.Unknown,
                    PublicKeySpkiBase64 = reader.GetString(3),
                    FingerprintHex = reader.GetString(4),
                    PairedVia = Enum.TryParse<PairingMethod>(reader.GetString(5), true, out var pm) ? pm : PairingMethod.Lan,
                    PairedAtUtc = DateTimeOffset.Parse(reader.GetString(6)),
                    LastConnectedUtc = DateTimeOffset.Parse(reader.GetString(7))
                });
            }
        }
        return list;
    }

    public TrustedDevice? GetTrustedDevice(string deviceId)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT device_id, display_name, platform, public_key_spki, fingerprint_hex,
                       paired_via, paired_at_utc, last_connected_utc
                FROM trusted_devices WHERE device_id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", deviceId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;

            return new TrustedDevice
            {
                DeviceId = reader.GetString(0),
                DisplayName = reader.GetString(1),
                Platform = Enum.TryParse<PlatformKind>(reader.GetString(2), true, out var plat) ? plat : PlatformKind.Unknown,
                PublicKeySpkiBase64 = reader.GetString(3),
                FingerprintHex = reader.GetString(4),
                PairedVia = Enum.TryParse<PairingMethod>(reader.GetString(5), true, out var pm) ? pm : PairingMethod.Lan,
                PairedAtUtc = DateTimeOffset.Parse(reader.GetString(6)),
                LastConnectedUtc = DateTimeOffset.Parse(reader.GetString(7))
            };
        }
    }

    public void SaveTrustedDevice(TrustedDevice device)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO trusted_devices (
                    device_id, display_name, platform, public_key_spki, fingerprint_hex,
                    paired_via, paired_at_utc, last_connected_utc
                )
                VALUES ($id, $name, $platform, $spki, $fp, $via, $pairedAt, $lastConnected)
                ON CONFLICT(device_id) DO UPDATE SET
                    display_name = excluded.display_name,
                    platform = excluded.platform,
                    public_key_spki = excluded.public_key_spki,
                    fingerprint_hex = excluded.fingerprint_hex,
                    paired_via = excluded.paired_via,
                    last_connected_utc = excluded.last_connected_utc;
                """;
            cmd.Parameters.AddWithValue("$id", device.DeviceId);
            cmd.Parameters.AddWithValue("$name", device.DisplayName);
            cmd.Parameters.AddWithValue("$platform", device.Platform.ToString());
            cmd.Parameters.AddWithValue("$spki", device.PublicKeySpkiBase64);
            cmd.Parameters.AddWithValue("$fp", device.FingerprintHex);
            cmd.Parameters.AddWithValue("$via", device.PairedVia.ToString());
            cmd.Parameters.AddWithValue("$pairedAt", device.PairedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$lastConnected", device.LastConnectedUtc.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public bool RevokeTrustedDevice(string deviceId)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM trusted_devices WHERE device_id = $id;";
            cmd.Parameters.AddWithValue("$id", deviceId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    // --- Per-User SQLite Chat History (v2.0.0) ---

    public void SaveChatMessage(ChatEntry entry, string peerId, string peerName)
    {
        var msgId = string.IsNullOrWhiteSpace(entry.MessageId) ? Guid.NewGuid().ToString("N") : entry.MessageId;
        var safePeerId = string.IsNullOrWhiteSpace(peerId) ? "default" : peerId.Trim();
        var safePeerName = string.IsNullOrWhiteSpace(peerName) ? safePeerId : peerName.Trim();

        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO chat_messages (
                    message_id, peer_id, peer_name, sender, role, text,
                    audio_base64, duration_sec, sample_rate, is_mine, ts_ms, is_edited, is_deleted
                )
                VALUES ($id, $pid, $pname, $sender, $role, $text, $audio, $dur, $sr, $mine, $ts, $edited, $deleted)
                ON CONFLICT(message_id) DO UPDATE SET
                    text = excluded.text,
                    is_edited = excluded.is_edited,
                    is_deleted = excluded.is_deleted;
                """;
            cmd.Parameters.AddWithValue("$id", msgId);
            cmd.Parameters.AddWithValue("$pid", safePeerId);
            cmd.Parameters.AddWithValue("$pname", safePeerName);
            cmd.Parameters.AddWithValue("$sender", entry.Sender);
            cmd.Parameters.AddWithValue("$role", entry.Role);
            cmd.Parameters.AddWithValue("$text", entry.Text);
            cmd.Parameters.AddWithValue("$audio", entry.AudioBase64 ?? string.Empty);
            cmd.Parameters.AddWithValue("$dur", entry.DurationSec);
            cmd.Parameters.AddWithValue("$sr", entry.SampleRate);
            cmd.Parameters.AddWithValue("$mine", entry.IsMine ? 1 : 0);
            cmd.Parameters.AddWithValue("$ts", entry.TimestampMs);
            cmd.Parameters.AddWithValue("$edited", entry.IsEdited ? 1 : 0);
            cmd.Parameters.AddWithValue("$deleted", entry.IsDeleted ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<ChatEntry> GetChatMessages(string peerId, string? search = null, int limit = 200)
    {
        var list = new List<ChatEntry>();
        var safePeerId = string.IsNullOrWhiteSpace(peerId) ? "default" : peerId.Trim();
        var hasSearch = !string.IsNullOrWhiteSpace(search);
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = hasSearch
                ? """
                  SELECT sender, role, text, ts_ms, is_mine, audio_base64, duration_sec, sample_rate, message_id, peer_id, is_edited, is_deleted
                  FROM chat_messages
                  WHERE peer_id = $pid AND is_deleted = 0 AND text LIKE $q
                  ORDER BY ts_ms ASC LIMIT $lim;
                  """
                : """
                  SELECT sender, role, text, ts_ms, is_mine, audio_base64, duration_sec, sample_rate, message_id, peer_id, is_edited, is_deleted
                  FROM chat_messages
                  WHERE peer_id = $pid
                  ORDER BY ts_ms ASC LIMIT $lim;
                  """;
            cmd.Parameters.AddWithValue("$pid", safePeerId);
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 1000));
            if (hasSearch)
                cmd.Parameters.AddWithValue("$q", $"%{search!.Trim()}%");

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ChatEntry(
                    Sender: r.GetString(0),
                    Role: r.GetString(1),
                    Text: r.GetString(2),
                    TimestampMs: r.GetInt64(3),
                    IsMine: r.GetInt32(4) != 0,
                    AudioBase64: r.GetString(5),
                    DurationSec: r.GetInt32(6),
                    SampleRate: r.GetInt32(7),
                    MessageId: r.GetString(8),
                    PeerId: r.GetString(9),
                    IsEdited: r.GetInt32(10) != 0,
                    IsDeleted: r.GetInt32(11) != 0));
            }
        }
        return list;
    }

    public IReadOnlyList<ChatConversationSummary> GetChatConversations()
    {
        var list = new List<ChatConversationSummary>();
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT peer_id,
                       MAX(peer_name),
                       COUNT(*),
                       MAX(ts_ms),
                       (SELECT CASE WHEN c2.is_deleted = 1 THEN 'Message deleted'
                                    WHEN length(c2.audio_base64) > 0 THEN '🎙 Voice Note'
                                    ELSE c2.text END
                        FROM chat_messages c2
                        WHERE c2.peer_id = chat_messages.peer_id
                        ORDER BY c2.ts_ms DESC LIMIT 1)
                FROM chat_messages
                GROUP BY peer_id
                ORDER BY MAX(ts_ms) DESC;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ChatConversationSummary(
                    PeerId: r.GetString(0),
                    PeerName: r.GetString(1),
                    MessageCount: r.GetInt32(2),
                    LastTimestampMs: r.GetInt64(3),
                    LastPreview: r.IsDBNull(4) ? string.Empty : r.GetString(4)));
            }
        }
        return list;
    }

    public bool EditChatMessage(string messageId, string newText)
    {
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(newText))
            return false;
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE chat_messages SET text = $text, is_edited = 1 WHERE message_id = $id AND is_deleted = 0;";
            cmd.Parameters.AddWithValue("$id", messageId);
            cmd.Parameters.AddWithValue("$text", newText.Trim());
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public bool DeleteChatMessage(string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
            return false;
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE chat_messages SET text = '', audio_base64 = '', is_deleted = 1 WHERE message_id = $id;";
            cmd.Parameters.AddWithValue("$id", messageId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    // --- File Transfer History (SHA-256 verified, v2.0.0) ---

    public void SaveFileTransfer(FileTransferRecord rec)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO file_transfers (
                    transfer_id, peer_name, direction, file_name, size_bytes,
                    sha256, integrity_verified, status, local_path, ts_ms
                )
                VALUES ($id, $peer, $dir, $name, $size, $sha, $ok, $status, $path, $ts)
                ON CONFLICT(transfer_id) DO UPDATE SET
                    sha256 = excluded.sha256,
                    integrity_verified = excluded.integrity_verified,
                    status = excluded.status,
                    local_path = excluded.local_path;
                """;
            cmd.Parameters.AddWithValue("$id", rec.TransferId);
            cmd.Parameters.AddWithValue("$peer", rec.PeerName);
            cmd.Parameters.AddWithValue("$dir", rec.Direction);
            cmd.Parameters.AddWithValue("$name", rec.FileName);
            cmd.Parameters.AddWithValue("$size", rec.SizeBytes);
            cmd.Parameters.AddWithValue("$sha", rec.Sha256 ?? string.Empty);
            cmd.Parameters.AddWithValue("$ok", rec.IntegrityVerified ? 1 : 0);
            cmd.Parameters.AddWithValue("$status", rec.Status);
            cmd.Parameters.AddWithValue("$path", rec.LocalPath ?? string.Empty);
            cmd.Parameters.AddWithValue("$ts", rec.TimestampMs);
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<FileTransferRecord> GetFileTransfers(int limit = 100)
    {
        var list = new List<FileTransferRecord>();
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT transfer_id, peer_name, direction, file_name, size_bytes,
                       sha256, integrity_verified, status, local_path, ts_ms
                FROM file_transfers
                ORDER BY ts_ms DESC LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 500));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new FileTransferRecord(
                    TransferId: r.GetString(0),
                    PeerName: r.GetString(1),
                    Direction: r.GetString(2),
                    FileName: r.GetString(3),
                    SizeBytes: r.GetInt64(4),
                    Sha256: r.GetString(5),
                    IntegrityVerified: r.GetInt32(6) != 0,
                    Status: r.GetString(7),
                    LocalPath: r.GetString(8),
                    TimestampMs: r.GetInt64(9)));
            }
        }
        return list;
    }

    public bool DeleteFileTransfer(string transferId)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM file_transfers WHERE transfer_id = $id;";
            cmd.Parameters.AddWithValue("$id", transferId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
    }
}
