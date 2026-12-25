using System.Runtime.InteropServices;
using UniversalCast.Core.Models;
using UniversalCast.Core.Streaming;

namespace UniversalCast.Platform.Windows;

/// <summary>
/// Windows 10/11 screen capture source enumerator & Windows Graphics Capture capability probe (US-08).
/// Windows Graphics Capture requires Windows 10 build 18307+ (1903+).
/// </summary>
public sealed class WindowsScreenCaptureSource : IScreenCaptureSource
{
    public bool IsSupported { get; } = CheckWgcSupported();

    public string PlatformDescription => IsSupported
        ? "Windows Graphics Capture available (displays & windows)"
        : "Windows Graphics Capture requires Windows 10 (build 18307+) or Windows 11";

    private static bool CheckWgcSupported()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return false;

        return Environment.OSVersion.Version.Major > 10 ||
               (Environment.OSVersion.Version.Major == 10 && Environment.OSVersion.Version.Build >= 18307);
    }

    public IReadOnlyList<CaptureSourceInfo> GetAvailableSources()
    {
        var sources = new List<CaptureSourceInfo>();

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            sources.Add(new CaptureSourceInfo("display-0", "Primary Display (Simulated)", true, false, 1920, 1080, false));
            return sources;
        }

        try
        {
            var idx = 0;
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
                (IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData) =>
                {
                    var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                    var ok = GetMonitorInfo(hMonitor, ref info);
                    var width = lprcMonitor.Right - lprcMonitor.Left;
                    var height = lprcMonitor.Bottom - lprcMonitor.Top;
                    var isPrimary = ok && (info.dwFlags & 1) != 0;
                    var name = isPrimary ? $"Primary Display ({width}×{height})" : $"Display {idx + 1} ({width}×{height})";

                    sources.Add(new CaptureSourceInfo(
                        $"display-{idx}",
                        name,
                        isPrimary,
                        false,
                        Math.Max(1, width),
                        Math.Max(1, height),
                        IsSupported));
                    idx++;
                    return true;
                }, IntPtr.Zero);
        }
        catch
        {
            // Fall back safely with explanation
        }

        if (sources.Count == 0)
        {
            sources.Add(new CaptureSourceInfo("display-0", "Primary Display", true, false, 1920, 1080, IsSupported));
        }

        return sources.OrderByDescending(s => s.IsPrimary).ToArray();
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }
}
