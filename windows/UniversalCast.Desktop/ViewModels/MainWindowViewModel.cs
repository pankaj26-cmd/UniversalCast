using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Discovery;
using UniversalCast.Core.Models;
using UniversalCast.Core.Pairing;
using UniversalCast.Core.Security;
using UniversalCast.Core.Signaling;
using UniversalCast.Core.Storage;
using UniversalCast.Core.Streaming;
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
    private readonly IScreenCaptureSource _captureSource;
    private readonly IBluetoothDiscoveryProvider _bluetoothProvider;
    private readonly DispatcherTimer _uiTimer;

    private LocalSignalingClient? _activeClient;
    private WebRtcMediaSession? _senderWebRtc;
    private WebRtcMediaSession? _receiverWebRtc;
    private CancellationTokenSource? _streamLoopCts;
    private CancellationTokenSource? _connectCts;
    private TaskCompletionSource<PairingDecision>? _pendingApprovalTcs;
    private DateTimeOffset _qrExpiresAtUtc;
    private DateTimeOffset _inviteExpiresAtUtc;
    private DateTimeOffset? _sessionStartedUtc;

    [ObservableProperty] private string _selectedTab = "Dashboard";
    [ObservableProperty] private string _deviceName = string.Empty;
    [ObservableProperty] private string _fingerprintPreview = string.Empty;
    [ObservableProperty] private string _networkSummary = "Checking local network...";
    [ObservableProperty] private string _bluetoothSummary = "Checking Bluetooth...";
    [ObservableProperty] private string _captureSummary = string.Empty;
    [ObservableProperty] private string _statusMessage = "Ready — 100% offline LAN mode";
    [ObservableProperty] private bool _isErrorBannerVisible;
    [ObservableProperty] private string _errorBannerTitle = string.Empty;
    [ObservableProperty] private string _errorBannerMessage = string.Empty;
    [ObservableProperty] private string _errorBannerGuidance = string.Empty;

    // Navigation booleans for clean XAML bindings
    public bool IsDashboardTab => SelectedTab == "Dashboard";
    public bool IsCastTab => SelectedTab == "Cast";
    public bool IsReceiveTab => SelectedTab == "Receive";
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
    [ObservableProperty] private string _activeSessionLabel = "No active session";
    [ObservableProperty] private string _activeStatsText = "Resolution: — | FPS: — | Bitrate: — | Duration: 00:00";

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
    [ObservableProperty] private string _settingsFeedback = string.Empty;

    public ObservableCollection<DiscoveredDevice> DiscoveredDevices { get; } = [];
    public ObservableCollection<LocalAddressInfo> LocalAddresses { get; } = [];
    public ObservableCollection<CaptureSourceInfo> CaptureSources { get; } = [];
    public ObservableCollection<TrustedDevice> TrustedDevices { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];

    public IReadOnlyList<string> ResolutionOptions { get; } = ["1280x720", "1920x1080"];
    public IReadOnlyList<int> FpsOptions { get; } = [30, 60];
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
            _ = HandleReceiverSessionStartAsync(peer, cfg);
        };

        _signalingServer.SdpOrIceReceived += (peer, type, payloadJson) =>
        {
            _ = HandleReceiverSdpOrIceAsync(peer, type, payloadJson);
        };

        _signalingServer.SessionStopped += (peer, reason) =>
        {
            _ = DisposeReceiverWebRtcAsync();
            Dispatcher.UIThread.Post(() =>
            {
                _sessionStartedUtc = null;
                HasReceivedFrame = false;
                ReceivedFrameBitmap = null;
                ReceiverStatusText = IsReceiving ? $"Listening on port {_signalingServer.ListeningPort} — session ended ({reason})" : "Server stopped";
                ActiveSessionLabel = "No active session";
                StatusMessage = $"Session ended: {reason}";
            });
        };

        _signalingServer.StatsReceived += (_, stats) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                ActiveStatsText = $"Resolution: {stats.ResolutionLabel} | FPS: {stats.ActualFps:0.0} | Bitrate: {stats.BitrateKbps:0} kbps | RTT: {stats.RttMs:0} ms";
            });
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
        _discovery.Start();
        _logger.Info("App", $"UniversalCast initialized ({DeviceName}, fp={_identity.FingerprintPreview})");
    }

    partial void OnSelectedTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsDashboardTab));
        OnPropertyChanged(nameof(IsCastTab));
        OnPropertyChanged(nameof(IsReceiveTab));
        OnPropertyChanged(nameof(IsSettingsTab));
        OnPropertyChanged(nameof(IsDiagnosticsTab));
    }

    [RelayCommand] private void Navigate(string tab) => SelectedTab = tab;

    [RelayCommand]
    private void DismissError() => IsErrorBannerVisible = false;

    [RelayCommand]
    private async Task RefreshDiscoveryAsync()
    {
        RefreshEnvironment();
        await _discovery.RefreshAsync();
        SyncDevices(_discovery.Registry.GetDevices());

        if (LocalAddresses.Count == 0)
            ShowError(ErrorCatalog.NoLocalNetwork());
        else if (DiscoveredDevices.Count == 0)
            StatusMessage = "Scanning LAN — no other UniversalCast devices found yet. Try Manual IP, QR, or Invitation Code.";
        else
            StatusMessage = $"Found {DiscoveredDevices.Count} local device(s)";
    }

    [RelayCommand]
    private void StartReceiveMode()
    {
        SelectedTab = "Receive";
        if (IsReceiving)
            return;

        try
        {
            DismissError();
            var settings = _store.LoadSettings();
            _signalingServer.Start(port: settings.SignalingPort);
            SignalingPort = _signalingServer.ListeningPort;
            IsReceiving = true;
            ReceiverStatusText = $"Listening on port {SignalingPort} (/ws/v1) — waiting for peer approval";
            RegenerateQr();
            RegenerateInviteCode();
            StatusMessage = $"Receive mode active on local port {SignalingPort}";
        }
        catch (Exception ex)
        {
            ShowError(new ErrorInfo("SERVER_START_FAILED", "Could not start receiver", ex.Message,
                "Check whether another instance is using the configured signaling port, or change it in Settings."));
        }
    }

    [RelayCommand]
    private async Task StopReceiveModeAsync()
    {
        if (!IsReceiving)
            return;

        await DisposeReceiverWebRtcAsync();
        await _signalingServer.StopActiveSessionsAsync();
        await _signalingServer.DisposeAsync();
        IsReceiving = false;
        HasReceivedFrame = false;
        ReceivedFrameBitmap = null;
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

    private async Task HandleReceiverSessionStartAsync(SignalingPeerContext peer, StreamConfig cfg)
    {
        await DisposeReceiverWebRtcAsync();
        var rtc = new WebRtcMediaSession(_logger);
        _receiverWebRtc = rtc;

        rtc.IceCandidateGenerated += candJson =>
        {
            _ = _signalingServer.SendAsync(peer, SignalingTypes.IceCandidate, System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(candJson));
        };

        rtc.FrameReceived += frame =>
        {
            if (frame.Flags != ReassembledFrame.FlagJpegVideo)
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
            });
        };

        rtc.StatsUpdated += stats =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                ActiveStatsText = $"Resolution: {stats.ResolutionLabel} | FPS: {stats.ActualFps:0.0} | Bitrate: {stats.BitrateKbps:0} kbps | Duration: {stats.Duration:mm\\:ss}";
            });
        };

        Dispatcher.UIThread.Post(() =>
        {
            _sessionStartedUtc = DateTimeOffset.UtcNow;
            ReceiverStatusText = $"Encrypted WebRTC stream from {peer.PeerDisplayName} ({cfg.Width}×{cfg.Height} @ {cfg.TargetFps} FPS)";
            ActiveSessionLabel = $"Receiving from {peer.PeerDisplayName} (DTLS Encrypted)";
            StatusMessage = $"Authorized WebRTC session with {peer.PeerDisplayName}";
        });
    }

    private async Task HandleReceiverSdpOrIceAsync(SignalingPeerContext peer, string type, string payloadJson)
    {
        if (_receiverWebRtc is null)
            return;

        try
        {
            if (type == SignalingTypes.SdpOffer)
            {
                var answerJson = await _receiverWebRtc.HandleOfferAndCreateAnswerSdpJsonAsync(payloadJson);
                await _signalingServer.SendAsync(peer, SignalingTypes.SdpAnswer, System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(answerJson));
            }
            else if (type == SignalingTypes.IceCandidate)
            {
                _receiverWebRtc.AddIceCandidateJson(payloadJson);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("WebRTC", $"Receiver negotiation error: {ex.Message}");
        }
    }

    private async Task DisposeReceiverWebRtcAsync()
    {
        if (_receiverWebRtc is not null)
        {
            await _receiverWebRtc.DisposeAsync();
            _receiverWebRtc = null;
        }
    }

    [RelayCommand]
    private void RegenerateQr()
    {
        RefreshEnvironment();
        var hosts = LocalAddresses.Where(a => !a.IsIpv6).Select(a => a.IpAddress).ToArray();
        if (hosts.Length == 0)
            hosts = ["127.0.0.1"];

        var settings = _store.LoadSettings();
        var port = IsReceiving ? _signalingServer.ListeningPort : settings.SignalingPort;
        var (payload, uri) = _qrService.CreatePairingQr(
            _identity,
            DeviceName,
            hosts,
            port,
            TimeSpan.FromSeconds(settings.PairingCodeTimeoutSeconds));

        QrPairingUri = uri;
        _qrExpiresAtUtc = payload.ExpiresAtUtc;

        var pngBytes = QrPairingService.RenderQrPng(uri, pixelsPerModule: 7);
        using var ms = new MemoryStream(pngBytes);
        QrCodeBitmap = new Bitmap(ms);
        UpdateCountdownsAndDuration();
        _logger.Info("Pairing", "Generated fresh single-use QR pairing code");
    }

    [RelayCommand]
    private void RegenerateInviteCode()
    {
        var settings = _store.LoadSettings();
        var issue = _inviteService.IssueCode(TimeSpan.FromSeconds(settings.PairingCodeTimeoutSeconds));
        ActiveInviteCode = issue.DisplayCode;
        _inviteExpiresAtUtc = issue.ExpiresAtUtc;
        UpdateCountdownsAndDuration();
        // Never log the plaintext invitation code!
        _logger.Info("Pairing", "Generated fresh single-use invitation code");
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
        string? inviteCode = null;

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
            method = PairingMethod.QrCode;
        }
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
            method = !string.IsNullOrWhiteSpace(InviteCodeInput) ? PairingMethod.InvitationCode : PairingMethod.ManualIp;
            inviteCode = string.IsNullOrWhiteSpace(InviteCodeInput) ? null : InviteCodeInput.Trim();
        }
        else if (SelectedPeer is not null)
        {
            host = SelectedPeer.PrimaryHost;
            port = SelectedPeer.SignalingPort;
            method = !string.IsNullOrWhiteSpace(InviteCodeInput) ? PairingMethod.InvitationCode : SelectedPeer.DiscoverySource;
            inviteCode = string.IsNullOrWhiteSpace(InviteCodeInput) ? null : InviteCodeInput.Trim();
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

        _connectCts = new CancellationTokenSource();
        IsConnecting = true;
        StatusMessage = $"Checking reachability for {host}:{port}...";

        try
        {
            var probe = await ManualIpValidator.ProbeTcpAsync(host, port, TimeSpan.FromSeconds(4), _connectCts.Token);
            if (!probe.IsReachable)
            {
                ShowError(probe.Error ?? ErrorCatalog.EndpointUnreachable(host, port));
                return;
            }

            _activeClient = new LocalSignalingClient(_identity, DeviceName, _logger);
            _activeClient.ErrorReceived += err => Dispatcher.UIThread.Post(() => ShowError(err));
            _activeClient.SessionStopped += reason => Dispatcher.UIThread.Post(() =>
            {
                IsCasting = false;
                _sessionStartedUtc = null;
                ActiveSessionLabel = "No active session";
                StatusMessage = $"Casting stopped: {reason}";
            });

            var peer = await _activeClient.ConnectAsync(host, port, _connectCts.Token);
            StatusMessage = $"Waiting for {peer.DisplayName} to approve pairing...";

            var decision = await _activeClient.RequestPairingAsync(method, qrToken, inviteCode, _connectCts.Token);
            if (!decision.Approved)
            {
                ShowError(decision.Error ?? ErrorCatalog.PairingRejected(decision.Reason));
                await CleanupClientAsync();
                return;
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
                ShowError(ErrorCatalog.UnauthenticatedSession());
                await CleanupClientAsync();
                return;
            }

            // Start real encrypted WebRTC DTLS-SCTP media session
            _senderWebRtc = new WebRtcMediaSession(_logger);
            _senderWebRtc.IceCandidateGenerated += candJson =>
            {
                if (_activeClient is not null)
                    _ = _activeClient.SendAsync(SignalingTypes.IceCandidate, System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(candJson));
            };
            _senderWebRtc.StatsUpdated += stats =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    ActiveStatsText = $"Resolution: {stats.ResolutionLabel} | FPS: {stats.ActualFps:0.0} | Bitrate: {stats.BitrateKbps:0} kbps | Duration: {stats.Duration:mm\\:ss}";
                });
                if (_activeClient is not null)
                    _ = _activeClient.SendStatsAsync(stats);
            };
            _activeClient.SdpOrIceReceived += (type, payloadJson) =>
            {
                if (_senderWebRtc is null) return;
                if (type == SignalingTypes.SdpAnswer)
                    _senderWebRtc.ApplyAnswerSdpJson(payloadJson);
                else if (type == SignalingTypes.IceCandidate)
                    _senderWebRtc.AddIceCandidateJson(payloadJson);
            };

            var offerJson = await _senderWebRtc.CreateOfferSdpJsonAsync();
            await _activeClient.SendAsync(SignalingTypes.SdpOffer, System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(offerJson), _connectCts.Token);

            var opened = await _senderWebRtc.WaitForChannelOpenAsync(TimeSpan.FromSeconds(10), _connectCts.Token);
            if (!opened)
            {
                ShowError(ErrorCatalog.EndpointUnreachable(host, port));
                await CleanupClientAsync();
                return;
            }

            IsCasting = true;
            _sessionStartedUtc = DateTimeOffset.UtcNow;
            ActiveSessionLabel = $"Casting LIVE (DTLS Encrypted) to {peer.DisplayName} ({config.Width}×{config.Height} @ {config.TargetFps} FPS)";
            StatusMessage = "Live encrypted screen mirroring active over local LAN";

            _streamLoopCts = new CancellationTokenSource();
            var winCap = _captureSource as WindowsScreenCaptureSource;
            _ = Task.Run(() => RunScreenStreamLoopAsync(winCap, config, _streamLoopCts.Token));
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Connection attempt cancelled";
            await CleanupClientAsync();
        }
        catch (Exception ex)
        {
            ShowError(ErrorCatalog.EndpointUnreachable(host, port));
            _logger.Warn("Cast", $"Connection failed: {ex.Message}");
            await CleanupClientAsync();
        }
        finally
        {
            IsConnecting = false;
            _connectCts?.Dispose();
            _connectCts = null;
        }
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
        _sessionStartedUtc = null;
        ActiveSessionLabel = "No active session";
        StatusMessage = "Casting stopped and resources released";
    }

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
            AutoAcceptTrustedDevices = SettingsAutoAcceptTrusted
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
        AudioEnabled = s.DefaultAudioEnabled;
    }

    private void RefreshEnvironment()
    {
        LocalAddresses.Clear();
        foreach (var addr in LanDiscoveryService.GetLocalAddresses())
            LocalAddresses.Add(addr);

        NetworkSummary = LocalAddresses.Count > 0
            ? $"LAN Ready ({LocalAddresses.First().IpAddress})"
            : "No Local LAN IP";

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
        if (_sessionStartedUtc is { } started && (IsCasting || (IsReceiving && ActiveSessionLabel != "No active session")))
        {
            var elapsed = now - started;
            ActiveStatsText = $"Mode: {(IsCasting ? "Sender" : "Receiver")} | Duration: {elapsed:mm\\:ss} | Protocol: v1 (offline LAN)";
        }
    }

    private async Task RunScreenStreamLoopAsync(WindowsScreenCaptureSource? capturer, StreamConfig config, CancellationToken token)
    {
        if (capturer is null)
            return;

        var frameDelayMs = Math.Max(16, 1000 / Math.Clamp(config.TargetFps, 10, 60));
        var quality = 62L;
        while (!token.IsCancellationRequested && _senderWebRtc is not null && _senderWebRtc.IsDataChannelOpen)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var frame = capturer.CaptureFrameJpeg(config.CaptureSourceId, config.Width, config.Height, quality);
            if (frame is not null)
            {
                _senderWebRtc.TrySendVideoFrame(frame.Value.JpegBytes, frame.Value.Width, frame.Value.Height);
                // Simple adaptive quality based on capture+send frame budget (US-10)
                if (sw.ElapsedMilliseconds > frameDelayMs * 1.4 && quality > 40)
                    quality -= 4;
                else if (sw.ElapsedMilliseconds < frameDelayMs * 0.6 && quality < 78)
                    quality += 2;
            }

            var wait = frameDelayMs - (int)sw.ElapsedMilliseconds;
            if (wait > 0)
            {
                try { await Task.Delay(wait, token); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task CleanupClientAsync()
    {
        if (_streamLoopCts is not null)
        {
            await _streamLoopCts.CancelAsync();
            _streamLoopCts.Dispose();
            _streamLoopCts = null;
        }
        if (_senderWebRtc is not null)
        {
            await _senderWebRtc.DisposeAsync();
            _senderWebRtc = null;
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
        await DisposeReceiverWebRtcAsync();
        await _signalingServer.DisposeAsync();
        await _discovery.DisposeAsync();
        _identity.Dispose();
        _store.Dispose();
    }
}
