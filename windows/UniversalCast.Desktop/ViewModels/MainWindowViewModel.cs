using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Discovery;
using UniversalCast.Core.Files;
using UniversalCast.Core.Models;
using UniversalCast.Core.Pairing;
using UniversalCast.Core.Security;
using UniversalCast.Core.Signaling;
using UniversalCast.Core.Storage;
using UniversalCast.Core.Streaming;
using UniversalCast.Core.Updates;
using UniversalCast.Platform.Windows;

namespace UniversalCast.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private readonly LocalSettingsStore _store;
    private readonly DeviceIdentity _identity;
    private readonly SafeLogger _logger;
    private readonly QrPairingService _qrService;
    private readonly InvitationCodeService _inviteService;
    private readonly LanDiscoveryService _discovery;
    private readonly LocalSignalingServer _signalingServer;
    private readonly BridgeReceiverClient _bridgeReceiver;
    private readonly IScreenCaptureSource _captureSource;
    private readonly IBluetoothDiscoveryProvider _bluetoothProvider;
    private readonly UpdateChecker _updateChecker;
    private readonly WindowsAudioPlayer _audioPlayer = new();
    private WindowsAudioCapture? _audioCapture;
    private WindowsAudioCapture? _voiceCapture;
    private readonly DispatcherTimer _uiTimer;
    private DateTimeOffset _lastUpdateCheckUtc = DateTimeOffset.MinValue;
    private string _updateReleaseUrl = string.Empty;
    private string _updateWindowsAssetUrl = string.Empty;
    private bool _isDownloadingUpdate;

    private LocalSignalingClient? _activeClient;
    private SignalingPeerContext? _activeRxPeer;
    private CancellationTokenSource? _streamLoopCts;
    private CancellationTokenSource? _connectCts;
    private TaskCompletionSource<PairingDecision>? _pendingApprovalTcs;
    private (string Host, int Port, PairingMethod Method, string PeerName)? _lastEndpoint;
    private DateTimeOffset _qrExpiresAtUtc;
    private DateTimeOffset _inviteExpiresAtUtc;
    private DateTimeOffset? _sessionStartedUtc;
    private DateTimeOffset _lastRxWindowUtc = DateTimeOffset.UtcNow;
    private long _rxWindowFrames;
    private long _rxWindowBytes;
    private int _rxFrameBusy;

    [ObservableProperty] private string _selectedTab = "Dashboard";
    [ObservableProperty] private string _deviceName = string.Empty;
    [ObservableProperty] private string _fingerprintPreview = string.Empty;
    [ObservableProperty] private string _primaryEndpointText = string.Empty;
    [ObservableProperty] private string _networkSummary = "Checking local network...";
    [ObservableProperty] private string _bluetoothSummary = "Checking Bluetooth...";
    [ObservableProperty] private string _captureSummary = string.Empty;
    [ObservableProperty] private string _statusMessage = "Ready — 100% offline LAN mode";
    [ObservableProperty] private bool _isErrorBannerVisible;
    [ObservableProperty] private string _errorBannerTitle = string.Empty;
    [ObservableProperty] private string _errorBannerMessage = string.Empty;
    [ObservableProperty] private string _errorBannerGuidance = string.Empty;
    [ObservableProperty] private bool _isUpdateBannerVisible;
    [ObservableProperty] private string _updateBannerText = string.Empty;
    [ObservableProperty] private string _installedVersionText = $"v{UpdateChecker.CurrentAppVersion}";
    [ObservableProperty] private string _updateCheckStatus = "Click 'Check for Updates' to check for newer releases.";

    public bool IsDashboardTab => SelectedTab == "Dashboard";
    public bool IsCastTab => SelectedTab == "Cast";
    public bool IsReceiveTab => SelectedTab == "Receive";
    public bool IsChatTab => SelectedTab == "Chat";
    public bool IsFilesTab => SelectedTab == "Files";
    public bool IsSettingsTab => SelectedTab == "Settings";
    public bool IsDiagnosticsTab => SelectedTab == "Diagnostics";

    // Pairing & Cast Inputs
    [ObservableProperty] private DiscoveredDevice? _selectedPeer;
    [ObservableProperty] private string _manualIpInput = string.Empty;
    [ObservableProperty] private string _qrUriInput = string.Empty;
    [ObservableProperty] private string _inviteCodeInput = string.Empty;
    [ObservableProperty] private CaptureSourceInfo? _selectedCaptureSource;
    [ObservableProperty] private string _selectedResolution = "1280x720";
    [ObservableProperty] private int _selectedFps = 30;
    [ObservableProperty] private bool _audioEnabled;
    [ObservableProperty] private bool _isConnecting;
    [ObservableProperty] private bool _isCasting;
    [ObservableProperty] private bool _canReconnect;
    [ObservableProperty] private string _reconnectButtonText = "Reconnect Last";
    [ObservableProperty] private string _activeSessionLabel = "No active session";
    [ObservableProperty] private string _activeStatsText = "Resolution: — | FPS: — | Bitrate: — | Duration: 00:00";
    [ObservableProperty] private Bitmap? _senderPreviewBitmap;
    [ObservableProperty] private bool _hasSenderPreview;

    // Receive Mode
    [ObservableProperty] private bool _isReceiving;
    [ObservableProperty] private int _signalingPort = 48210;
    [ObservableProperty] private Bitmap? _qrCodeBitmap;
    [ObservableProperty] private string _qrPairingUri = string.Empty;
    [ObservableProperty] private string _qrCountdownText = "Not generated";
    [ObservableProperty] private string _activeInviteCode = "---- ----";
    [ObservableProperty] private string _inviteCountdownText = "Not generated";
    [ObservableProperty] private string _receiverStatusText = "Server stopped";
    [ObservableProperty] private Bitmap? _receivedFrameBitmap;
    [ObservableProperty] private bool _hasReceivedFrame;
    [ObservableProperty] private Avalonia.Media.Stretch _videoStretchMode = Avalonia.Media.Stretch.Uniform;
    [ObservableProperty] private bool _isVideoFullscreenFit = true;
    [ObservableProperty] private bool _isReceiverFullScreen;
    [ObservableProperty] private bool _isFullScreenControlsVisible = true;
    [ObservableProperty] private bool _isSplashVisible = true;
    [ObservableProperty] private double _splashOpacity = 1.0;

    public const string GitHubRepoUrl = "https://github.com/pankaj26-cmd/UniversalCast";
    public const string GitHubReleasesUrl = "https://github.com/pankaj26-cmd/UniversalCast/releases/latest";

    public event Action<bool>? FullScreenRequested;

    // Pending Approval Modal (US-15)
    [ObservableProperty] private bool _isApprovalDialogOpen;
    [ObservableProperty] private string _approvalPeerName = string.Empty;
    [ObservableProperty] private string _approvalPeerPlatform = string.Empty;
    [ObservableProperty] private string _approvalPeerMethod = string.Empty;
    [ObservableProperty] private string _approvalPeerFingerprint = string.Empty;

    // Settings (US-16)
    [ObservableProperty] private string _settingsDeviceName = string.Empty;
    [ObservableProperty] private string _settingsSignalingPort = "48210";
    [ObservableProperty] private PairingMethod _settingsPreferredPairing = PairingMethod.Lan;
    [ObservableProperty] private int _settingsTimeoutSeconds = 120;
    [ObservableProperty] private bool _settingsRequireApproval = true;
    [ObservableProperty] private bool _settingsAutoAcceptTrusted;
    [ObservableProperty] private bool _settingsHubServerMode;
    [ObservableProperty] private string _settingsRemoteRelayUrl = string.Empty;
    [ObservableProperty] private string _settingsPublicShareUrl = string.Empty;
    [ObservableProperty] private bool _settingsUsePublicStun = true;
    [ObservableProperty] private string _settingsAdaptiveMode = "Quality";
    [ObservableProperty] private string _shareBrowserLink = string.Empty;
    [ObservableProperty] private bool _isReceiverAudioMuted;
    [ObservableProperty] private string _receiverAudioButtonText = "🔊 Audio ON";
    [ObservableProperty] private bool _isSenderMicMuted;
    [ObservableProperty] private string _senderMicButtonText = "🎤 Mic ON";
    [ObservableProperty] private bool _settingsAllowMediaControl;
    [ObservableProperty] private int _settingsSeekIntervalSeconds = 10;
    [ObservableProperty] private int _selectedSeekIntervalSeconds = 10;
    [ObservableProperty] private string _seekBackButtonText = "⏪ 10s";
    [ObservableProperty] private string _seekForwardButtonText = "10s ⏩";
    public IReadOnlyList<int> SeekIntervalOptions { get; } = AppSettings.AllowedSeekIntervals;
    [ObservableProperty] private bool _settingsAllowRemoteControl;
    [ObservableProperty] private bool _settingsAllowRemoteFileAccess;
    [ObservableProperty] private bool _settingsAllowMutualComm;
    [ObservableProperty] private bool _settingsPreserveNativeRes = true;

    // Two-Way Voice Mic Talkback & Live Chat (every Cast, Receive & Fullscreen view)
    [ObservableProperty] private bool _isTalkMicOn;
    [ObservableProperty] private string _talkMicButtonText = "🔇 Talk Off";
    [ObservableProperty] private bool _isChatOpen;
    [ObservableProperty] private string _chatDraftText = string.Empty;
    [ObservableProperty] private int _unreadChatCount;
    [ObservableProperty] private string _chatButtonText = "💬 Chat";
    [ObservableProperty] private bool _isRecordingVoiceNote;
    [ObservableProperty] private string _voiceNoteButtonText = "🎙 Voice Note";
    [ObservableProperty] private string _relayBridgeStatusText = "Connecting to any-network relay...";
    [ObservableProperty] private string _bugReportText = string.Empty;
    [ObservableProperty] private string _bugScreenshotPath = string.Empty;
    [ObservableProperty] private string _bugScreenshotLabel = "No screenshot attached";
    [ObservableProperty] private string _bugReportStatus = "Found a bug? Attach a screenshot, describe it, and send directly to the owner.";
    [ObservableProperty] private bool _isSubmittingBugReport;
    [ObservableProperty] private int _ownerReportCount;
    [ObservableProperty] private bool _isOwnerReportAlertVisible;
    [ObservableProperty] private string _ownerReportAlertText = string.Empty;
    private string _bugScreenshotBase64 = string.Empty;
    private string _bugScreenshotMime = "image/png";
    private int _lastSeenOwnerReportCount;
    private DateTimeOffset _lastOwnerPollUtc = DateTimeOffset.MinValue;
    private WindowsAudioCapture? _voiceNoteCapture;
    private MemoryStream? _voiceNoteStream;
    private DateTimeOffset _voiceNoteStartedUtc;
    public ObservableCollection<ChatEntry> ChatMessages { get; } = [];
    public ObservableCollection<ChatConversationSummary> ChatConversations { get; } = [];
    public ObservableCollection<FileTransferRecord> FileTransferHistory { get; } = [];
    [ObservableProperty] private string _activeChatPeerId = "default";
    [ObservableProperty] private string _activeChatPeerName = "Connected Peer";
    [ObservableProperty] private ChatConversationSummary? _selectedChatConversation;
    [ObservableProperty] private string _chatSearchQuery = string.Empty;
    [ObservableProperty] private bool _isChatNotificationVisible;
    [ObservableProperty] private string _chatNotificationText = string.Empty;
    [ObservableProperty] private string _activeTransferProgressText = "No active file transfer.";
    [ObservableProperty] private int _activeTransferPercent;
    public IReadOnlyList<string> QuickEmojis { get; } = ["👍", "❤️", "😂", "🔥", "👏", "🎉", "🙏", "✨"];
    public IReadOnlyList<string> AdaptiveModeOptions { get; } = ["Quality", "Performance"];

    // First-Time After Update & Replayable Guided Tour
    [ObservableProperty] private bool _isGuidedTourOpen;
    [ObservableProperty] private int _tourStepIndex;
    [ObservableProperty] private string _tourStepTitle = string.Empty;
    [ObservableProperty] private string _tourStepBody = string.Empty;
    [ObservableProperty] private string _tourProgressLabel = string.Empty;
    [ObservableProperty] private bool _canTourGoBack;
    [ObservableProperty] private bool _canTourGoNext;
    [ObservableProperty] private bool _isTourLastStep;

    private static readonly (string Title, string Body)[] GuidedTourSteps =
    [
        ($"Welcome to UniversalCast v{UpdateChecker.CurrentAppVersion}!", "This quick tour shows what's new: sharper instant HD streaming, two-way voice mic talkback, live chat everywhere, and reliable mobile-to-mobile casting."),
        ("Cast Tab — Share to Any Device", "Select a discovered PC/phone, scan a QR, or enter an IP:Port. You can also share a browser link so friends without the app can view or cast."),
        ("Receive Tab — QR, Code & Fullscreen", "Share your QR or 8-char Invite Code. Use Full Screen (F11), media/volume controls, and browse/download files from the sender."),
        ("Two-Way Voice Mic & Live Chat", "Turn ON 'Allow Two-Way Voice Mic & Live Chat' in Settings (or click Enable Comm in Chat). Then tap Talk Mic and Chat on Cast, Receive, and Fullscreen!"),
        ("Settings, Themes & In-App Updates", "Switch between Spatial Glass, Daylight Crisp, and Stage Focus themes, keep native 1:1 resolution, and install updates right inside the app."),
        ("You're All Set!", "You can replay this Guided Tour anytime from Settings & Trust → Help & Guided Tour. © 2026 Pankaj (pankaj26-cmd).")
    ];

    // Remote File Browser (on Receiver)
    [ObservableProperty] private bool _isRemoteFilesOpen;
    [ObservableProperty] private string _remoteFilesCurrentPath = string.Empty;
    [ObservableProperty] private string _remoteFilesParentPath = string.Empty;
    [ObservableProperty] private string _remoteFilesStatusText = "Click 'Sender Files' while connected to browse.";
    public ObservableCollection<RemoteFileEntry> RemoteFileItems { get; } = [];
    private readonly Dictionary<string, (FileStream Stream, string FilePath, string FileName, long TotalBytes, long ReceivedBytes, string ExpectedSha256, DateTimeOffset StartedUtc)> _activeDownloads = new();
    [ObservableProperty] private string _logFilePathText = string.Empty;
    [ObservableProperty] private AppTheme _settingsSelectedTheme = AppTheme.SpatialGlass;
    [ObservableProperty] private string _settingsFeedback = string.Empty;

    // Live theme brush strings (instant switch without restart!)
    [ObservableProperty] private string _themeBg = "#12102C";
    [ObservableProperty] private string _themeChrome = "#191540";
    [ObservableProperty] private string _themeCard = "#231D57";
    [ObservableProperty] private string _themePanel = "#161238";
    [ObservableProperty] private string _themeBorder = "#4338CA";
    [ObservableProperty] private string _themeText = "#F8FAFC";
    [ObservableProperty] private string _themeMuted = "#C4B5FD";
    [ObservableProperty] private string _themeAccent = "#6366F1";
    [ObservableProperty] private string _themeAccentFg = "#FFFFFF";
    [ObservableProperty] private string _themeHighlight = "#38BDF8";

    public IReadOnlyList<AppTheme> ThemeOptions { get; } = [AppTheme.SpatialGlass, AppTheme.DaylightCrisp, AppTheme.StageFocus];

    public ObservableCollection<DiscoveredDevice> DiscoveredDevices { get; } = [];
    public ObservableCollection<LocalAddressInfo> LocalAddresses { get; } = [];
    public ObservableCollection<CaptureSourceInfo> CaptureSources { get; } = [];
    public ObservableCollection<TrustedDevice> TrustedDevices { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];

    public IReadOnlyList<string> ResolutionOptions { get; } = ["1280x720", "1920x1080", "2560x1440", "3840x2160"];
    public IReadOnlyList<int> FpsOptions { get; } = [15, 24, 30, 60];
    public IReadOnlyList<PairingMethod> PairingMethodOptions { get; } =
        [PairingMethod.Lan, PairingMethod.Bluetooth, PairingMethod.QrCode, PairingMethod.InvitationCode, PairingMethod.ManualIp];

    public MainWindowViewModel()
    {
        _store = new LocalSettingsStore();
        _identity = _store.LoadOrCreateIdentity();
        _logger = new SafeLogger();
        _qrService = new QrPairingService();
        _inviteService = new InvitationCodeService();
        _captureSource = new WindowsScreenCaptureSource();
        _bluetoothProvider = new WindowsBluetoothDiscoveryProvider();
        _updateChecker = new UpdateChecker(_logger);

        var settings = _store.LoadSettings();
        ApplySettingsToFields(settings);

        _discovery = new LanDiscoveryService(
            _identity.DeviceId,
            () => DeviceName,
            PlatformKind.Windows,
            settings.SignalingPort,
            _identity.FingerprintPreview,
            _logger);

        _signalingServer = new LocalSignalingServer(
            _identity,
            () => _store.LoadSettings(),
            _store,
            _qrService,
            _inviteService,
            _logger)
        {
            ApprovalHandler = HandleIncomingApprovalAsync
        };

        _logger.EntryLogged += entry =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                LogLines.Add($"[{entry.TimestampUtc:HH:mm:ss}] [{entry.Level}] [{entry.Category}] {entry.Message}");
                while (LogLines.Count > 200) LogLines.RemoveAt(0);
            });
        };

        _discovery.Registry.DevicesChanged += devices =>
        {
            Dispatcher.UIThread.Post(() => SyncDevices(devices));
        };

        _signalingServer.SessionStartRequested += (peer, cfg) =>
        {
            _activeRxPeer = peer;
            Dispatcher.UIThread.Post(() =>
            {
                ActiveChatPeerId = string.IsNullOrWhiteSpace(peer.PeerDeviceId) ? peer.PeerDisplayName : peer.PeerDeviceId;
                ActiveChatPeerName = peer.PeerDisplayName;
                ReloadActiveChatMessages();
                _sessionStartedUtc = DateTimeOffset.UtcNow;
                _lastRxWindowUtc = DateTimeOffset.UtcNow;
                _rxWindowFrames = 0;
                _rxWindowBytes = 0;
                ReceiverStatusText = $"LIVE encrypted stream from {peer.PeerDisplayName} ({cfg.Width}×{cfg.Height} @ {cfg.TargetFps} FPS)";
                ActiveSessionLabel = $"Receiving LIVE from {peer.PeerDisplayName} (AES-256-GCM)";
                StatusMessage = $"Receiving live encrypted video from {peer.PeerDisplayName}";
                SelectedTab = "Receive";
            });
        };

        _signalingServer.VideoFrameReceived += (_, frame) =>
        {
            if (frame.Flags == SessionFrameCipher.FlagPcmAudio || frame.Flags == SessionFrameCipher.FlagVoiceAudio)
            {
                var allowed = frame.Flags != SessionFrameCipher.FlagVoiceAudio || _store.LoadSettings().AllowMutualComm;
                if (allowed && !IsReceiverAudioMuted)
                    _audioPlayer.PlayPcm16(frame.Payload, frame.Width, frame.Height);
                return;
            }
            if (frame.Flags != SessionFrameCipher.FlagJpegVideo)
                return;

            _rxWindowFrames++;
            _rxWindowBytes += frame.Payload.Length;
            var now = DateTimeOffset.UtcNow;
            var elapsed = (now - _lastRxWindowUtc).TotalSeconds;
            if (elapsed >= 1.0)
            {
                var fps = _rxWindowFrames / elapsed;
                var kbps = (_rxWindowBytes * 8.0 / 1000.0) / elapsed;
                var dur = _sessionStartedUtc is { } s ? now - s : TimeSpan.Zero;
                _rxWindowFrames = 0;
                _rxWindowBytes = 0;
                _lastRxWindowUtc = now;
                Dispatcher.UIThread.Post(() =>
                {
                    ActiveStatsText = $"Resolution: {frame.Width}×{frame.Height} | FPS: {fps:0.0} | Bitrate: {kbps:0} kbps | Duration: {dur:mm\\:ss}";
                });
            }

            if (Interlocked.Exchange(ref _rxFrameBusy, 1) == 1)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    using var ms = new MemoryStream(frame.Payload);
                    var bmp = new Bitmap(ms);
                    var old = ReceivedFrameBitmap;
                    ReceivedFrameBitmap = bmp;
                    HasReceivedFrame = true;
                    old?.Dispose();
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _rxFrameBusy, 0);
                }
            });
        };

        _signalingServer.SessionStopped += (peer, reason) =>
        {
            if (ReferenceEquals(_activeRxPeer, peer)) _activeRxPeer = null;
            Dispatcher.UIThread.Post(() =>
            {
                if (IsReceiverFullScreen) ExitReceiverFullScreen();
                _sessionStartedUtc = null;
                HasReceivedFrame = false;
                var old = ReceivedFrameBitmap;
                ReceivedFrameBitmap = null;
                old?.Dispose();
                ReceiverStatusText = IsReceiving ? $"Listening on {PrimaryEndpointText} — session ended ({reason})" : "Server stopped";
                ActiveSessionLabel = "No active session";
                StatusMessage = $"Session ended: {reason}";
            });
        };

        _signalingServer.StatsReceived += (_, stats) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                ActiveStatsText = $"Resolution: {stats.ResolutionLabel} | FPS: {stats.ActualFps:0.0} | Bitrate: {stats.BitrateKbps:0} kbps | Duration: {stats.Duration:mm\\:ss}";
            });
        };

        _signalingServer.RemoteMediaControlRequested += (_, action) =>
        {
            if (HandleMicActionIfMatch(action)) return;
            if (WindowsRemoteControl.ExecuteMediaAction(action))
                _logger.Info("RemoteControl", $"Executed media action: {action}");
        };

        _signalingServer.RemoteInputRequested += (_, payload) =>
        {
            WindowsRemoteControl.ExecuteRemoteInput(payload);
        };

        _signalingServer.RemoteFileListRequested += async (peer, path) =>
        {
            var resp = RemoteFileService.ListDirectory(path);
            await _signalingServer.SendAsync(peer, SignalingTypes.RemoteFileListResponse, resp);
        };

        _signalingServer.RemoteFileOpenRequested += async (peer, path) =>
        {
            var res = RemoteFileService.OpenFileWithDefaultApp(path);
            await _signalingServer.SendAsync(peer, SignalingTypes.RemoteFileOpenResult, res);
            _logger.Info("RemoteFiles", res.Message);
        };

        _signalingServer.RemoteFileListReceived += (_, resp) =>
        {
            Dispatcher.UIThread.Post(() => ApplyRemoteFileList(resp));
        };

        _signalingServer.RemoteFileOpenResultReceived += (_, res) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                RemoteFilesStatusText = res.Message;
                StatusMessage = res.Message;
            });
        };

        _signalingServer.RemoteFileDownloadRequested += (peer, path) =>
        {
            _ = Task.Run(() => RemoteFileService.SendFileAsync(
                path,
                start => _signalingServer.SendAsync(peer, SignalingTypes.RemoteFileTransferStart, start),
                chunk => _signalingServer.SendAsync(peer, SignalingTypes.RemoteFileTransferChunk, chunk),
                err => _signalingServer.SendAsync(peer, SignalingTypes.RemoteFileTransferError, err)));
        };

        _signalingServer.RemoteFileTransferStarted += (_, st) => HandleIncomingTransferStart(st);
        _signalingServer.RemoteFileTransferChunkReceived += (_, ck) => HandleIncomingTransferChunk(ck);
        _signalingServer.RemoteFileTransferErrorReceived += (_, err) => HandleIncomingTransferError(err);
        _signalingServer.ChatMessageReceived += (_, entry) =>
        {
            if (_store.LoadSettings().AllowMutualComm)
                Dispatcher.UIThread.Post(() => AppendChatMessage(entry));
        };

        _bridgeReceiver = new BridgeReceiverClient(_identity, () => _store.LoadSettings(), _store, _qrService, _inviteService, _logger)
        {
            ApprovalHandler = HandleIncomingApprovalAsync
        };
        _bridgeReceiver.StatusChanged += msg => Dispatcher.UIThread.Post(() =>
        {
            RelayBridgeStatusText = msg;
            StatusMessage = msg;
        });
        _bridgeReceiver.SessionStarted += (peerName, cfg) => Dispatcher.UIThread.Post(() =>
        {
            ActiveChatPeerId = peerName;
            ActiveChatPeerName = peerName;
            ReloadActiveChatMessages();
            _sessionStartedUtc = DateTimeOffset.UtcNow;
            _lastRxWindowUtc = DateTimeOffset.UtcNow;
            _rxWindowFrames = 0;
            _rxWindowBytes = 0;
            ReceiverStatusText = $"ANY-NETWORK LIVE from {peerName} ({cfg.Width}×{cfg.Height} @ {cfg.TargetFps} FPS)";
            ActiveSessionLabel = $"Receiving LIVE from {peerName} (E2EE Relay)";
            StatusMessage = $"Receiving live encrypted video from {peerName} (Any Network)";
            SelectedTab = "Receive";
        });
        _bridgeReceiver.VideoFrameReceived += frame =>
        {
            if (frame.Flags == SessionFrameCipher.FlagPcmAudio || frame.Flags == SessionFrameCipher.FlagVoiceAudio)
            {
                var allowed = frame.Flags != SessionFrameCipher.FlagVoiceAudio || _store.LoadSettings().AllowMutualComm;
                if (allowed && !IsReceiverAudioMuted)
                    _audioPlayer.PlayPcm16(frame.Payload, frame.Width, frame.Height);
                return;
            }
            if (frame.Flags != SessionFrameCipher.FlagJpegVideo) return;

            _rxWindowFrames++;
            _rxWindowBytes += frame.Payload.Length;
            var now = DateTimeOffset.UtcNow;
            var elapsed = (now - _lastRxWindowUtc).TotalSeconds;
            if (elapsed >= 1.0)
            {
                var fps = _rxWindowFrames / elapsed;
                var kbps = (_rxWindowBytes * 8.0 / 1000.0) / elapsed;
                var dur = _sessionStartedUtc is { } s ? now - s : TimeSpan.Zero;
                _rxWindowFrames = 0;
                _rxWindowBytes = 0;
                _lastRxWindowUtc = now;
                Dispatcher.UIThread.Post(() =>
                {
                    ActiveStatsText = $"Resolution: {frame.Width}×{frame.Height} | FPS: {fps:0.0} | Bitrate: {kbps:0} kbps | Duration: {dur:mm\\:ss}";
                });
            }

            if (Interlocked.Exchange(ref _rxFrameBusy, 1) == 1) return;
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    using var ms = new MemoryStream(frame.Payload);
                    var bmp = new Bitmap(ms);
                    var old = ReceivedFrameBitmap;
                    ReceivedFrameBitmap = bmp;
                    HasReceivedFrame = true;
                    old?.Dispose();
                }
                catch { }
                finally { Interlocked.Exchange(ref _rxFrameBusy, 0); }
            });
        };
        _bridgeReceiver.SessionStopped += reason => Dispatcher.UIThread.Post(() =>
        {
            if (IsReceiverFullScreen) ExitReceiverFullScreen();
            _sessionStartedUtc = null;
            HasReceivedFrame = false;
            var old = ReceivedFrameBitmap;
            ReceivedFrameBitmap = null;
            old?.Dispose();
            ReceiverStatusText = $"Relay session ended ({reason})";
        });
        _bridgeReceiver.RemoteMediaControlRequested += action =>
        {
            if (HandleMicActionIfMatch(action)) return;
            WindowsRemoteControl.ExecuteMediaAction(action);
        };
        _bridgeReceiver.RemoteInputRequested += payload => WindowsRemoteControl.ExecuteRemoteInput(payload);
        _bridgeReceiver.RemoteFileListRequested += async path =>
        {
            await _bridgeReceiver.SendAsync(SignalingTypes.RemoteFileListResponse, RemoteFileService.ListDirectory(path));
        };
        _bridgeReceiver.RemoteFileOpenRequested += async path =>
        {
            await _bridgeReceiver.SendAsync(SignalingTypes.RemoteFileOpenResult, RemoteFileService.OpenFileWithDefaultApp(path));
        };
        _bridgeReceiver.RemoteFileDownloadRequested += path =>
        {
            _ = Task.Run(() => RemoteFileService.SendFileAsync(
                path,
                start => _bridgeReceiver.SendAsync(SignalingTypes.RemoteFileTransferStart, start),
                chunk => _bridgeReceiver.SendAsync(SignalingTypes.RemoteFileTransferChunk, chunk),
                err => _bridgeReceiver.SendAsync(SignalingTypes.RemoteFileTransferError, err)));
        };
        _bridgeReceiver.ChatMessageReceived += entry =>
        {
            if (_store.LoadSettings().AllowMutualComm)
                Dispatcher.UIThread.Post(() => AppendChatMessage(entry));
        };

        _signalingServer.SecurityAlert += err =>
        {
            Dispatcher.UIThread.Post(() => ShowError(err));
        };

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiTimer.Tick += (_, _) => UpdateCountdownsAndDuration();
        _uiTimer.Start();

        RefreshEnvironment();
        ReloadTrustedDevices();
        ReloadChatConversations();
        ReloadFileTransferHistory();
        // Start discovery AND receiver listener automatically so this PC is immediately reachable
        _discovery.Start();
        StartReceiveServerInternal(navigateToReceive: false);
        LogFilePathText = $"Parallel log file: {_logger.CurrentLogFilePath}";
        _ = CheckForUpdatesAsync();
        _ = RunLaunchSplashAsync();
        _logger.Info("App", $"UniversalCast v{UpdateChecker.CurrentAppVersion} ready ({DeviceName}, endpoint={PrimaryEndpointText}, fp={_identity.FingerprintPreview})");
    }

    partial void OnSelectedTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsDashboardTab));
        OnPropertyChanged(nameof(IsCastTab));
        OnPropertyChanged(nameof(IsReceiveTab));
        OnPropertyChanged(nameof(IsChatTab));
        OnPropertyChanged(nameof(IsFilesTab));
        OnPropertyChanged(nameof(IsSettingsTab));
        OnPropertyChanged(nameof(IsDiagnosticsTab));

        if (value == "Chat")
        {
            UnreadChatCount = 0;
            ChatButtonText = "💬 Chat";
            IsChatNotificationVisible = false;
            ReloadChatConversations();
            ReloadActiveChatMessages();
        }
        if (value == "Files")
            ReloadFileTransferHistory();
        if (value == "Receive" && !IsReceiving)
            StartReceiveServerInternal(navigateToReceive: false);
    }

    partial void OnSelectedChatConversationChanged(ChatConversationSummary? value)
    {
        if (value is null) return;
        ActiveChatPeerId = value.PeerId;
        ActiveChatPeerName = value.PeerName;
        ReloadActiveChatMessages();
    }

    partial void OnChatSearchQueryChanged(string value) => ReloadActiveChatMessages();

    partial void OnSelectedPeerChanged(DiscoveredDevice? value)
    {
        if (value is not null && !string.IsNullOrWhiteSpace(value.PrimaryHost))
        {
            ManualIpInput = $"{value.PrimaryHost}:{value.SignalingPort}";
            StatusMessage = $"Selected {value.DisplayName} ({ManualIpInput})";
        }
    }

    [RelayCommand] private void Navigate(string tab) => SelectedTab = tab;

    [RelayCommand] private void DismissError() => IsErrorBannerVisible = false;

    [RelayCommand]
    private void OpenGitHubRepo() => OpenExternalUrl(GitHubRepoUrl);

    [RelayCommand]
    private void OpenGitHubReleases() => OpenExternalUrl(GitHubReleasesUrl);

    private bool HandleMicActionIfMatch(string action)
    {
        switch (action.Trim().ToLowerInvariant())
        {
            case "mic_mute":
                Dispatcher.UIThread.Post(() => SetSenderMicMuted(true));
                return true;
            case "mic_unmute":
                Dispatcher.UIThread.Post(() => SetSenderMicMuted(false));
                return true;
            case "mic_toggle":
                Dispatcher.UIThread.Post(() => SetSenderMicMuted(!IsSenderMicMuted));
                return true;
            default:
                return false;
        }
    }

    private void SetSenderMicMuted(bool muted)
    {
        IsSenderMicMuted = muted;
        SenderMicButtonText = muted ? "🔇 Mic Muted" : "🎤 Mic ON";
        StatusMessage = muted ? "Microphone muted." : "Microphone unmuted.";
        _logger.Info("Audio", StatusMessage);
    }

    [RelayCommand]
    private void ToggleSenderMicMute() => SetSenderMicMuted(!IsSenderMicMuted);

    [RelayCommand]
    private void ToggleReceiverAudioMute()
    {
        IsReceiverAudioMuted = !IsReceiverAudioMuted;
        _audioPlayer.IsMuted = IsReceiverAudioMuted;
        ReceiverAudioButtonText = IsReceiverAudioMuted ? "🔇 Audio Muted" : "🔊 Audio ON";
        StatusMessage = IsReceiverAudioMuted ? "Receiver audio muted." : "Receiver audio enabled.";
    }

    private void AppendChatMessage(ChatEntry entry)
    {
        var peerId = string.IsNullOrWhiteSpace(entry.PeerId) || entry.PeerId == "default"
            ? (string.IsNullOrWhiteSpace(ActiveChatPeerId) ? (entry.IsMine ? "default" : entry.Sender) : ActiveChatPeerId)
            : entry.PeerId;
        var peerName = entry.IsMine ? ActiveChatPeerName : (string.IsNullOrWhiteSpace(entry.Sender) ? ActiveChatPeerName : entry.Sender);
        if (!entry.IsMine && ActiveChatPeerId == "default" && !string.IsNullOrWhiteSpace(entry.Sender))
        {
            ActiveChatPeerId = entry.Sender;
            ActiveChatPeerName = entry.Sender;
            peerId = entry.Sender;
        }
        var msgId = string.IsNullOrWhiteSpace(entry.MessageId) ? Guid.NewGuid().ToString("N") : entry.MessageId;
        var persisted = entry with { MessageId = msgId, PeerId = peerId };
        try { _store.SaveChatMessage(persisted, peerId, peerName); } catch { }

        ChatMessages.Add(persisted);
        while (ChatMessages.Count > 200) ChatMessages.RemoveAt(0);
        ReloadChatConversations();
        if (!entry.IsMine && !IsChatOpen && !IsChatTab)
        {
            UnreadChatCount++;
            ChatButtonText = $"💬 Chat ({UnreadChatCount})";
            ChatNotificationText = $"New message from {entry.Sender}: {entry.DisplayText}";
            IsChatNotificationVisible = true;
        }
    }

    private void ReloadChatConversations()
    {
        try
        {
            ChatConversations.Clear();
            foreach (var c in _store.GetChatConversations())
                ChatConversations.Add(c);
        }
        catch { }
    }

    private void ReloadActiveChatMessages()
    {
        try
        {
            ChatMessages.Clear();
            foreach (var m in _store.GetChatMessages(ActiveChatPeerId, ChatSearchQuery))
                ChatMessages.Add(m);
        }
        catch { }
    }

    private void ReloadFileTransferHistory()
    {
        try
        {
            FileTransferHistory.Clear();
            foreach (var r in _store.GetFileTransfers())
                FileTransferHistory.Add(r);
        }
        catch { }
    }

    [RelayCommand]
    private void InsertEmoji(string emoji) => ChatDraftText = (ChatDraftText ?? string.Empty) + emoji;

    [RelayCommand]
    private void DeleteChatMessage(ChatEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.MessageId)) return;
        _store.DeleteChatMessage(entry.MessageId);
        ReloadActiveChatMessages();
        ReloadChatConversations();
    }

    [RelayCommand]
    private void DismissChatNotification() => IsChatNotificationVisible = false;

    [RelayCommand]
    private void OpenChatFromNotification()
    {
        IsChatNotificationVisible = false;
        SelectedTab = "Chat";
    }

    [RelayCommand]
    private void ToggleChat()
    {
        IsChatOpen = !IsChatOpen;
        if (IsChatOpen)
        {
            UnreadChatCount = 0;
            ChatButtonText = "💬 Chat";
        }
    }

    [RelayCommand]
    private void CloseChat() => IsChatOpen = false;

    [RelayCommand]
    private void EnableMutualCommQuick()
    {
        SettingsAllowMutualComm = true;
        SaveSettings();
        StatusMessage = "Two-way voice mic & live chat enabled!";
    }

    [RelayCommand]
    private async Task SendChatAsync()
    {
        var txt = (ChatDraftText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(txt)) return;
        if (!_store.LoadSettings().AllowMutualComm)
        {
            StatusMessage = "Enable 'Allow Two-Way Voice Mic & Live Chat' in Settings first.";
            return;
        }
        ChatDraftText = string.Empty;
        var entry = new ChatEntry(DeviceName, _activeClient is not null ? "sender" : "receiver", txt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), true);
        AppendChatMessage(entry);
        if (_activeClient is not null && _activeClient.IsConnected)
            await _activeClient.SendChatMessageAsync(DeviceName, txt, "sender");
        if (_activeRxPeer is not null && _activeRxPeer.Socket.State == System.Net.WebSockets.WebSocketState.Open)
            await _signalingServer.SendChatMessageAsync(_activeRxPeer, DeviceName, txt, "receiver");
        if (_bridgeReceiver.HasActiveSession)
            await _bridgeReceiver.SendChatMessageAsync(DeviceName, txt, "receiver");
    }

    [RelayCommand]
    private async Task ToggleVoiceNoteAsync()
    {
        if (IsRecordingVoiceNote)
        {
            IsRecordingVoiceNote = false;
            VoiceNoteButtonText = "🎙 Voice Note";
            _voiceNoteCapture?.Dispose();
            _voiceNoteCapture = null;
            var pcm = _voiceNoteStream?.ToArray() ?? [];
            _voiceNoteStream?.Dispose();
            _voiceNoteStream = null;
            if (pcm.Length < 3200)
            {
                StatusMessage = "Voice note too short — speak at least 1 second.";
                return;
            }
            var durSec = Math.Max(1, (int)(DateTimeOffset.UtcNow - _voiceNoteStartedUtc).TotalSeconds);
            var b64 = Convert.ToBase64String(pcm);
            var entry = new ChatEntry(DeviceName, _activeClient is not null ? "sender" : "receiver", "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), true, b64, durSec, WindowsAudioCapture.SampleRate);
            AppendChatMessage(entry);
            if (_activeClient is not null && _activeClient.IsConnected)
                await _activeClient.SendChatMessageAsync(DeviceName, "", "sender", audioBase64: b64, durationSec: durSec, sampleRate: WindowsAudioCapture.SampleRate);
            if (_activeRxPeer is not null && _activeRxPeer.Socket.State == System.Net.WebSockets.WebSocketState.Open)
                await _signalingServer.SendChatMessageAsync(_activeRxPeer, DeviceName, "", "receiver", audioBase64: b64, durationSec: durSec, sampleRate: WindowsAudioCapture.SampleRate);
            if (_bridgeReceiver.HasActiveSession)
                await _bridgeReceiver.SendChatMessageAsync(DeviceName, "", "receiver", audioBase64: b64, durationSec: durSec, sampleRate: WindowsAudioCapture.SampleRate);
            StatusMessage = $"Voice note ({durSec}s) sent!";
        }
        else
        {
            _voiceNoteStream?.Dispose();
            _voiceNoteStream = new MemoryStream();
            _voiceNoteStartedUtc = DateTimeOffset.UtcNow;
            _voiceNoteCapture?.Dispose();
            _voiceNoteCapture = new WindowsAudioCapture();
            _voiceNoteCapture.AudioChunkCaptured += pcm =>
            {
                if (IsRecordingVoiceNote && _voiceNoteStream is not null && _voiceNoteStream.Length < 320_000)
                    _voiceNoteStream.Write(pcm, 0, pcm.Length);
            };
            if (_voiceNoteCapture.Start())
            {
                IsRecordingVoiceNote = true;
                VoiceNoteButtonText = "⏹ Stop & Send";
                StatusMessage = "Recording voice note... click Stop & Send when done.";
            }
            else
            {
                _voiceNoteCapture.Dispose();
                _voiceNoteCapture = null;
                StatusMessage = "Could not open microphone to record voice note.";
            }
        }
    }

    [RelayCommand]
    private void PlayVoiceNote(ChatEntry entry)
    {
        if (!entry.IsVoiceNote) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var pcm = Convert.FromBase64String(entry.AudioBase64);
                for (var offset = 0; offset < pcm.Length; offset += 3200)
                {
                    var len = Math.Min(3200, pcm.Length - offset);
                    var chunk = new byte[len];
                    Buffer.BlockCopy(pcm, offset, chunk, 0, len);
                    _audioPlayer.PlayPcm16(chunk, entry.SampleRate > 0 ? entry.SampleRate : 16000, 1);
                    await Task.Delay(90);
                }
            }
            catch { }
        });
    }

    [RelayCommand]
    private void ToggleTalkMic()
    {
        if (IsTalkMicOn)
        {
            _voiceCapture?.Dispose();
            _voiceCapture = null;
            IsTalkMicOn = false;
            TalkMicButtonText = "🔇 Talk Off";
            StatusMessage = "Talk Mic muted.";
            return;
        }
        if (!_store.LoadSettings().AllowMutualComm)
        {
            StatusMessage = "Enable 'Allow Two-Way Voice Mic & Live Chat' in Settings first.";
            return;
        }
        _voiceCapture?.Dispose();
        _voiceCapture = new WindowsAudioCapture();
        _voiceCapture.AudioChunkCaptured += pcm =>
        {
            if (!IsTalkMicOn) return;
            if (_activeClient is not null && _activeClient.IsConnected)
                _ = _activeClient.SendEncryptedVoiceFrameAsync(pcm, WindowsAudioCapture.SampleRate, WindowsAudioCapture.Channels);
            if (_activeRxPeer is not null && _activeRxPeer.Socket.State == System.Net.WebSockets.WebSocketState.Open)
                _ = _signalingServer.SendEncryptedVoiceFrameAsync(_activeRxPeer, pcm, WindowsAudioCapture.SampleRate, WindowsAudioCapture.Channels);
            if (_bridgeReceiver.HasActiveSession)
                _ = _bridgeReceiver.SendEncryptedVoiceFrameAsync(pcm, WindowsAudioCapture.SampleRate, WindowsAudioCapture.Channels);
        };
        if (_voiceCapture.Start())
        {
            IsTalkMicOn = true;
            TalkMicButtonText = "🎤 Talk ON";
            StatusMessage = "Talk Mic ON — speaking live!";
            _logger.Info("Voice", "Two-way talkback mic started.");
        }
        else
        {
            _voiceCapture.Dispose();
            _voiceCapture = null;
            StatusMessage = "Could not open microphone device.";
        }
    }

    private void SyncTourStep()
    {
        var idx = Math.Clamp(TourStepIndex, 0, GuidedTourSteps.Length - 1);
        TourStepIndex = idx;
        TourStepTitle = GuidedTourSteps[idx].Title;
        TourStepBody = GuidedTourSteps[idx].Body;
        TourProgressLabel = $"Step {idx + 1} of {GuidedTourSteps.Length}";
        CanTourGoBack = idx > 0;
        CanTourGoNext = idx < GuidedTourSteps.Length - 1;
        IsTourLastStep = idx == GuidedTourSteps.Length - 1;
    }

    [RelayCommand]
    private void OpenGuidedTour()
    {
        TourStepIndex = 0;
        SyncTourStep();
        IsGuidedTourOpen = true;
    }

    [RelayCommand]
    private void TourNext()
    {
        if (TourStepIndex < GuidedTourSteps.Length - 1)
        {
            TourStepIndex++;
            SyncTourStep();
        }
    }

    [RelayCommand]
    private void TourBack()
    {
        if (TourStepIndex > 0)
        {
            TourStepIndex--;
            SyncTourStep();
        }
    }

    [RelayCommand]
    private void OpenOwnerReports()
    {
        IsOwnerReportAlertVisible = false;
        var pub = string.IsNullOrWhiteSpace(SettingsPublicShareUrl) ? AppSettings.DefaultPublicRelayUrl : SettingsPublicShareUrl.Trim().TrimEnd('/');
        OpenExternalUrl($"{pub}/owner/reports");
    }

    [RelayCommand]
    private void DismissOwnerReportAlert() => IsOwnerReportAlertVisible = false;

    [RelayCommand]
    private async Task AttachBugScreenshotAsync()
    {
        try
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop ||
                desktop.MainWindow?.StorageProvider is not { } sp) return;
            var files = await sp.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = "Select Bug Screenshot",
                AllowMultiple = false,
                FileTypeFilter = [Avalonia.Platform.Storage.FilePickerFileTypes.ImageAll]
            });
            var file = files.FirstOrDefault();
            if (file is null) return;
            await using var stream = await file.OpenReadAsync();
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            if (ms.Length > 3 * 1024 * 1024)
            {
                BugReportStatus = "Screenshot is larger than 3 MB — pick a smaller image.";
                return;
            }
            _bugScreenshotBase64 = Convert.ToBase64String(ms.ToArray());
            var name = file.Name;
            _bugScreenshotMime = name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                ? "image/jpeg" : "image/png";
            BugScreenshotPath = name;
            BugScreenshotLabel = $"Attached: {name} ({ms.Length / 1024} KB)";
        }
        catch (Exception ex) { BugReportStatus = $"Could not attach screenshot: {ex.Message}"; }
    }

    [RelayCommand]
    private async Task SubmitBugReportAsync()
    {
        if (IsSubmittingBugReport) return;
        var desc = (BugReportText ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(desc))
        {
            BugReportStatus = "Please write a short description of the issue first.";
            return;
        }
        IsSubmittingBugReport = true;
        BugReportStatus = "Sending report to owner...";
        try
        {
            var pub = string.IsNullOrWhiteSpace(SettingsPublicShareUrl) ? AppSettings.DefaultPublicRelayUrl : SettingsPublicShareUrl.Trim().TrimEnd('/');
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                appVersion = UpdateChecker.CurrentAppVersion,
                platform = "Windows",
                deviceName = DeviceName,
                description = desc,
                mimeType = _bugScreenshotMime,
                screenshotBase64 = _bugScreenshotBase64
            });
            using var resp = await http.PostAsync($"{pub}/api/report", new StringContent(payload, System.Text.Encoding.UTF8, "application/json"));
            if (resp.IsSuccessStatusCode)
            {
                var reportId = string.Empty;
                try
                {
                    var body = await resp.Content.ReadAsStringAsync();
                    using var doc = System.Text.Json.JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("id", out var idEl))
                        reportId = idEl.GetString() ?? string.Empty;
                }
                catch { }
                BugReportText = string.Empty;
                _bugScreenshotBase64 = string.Empty;
                BugScreenshotLabel = "No screenshot attached";
                var idSuffix = string.IsNullOrWhiteSpace(reportId) ? string.Empty : $" (ID #{reportId})";
                BugReportStatus = $"✅ Bug report submitted{idSuffix}! Only you see this confirmation.";
                OwnerReportAlertText = $"✅ Bug Raised{idSuffix} — submitted from this session only.";
                IsOwnerReportAlertVisible = true;
            }
            else
            {
                BugReportStatus = $"Could not send report (HTTP {(int)resp.StatusCode}).";
            }
        }
        catch (Exception ex) { BugReportStatus = $"Send failed: {ex.Message}"; }
        finally { IsSubmittingBugReport = false; }
    }

    private async Task PollOwnerReportsAsync()
    {
        try
        {
            var pub = string.IsNullOrWhiteSpace(SettingsPublicShareUrl) ? AppSettings.DefaultPublicRelayUrl : SettingsPublicShareUrl.Trim().TrimEnd('/');
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            var json = await http.GetStringAsync($"{pub}/api/report?slim=1");
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("count", out var cEl))
            {
                var count = cEl.GetInt32();
                Dispatcher.UIThread.Post(() =>
                {
                    OwnerReportCount = count;
                    if (count > _lastSeenOwnerReportCount)
                    {
                        OwnerReportAlertText = $"🐛 {count} bug report(s) waiting for review in Owner Inbox!";
                        IsOwnerReportAlertVisible = true;
                        _lastSeenOwnerReportCount = count;
                    }
                });
            }
        }
        catch { }
    }

    [RelayCommand]
    private void FinishGuidedTour()
    {
        IsGuidedTourOpen = false;
        var current = _store.LoadSettings();
        _store.SaveSettings(current with { LastSeenTourVersion = UpdateChecker.CurrentAppVersion });
    }

    [RelayCommand]
    private async Task CopyShareLinkAsync()
    {
        UpdateShareBrowserLink();
        if (string.IsNullOrWhiteSpace(ShareBrowserLink))
            return;
        try
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow?.Clipboard is { } cb)
            {
                await cb.SetTextAsync(ShareBrowserLink);
                StatusMessage = $"Copied share link: {ShareBrowserLink}";
                _logger.Info("WebCast", "Copied browser cast share link to clipboard");
            }
        }
        catch { }
    }

    private void UpdateShareBrowserLink()
    {
        var code = InvitationCodeService.NormalizeCode(ActiveInviteCode);
        var hasCode = !string.IsNullOrWhiteSpace(code) && ActiveInviteCode != "---- ----";
        ShareBrowserLink = hasCode ? $"{AppSettings.DefaultWebAppUrl}/?room={code}" : AppSettings.DefaultWebAppUrl;
    }

    [RelayCommand]
    private async Task OpenUpdateDownloadAsync()
    {
        if (_isDownloadingUpdate)
            return;

        if (string.IsNullOrWhiteSpace(_updateWindowsAssetUrl))
        {
            // Stay STRICTLY in-app — never route the user out to GitHub!
            UpdateBannerText = "No .exe installer attached on this GitHub Release yet (in-app update only).";
            UpdateCheckStatus = "In-app download unavailable: latest GitHub Release has no .exe asset uploaded yet.";
            _logger.Warn("Updates", "Skipped external redirect because release has no .exe asset.");
            return;
        }

        _isDownloadingUpdate = true;
        UpdateBannerText = "Downloading update inside app... 0%";
        UpdateCheckStatus = "Downloading update inside app... 0%";
        var tempExe = Path.Combine(Path.GetTempPath(), $"UniversalCast-update-{Guid.NewGuid():N}.exe");
        var downloaded = await _updateChecker.DownloadFileWithProgressAsync(
            _updateWindowsAssetUrl,
            tempExe,
            pct => Dispatcher.UIThread.Post(() =>
            {
                UpdateBannerText = $"Downloading update inside app... {pct}%";
                UpdateCheckStatus = $"Downloading update inside app... {pct}%";
            }));

        _isDownloadingUpdate = false;
        if (downloaded is null)
        {
            UpdateBannerText = "In-app download failed — check internet and retry.";
            UpdateCheckStatus = "In-app download failed. Stayed in app (no browser redirect).";
            return;
        }

        UpdateBannerText = "Installing update & restarting...";
        if (UpdateChecker.LaunchSelfUpdate(downloaded))
        {
            Environment.Exit(0);
        }
        else
        {
            UpdateCheckStatus = $"Downloaded update to {downloaded} — run it to finish updating.";
        }
    }

    private bool IsActiveRxPeerOpen => _activeRxPeer is not null && _activeRxPeer.Socket.State == System.Net.WebSockets.WebSocketState.Open;

    private bool _syncingSeekInterval;

    partial void OnSelectedSeekIntervalSecondsChanged(int value)
    {
        var norm = AppSettings.NormalizeSeekInterval(value);
        SeekBackButtonText = $"⏪ {norm}s";
        SeekForwardButtonText = $"{norm}s ⏩";
        if (_syncingSeekInterval) return;
        _syncingSeekInterval = true;
        try
        {
            SettingsSeekIntervalSeconds = norm;
            var cur = _store.LoadSettings();
            if (cur.SeekIntervalSeconds != norm)
            {
                _store.SaveSettings(cur with { SeekIntervalSeconds = norm });
                StatusMessage = $"Seek interval set to ±{norm}s";
            }
        }
        finally { _syncingSeekInterval = false; }
    }

    partial void OnSettingsSeekIntervalSecondsChanged(int value)
    {
        if (_syncingSeekInterval) return;
        _syncingSeekInterval = true;
        try
        {
            var norm = AppSettings.NormalizeSeekInterval(value);
            SelectedSeekIntervalSeconds = norm;
            SeekBackButtonText = $"⏪ {norm}s";
            SeekForwardButtonText = $"{norm}s ⏩";
        }
        finally { _syncingSeekInterval = false; }
    }

    [RelayCommand]
    private async Task SendReceiverMediaActionAsync(string action)
    {
        var effectiveAction = action switch
        {
            "seek_back" => $"seek_back:{AppSettings.NormalizeSeekInterval(SelectedSeekIntervalSeconds)}",
            "seek_forward" => $"seek_forward:{AppSettings.NormalizeSeekInterval(SelectedSeekIntervalSeconds)}",
            _ => action
        };
        if (IsActiveRxPeerOpen)
        {
            await _signalingServer.SendAsync(_activeRxPeer!, SignalingTypes.RemoteMediaControl, new { action = effectiveAction });
            StatusMessage = $"Sent control (LAN): {effectiveAction}";
        }
        else if (_bridgeReceiver.HasActiveSession)
        {
            await _bridgeReceiver.SendAsync(SignalingTypes.RemoteMediaControl, new { action = effectiveAction });
            StatusMessage = $"Sent control (Relay): {effectiveAction}";
        }
        else if (_activeClient is not null && _activeClient.IsConnected)
        {
            await _activeClient.SendRemoteMediaControlAsync(effectiveAction);
            StatusMessage = $"Sent control (Cast): {effectiveAction}";
        }
        else
        {
            StatusMessage = "No active session connected — connect a sender first.";
        }
    }

    [RelayCommand]
    private async Task OpenRemoteFilesBrowserAsync()
    {
        IsRemoteFilesOpen = true;
        await RequestRemoteFilesAsync(RemoteFilesCurrentPath);
    }

    [RelayCommand]
    private void CloseRemoteFilesBrowser() => IsRemoteFilesOpen = false;

    [RelayCommand]
    private async Task BrowseRemoteRootAsync() => await RequestRemoteFilesAsync("");

    [RelayCommand]
    private async Task BrowseRemoteParentAsync() => await RequestRemoteFilesAsync(RemoteFilesParentPath);

    [RelayCommand]
    private async Task RefreshRemoteFilesAsync() => await RequestRemoteFilesAsync(RemoteFilesCurrentPath);

    [RelayCommand]
    private async Task OpenOrBrowseRemoteEntryAsync(RemoteFileEntry entry)
    {
        if (entry.IsDirectory)
        {
            await RequestRemoteFilesAsync(entry.Path);
            return;
        }

        RemoteFilesStatusText = $"Opening {entry.Name} on sender...";
        try
        {
            if (IsActiveRxPeerOpen)
                await _signalingServer.SendAsync(_activeRxPeer!, SignalingTypes.RemoteFileOpen, new { path = entry.Path });
            else if (_bridgeReceiver.HasActiveSession)
                await _bridgeReceiver.SendAsync(SignalingTypes.RemoteFileOpen, new { path = entry.Path });
            else if (_activeClient is not null && _activeClient.IsConnected)
                await _activeClient.RequestRemoteFileOpenAsync(entry.Path);
            else
                RemoteFilesStatusText = "Not connected to a sender device.";
        }
        catch (Exception ex)
        {
            RemoteFilesStatusText = $"Could not send open request: {ex.Message}";
        }
    }

    private async Task RequestRemoteFilesAsync(string path)
    {
        RemoteFilesStatusText = "Loading sender files...";
        try
        {
            if (IsActiveRxPeerOpen)
                await _signalingServer.SendAsync(_activeRxPeer!, SignalingTypes.RemoteFileListRequest, new { path });
            else if (_bridgeReceiver.HasActiveSession)
                await _bridgeReceiver.SendAsync(SignalingTypes.RemoteFileListRequest, new { path });
            else if (_activeClient is not null && _activeClient.IsConnected)
                await _activeClient.RequestRemoteFileListAsync(path);
            else
                RemoteFilesStatusText = "Connect a sender device first to browse its files.";
        }
        catch (Exception ex)
        {
            RemoteFilesStatusText = $"Failed to list files: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenReceivedDownloadsFolder()
    {
        try
        {
            var dir = RemoteFileService.GetReceiveDownloadsDirectory();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch { }
    }

    [RelayCommand]
    private async Task DownloadRemoteFileAsync(RemoteFileEntry entry)
    {
        if (entry.IsDirectory)
        {
            await RequestRemoteFilesAsync(entry.Path);
            return;
        }

        RemoteFilesStatusText = $"Requesting download: {entry.Name}...";
        try
        {
            if (IsActiveRxPeerOpen)
                await _signalingServer.SendAsync(_activeRxPeer!, SignalingTypes.RemoteFileDownloadRequest, new { path = entry.Path });
            else if (_bridgeReceiver.HasActiveSession)
                await _bridgeReceiver.SendAsync(SignalingTypes.RemoteFileDownloadRequest, new { path = entry.Path });
            else if (_activeClient is not null && _activeClient.IsConnected)
                await _activeClient.RequestRemoteFileDownloadAsync(entry.Path);
            else
                RemoteFilesStatusText = "Not connected to a sender device.";
        }
        catch (Exception ex)
        {
            RemoteFilesStatusText = $"Download request failed: {ex.Message}";
        }
    }

    private void HandleIncomingTransferStart(RemoteFileTransferStart st)
    {
        try
        {
            var dir = RemoteFileService.GetReceiveDownloadsDirectory();
            var target = RemoteFileService.GetUniqueDestinationPath(dir, st.FileName);
            var fs = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            lock (_activeDownloads)
                _activeDownloads[st.TransferId] = (fs, target, Path.GetFileName(target), st.SizeBytes, 0L, st.Sha256 ?? string.Empty, DateTimeOffset.UtcNow);

            Dispatcher.UIThread.Post(() =>
            {
                ActiveTransferPercent = 0;
                ActiveTransferProgressText = $"Downloading {st.FileName}... 0%";
                RemoteFilesStatusText = $"Downloading {st.FileName}... 0%";
                StatusMessage = $"Downloading {st.FileName}...";
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => RemoteFilesStatusText = $"Could not create local file: {ex.Message}");
        }
    }

    private void HandleIncomingTransferChunk(RemoteFileTransferChunk ck)
    {
        (FileStream Stream, string FilePath, string FileName, long TotalBytes, long ReceivedBytes, string ExpectedSha256, DateTimeOffset StartedUtc) state;
        lock (_activeDownloads)
        {
            if (!_activeDownloads.TryGetValue(ck.TransferId, out state))
                return;
        }

        try
        {
            if (!string.IsNullOrEmpty(ck.DataBase64))
            {
                var bytes = Convert.FromBase64String(ck.DataBase64);
                state.Stream.Write(bytes, 0, bytes.Length);
                state.ReceivedBytes += bytes.Length;
            }

            if (ck.IsLast)
            {
                state.Stream.Flush();
                state.Stream.Dispose();
                lock (_activeDownloads) _activeDownloads.Remove(ck.TransferId);
                var hasExpected = !string.IsNullOrWhiteSpace(state.ExpectedSha256);
                var verified = hasExpected && RemoteFileService.VerifySha256(state.FilePath, state.ExpectedSha256);
                var actualSha = hasExpected
                    ? state.ExpectedSha256
                    : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(state.FilePath))).ToLowerInvariant();
                var statusLabel = hasExpected ? (verified ? "Completed (SHA-256 ✓)" : "SHA-256 Mismatch!") : "Completed";
                try
                {
                    _store.SaveFileTransfer(new FileTransferRecord(
                        ck.TransferId, ActiveChatPeerName, "Receive", state.FileName,
                        state.ReceivedBytes, actualSha, !hasExpected || verified, statusLabel,
                        state.FilePath, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                }
                catch { }
                Dispatcher.UIThread.Post(() =>
                {
                    ActiveTransferPercent = 100;
                    ActiveTransferProgressText = $"✅ {state.FileName} — {statusLabel}";
                    RemoteFilesStatusText = $"Saved to Downloads\\UniversalCast\\{state.FileName} ({statusLabel})";
                    StatusMessage = $"File received: {state.FileName} ({statusLabel})";
                    ReloadFileTransferHistory();
                });
                _logger.Info("FileTransfer", $"Saved received file: {state.FilePath} ({state.ReceivedBytes} B, {statusLabel})");
            }
            else
            {
                lock (_activeDownloads) _activeDownloads[ck.TransferId] = state;
                var pct = state.TotalBytes > 0 ? (int)Math.Clamp(state.ReceivedBytes * 100L / state.TotalBytes, 0, 99) : 0;
                var elapsed = Math.Max(0.1, (DateTimeOffset.UtcNow - state.StartedUtc).TotalSeconds);
                var kbps = (state.ReceivedBytes / 1024.0) / elapsed;
                Dispatcher.UIThread.Post(() =>
                {
                    ActiveTransferPercent = pct;
                    ActiveTransferProgressText = $"Downloading {state.FileName}... {pct}% ({kbps:0} KB/s)";
                    RemoteFilesStatusText = $"Downloading {state.FileName}... {pct}% ({state.ReceivedBytes / 1024} KB · {kbps:0} KB/s)";
                });
            }
        }
        catch (Exception ex)
        {
            try { state.Stream.Dispose(); } catch { }
            lock (_activeDownloads) _activeDownloads.Remove(ck.TransferId);
            Dispatcher.UIThread.Post(() => RemoteFilesStatusText = $"Transfer failed: {ex.Message}");
        }
    }

    private void HandleIncomingTransferError(RemoteFileTransferError err)
    {
        lock (_activeDownloads)
        {
            if (_activeDownloads.Remove(err.TransferId, out var st))
                try { st.Stream.Dispose(); } catch { }
        }
        Dispatcher.UIThread.Post(() =>
        {
            RemoteFilesStatusText = err.Message;
            StatusMessage = err.Message;
        });
    }

    private void ApplyRemoteFileList(RemoteFileListResponse resp)
    {
        RemoteFileItems.Clear();
        RemoteFilesCurrentPath = resp.Path;
        RemoteFilesParentPath = resp.ParentPath;
        if (!resp.Allowed)
        {
            RemoteFilesStatusText = string.IsNullOrWhiteSpace(resp.Error)
                ? "Remote file access is disabled on the sender device."
                : resp.Error;
            return;
        }
        if (!string.IsNullOrWhiteSpace(resp.Error))
        {
            RemoteFilesStatusText = resp.Error;
            return;
        }
        foreach (var item in resp.Items)
            RemoteFileItems.Add(item);
        RemoteFilesStatusText = string.IsNullOrWhiteSpace(resp.Path)
            ? $"Sender Folders ({resp.Items.Count})"
            : $"{resp.Path} ({resp.Items.Count} item(s))";
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            Directory.CreateDirectory(_logger.LogDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _logger.LogDirectory,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private static void OpenExternalUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private async Task RunLaunchSplashAsync()
    {
        try
        {
            await Task.Delay(2000);
            for (var step = 10; step >= 0; step--)
            {
                var op = step / 10.0;
                Dispatcher.UIThread.Post(() => SplashOpacity = op);
                await Task.Delay(30);
            }
            Dispatcher.UIThread.Post(() =>
            {
                IsSplashVisible = false;
                if (_store.LoadSettings().LastSeenTourVersion != UpdateChecker.CurrentAppVersion)
                    OpenGuidedTour();
            });
        }
        catch
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsSplashVisible = false;
                if (_store.LoadSettings().LastSeenTourVersion != UpdateChecker.CurrentAppVersion)
                    OpenGuidedTour();
            });
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        _lastUpdateCheckUtc = DateTimeOffset.UtcNow;
        UpdateCheckStatus = "Checking for updates...";
        var info = await _updateChecker.CheckForUpdateAsync();
        if (info.IsUpdateAvailable)
        {
            _updateReleaseUrl = info.ReleaseUrl;
            _updateWindowsAssetUrl = info.WindowsAssetUrl;
            Dispatcher.UIThread.Post(() =>
            {
                UpdateBannerText = $"Update available: v{info.LatestVersion} (installed: v{info.CurrentVersion}). This reminder stays visible until updated.";
                UpdateCheckStatus = info.StatusMessage;
                IsUpdateBannerVisible = true;
            });
            _logger.Info("Updates", $"Newer version v{info.LatestVersion} detected (current v{info.CurrentVersion})");
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsUpdateBannerVisible = false;
                UpdateCheckStatus = info.StatusMessage;
            });
            _logger.Info("Updates", info.StatusMessage);
        }
    }

    [RelayCommand]
    private void SelectPeerAndCast(DiscoveredDevice? device)
    {
        var peer = device ?? SelectedPeer;
        if (peer is null)
            return;
        SelectedPeer = peer;
        ManualIpInput = $"{peer.PrimaryHost}:{peer.SignalingPort}";
        SelectedTab = "Cast";
    }

    [RelayCommand]
    private async Task RefreshDiscoveryAsync()
    {
        RefreshEnvironment();
        await _discovery.RefreshAsync();
        SyncDevices(_discovery.Registry.GetDevices());

        if (LocalAddresses.Count == 0)
            ShowError(ErrorCatalog.NoLocalNetwork());
        else if (DiscoveredDevices.Count == 0)
            StatusMessage = $"Scanning LAN from {PrimaryEndpointText} — no other devices found yet. Use IP/QR/Code on both devices.";
        else
            StatusMessage = $"Found {DiscoveredDevices.Count} local device(s)";
    }

    [RelayCommand]
    private void PreviewLocalCapture()
    {
        if (_captureSource is not WindowsScreenCaptureSource winCap)
            return;

        var dims = SelectedResolution.Split('x');
        var frame = winCap.CaptureFrameJpeg(SelectedCaptureSource?.SourceId, int.Parse(dims[0]), int.Parse(dims[1]), 65L);
        if (frame is null)
        {
            ShowError(ErrorCatalog.CapturePermissionDenied("Windows"));
            return;
        }

        using var ms = new MemoryStream(frame.Value.JpegBytes);
        var bmp = new Bitmap(ms);
        var old = SenderPreviewBitmap;
        SenderPreviewBitmap = bmp;
        HasSenderPreview = true;
        old?.Dispose();
        StatusMessage = $"Screen capture OK ({frame.Value.Width}×{frame.Value.Height}, {frame.Value.JpegBytes.Length / 1024} KB JPEG)";
    }

    [RelayCommand]
    private void StartReceiveMode() => StartReceiveServerInternal(navigateToReceive: true);

    private void StartReceiveServerInternal(bool navigateToReceive)
    {
        if (navigateToReceive)
            SelectedTab = "Receive";

        if (IsReceiving)
            return;

        try
        {
            DismissError();
            var settings = _store.LoadSettings();
            try
            {
                _signalingServer.Start(port: settings.SignalingPort);
            }
            catch (System.Net.Sockets.SocketException)
            {
                // Port already taken (e.g., testing 2 instances on one PC) -> bind ephemeral port!
                _signalingServer.Start(port: 0);
                _logger.Warn("Signaling", $"Port {settings.SignalingPort} busy; using port {_signalingServer.ListeningPort}");
            }

            SignalingPort = _signalingServer.ListeningPort;
            IsReceiving = true;
            RefreshEnvironment();
            ReceiverStatusText = $"Listening on {PrimaryEndpointText} — ready for Windows & Android connections";
            RegenerateInviteCode();
            RegenerateQr();
            StatusMessage = $"Receiver ready at {PrimaryEndpointText}";
        }
        catch (Exception ex)
        {
            ShowError(new ErrorInfo("SERVER_START_FAILED", "Could not start receiver", ex.Message,
                "Check Windows Firewall or change the signaling port in Settings."));
        }
    }

    [RelayCommand]
    private async Task StopReceiveModeAsync()
    {
        if (!IsReceiving)
            return;

        await _signalingServer.StopActiveSessionsAsync();
        await _signalingServer.DisposeAsync();
        _activeRxPeer = null;
        IsReceiving = false;
        HasReceivedFrame = false;
        var old = ReceivedFrameBitmap;
        ReceivedFrameBitmap = null;
        old?.Dispose();
        _sessionStartedUtc = null;
        ReceiverStatusText = "Server stopped";
        QrCountdownText = "Not active";
        InviteCountdownText = "Not active";
        ActiveSessionLabel = "No active session";
        StatusMessage = "Receive mode stopped";
        _logger.Info("Signaling", "Receiver stopped cleanly");
    }

    [RelayCommand]
    private void ToggleVideoFit()
    {
        IsVideoFullscreenFit = !IsVideoFullscreenFit;
        VideoStretchMode = IsVideoFullscreenFit ? Avalonia.Media.Stretch.Uniform : Avalonia.Media.Stretch.UniformToFill;
    }

    [RelayCommand]
    private void ToggleFullScreenControls() => IsFullScreenControlsVisible = !IsFullScreenControlsVisible;

    [RelayCommand]
    private void ToggleReceiverFullScreen()
    {
        IsReceiverFullScreen = !IsReceiverFullScreen;
        if (IsReceiverFullScreen) IsFullScreenControlsVisible = true;
        FullScreenRequested?.Invoke(IsReceiverFullScreen);
    }

    [RelayCommand]
    private void ExitReceiverFullScreen()
    {
        if (!IsReceiverFullScreen) return;
        IsReceiverFullScreen = false;
        FullScreenRequested?.Invoke(false);
    }

    [RelayCommand]
    private void RegenerateQr()
    {
        RefreshEnvironment();
        var hosts = LocalAddresses.Where(a => !a.IsIpv6).Select(a => a.IpAddress).ToArray();
        if (hosts.Length == 0)
            hosts = ["127.0.0.1"];

        var settings = _store.LoadSettings();
        // ALWAYS synchronize QR code and Invite Code expiry so they never disagree!
        RegenerateInviteCode();

        var port = IsReceiving ? _signalingServer.ListeningPort : settings.SignalingPort;
        var pubRelay = string.IsNullOrWhiteSpace(settings.PublicShareBaseUrl) ? AppSettings.DefaultPublicRelayUrl : settings.PublicShareBaseUrl;
        var bridgeCode = ActiveInviteCode == "---- ----" ? string.Empty : InvitationCodeService.NormalizeCode(ActiveInviteCode);
        var (payload, uri) = _qrService.CreatePairingQr(
            _identity,
            DeviceName,
            hosts,
            port,
            TimeSpan.FromSeconds(settings.PairingCodeTimeoutSeconds),
            relayUrl: pubRelay,
            bridgeCode: bridgeCode);

        QrPairingUri = uri;
        _qrExpiresAtUtc = _inviteExpiresAtUtc;

        var pngBytes = QrPairingService.RenderQrPng(uri, pixelsPerModule: 7);
        using var ms = new MemoryStream(pngBytes);
        QrCodeBitmap = new Bitmap(ms);
        UpdateShareBrowserLink();
        UpdateCountdownsAndDuration();
        _logger.Info("Pairing", $"Generated fresh QR code for {hosts[0]}:{port}");
    }

    [RelayCommand]
    private void RegenerateInviteCode()
    {
        var settings = _store.LoadSettings();
        var issue = _inviteService.IssueCode(TimeSpan.FromSeconds(settings.PairingCodeTimeoutSeconds));
        ActiveInviteCode = issue.DisplayCode;
        _inviteExpiresAtUtc = issue.ExpiresAtUtc;
        var pubRelay = string.IsNullOrWhiteSpace(settings.PublicShareBaseUrl) ? AppSettings.DefaultPublicRelayUrl : settings.PublicShareBaseUrl;
        _bridgeReceiver.Register(pubRelay, issue.DisplayCode);
        UpdateShareBrowserLink();
        UpdateCountdownsAndDuration();
        _logger.Info("Pairing", "Generated fresh single-use invitation code (registered on any-network relay)");
    }

    [RelayCommand]
    private void ApproveOnce() => CompleteApproval(new PairingDecision(true, false, "Approved once"));

    [RelayCommand]
    private void ApproveAndTrust() => CompleteApproval(new PairingDecision(true, true, "Approved and trusted"));

    [RelayCommand]
    private void RejectPairing() => CompleteApproval(new PairingDecision(false, false, "Rejected by user"));

    private void CompleteApproval(PairingDecision decision)
    {
        IsApprovalDialogOpen = false;
        _pendingApprovalTcs?.TrySetResult(decision);
        _pendingApprovalTcs = null;
        ReloadTrustedDevices();
    }

    private Task<PairingDecision> HandleIncomingApprovalAsync(PairingRequestInfo req)
    {
        var tcs = new TaskCompletionSource<PairingDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            _pendingApprovalTcs = tcs;
            ApprovalPeerName = req.PeerDisplayName;
            ApprovalPeerPlatform = req.PeerPlatform.ToString();
            ApprovalPeerMethod = req.Method.ToString();
            ApprovalPeerFingerprint = req.PeerFingerprintHex.Length >= 16 ? req.PeerFingerprintHex[..16] : req.PeerFingerprintHex;
            IsApprovalDialogOpen = true;
        });
        return tcs.Task;
    }

    [RelayCommand]
    private async Task ConnectAndCastAsync()
    {
        if (IsConnecting || IsCasting)
            return;

        DismissError();
        string? host = null;
        var port = 48210;
        var method = PairingMethod.Lan;
        string? qrToken = null;
        string? inviteCode = string.IsNullOrWhiteSpace(InviteCodeInput) ? null : InviteCodeInput.Trim();

        var settings = _store.LoadSettings();
        var defaultRelay = string.IsNullOrWhiteSpace(settings.PublicShareBaseUrl) ? AppSettings.DefaultPublicRelayUrl : settings.PublicShareBaseUrl;
        string? relayFallback = null;
        string? bridgeCodeFallback = null;

        // 1. QR URI pasted
        if (!string.IsNullOrWhiteSpace(QrUriInput))
        {
            var qrParsed = QrPairingService.ParseUri(QrUriInput);
            if (!qrParsed.IsValid || qrParsed.Payload is null)
            {
                ShowError(qrParsed.Error ?? ErrorCatalog.QrInvalid());
                return;
            }
            host = qrParsed.Payload.HostAddresses.FirstOrDefault() ?? "127.0.0.1";
            port = qrParsed.Payload.Port;
            qrToken = qrParsed.Payload.Token;
            relayFallback = string.IsNullOrWhiteSpace(qrParsed.Payload.RelayUrl) ? defaultRelay : qrParsed.Payload.RelayUrl;
            bridgeCodeFallback = qrParsed.Payload.BridgeCode;
            method = PairingMethod.QrCode;
        }
        // 1b. Helpful UX: Invite Code pasted into Manual IP box
        else if (!string.IsNullOrWhiteSpace(ManualIpInput) && InvitationCodeService.IsValidFormat(ManualIpInput) && inviteCode is null)
        {
            await ConnectAndStreamToEndpointAsync("0.0.0.0", 0, PairingMethod.InvitationCode, null, ManualIpInput.Trim(), relayUrlFallback: defaultRelay, bridgeCodeFallback: ManualIpInput.Trim());
            return;
        }
        // 2. Manual IP entered (optionally with Invitation Code)
        else if (!string.IsNullOrWhiteSpace(ManualIpInput))
        {
            var parsed = ManualIpValidator.Parse(ManualIpInput);
            if (!parsed.IsValid)
            {
                ShowError(parsed.Error ?? ErrorCatalog.InvalidIpFormat(ManualIpInput));
                return;
            }
            host = parsed.Host;
            port = parsed.Port;
            method = inviteCode is not null ? PairingMethod.InvitationCode : PairingMethod.ManualIp;
            if (inviteCode is not null)
            {
                relayFallback = defaultRelay;
                bridgeCodeFallback = inviteCode;
            }
        }
        // 3. Discovered LAN peer selected
        else if (SelectedPeer is not null)
        {
            host = SelectedPeer.PrimaryHost;
            port = SelectedPeer.SignalingPort;
            method = inviteCode is not null ? PairingMethod.InvitationCode : SelectedPeer.DiscoverySource;
        }
        // 4. Invitation Code only -> try LAN first, automatically fall back to Global E2EE Relay Bridge!
        else if (inviteCode is not null)
        {
            if (!InvitationCodeService.IsValidFormat(inviteCode))
            {
                ShowError(ErrorCatalog.InviteInvalid());
                return;
            }
            var foundPeer = await TryLocateReceiverByInviteCodeAsync(inviteCode);
            if (foundPeer is not null)
            {
                IsCasting = true;
                return;
            }
            StatusMessage = $"Connecting via Global Encrypted Relay with code {inviteCode}...";
            await ConnectAndStreamToEndpointAsync("0.0.0.0", 0, PairingMethod.InvitationCode, null, inviteCode, relayUrlFallback: defaultRelay, bridgeCodeFallback: inviteCode);
            return;
        }
        else
        {
            ShowError(ErrorCatalog.IsolatedNetwork());
            return;
        }

        if (method == PairingMethod.InvitationCode && !InvitationCodeService.IsValidFormat(inviteCode ?? ""))
        {
            ShowError(ErrorCatalog.InviteInvalid());
            return;
        }

        await ConnectAndStreamToEndpointAsync(host, port, method, qrToken, inviteCode, relayUrlFallback: relayFallback, bridgeCodeFallback: bridgeCodeFallback);
    }

    private async Task<DiscoveredDevice?> TryLocateReceiverByInviteCodeAsync(string inviteCode)
    {
        await _discovery.RefreshAsync();
        var candidates = _discovery.Registry.GetDevices()
            .Where(d => d.Availability == DeviceAvailability.Online && !string.IsNullOrWhiteSpace(d.PrimaryHost))
            .ToArray();

        if (candidates.Length == 0)
            return null;

        StatusMessage = $"Searching {candidates.Length} local device(s) for invitation code...";
        foreach (var candidate in candidates)
        {
            var ok = await ConnectAndStreamToEndpointAsync(candidate.PrimaryHost, candidate.SignalingPort, PairingMethod.InvitationCode, null, inviteCode, suppressFailureBanner: true);
            if (ok) return candidate;
        }

        return null;
    }

    private async Task<bool> ConnectAndStreamToEndpointAsync(
        string host,
        int port,
        PairingMethod method,
        string? qrToken,
        string? inviteCode,
        bool suppressFailureBanner = false,
        string? relayUrlFallback = null,
        string? bridgeCodeFallback = null)
    {
        _connectCts = new CancellationTokenSource();
        IsConnecting = true;
        var useBridgeOnly = port <= 0 && !string.IsNullOrWhiteSpace(bridgeCodeFallback);
        StatusMessage = useBridgeOnly
            ? $"Connecting via Global Encrypted Relay ({bridgeCodeFallback})..."
            : $"Connecting to {host}:{port}...";

        try
        {
            var viaBridge = useBridgeOnly;
            if (!useBridgeOnly)
            {
                var probe = await ManualIpValidator.ProbeTcpAsync(host, port, TimeSpan.FromSeconds(string.IsNullOrWhiteSpace(bridgeCodeFallback) ? 4 : 2.5), _connectCts.Token);
                if (!probe.IsReachable)
                {
                    if (!string.IsNullOrWhiteSpace(bridgeCodeFallback))
                    {
                        viaBridge = true;
                        StatusMessage = "Direct LAN unreachable — switching to Global Encrypted Relay...";
                    }
                    else
                    {
                        if (!suppressFailureBanner)
                            ShowError(probe.Error ?? ErrorCatalog.EndpointUnreachable(host, port));
                        return false;
                    }
                }
            }

            _activeClient = new LocalSignalingClient(_identity, DeviceName, _logger);
            _activeClient.ErrorReceived += err => Dispatcher.UIThread.Post(() =>
            {
                if (!suppressFailureBanner) ShowError(err);
            });
            _activeClient.RemoteMediaControlReceived += action =>
            {
                if (_store.LoadSettings().AllowRemoteMediaControl)
                {
                    if (HandleMicActionIfMatch(action)) return;
                    if (WindowsRemoteControl.ExecuteMediaAction(action))
                        _logger.Info("RemoteControl", $"Executed media/volume action from receiver: {action}");
                }
            };
            _activeClient.RemoteFileListRequested += async path =>
            {
                if (!_store.LoadSettings().AllowRemoteFileAccess)
                {
                    var denied = new RemoteFileListResponse(path, "", false, "Remote file access is disabled in Settings & Trust on this PC.", []);
                    if (_activeClient is not null && _activeClient.IsConnected)
                        await _activeClient.SendRemoteFileListResponseAsync(denied);
                    return;
                }
                var resp = RemoteFileService.ListDirectory(path);
                if (_activeClient is not null && _activeClient.IsConnected)
                    await _activeClient.SendRemoteFileListResponseAsync(resp);
            };
            _activeClient.RemoteFileOpenRequested += async path =>
            {
                if (!_store.LoadSettings().AllowRemoteFileAccess)
                {
                    var denied = new RemoteFileOpenResult(false, path, "Remote file access is disabled in Settings & Trust on this PC.");
                    if (_activeClient is not null && _activeClient.IsConnected)
                        await _activeClient.SendRemoteFileOpenResultAsync(denied);
                    return;
                }
                var res = RemoteFileService.OpenFileWithDefaultApp(path);
                if (_activeClient is not null && _activeClient.IsConnected)
                    await _activeClient.SendRemoteFileOpenResultAsync(res);
                _logger.Info("RemoteFiles", res.Message);
            };
            _activeClient.RemoteFileListReceived += resp => Dispatcher.UIThread.Post(() => ApplyRemoteFileList(resp));
            _activeClient.RemoteFileOpenResultReceived += res => Dispatcher.UIThread.Post(() =>
            {
                RemoteFilesStatusText = res.Message;
                StatusMessage = res.Message;
            });
            _activeClient.RemoteFileDownloadRequested += path =>
            {
                if (!_store.LoadSettings().AllowRemoteFileAccess)
                {
                    if (_activeClient is not null && _activeClient.IsConnected)
                        _ = _activeClient.SendRemoteFileTransferErrorAsync(new RemoteFileTransferError("denied", "Remote file access is disabled in Settings & Trust on this PC."));
                    return;
                }
                _ = Task.Run(() => RemoteFileService.SendFileAsync(
                    path,
                    st => _activeClient is not null && _activeClient.IsConnected ? _activeClient.SendRemoteFileTransferStartAsync(st) : Task.CompletedTask,
                    ck => _activeClient is not null && _activeClient.IsConnected ? _activeClient.SendRemoteFileTransferChunkAsync(ck) : Task.CompletedTask,
                    er => _activeClient is not null && _activeClient.IsConnected ? _activeClient.SendRemoteFileTransferErrorAsync(er) : Task.CompletedTask));
            };
            _activeClient.RemoteFileTransferStarted += HandleIncomingTransferStart;
            _activeClient.RemoteFileTransferChunkReceived += HandleIncomingTransferChunk;
            _activeClient.RemoteFileTransferErrorReceived += HandleIncomingTransferError;
            _activeClient.VideoFrameReceived += frame =>
            {
                if ((frame.Flags == SessionFrameCipher.FlagPcmAudio || frame.Flags == SessionFrameCipher.FlagVoiceAudio) &&
                    !IsReceiverAudioMuted &&
                    (frame.Flags != SessionFrameCipher.FlagVoiceAudio || _store.LoadSettings().AllowMutualComm))
                {
                    _audioPlayer.PlayPcm16(frame.Payload, frame.Width, frame.Height);
                }
            };
            _activeClient.ChatMessageReceived += entry =>
            {
                if (_store.LoadSettings().AllowMutualComm)
                    Dispatcher.UIThread.Post(() => AppendChatMessage(entry));
            };
            _activeClient.SessionStopped += reason => Dispatcher.UIThread.Post(() =>
            {
                IsCasting = false;
                _sessionStartedUtc = null;
                CanReconnect = _lastEndpoint is not null;
                ActiveSessionLabel = $"Session ended ({reason}) — click Reconnect to resume";
                StatusMessage = $"Session ended: {reason}. Click Reconnect to try again.";
            });

            PeerHelloInfo peer;
            if (viaBridge && !string.IsNullOrWhiteSpace(bridgeCodeFallback))
            {
                var baseUrl = string.IsNullOrWhiteSpace(relayUrlFallback) ? AppSettings.DefaultPublicRelayUrl : relayUrlFallback.Trim().TrimEnd('/');
                var wsBase = baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss://" + baseUrl[8..]
                    : baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "ws://" + baseUrl[7..]
                    : baseUrl.StartsWith("ws", StringComparison.OrdinalIgnoreCase) ? baseUrl
                    : "wss://" + baseUrl;
                var codeNorm = InvitationCodeService.NormalizeCode(bridgeCodeFallback);
                peer = await _activeClient.ConnectUriAsync(new Uri($"{wsBase}/ws/bridge?role=sender&code={codeNorm}"), _connectCts.Token);
            }
            else
            {
                peer = await _activeClient.ConnectAsync(host, port, _connectCts.Token);
            }
            StatusMessage = $"Waiting for {peer.DisplayName} to approve pairing...";

            var decision = await _activeClient.RequestPairingAsync(method, qrToken, inviteCode, _connectCts.Token);
            if (!decision.Approved)
            {
                if (!suppressFailureBanner)
                    ShowError(decision.Error ?? ErrorCatalog.PairingRejected(decision.Reason));
                await CleanupClientAsync();
                return false;
            }

            var dims = SelectedResolution.Split('x');
            var config = new StreamConfig
            {
                Width = int.Parse(dims[0]),
                Height = int.Parse(dims[1]),
                TargetFps = SelectedFps,
                AudioEnabled = AudioEnabled,
                CaptureSourceId = SelectedCaptureSource?.SourceId,
                CaptureSourceName = SelectedCaptureSource?.DisplayName ?? "Primary Display"
            };

            var started = await _activeClient.StartSessionAsync(config, _connectCts.Token);
            if (!started)
            {
                if (!suppressFailureBanner)
                    ShowError(ErrorCatalog.UnauthenticatedSession());
                await CleanupClientAsync();
                return false;
            }

            if (!_activeClient.HasFrameCipher)
            {
                if (!suppressFailureBanner)
                    ShowError(ErrorCatalog.MalformedSignaling("Peer did not negotiate AES-256-GCM session encryption."));
                await CleanupClientAsync();
                return false;
            }

            IsCasting = true;
            CanReconnect = false;
            ActiveChatPeerId = string.IsNullOrWhiteSpace(peer.DeviceId) ? peer.DisplayName : peer.DeviceId;
            ActiveChatPeerName = peer.DisplayName;
            ReloadActiveChatMessages();
            _lastEndpoint = (host, port, method, peer.DisplayName);
            ReconnectButtonText = $"Reconnect to {peer.DisplayName}";
            _sessionStartedUtc = DateTimeOffset.UtcNow;
            ActiveSessionLabel = $"Casting LIVE (AES-256-GCM) to {peer.DisplayName} ({config.Width}×{config.Height} @ {config.TargetFps} FPS)";
            StatusMessage = $"Live encrypted screen casting active → {peer.DisplayName}";

            _streamLoopCts = new CancellationTokenSource();
            var winCap = _captureSource as WindowsScreenCaptureSource;
            _ = Task.Run(() => RunScreenStreamLoopAsync(winCap, config, _streamLoopCts.Token));
            if (config.AudioEnabled)
            {
                _audioCapture?.Dispose();
                _audioCapture = new WindowsAudioCapture();
                _audioCapture.AudioChunkCaptured += pcm =>
                {
                    if (!IsSenderMicMuted && _activeClient is not null && _activeClient.IsConnected && !tokenIsCanceled(_streamLoopCts))
                        _ = _activeClient.SendEncryptedAudioFrameAsync(pcm, WindowsAudioCapture.SampleRate, WindowsAudioCapture.Channels);
                };
                if (_audioCapture.Start())
                    _logger.Info("Audio", "Started Windows audio capture (16 kHz PCM16 mono)");
                else
                    _logger.Warn("Audio", "Could not open Windows audio capture device (video-only).");
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Connection attempt cancelled";
            await CleanupClientAsync();
            return false;
        }
        catch (Exception ex)
        {
            if (!suppressFailureBanner)
                ShowError(ErrorCatalog.EndpointUnreachable(host, port));
            _logger.Warn("Cast", $"Connection failed: {ex.Message}");
            await CleanupClientAsync();
            return false;
        }
        finally
        {
            IsConnecting = false;
            _connectCts?.Dispose();
            _connectCts = null;
        }
    }

    private async Task RunScreenStreamLoopAsync(WindowsScreenCaptureSource? capturer, StreamConfig config, CancellationToken token)
    {
        if (capturer is null)
        {
            Dispatcher.UIThread.Post(() => ShowError(ErrorCatalog.CapturePermissionDenied("Windows")));
            return;
        }

        var frameDelayMs = Math.Max(45, 1000 / Math.Clamp(config.TargetFps, 10, 20));
        var quality = 55L;
        var windowStart = DateTimeOffset.UtcNow;
        long windowFrames = 0;
        long totalFrames = 0;
        long windowBytes = 0;
        var consecutiveNulls = 0;

        try
        {
            while (!token.IsCancellationRequested && _activeClient is not null && _activeClient.IsConnected)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var frame = capturer.CaptureFrameJpeg(config.CaptureSourceId, config.Width, config.Height, quality);
                if (frame is null)
                {
                    consecutiveNulls++;
                    if (consecutiveNulls == 3)
                    {
                        _logger.Warn("Cast", "Screen capture returned empty frames — check display access.");
                        Dispatcher.UIThread.Post(() => StatusMessage = "Capture returned empty frames — check selected display.");
                    }
                    await Task.Delay(200, token);
                    continue;
                }

                consecutiveNulls = 0;
                var ok = await _activeClient.SendEncryptedVideoFrameAsync(frame.Value.JpegBytes, frame.Value.Width, frame.Value.Height, token);
                if (!ok)
                {
                    _logger.Warn("Cast", "Failed sending encrypted frame — connection closed.");
                    break;
                }

                totalFrames++;
                windowFrames++;
                windowBytes += frame.Value.JpegBytes.Length;

                if (totalFrames == 1)
                {
                    _logger.Info("Cast", $"Sent first encrypted frame ({frame.Value.Width}×{frame.Value.Height}, {frame.Value.JpegBytes.Length / 1024} KB)");
                }

                var now = DateTimeOffset.UtcNow;
                var elapsed = (now - windowStart).TotalSeconds;
                if (elapsed >= 1.0)
                {
                    var fps = windowFrames / elapsed;
                    var kbps = (windowBytes * 8.0 / 1000.0) / elapsed;
                    var dur = _sessionStartedUtc is { } s ? now - s : TimeSpan.Zero;
                    windowFrames = 0;
                    windowBytes = 0;
                    windowStart = now;

                    Dispatcher.UIThread.Post(() =>
                    {
                        ActiveStatsText = $"Resolution: {frame.Value.Width}×{frame.Value.Height} | FPS: {fps:0.0} | Bitrate: {kbps:0} kbps | Duration: {dur:mm\\:ss}";
                    });
                }

                if (sw.ElapsedMilliseconds > frameDelayMs * 1.4 && quality > 38)
                    quality -= 4;
                else if (sw.ElapsedMilliseconds < frameDelayMs * 0.6 && quality < 70)
                    quality += 2;

                var wait = frameDelayMs - (int)sw.ElapsedMilliseconds;
                if (wait > 0)
                    await Task.Delay(wait, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Error("Cast", "Screen streaming loop failed", ex);
            Dispatcher.UIThread.Post(() =>
            {
                IsCasting = false;
                ShowError(new ErrorInfo("STREAM_ERROR", "Screen streaming stopped", ex.Message,
                    "Verify the receiver is still open and on the same Wi-Fi LAN, then reconnect."));
            });
        }
    }

    [RelayCommand]
    private async Task ReconnectLastAsync()
    {
        if (_lastEndpoint is not { } ep || IsConnecting || IsCasting)
            return;

        // Fresh reconnect uses ManualIp/Lan auth (never replays expired single-use QR/invite tokens!)
        var reconnectMethod = ep.Method is PairingMethod.QrCode or PairingMethod.InvitationCode
            ? PairingMethod.ManualIp
            : ep.Method;
        StatusMessage = $"Reconnecting to {ep.PeerName} ({ep.Host}:{ep.Port})...";
        await ConnectAndStreamToEndpointAsync(ep.Host, ep.Port, reconnectMethod, qrToken: null, inviteCode: null);
    }

    [RelayCommand]
    private async Task CancelOrStopCastAsync()
    {
        _connectCts?.Cancel();
        if (_activeClient is not null)
        {
            try { await _activeClient.StopSessionAsync(); } catch { }
            await CleanupClientAsync();
        }
        IsCasting = false;
        IsConnecting = false;
        CanReconnect = _lastEndpoint is not null;
        _sessionStartedUtc = null;
        ActiveSessionLabel = CanReconnect ? "Disconnected — click Reconnect to resume" : "No active session";
        StatusMessage = "Casting stopped and resources released";
    }

    [RelayCommand]
    private void SelectTheme(AppTheme theme)
    {
        SettingsSelectedTheme = theme;
        ApplyThemePalette(theme);
        var current = _store.LoadSettings() with { SelectedTheme = theme };
        _store.SaveSettings(current);
        StatusMessage = $"UI theme switched to {theme}";
        _logger.Info("Theme", $"Switched UI theme to {theme}");
    }

    private void ApplyThemePalette(AppTheme theme)
    {
        switch (theme)
        {
            case AppTheme.DaylightCrisp:
                ThemeBg = "#EFF4F9";
                ThemeChrome = "#FFFFFF";
                ThemeCard = "#FFFFFF";
                ThemePanel = "#E2E8F0";
                ThemeBorder = "#CBD5E1";
                ThemeText = "#0F172A";
                ThemeMuted = "#334155";
                ThemeAccent = "#2563EB";
                ThemeAccentFg = "#FFFFFF";
                ThemeHighlight = "#0F766E";
                if (Avalonia.Application.Current is not null)
                    Avalonia.Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
                break;

            case AppTheme.StageFocus:
                ThemeBg = "#000000";
                ThemeChrome = "#060909";
                ThemeCard = "#0B1110";
                ThemePanel = "#030606";
                ThemeBorder = "#115E59";
                ThemeText = "#ECFEFF";
                ThemeMuted = "#99F6E4";
                ThemeAccent = "#0D9488";
                ThemeAccentFg = "#FFFFFF";
                ThemeHighlight = "#2DD4BF";
                if (Avalonia.Application.Current is not null)
                    Avalonia.Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
                break;

            default: // SpatialGlass — rich deep indigo-violet glass
                ThemeBg = "#12102C";
                ThemeChrome = "#191540";
                ThemeCard = "#231D57";
                ThemePanel = "#161238";
                ThemeBorder = "#4338CA";
                ThemeText = "#F8FAFC";
                ThemeMuted = "#C4B5FD";
                ThemeAccent = "#6366F1";
                ThemeAccentFg = "#FFFFFF";
                ThemeHighlight = "#38BDF8";
                if (Avalonia.Application.Current is not null)
                    Avalonia.Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
                break;
        }

        if (Avalonia.Application.Current?.Resources is { } res)
        {
            res["UcBg"] = Avalonia.Media.SolidColorBrush.Parse(ThemeBg);
            res["UcChrome"] = Avalonia.Media.SolidColorBrush.Parse(ThemeChrome);
            res["UcCard"] = Avalonia.Media.SolidColorBrush.Parse(ThemeCard);
            res["UcPanel"] = Avalonia.Media.SolidColorBrush.Parse(ThemePanel);
            res["UcBorder"] = Avalonia.Media.SolidColorBrush.Parse(ThemeBorder);
            res["UcText"] = Avalonia.Media.SolidColorBrush.Parse(ThemeText);
            res["UcMuted"] = Avalonia.Media.SolidColorBrush.Parse(ThemeMuted);
            res["UcAccent"] = Avalonia.Media.SolidColorBrush.Parse(ThemeAccent);
            res["UcHighlight"] = Avalonia.Media.SolidColorBrush.Parse(ThemeHighlight);
        }
    }

    private static bool tokenIsCanceled(CancellationTokenSource? cts) => cts is null || cts.IsCancellationRequested;

    [RelayCommand]
    private void SaveSettings()
    {
        if (!int.TryParse(SettingsSignalingPort, out var port))
        {
            SettingsFeedback = "Error: Signaling port must be a number between 1024 and 65535.";
            return;
        }

        var candidate = new AppSettings
        {
            DeviceName = SettingsDeviceName,
            SignalingPort = port,
            PreferredPairingMethod = SettingsPreferredPairing,
            PairingCodeTimeoutSeconds = SettingsTimeoutSeconds,
            RequireApprovalForUnknownDevices = SettingsRequireApproval,
            AutoAcceptTrustedDevices = SettingsAutoAcceptTrusted,
            SelectedTheme = SettingsSelectedTheme,
            HubServerModeEnabled = SettingsHubServerMode,
            RemoteRelayUrl = SettingsRemoteRelayUrl,
            PublicShareBaseUrl = SettingsPublicShareUrl,
            AllowRemoteMediaControl = SettingsAllowMediaControl,
            SeekIntervalSeconds = AppSettings.NormalizeSeekInterval(SettingsSeekIntervalSeconds),
            AllowRemoteDeviceControl = SettingsAllowRemoteControl,
            AllowRemoteFileAccess = SettingsAllowRemoteFileAccess,
            AllowMutualComm = SettingsAllowMutualComm,
            LastSeenTourVersion = _store.LoadSettings().LastSeenTourVersion,
            PreserveNativeResolution = SettingsPreserveNativeRes,
            UsePublicStunForWebRtc = SettingsUsePublicStun,
            AdaptiveStreamingMode = SettingsAdaptiveMode
        };

        var (ok, err) = LocalSettingsStore.ValidateSettings(candidate);
        if (!ok)
        {
            SettingsFeedback = $"Error: {err}";
            return;
        }

        _store.SaveSettings(candidate);
        ApplySettingsToFields(candidate);
        SettingsFeedback = "Settings saved locally to SQLite.";
        _logger.Info("Settings", "Preferences updated and persisted locally");
    }

    [RelayCommand]
    private void RestoreDefaultSettings()
    {
        var defaults = _store.RestoreSafeDefaults();
        ApplySettingsToFields(defaults);
        SettingsFeedback = "Safe defaults restored (security protections preserved).";
        _logger.Info("Settings", "Restored safe default preferences");
    }

    [RelayCommand]
    private async Task RevokeTrustedDeviceAsync(TrustedDevice device)
    {
        await _signalingServer.RevokePeerAsync(device.DeviceId);
        ReloadTrustedDevices();
        StatusMessage = $"Revoked trust for {device.DisplayName}";
    }

    [RelayCommand]
    private void ClearLogs()
    {
        _logger.Clear();
        LogLines.Clear();
    }

    private void ApplySettingsToFields(AppSettings s)
    {
        DeviceName = s.DeviceName;
        SignalingPort = s.SignalingPort;
        FingerprintPreview = _identity.FingerprintPreview;
        SettingsDeviceName = s.DeviceName;
        SettingsSignalingPort = s.SignalingPort.ToString();
        SettingsPreferredPairing = s.PreferredPairingMethod;
        SettingsTimeoutSeconds = s.PairingCodeTimeoutSeconds;
        SettingsRequireApproval = s.RequireApprovalForUnknownDevices;
        SettingsAutoAcceptTrusted = s.AutoAcceptTrustedDevices;
        SettingsHubServerMode = s.HubServerModeEnabled;
        SettingsRemoteRelayUrl = s.RemoteRelayUrl;
        SettingsPublicShareUrl = s.PublicShareBaseUrl;
        SettingsAllowMediaControl = s.AllowRemoteMediaControl;
        _syncingSeekInterval = true;
        try
        {
            var normSeek = AppSettings.NormalizeSeekInterval(s.SeekIntervalSeconds);
            SettingsSeekIntervalSeconds = normSeek;
            SelectedSeekIntervalSeconds = normSeek;
            SeekBackButtonText = $"⏪ {normSeek}s";
            SeekForwardButtonText = $"{normSeek}s ⏩";
        }
        finally { _syncingSeekInterval = false; }
        SettingsAllowRemoteControl = s.AllowRemoteDeviceControl;
        SettingsAllowRemoteFileAccess = s.AllowRemoteFileAccess;
        SettingsAllowMutualComm = s.AllowMutualComm;
        SettingsPreserveNativeRes = s.PreserveNativeResolution;
        SettingsUsePublicStun = s.UsePublicStunForWebRtc;
        SettingsAdaptiveMode = s.AdaptiveStreamingMode;
        SettingsSelectedTheme = s.SelectedTheme;
        ApplyThemePalette(s.SelectedTheme);
        AudioEnabled = s.DefaultAudioEnabled;
    }

    private void RefreshEnvironment()
    {
        LocalAddresses.Clear();
        foreach (var addr in LanDiscoveryService.GetLocalAddresses())
            LocalAddresses.Add(addr);

        var primaryIp = LocalAddresses.FirstOrDefault(a => !a.IsIpv6)?.IpAddress;
        var activePort = IsReceiving ? _signalingServer.ListeningPort : SignalingPort;
        PrimaryEndpointText = primaryIp is not null ? $"{primaryIp}:{activePort}" : $"127.0.0.1:{activePort}";
        NetworkSummary = primaryIp is not null ? $"Wi-Fi/LAN: {primaryIp}:{activePort}" : "No Local LAN IP";

        var bt = _bluetoothProvider.GetStatus();
        BluetoothSummary = bt.IsEnabled ? "Bluetooth Ready" : (bt.IsSupported ? "Bluetooth Off" : "Bluetooth Unavailable");
        CaptureSummary = _captureSource.PlatformDescription;

        CaptureSources.Clear();
        foreach (var src in _captureSource.GetAvailableSources())
            CaptureSources.Add(src);
        SelectedCaptureSource ??= CaptureSources.FirstOrDefault();
    }

    private void SyncDevices(IReadOnlyList<DiscoveredDevice> devices)
    {
        DiscoveredDevices.Clear();
        foreach (var d in devices)
            DiscoveredDevices.Add(d);
    }

    private void ReloadTrustedDevices()
    {
        TrustedDevices.Clear();
        foreach (var td in _store.GetTrustedDevices())
            TrustedDevices.Add(td);
    }

    private void ShowError(ErrorInfo error)
    {
        ErrorBannerTitle = error.Title;
        ErrorBannerMessage = error.Message;
        ErrorBannerGuidance = error.Guidance;
        IsErrorBannerVisible = true;
        StatusMessage = error.Title;
    }

    private void UpdateCountdownsAndDuration()
    {
        var now = DateTimeOffset.UtcNow;
        if (QrCodeBitmap is not null)
        {
            var left = _qrExpiresAtUtc - now;
            QrCountdownText = left > TimeSpan.Zero ? $"Expires in {(int)left.TotalSeconds}s" : "Expired — regenerate";
        }
        if (ActiveInviteCode != "---- ----")
        {
            var left = _inviteExpiresAtUtc - now;
            InviteCountdownText = left > TimeSpan.Zero ? $"Expires in {(int)left.TotalSeconds}s" : "Expired — regenerate";
        }
        // Re-check for updates every 6 hours until latest version is installed (non-blocking, silent when offline)
        if ((now - _lastUpdateCheckUtc) > TimeSpan.FromHours(6))
        {
            _ = CheckForUpdatesAsync();
        }
        // Bug-report confirmation popups are strictly session-scoped to the reporting user (never broadcast to all users).
    }

    private async Task CleanupClientAsync()
    {
        _audioCapture?.Dispose();
        _audioCapture = null;
        _voiceNoteCapture?.Dispose();
        _voiceNoteCapture = null;
        _voiceNoteStream?.Dispose();
        _voiceNoteStream = null;
        _voiceCapture?.Dispose();
        _voiceCapture = null;
        IsTalkMicOn = false;
        TalkMicButtonText = "🔇 Talk Off";
        if (_streamLoopCts is not null)
        {
            await _streamLoopCts.CancelAsync();
            _streamLoopCts.Dispose();
            _streamLoopCts = null;
        }
        if (_activeClient is not null)
        {
            await _activeClient.DisposeAsync();
            _activeClient = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _uiTimer.Stop();
        await CleanupClientAsync();
        await _bridgeReceiver.DisposeAsync();
        await _signalingServer.DisposeAsync();
        await _discovery.DisposeAsync();
        _audioPlayer.Dispose();
        _identity.Dispose();
        _store.Dispose();
    }
}
