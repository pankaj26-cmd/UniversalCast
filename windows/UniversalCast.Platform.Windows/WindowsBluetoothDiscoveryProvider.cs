using System.Runtime.InteropServices;
using UniversalCast.Core.Models;
using UniversalCast.Core.Streaming;

namespace UniversalCast.Platform.Windows;

/// <summary>
/// Windows Bluetooth adapter capability probe and peer discovery boundary (US-03).
/// Bluetooth/BLE is strictly used for discovery and exchanging signed local IP details,
/// never for carrying high-resolution video.
/// </summary>
public sealed class WindowsBluetoothDiscoveryProvider : IBluetoothDiscoveryProvider
{
    public BluetoothStatus GetStatus()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return new BluetoothStatus(false, false, false, "Bluetooth discovery is only available on supported Windows/Android devices.");

        // Safe capability probe via Win32 BluetoothFindFirstRadio (bthprops.cpl)
        try
        {
            var findParams = new BLUETOOTH_FIND_RADIO_PARAMS
            {
                dwSize = Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
            };

            var hFind = BluetoothFindFirstRadio(ref findParams, out var hRadio);
            if (hFind == IntPtr.Zero)
            {
                return new BluetoothStatus(
                    IsSupported: false,
                    IsEnabled: false,
                    HasPermission: true,
                    StatusMessage: "No active Bluetooth radio detected. Enable Bluetooth in Windows Settings or use LAN, QR, Invitation Code, or Manual IP.");
            }

            try
            {
                var radioInfo = new BLUETOOTH_RADIO_INFO { dwSize = Marshal.SizeOf<BLUETOOTH_RADIO_INFO>() };
                var gotInfo = BluetoothGetRadioInfo(hRadio, ref radioInfo) == 0;
                var msg = gotInfo
                    ? $"Bluetooth radio ready ({radioInfo.szName}). Used for discovery/pairing only — video uses local IP."
                    : "Bluetooth radio detected. Used for discovery/pairing only — video uses local IP.";

                return new BluetoothStatus(true, true, true, msg);
            }
            finally
            {
                CloseHandle(hRadio);
                BluetoothFindRadioClose(hFind);
            }
        }
        catch (DllNotFoundException)
        {
            return new BluetoothStatus(false, false, false, "Bluetooth stack (bthprops.cpl) is unavailable on this Windows configuration.");
        }
        catch (Exception ex)
        {
            return new BluetoothStatus(false, false, false, $"Bluetooth probe unavailable ({ex.Message}). Use LAN, QR, Invitation Code, or Manual IP.");
        }
    }

    public Task<IReadOnlyList<DiscoveredDevice>> ScanNearbyPeersAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // BLE GATT advertisement scanning for UniversalCast service UUID requires Windows Runtime
        // BluetoothLEAdvertisementWatcher in a packaged/WinRT build. Return empty safely without crashing.
        return Task.FromResult<IReadOnlyList<DiscoveredDevice>>([]);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS
    {
        public int dwSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_RADIO_INFO
    {
        public int dwSize;
        public ulong address;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string szName;
        public uint ulClassofDevice;
        public ushort lmpSubversion;
        public ushort manufacturer;
    }

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp, out IntPtr phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern uint BluetoothGetRadioInfo(IntPtr hRadio, ref BLUETOOTH_RADIO_INFO pRadioInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
