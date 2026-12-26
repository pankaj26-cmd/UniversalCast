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

    private static bool IsVirtualOrTunnelInterface(NetworkInterface ni)
    {
        var name = ni.Name;
        var desc = ni.Description;
        string[] virtualTokens = [
            "vEthernet", "WSL", "Hyper-V", "Default Switch", "VirtualBox", "VMware",
            "Docker", "Container", "Loopback", "Teredo", "isatap", "Bluetooth",
            "ZeroTier", "Tailscale", "Hamachi", "Npcap", "Radmin", "WireGuard",
            "ProtonVPN", "NordLynx", "TAP-", "Virtual Ethernet", "Host-Only"
        ];
        foreach (var token in virtualTokens)
        {
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                desc.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasIpv4DefaultGateway(NetworkInterface ni)
    {
        try
        {
            return ni.GetIPProperties().GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork &&
                !g.Address.Equals(IPAddress.Any) &&
                !g.Address.Equals(IPAddress.None));
        }
        catch
        {
            return false;
        }
    }

    private static int InterfacePriority(LocalAddressInfo info, bool hasGateway)
    {
        if (info.IsIpv6) return 20;
        var gwBonus = hasGateway ? 0 : 8;
        if (info.InterfaceType.Equals("Wireless80211", StringComparison.OrdinalIgnoreCase)) return 0 + gwBonus;
        if (info.InterfaceType.Equals("Ethernet", StringComparison.OrdinalIgnoreCase) &&
            !info.InterfaceName.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) &&
            !info.InterfaceName.Contains("WSL", StringComparison.OrdinalIgnoreCase)) return 1 + gwBonus;
        return 5 + gwBonus;
    }

    public static IReadOnlyList<LocalAddressInfo> GetLocalAddresses()
    {
        var preferred = new List<(LocalAddressInfo Info, int Priority)>();
        var fallback = new List<(LocalAddressInfo Info, int Priority)>();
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

                var isVirtual = IsVirtualOrTunnelInterface(ni);
                var hasGateway = HasIpv4DefaultGateway(ni);
                var props = ni.GetIPProperties();
                foreach (var ua in props.UnicastAddresses)
                {
                    var addr = ua.Address;
                    if (IPAddress.IsLoopback(addr) || addr.IsIPv6LinkLocal || addr.IsIPv6Multicast)
                        continue;

                    if (addr.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var bytes = addr.GetAddressBytes();
                        if (bytes[0] == 169 && bytes[1] == 254)
                            continue;

                        // Demote WSL/Hyper-V 172.16-31.x.x subnets with no default gateway even if renamed
                        var looksVirtualSubnet = !hasGateway && bytes[0] == 172 && bytes[1] is >= 16 and <= 31;
                        var entry = new LocalAddressInfo(ni.Name, addr.ToString(), ni.NetworkInterfaceType.ToString(), false);
                        var prio = InterfacePriority(entry, hasGateway);
                        if (isVirtual || looksVirtualSubnet) fallback.Add((entry, prio + 30));
                        else preferred.Add((entry, prio));
                    }
                    else if (addr.AddressFamily == AddressFamily.InterNetworkV6 && !isVirtual)
                    {
                        var entry = new LocalAddressInfo(ni.Name, addr.ToString(), ni.NetworkInterfaceType.ToString(), true);
                        preferred.Add((entry, InterfacePriority(entry, hasGateway)));
                    }
                }
            }
        }
        catch
        {
            // Return empty safely; caller displays ErrorCatalog.NoLocalNetwork()
        }

        var chosen = preferred.Count > 0 ? preferred : fallback;
        return chosen
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.Info.InterfaceName, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Info)
            .ToArray();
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

        // Send directed subnet broadcasts for every real active IPv4 adapter (fixes WSL/vEthernet routing!)
        foreach (var target in GetDirectedBroadcastAddresses())
        {
            try
            {
                await sender.SendAsync(bytes, new IPEndPoint(target, beaconPort), cancellationToken).ConfigureAwait(false);
            }
            catch { }
        }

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

    private static IReadOnlyList<IPAddress> GetDirectedBroadcastAddresses()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                    IsVirtualOrTunnelInterface(ni))
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null)
                        continue;

                    var ipBytes = ua.Address.GetAddressBytes();
                    if (ipBytes[0] == 169 && ipBytes[1] == 254)
                        continue;

                    var maskBytes = ua.IPv4Mask.GetAddressBytes();
                    var bcastBytes = new byte[4];
                    for (var i = 0; i < 4; i++)
                        bcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);

                    list.Add(new IPAddress(bcastBytes));
                }
            }
        }
        catch { }
        return list;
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
