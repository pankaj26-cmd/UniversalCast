using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Models;

namespace UniversalCast.Core.Discovery;

public sealed record LanBeaconPacket(
    [property: JsonPropertyName("svc")] string Service,
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("id")] string DeviceId,
    [property: JsonPropertyName("name")] string DisplayName,
    [property: JsonPropertyName("platform")] PlatformKind Platform,
    [property: JsonPropertyName("port")] int SignalingPort,
    [property: JsonPropertyName("fp")] string FingerprintPreview,
    [property: JsonPropertyName("caps")] IReadOnlyList<string> Capabilities,
    [property: JsonPropertyName("avail")] DeviceAvailability Availability);

/// <summary>
/// Offline-first LAN discovery using UDP broadcast/multicast beacons aligned with
/// the _universalcast._tcp.local. service schema (US-02, US-13).
/// </summary>
public sealed class LanDiscoveryService : IAsyncDisposable
{
    public const string ServiceType = "_universalcast._tcp.local.";
    public const int BeaconPort = 48211;
    private static readonly IPAddress MulticastGroup = IPAddress.Parse("239.255.48.21");

    private readonly string _selfDeviceId;
    private readonly Func<string> _displayNameProvider;
    private readonly PlatformKind _platform;
    private readonly int _signalingPort;
    private readonly string _fingerprintPreview;
    private readonly IReadOnlyList<string> _capabilities;
    private readonly SafeLogger _logger;
    private readonly DeviceRegistry _registry;

    private CancellationTokenSource? _cts;
    private UdpClient? _listener;
    private Task? _listenTask;
    private Task? _broadcastTask;
    private DeviceAvailability _availability = DeviceAvailability.Online;

    public DeviceRegistry Registry => _registry;
    public bool IsRunning => _cts is not null && !_cts.IsCancellationRequested;

    public LanDiscoveryService(
        string selfDeviceId,
        Func<string> displayNameProvider,
        PlatformKind platform,
        int signalingPort,
        string fingerprintPreview,
        SafeLogger logger,
        DeviceRegistry? registry = null,
        IReadOnlyList<string>? capabilities = null)
    {
        _selfDeviceId = selfDeviceId;
        _displayNameProvider = displayNameProvider;
        _platform = platform;
        _signalingPort = signalingPort;
        _fingerprintPreview = fingerprintPreview;
        _logger = logger;
        _registry = registry ?? new DeviceRegistry();
        _capabilities = capabilities ?? ["video", "audio"];
    }

    public static IReadOnlyList<LocalAddressInfo> GetLocalAddresses()
    {
        var results = new List<LocalAddressInfo>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var props = ni.GetIPProperties();
                foreach (var ua in props.UnicastAddresses)
                {
                    var addr = ua.Address;
                    if (IPAddress.IsLoopback(addr) || addr.IsIPv6LinkLocal || addr.IsIPv6Multicast)
                        continue;

                    if (addr.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var bytes = addr.GetAddressBytes();
                        // Skip APIPA 169.254.x.x if non-routable unless it's the only option
                        if (bytes[0] == 169 && bytes[1] == 254)
                            continue;

                        results.Add(new LocalAddressInfo(ni.Name, addr.ToString(), ni.NetworkInterfaceType.ToString(), false));
                    }
                    else if (addr.AddressFamily == AddressFamily.InterNetworkV6)
                    {
                        results.Add(new LocalAddressInfo(ni.Name, addr.ToString(), ni.NetworkInterfaceType.ToString(), true));
                    }
                }
            }
        }
        catch
        {
            // Return empty safely; caller displays ErrorCatalog.NoLocalNetwork()
        }

        return results.OrderBy(a => a.IsIpv6).ThenBy(a => a.InterfaceName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void SetAvailability(DeviceAvailability availability) => _availability = availability;

    public void Start(int beaconPort = BeaconPort)
    {
        if (IsRunning)
            return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            _listener = new UdpClient();
            _listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Client.Bind(new IPEndPoint(IPAddress.Any, beaconPort));
            _listener.EnableBroadcast = true;

            try
            {
                _listener.JoinMulticastGroup(MulticastGroup);
            }
            catch (Exception ex)
            {
                _logger.Warn("Discovery", $"Multicast group join skipped; using LAN broadcast ({ex.Message})");
            }

            _listenTask = Task.Run(() => ListenLoopAsync(token), token);
            _broadcastTask = Task.Run(() => BroadcastLoopAsync(beaconPort, token), token);
            _logger.Info("Discovery", $"LAN discovery started on UDP {beaconPort} ({ServiceType})");
        }
        catch (Exception ex)
        {
            _logger.Error("Discovery", "Could not start LAN discovery listener", ex);
            _cts.Cancel();
        }
    }

    public async Task AnnounceNowAsync(int beaconPort = BeaconPort, CancellationToken cancellationToken = default)
    {
        var packet = new LanBeaconPacket(
            ServiceType,
            1,
            _selfDeviceId,
            _displayNameProvider(),
            _platform,
            _signalingPort,
            _fingerprintPreview,
            _capabilities,
            _availability);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(packet);
        using var sender = new UdpClient { EnableBroadcast = true };

        try
        {
            await sender.SendAsync(bytes, new IPEndPoint(IPAddress.Broadcast, beaconPort), cancellationToken).ConfigureAwait(false);
        }
        catch { /* Isolated or offline interface */ }

        try
        {
            await sender.SendAsync(bytes, new IPEndPoint(MulticastGroup, beaconPort), cancellationToken).ConfigureAwait(false);
        }
        catch { /* Multicast blocked on AP */ }
    }

    public async Task RefreshAsync(int beaconPort = BeaconPort, CancellationToken cancellationToken = default)
    {
        _registry.PruneStale();
        await AnnounceNowAsync(beaconPort, cancellationToken).ConfigureAwait(false);
    }

    private async Task ListenLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var result = await _listener.ReceiveAsync(token).ConfigureAwait(false);
                var packet = JsonSerializer.Deserialize<LanBeaconPacket>(result.Buffer);
                if (packet is null ||
                    packet.Service != ServiceType ||
                    packet.Version != 1 ||
                    string.IsNullOrWhiteSpace(packet.DeviceId) ||
                    packet.DeviceId == _selfDeviceId ||
                    packet.SignalingPort is < 1 or > 65535)
                {
                    continue;
                }

                var senderIp = result.RemoteEndPoint.Address.ToString();
                _registry.Upsert(new DiscoveredDevice
                {
                    DeviceId = packet.DeviceId,
                    DisplayName = packet.DisplayName.Length > 64 ? packet.DisplayName[..64] : packet.DisplayName,
                    Platform = packet.Platform,
                    HostAddresses = [senderIp],
                    SignalingPort = packet.SignalingPort,
                    FingerprintPreview = packet.FingerprintPreview,
                    Capabilities = packet.Capabilities,
                    Availability = packet.Availability,
                    DiscoverySource = PairingMethod.Lan,
                    LastSeenUtc = DateTimeOffset.UtcNow
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Debug("Discovery", $"Ignored malformed LAN beacon ({ex.GetType().Name})");
            }
        }
    }

    private async Task BroadcastLoopAsync(int beaconPort, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await AnnounceNowAsync(beaconPort, token).ConfigureAwait(false);
            _registry.PruneStale();

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is null)
            return;

        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Close();
        _listener?.Dispose();
        _listener = null;

        try
        {
            if (_listenTask is not null) await _listenTask.ConfigureAwait(false);
            if (_broadcastTask is not null) await _broadcastTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch { }

        _cts.Dispose();
        _cts = null;
    }
}
