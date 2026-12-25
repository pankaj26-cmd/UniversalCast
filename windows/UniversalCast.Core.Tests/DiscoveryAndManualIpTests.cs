using UniversalCast.Core.Discovery;
using UniversalCast.Core.Models;
using UniversalCast.Core.Pairing;

namespace UniversalCast.Core.Tests;

public class DiscoveryAndManualIpTests
{
    [Fact]
    public void DeviceRegistry_DeduplicatesByDeviceIdAndUpdatesMetadata()
    {
        var registry = new DeviceRegistry(TimeSpan.FromSeconds(10));
        var now = DateTimeOffset.UtcNow;

        registry.Upsert(new DiscoveredDevice
        {
            DeviceId = "peer-1",
            DisplayName = "Old Name",
            Platform = PlatformKind.Android,
            HostAddresses = ["192.168.1.10"],
            LastSeenUtc = now
        });
        registry.Upsert(new DiscoveredDevice
        {
            DeviceId = "peer-1",
            DisplayName = "New Name",
            Platform = PlatformKind.Android,
            HostAddresses = ["192.168.1.11"],
            LastSeenUtc = now.AddSeconds(2)
        });

        var list = registry.GetDevices(now.AddSeconds(3));
        Assert.Single(list);
        Assert.Equal("New Name", list[0].DisplayName);
        Assert.Equal("192.168.1.11", list[0].PrimaryHost);
        Assert.Equal(DeviceAvailability.Online, list[0].Availability);
    }

    [Fact]
    public void DeviceRegistry_MarksStaleDevicesOfflineAndPrunes()
    {
        var registry = new DeviceRegistry(TimeSpan.FromSeconds(5));
        var baseTime = DateTimeOffset.UtcNow;

        registry.Upsert(new DiscoveredDevice
        {
            DeviceId = "peer-stale",
            DisplayName = "Old PC",
            HostAddresses = ["192.168.1.20"],
            LastSeenUtc = baseTime
        });

        var afterStale = registry.GetDevices(baseTime.AddSeconds(10));
        Assert.Single(afterStale);
        Assert.Equal(DeviceAvailability.Offline, afterStale[0].Availability);

        var pruned = registry.PruneStale(TimeSpan.FromSeconds(20), baseTime.AddSeconds(30));
        Assert.Equal(1, pruned);
        Assert.Empty(registry.GetDevices(baseTime.AddSeconds(30)));
    }

    [Theory]
    [InlineData("192.168.1.42", "192.168.1.42", 48210)]
    [InlineData("192.168.1.42:50000", "192.168.1.42", 50000)]
    [InlineData("ws://10.0.0.5:48210/ws/v1", "10.0.0.5", 48210)]
    [InlineData("[::1]:48210", "::1", 48210)]
    public void ManualIpValidator_ParsesValidEndpoints(string input, string expectedHost, int expectedPort)
    {
        var result = ManualIpValidator.Parse(input);
        Assert.True(result.IsValid);
        Assert.Equal(expectedHost, result.Host);
        Assert.Equal(expectedPort, result.Port);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-ip")]
    [InlineData("192.168.1.999")]
    [InlineData("192.168.1.10:99999")]
    [InlineData("[::1:48210")]
    public void ManualIpValidator_RejectsInvalidFormatWithDistinctCode(string input)
    {
        var result = ManualIpValidator.Parse(input);
        Assert.False(result.IsValid);
        Assert.Equal("IP_INVALID_FORMAT", result.Error?.Code);
    }

    [Fact]
    public async Task ManualIpValidator_ProbeReturnsUnreachableForClosedLoopbackPort()
    {
        var res = await ManualIpValidator.ProbeTcpAsync("127.0.0.1", 1, TimeSpan.FromMilliseconds(350));
        Assert.False(res.IsReachable);
        Assert.Equal("ENDPOINT_UNREACHABLE", res.Error?.Code);
    }
}
