using System.Runtime.InteropServices;
using System.Text.Json;

namespace UniversalCast.Platform.Windows;

/// <summary>
/// Opt-in Windows media key and pointer/keyboard executor (US-18).
/// ONLY called when the user explicitly enables the corresponding permission toggle in Settings.
/// </summary>
public static class WindowsRemoteControl
{
    private const byte VK_MEDIA_NEXT_TRACK = 0xB0;
    private const byte VK_MEDIA_PREV_TRACK = 0xB1;
    private const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
    private const byte VK_VOLUME_DOWN = 0xAE;
    private const byte VK_VOLUME_UP = 0xAF;
    private const byte VK_VOLUME_MUTE = 0xAD;
    private const byte VK_LEFT = 0x25;
    private const byte VK_RIGHT = 0x27;
    private const byte VK_RETURN = 0x0D;
    private const byte VK_BACK = 0x08;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    public static bool ExecuteMediaAction(string action)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var baseAction = action.Trim().ToLowerInvariant().Split(':', 2)[0];
        byte vk = baseAction switch
        {
            "play_pause" or "play" or "pause" => VK_MEDIA_PLAY_PAUSE,
            "seek_back" or "rewind" => VK_LEFT,
            "seek_forward" or "fast_forward" => VK_RIGHT,
            "next" => VK_MEDIA_NEXT_TRACK,
            "prev" or "previous" => VK_MEDIA_PREV_TRACK,
            "vol_up" => VK_VOLUME_UP,
            "vol_down" => VK_VOLUME_DOWN,
            "mute" => VK_VOLUME_MUTE,
            _ => 0
        };

        if (vk == 0)
            return false;

        try
        {
            keybd_event(vk, 0, 0, UIntPtr.Zero);
            keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool ExecuteRemoteInput(JsonElement payload)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            var kind = payload.TryGetProperty("kind", out var kEl) ? kEl.GetString()?.ToLowerInvariant() ?? "" : "";
            var sw = Math.Max(1, GetSystemMetrics(SM_CXSCREEN));
            var sh = Math.Max(1, GetSystemMetrics(SM_CYSCREEN));

            switch (kind)
            {
                case "move":
                {
                    var (x, y) = ReadNormalizedPoint(payload, sw, sh);
                    SetCursorPos(x, y);
                    return true;
                }
                case "tap":
                case "click":
                {
                    var (x, y) = ReadNormalizedPoint(payload, sw, sh);
                    SetCursorPos(x, y);
                    mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    return true;
                }
                case "right_click":
                {
                    var (x, y) = ReadNormalizedPoint(payload, sw, sh);
                    SetCursorPos(x, y);
                    mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
                    mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
                    return true;
                }
                case "key":
                {
                    var key = payload.TryGetProperty("key", out var keyEl) ? keyEl.GetString()?.ToLowerInvariant() ?? "" : "";
                    if (key == "enter") { TapKey(VK_RETURN); return true; }
                    if (key == "backspace") { TapKey(VK_BACK); return true; }
                    if (key == "space") { TapKey(0x20); return true; }
                    return false;
                }
                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static void TapKey(byte vk)
    {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    private static (int X, int Y) ReadNormalizedPoint(JsonElement payload, int screenW, int screenH)
    {
        var nx = payload.TryGetProperty("nx", out var xEl) ? Math.Clamp(xEl.GetDouble(), 0.0, 1.0) : 0.5;
        var ny = payload.TryGetProperty("ny", out var yEl) ? Math.Clamp(yEl.GetDouble(), 0.0, 1.0) : 0.5;
        return ((int)Math.Round(nx * (screenW - 1)), (int)Math.Round(ny * (screenH - 1)));
    }

    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
}
