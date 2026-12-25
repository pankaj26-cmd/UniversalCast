using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using UniversalCast.Core.Models;
using UniversalCast.Core.Streaming;

namespace UniversalCast.Platform.Windows;

/// <summary>
/// Windows 10/11 screen capture source enumerator, Windows Graphics Capture capability probe,
/// and live screen-frame JPEG capturer respecting monitor bounds & aspect ratio (US-08, US-10).
/// </summary>
public sealed class WindowsScreenCaptureSource : IScreenCaptureSource
{
    private readonly List<(string Id, Rectangle Bounds)> _monitorBounds = [];
    private static ImageCodecInfo? _jpegEncoder;

    public bool IsSupported { get; } = CheckWgcSupported();

    public string PlatformDescription => IsSupported
        ? "Windows screen capture ready (multi-monitor aware, aspect-ratio preserved)"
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
        _monitorBounds.Clear();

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
                    var width = Math.Max(1, lprcMonitor.Right - lprcMonitor.Left);
                    var height = Math.Max(1, lprcMonitor.Bottom - lprcMonitor.Top);
                    var isPrimary = ok && (info.dwFlags & 1) != 0;
                    var id = $"display-{idx}";
                    var name = isPrimary ? $"Primary Display ({width}×{height})" : $"Display {idx + 1} ({width}×{height})";

                    _monitorBounds.Add((id, new Rectangle(lprcMonitor.Left, lprcMonitor.Top, width, height)));
                    sources.Add(new CaptureSourceInfo(id, name, isPrimary, false, width, height, IsSupported));
                    idx++;
                    return true;
                }, IntPtr.Zero);
        }
        catch { }

        if (sources.Count == 0)
        {
            sources.Add(new CaptureSourceInfo("display-0", "Primary Display", true, false, 1920, 1080, IsSupported));
        }

        return sources.OrderByDescending(s => s.IsPrimary).ToArray();
    }

    /// <summary>
    /// Captures a live frame from the selected display, scales down preserving aspect ratio,
    /// and returns JPEG-encoded bytes ready for encrypted WebRTC transport.
    /// </summary>
    public (byte[] JpegBytes, int Width, int Height)? CaptureFrameJpeg(
        string? sourceId,
        int maxWidth,
        int maxHeight,
        long jpegQuality = 65L)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        return CaptureFrameJpegWindows(sourceId, maxWidth, maxHeight, jpegQuality);
    }

    [SupportedOSPlatform("windows")]
    private (byte[] JpegBytes, int Width, int Height)? CaptureFrameJpegWindows(
        string? sourceId,
        int maxWidth,
        int maxHeight,
        long jpegQuality)
    {
        _jpegEncoder ??= ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
        if (_jpegEncoder is null)
            return null;

        if (_monitorBounds.Count == 0)
            GetAvailableSources();

        var bounds = _monitorBounds.FirstOrDefault(m => m.Id == sourceId).Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            bounds = _monitorBounds.Count > 0 ? _monitorBounds[0].Bounds : new Rectangle(0, 0, 1280, 720);

        // Scale preserving aspect ratio (never upscale beyond monitor size)
        var scale = Math.Min(1.0, Math.Min((double)maxWidth / bounds.Width, (double)maxHeight / bounds.Height));
        var targetW = Math.Max(160, (int)Math.Round(bounds.Width * scale));
        var targetH = Math.Max(90, (int)Math.Round(bounds.Height * scale));

        try
        {
            using var raw = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(raw))
            {
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
            }

            Bitmap toEncode = raw;
            Bitmap? scaled = null;
            if (targetW != bounds.Width || targetH != bounds.Height)
            {
                scaled = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
                using var gs = Graphics.FromImage(scaled);
                gs.InterpolationMode = InterpolationMode.Bilinear;
                gs.DrawImage(raw, 0, 0, targetW, targetH);
                toEncode = scaled;
            }

            try
            {
                using var encParams = new EncoderParameters(1);
                encParams.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(jpegQuality, 30L, 90L));
                using var ms = new MemoryStream(64 * 1024);
                toEncode.Save(ms, _jpegEncoder, encParams);
                return (ms.ToArray(), targetW, targetH);
            }
            finally
            {
                scaled?.Dispose();
            }
        }
        catch
        {
            return null;
        }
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
