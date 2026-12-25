using System.Runtime.InteropServices;
using Rect = MiroWorld.Windows.WindowEnumerator.Rect;

namespace MiroWorld.Windows;

internal static class WindowCaptionResolver
{
    private readonly record struct Key(nint Hwnd, int Pid, int Width, int Height, int Style, int ExStyle, uint Dpi);
    private static readonly Dictionary<Key, (long Timestamp, CaptionDragRect Caption)> Cache = [];

    internal static CaptionDragRect Resolve(nint hwnd, int pid, Rect mainRect, bool hasActiveMenuOrPopup,
        IReadOnlyList<Rect> overlayBounds)
    {
        if (hasActiveMenuOrPopup || !WindowEnumerator.IsWindowAlive(hwnd, pid)) return default;
        var style = GetWindowLongW(hwnd, -16);
        var exStyle = GetWindowLongW(hwnd, -20);
        var dpi = GetDpiForWindow(hwnd);
        if ((style & 0x00C00000) != 0x00C00000 || (exStyle & 0x00400000) != 0 || dpi == 0) return default;

        var key = new Key(hwnd, pid, mainRect.Width, mainRect.Height, style, exStyle, dpi);
        var now = Environment.TickCount64;
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var entry) && now - entry.Timestamp < 1000)
                return ExcludeOverlays(entry.Caption, mainRect, overlayBounds);
        }
        var caption = Probe(hwnd, mainRect, dpi);
        lock (Cache)
        {
            if (Cache.Count >= 128) Cache.Clear();
            Cache[key] = (now, caption);
        }
        return ExcludeOverlays(caption, mainRect, overlayBounds);
    }

    private static CaptionDragRect Probe(nint hwnd, Rect main, uint dpi)
    {
        // DWM button bounds are window-relative; the layout helper takes screen coordinates.
        if (DwmGetWindowAttribute(hwnd, 5, out var buttons, Marshal.SizeOf<Rect>()) != 0 ||
            buttons.Width <= 0 || buttons.Height <= 0 || buttons.Left < 0 || buttons.Right > main.Width)
            return default;
        buttons.Left += main.Left;
        buttons.Right += main.Left;
        buttons.Top += main.Top;
        buttons.Bottom += main.Top;
        var border = GetSystemMetricsForDpi(33, dpi) + GetSystemMetricsForDpi(92, dpi);
        var title = main;
        title.Bottom = main.Top + border + GetSystemMetricsForDpi(4, dpi);
        var safe = ComputeSafeRect(main, title, buttons, border, GetSystemMetricsForDpi(49, dpi),
            Math.Max(6, border), false, []);
        if (safe.Width < 3 || !safe.IsValid) return default;
        var y = main.Top + safe.Y + safe.Height / 2;
        var inset = Math.Min(4, (safe.Width - 1) / 3);
        foreach (var offset in new[] { safe.Width / 2, inset, safe.Width - 1 - inset })
        {
            var x = main.Left + safe.X + offset;
            if (SendMessageTimeoutW(hwnd, 0x84, 0, (x & 0xffff) | (y << 16), 0x3, 50, out var hit) == 0 || hit != 2)
                return default;
        }
        return safe;
    }

    internal static CaptionDragRect ComputeSafeRect(Rect mainRect, Rect titleBarRect, Rect? buttonClusterRect,
        int topBorder, int iconWidth, int padding, bool isRtl, IReadOnlyList<Rect> overlayBounds)
    {
        if (isRtl || buttonClusterRect is not { } buttons || buttons.Width <= 0 || buttons.Height <= 0)
            return default;
        var left = Math.Max(titleBarRect.Left, mainRect.Left + iconWidth + padding);
        var right = Math.Min(Math.Min(mainRect.Right, titleBarRect.Right), buttons.Left - padding);
        var top = Math.Max(titleBarRect.Top, mainRect.Top + Math.Max(6, topBorder));
        var bottom = Math.Min(mainRect.Bottom, titleBarRect.Bottom);
        return ExcludeOverlays(new(left - mainRect.Left, top - mainRect.Top, right - left, bottom - top),
            mainRect, overlayBounds);
    }

    private static CaptionDragRect ExcludeOverlays(CaptionDragRect caption, Rect main, IReadOnlyList<Rect> overlays)
    {
        if (!caption.IsValid) return default;
        var x = main.Left + caption.X;
        var y = main.Top + caption.Y;
        foreach (var overlay in overlays)
            if (overlay.Left < x + caption.Width && overlay.Right > x &&
                overlay.Top < y + caption.Height && overlay.Bottom > y)
                return default;
        return caption;
    }

    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Rect rect, int size);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint hwnd, uint message, nint wParam,
        nint lParam, uint flags, uint timeout, out nint result);
}
