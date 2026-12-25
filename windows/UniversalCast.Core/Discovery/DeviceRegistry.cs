using System.Collections.Concurrent;
using UniversalCast.Core.Models;

namespace UniversalCast.Core.Discovery;

/// <summary>
/// Thread-safe registry of discovered LAN/Bluetooth UniversalCast peers with
/// strict deduplication by DeviceId and TTL staleness eviction (US-02).
/// Discovery never grants authorization by itself.
/// </summary>
public sealed class DeviceRegistry
{
    private readonly ConcurrentDictionary<string, DiscoveredDevice> _devices = new(StringComparer.Ordinal);
    private readonly TimeSpan _staleAfter;

    public event Action<IReadOnlyList<DiscoveredDevice>>? DevicesChanged;

    public DeviceRegistry(TimeSpan? staleAfter = null)
    {
        _staleAfter = staleAfter ?? TimeSpan.FromSeconds(15);
    }

    public IReadOnlyList<DiscoveredDevice> GetDevices(DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        return _devices.Values
            .OrderByDescending(d => d.Availability == DeviceAvailability.Online)
            .ThenBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(d => (now - d.LastSeenUtc) > _staleAfter
                ? d with { Availability = DeviceAvailability.Offline }
                : d)
            .ToArray();
    }

    public void Upsert(DiscoveredDevice device)
    {
        if (string.IsNullOrWhiteSpace(device.DeviceId))
            return;

        _devices.AddOrUpdate(
            device.DeviceId,
            device,
            (_, existing) => existing with
            {
                DisplayName = device.DisplayName,
                Platform = device.Platform != PlatformKind.Unknown ? device.Platform : existing.Platform,
                HostAddresses = device.HostAddresses.Count > 0
                    ? device.HostAddresses
                    : existing.HostAddresses,
                SignalingPort = device.SignalingPort > 0 ? device.SignalingPort : existing.SignalingPort,
                FingerprintPreview = !string.IsNullOrEmpty(device.FingerprintPreview)
                    ? device.FingerprintPreview
                    : existing.FingerprintPreview,
                Capabilities = device.Capabilities.Count > 0 ? device.Capabilities : existing.Capabilities,
                Availability = device.Availability,
                DiscoverySource = device.DiscoverySource,
                LastSeenUtc = device.LastSeenUtc
            });

        NotifyChanged();
    }

    public void MarkOffline(string deviceId)
    {
        if (_devices.TryGetValue(deviceId, out var existing))
        {
            _devices[deviceId] = existing with { Availability = DeviceAvailability.Offline };
            NotifyChanged();
        }
    }

    public int PruneStale(TimeSpan? removeAfter = null, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var cutoff = removeAfter ?? TimeSpan.FromSeconds(45);
        var removed = 0;

        foreach (var kv in _devices)
        {
            if (now - kv.Value.LastSeenUtc > cutoff)
            {
                if (_devices.TryRemove(kv.Key, out _))
                    removed++;
            }
        }

        if (removed > 0)
            NotifyChanged();

        return removed;
    }

    public void Clear()
    {
        _devices.Clear();
        NotifyChanged();
    }

    private void NotifyChanged() => DevicesChanged?.Invoke(GetDevices());
}
