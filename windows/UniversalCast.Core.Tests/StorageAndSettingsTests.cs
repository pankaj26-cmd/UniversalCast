using UniversalCast.Core.Models;
using UniversalCast.Core.Security;
using UniversalCast.Core.Storage;

namespace UniversalCast.Core.Tests;

public class StorageAndSettingsTests : IDisposable
{
    private readonly string _tempDbPath;

    public StorageAndSettingsTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"universalcast-test-{Guid.NewGuid():N}.db");
    }

    [Fact]
    public void Settings_PersistAcrossReopenAndRejectInvalidValues()
    {
        using (var store = new LocalSettingsStore(_tempDbPath))
        {
            var custom = new AppSettings
            {
                DeviceName = "Office-Laptop",
                SignalingPort = 48300,
                PreferredPairingMethod = PairingMethod.QrCode,
                DefaultWidth = 1920,
                DefaultHeight = 1080,
                DefaultFps = 60,
                DefaultAudioEnabled = true,
                PairingCodeTimeoutSeconds = 180,
                RequireApprovalForUnknownDevices = true,
                AutoAcceptTrustedDevices = false,
                MaxReconnectAttempts = 4
            };
            store.SaveSettings(custom);

            var invalid = custom with { SignalingPort = 80 };
            Assert.Throws<ArgumentException>(() => store.SaveSettings(invalid));
        }

        using (var reopened = new LocalSettingsStore(_tempDbPath))
        {
            var loaded = reopened.LoadSettings();
            Assert.Equal("Office-Laptop", loaded.DeviceName);
            Assert.Equal(48300, loaded.SignalingPort);
            Assert.Equal(PairingMethod.QrCode, loaded.PreferredPairingMethod);
            Assert.Equal(1920, loaded.DefaultWidth);
            Assert.Equal(60, loaded.DefaultFps);
            Assert.True(loaded.DefaultAudioEnabled);

            var defaults = reopened.RestoreSafeDefaults();
            Assert.True(defaults.RequireApprovalForUnknownDevices);
            Assert.False(defaults.AutoAcceptTrustedDevices);
            Assert.Equal(120, defaults.PairingCodeTimeoutSeconds);
        }
    }

    [Fact]
    public void TrustedDevices_PersistAndRevokeCleanly()
    {
        using var peer = DeviceIdentity.CreateNew("peer-android-1");
        using var store = new LocalSettingsStore(_tempDbPath);

        store.SaveTrustedDevice(new TrustedDevice
        {
            DeviceId = peer.DeviceId,
            DisplayName = "Pixel Test",
            Platform = PlatformKind.Android,
            PublicKeySpkiBase64 = peer.PublicKeySpkiBase64,
            FingerprintHex = peer.FingerprintHex,
            PairedVia = PairingMethod.QrCode
        });

        Assert.Single(store.GetTrustedDevices());
        Assert.NotNull(store.GetTrustedDevice(peer.DeviceId));

        Assert.True(store.RevokeTrustedDevice(peer.DeviceId));
        Assert.Null(store.GetTrustedDevice(peer.DeviceId));
        Assert.Empty(store.GetTrustedDevices());
    }

    [Fact]
    public void Identity_PersistsSameDeviceIdAcrossRestarts()
    {
        string firstId;
        string firstFp;

        using (var store = new LocalSettingsStore(_tempDbPath))
        {
            using var id = store.LoadOrCreateIdentity();
            firstId = id.DeviceId;
            firstFp = id.FingerprintHex;
        }

        using (var store = new LocalSettingsStore(_tempDbPath))
        {
            using var id = store.LoadOrCreateIdentity();
            Assert.Equal(firstId, id.DeviceId);
            Assert.Equal(firstFp, id.FingerprintHex);
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_tempDbPath))
        {
            try { File.Delete(_tempDbPath); } catch { }
        }
    }
}
