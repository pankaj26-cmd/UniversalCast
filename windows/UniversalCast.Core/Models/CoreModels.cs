using System.Text.Json;
using System.Text.Json.Serialization;

namespace UniversalCast.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PlatformKind
{
    Windows,
    Android,
    Unknown
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppTheme
{
    SpatialGlass,
    DaylightCrisp,
    StageFocus
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PairingMethod
{
    Lan,
    Bluetooth,
    QrCode,
    InvitationCode,
    ManualIp
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DeviceAvailability
{
    Online,
    Busy,
    Offline
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SessionState
{
    Idle,
    Discovering,
    PairingPending,
    AwaitingApproval,
    Negotiating,
    Streaming,
    Reconnecting,
    Error
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SessionRole
{
    None,
    Sender,
    Receiver
}

public sealed record DiscoveredDevice
{
    public required string DeviceId { get; init; }
    public required string DisplayName { get; init; }
    public PlatformKind Platform { get; init; } = PlatformKind.Unknown;
    public IReadOnlyList<string> HostAddresses { get; init; } = [];
    public int SignalingPort { get; init; } = 48210;
    public string FingerprintPreview { get; init; } = string.Empty;
    public IReadOnlyList<string> Capabilities { get; init; } = [];
    public DeviceAvailability Availability { get; init; } = DeviceAvailability.Online;
    public PairingMethod DiscoverySource { get; init; } = PairingMethod.Lan;
    public DateTimeOffset LastSeenUtc { get; init; } = DateTimeOffset.UtcNow;

    public string PrimaryHost => HostAddresses.Count > 0 ? HostAddresses[0] : string.Empty;
}

public sealed record TrustedDevice
{
    public required string DeviceId { get; init; }
    public required string DisplayName { get; init; }
    public PlatformKind Platform { get; init; } = PlatformKind.Unknown;
    public required string PublicKeySpkiBase64 { get; init; }
    public required string FingerprintHex { get; init; }
    public PairingMethod PairedVia { get; init; }
    public DateTimeOffset PairedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastConnectedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record StreamConfig
{
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 720;
    public int TargetFps { get; init; } = 30;
    public int MaxBitrateKbps { get; init; } = 4000;
    public bool AudioEnabled { get; init; } = false;
    public string VideoCodec { get; init; } = "VP8";
    public string? CaptureSourceId { get; init; }
    public string CaptureSourceName { get; init; } = "Primary Display";

    public static StreamConfig Baseline720p => new() { Width = 1280, Height = 720, TargetFps = 30, MaxBitrateKbps = 4000 };
    public static StreamConfig FullHd1080p => new() { Width = 1920, Height = 1080, TargetFps = 30, MaxBitrateKbps = 8000 };
}

public sealed record SessionStats
{
    public int ActualWidth { get; init; }
    public int ActualHeight { get; init; }
    public double ActualFps { get; init; }
    public double BitrateKbps { get; init; }
    public double RttMs { get; init; }
    public long FramesTransferred { get; init; }
    public TimeSpan Duration { get; init; }
    public string ResolutionLabel => ActualWidth > 0 && ActualHeight > 0 ? $"{ActualWidth}×{ActualHeight}" : "—";
}

public sealed record CaptureSourceInfo(
    string SourceId,
    string DisplayName,
    bool IsPrimary,
    bool IsWindow,
    int Width,
    int Height,
    bool IsSupported = true);

public sealed record BluetoothStatus(
    bool IsSupported,
    bool IsEnabled,
    bool HasPermission,
    string StatusMessage);

public sealed record LocalAddressInfo(
    string InterfaceName,
    string IpAddress,
    string InterfaceType,
    bool IsIpv6);

public sealed record AppSettings
{
    public string DeviceName { get; init; } = Environment.MachineName;
    public int SignalingPort { get; init; } = 48210;
    public PairingMethod PreferredPairingMethod { get; init; } = PairingMethod.Lan;
    public int DefaultWidth { get; init; } = 1280;
    public int DefaultHeight { get; init; } = 720;
    public int DefaultFps { get; init; } = 30;
    public bool DefaultAudioEnabled { get; init; } = false;
    public int PairingCodeTimeoutSeconds { get; init; } = 120;
    public bool RequireApprovalForUnknownDevices { get; init; } = true;
    public bool AutoAcceptTrustedDevices { get; init; } = false;
    public int MaxReconnectAttempts { get; init; } = 3;
    public AppTheme SelectedTheme { get; init; } = AppTheme.SpatialGlass;
    public bool HubServerModeEnabled { get; init; } = false;
    public string RemoteRelayUrl { get; init; } = string.Empty;
    public bool AllowRemoteMediaControl { get; init; } = false;
    public int SeekIntervalSeconds { get; init; } = 10; // Supported: 3, 5, 10, 15
    public bool AllowRemoteDeviceControl { get; init; } = false;
    public bool AllowRemoteFileAccess { get; init; } = false;
    public bool AllowMutualComm { get; init; } = true;
    public string LastSeenTourVersion { get; init; } = string.Empty;
    public bool PreserveNativeResolution { get; init; } = true;
    public const string DefaultPublicRelayUrl = "https://universalcast-relay.universalcast-relay.workers.dev";
    public const string DefaultWebAppUrl = "https://universalcast-p2p.vercel.app";
    public string PublicShareBaseUrl { get; init; } = DefaultPublicRelayUrl;
    public const string LegacyRailwayRelayUrl = "https://relay-production-3e213119.up.railway.app";
    public bool UsePublicStunForWebRtc { get; init; } = true;
    public string AdaptiveStreamingMode { get; init; } = "Quality"; // Quality or Performance

    public static readonly int[] AllowedSeekIntervals = [3, 5, 10, 15];

    public static int NormalizeSeekInterval(int seconds) => seconds switch
    {
        3 or 5 or 10 or 15 => seconds,
        _ => 10
    };

    public static AppSettings CreateSafeDefaults(string? deviceName = null) => new()
    {
        DeviceName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim(),
        SignalingPort = 48210,
        PreferredPairingMethod = PairingMethod.Lan,
        DefaultWidth = 1920,
        DefaultHeight = 1080,
        DefaultFps = 30,
        DefaultAudioEnabled = false,
        PairingCodeTimeoutSeconds = 120,
        RequireApprovalForUnknownDevices = true,
        AutoAcceptTrustedDevices = false,
        MaxReconnectAttempts = 3,
        SelectedTheme = AppTheme.SpatialGlass,
        HubServerModeEnabled = false,
        RemoteRelayUrl = string.Empty,
        AllowRemoteMediaControl = false,
        SeekIntervalSeconds = 10,
        AllowRemoteDeviceControl = false,
        AllowRemoteFileAccess = false,
        AllowMutualComm = true,
        LastSeenTourVersion = string.Empty,
        PreserveNativeResolution = true,
        PublicShareBaseUrl = DefaultPublicRelayUrl
    };
}

public sealed record PairingRequestInfo
{
    public required string RequestId { get; init; }
    public required string PeerDeviceId { get; init; }
    public required string PeerDisplayName { get; init; }
    public PlatformKind PeerPlatform { get; init; } = PlatformKind.Unknown;
    public required string PeerFingerprintHex { get; init; }
    public required string PeerPublicKeySpkiBase64 { get; init; }
    public PairingMethod Method { get; init; }
    public bool IsPreviouslyTrusted { get; init; }
    public DateTimeOffset RequestedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record PairingDecision(
    bool Approved,
    bool RememberAsTrusted,
    string Reason = "");

public sealed record ErrorInfo(
    string Code,
    string Title,
    string Message,
    string Guidance,
    bool Retryable = true);

public sealed record SignalingMessage
{
    [JsonPropertyName("v")]
    public int Version { get; init; } = 1;

    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("id")]
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("ts")]
    public long TimestampMs { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    [JsonPropertyName("nonce")]
    public string Nonce { get; init; } = string.Empty;

    [JsonPropertyName("payload")]
    public JsonElement Payload { get; init; }
}

public static class SignalingTypes
{
    public const string Hello = "hello";
    public const string PairRequest = "pair_request";
    public const string PairChallenge = "pair_challenge";
    public const string PairDecision = "pair_decision";
    public const string PairRevoke = "pair_revoke";
    public const string SessionStart = "session_start";
    public const string SessionReady = "session_ready";
    public const string SessionStop = "session_stop";
    public const string SdpOffer = "sdp_offer";
    public const string SdpAnswer = "sdp_answer";
    public const string IceCandidate = "ice_candidate";
    public const string StatsReport = "stats_report";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Error = "error";
    public const string HubJoinRoom = "hub_join_room";
    public const string HubPeerList = "hub_peer_list";
    public const string RemoteMediaControl = "remote_media_control";
    public const string RemoteInput = "remote_input";
    public const string RemoteFileListRequest = "remote_file_list_request";
    public const string RemoteFileListResponse = "remote_file_list_response";
    public const string RemoteFileOpen = "remote_file_open";
    public const string RemoteFileOpenResult = "remote_file_open_result";
    public const string RemoteFileDownloadRequest = "remote_file_download_request";
    public const string RemoteFileTransferStart = "remote_file_transfer_start";
    public const string RemoteFileTransferChunk = "remote_file_transfer_chunk";
    public const string RemoteFileTransferError = "remote_file_transfer_error";
    public const string ChatMessage = "chat_message";
}

public sealed record ChatEntry(
    string Sender,
    string Role,
    string Text,
    long TimestampMs,
    bool IsMine,
    string AudioBase64 = "",
    int DurationSec = 0,
    int SampleRate = 16000,
    string MessageId = "",
    string PeerId = "default",
    bool IsEdited = false,
    bool IsDeleted = false)
{
    public bool IsVoiceNote => !IsDeleted && !string.IsNullOrEmpty(AudioBase64);
    public string TimeLabel => DateTimeOffset.FromUnixTimeMilliseconds(TimestampMs).ToLocalTime().ToString("HH:mm");
    public string HeaderLabel => $"{(IsMine ? "You" : Sender)} · {TimeLabel}{(IsEdited && !IsDeleted ? " (edited)" : "")}";
    public string DisplayText => IsDeleted ? "Message deleted" : (IsVoiceNote ? $"🎙 Voice Note ({DurationSec}s)" : Text);
}

public sealed record ChatConversationSummary(
    string PeerId,
    string PeerName,
    string LastPreview,
    long LastTimestampMs,
    int MessageCount)
{
    public string TimeLabel => LastTimestampMs > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(LastTimestampMs).ToLocalTime().ToString("HH:mm")
        : "";
    public string DisplayLabel => $"{PeerName} ({MessageCount})";
}

public sealed record FileTransferRecord(
    string TransferId,
    string PeerName,
    string Direction, // "Send" or "Receive"
    string FileName,
    long SizeBytes,
    string Sha256,
    bool IntegrityVerified,
    string Status, // "Completed", "Failed", "Cancelled", "In Progress"
    string LocalPath,
    long TimestampMs)
{
    public string SizeLabel => SizeBytes < 1024 ? $"{SizeBytes} B"
        : SizeBytes < 1024 * 1024 ? $"{SizeBytes / 1024.0:0.0} KB"
        : SizeBytes < 1024L * 1024 * 1024 ? $"{SizeBytes / (1024.0 * 1024.0):0.0} MB"
        : $"{SizeBytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
    public string TimeLabel => DateTimeOffset.FromUnixTimeMilliseconds(TimestampMs).ToLocalTime().ToString("HH:mm");
    public string IntegrityLabel => string.IsNullOrWhiteSpace(Sha256) ? "—"
        : (IntegrityVerified ? $"SHA-256 ✓ ({Sha256[..Math.Min(10, Sha256.Length)]}…)" : "SHA-256 ✗ Mismatch");
}

public sealed record RemoteFileEntry(
    string Name,
    string Path,
    bool IsDirectory,
    long SizeBytes)
{
    public bool IsFile => !IsDirectory;
    public string Icon => IsDirectory ? "📁" : "📄";
    public string OpenButtonLabel => IsDirectory ? "Open" : "Play";
    public string SizeLabel => IsDirectory ? "Folder" : FormatBytes(SizeBytes);

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
    }
}

public sealed record RemoteFileListResponse(
    string Path,
    string ParentPath,
    bool Allowed,
    string Error,
    IReadOnlyList<RemoteFileEntry> Items);

public sealed record RemoteFileOpenResult(
    bool Ok,
    string Path,
    string Message);

public sealed record RemoteFileTransferStart(
    string TransferId,
    string FileName,
    long SizeBytes,
    string Sha256 = "");

public sealed record RemoteFileTransferChunk(
    string TransferId,
    int Index,
    string DataBase64,
    bool IsLast);

public sealed record RemoteFileTransferError(
    string TransferId,
    string Message);
