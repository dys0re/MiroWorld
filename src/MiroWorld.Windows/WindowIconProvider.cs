using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using MiroWorld.Core;

namespace MiroWorld.Windows;

public sealed class WindowIconProvider : IWindowIconProvider
{
    public byte[]? GetIconPng(WindowInfo window)
    {
        var hwnd = (nint)window.Hwnd;
        if (!WindowEnumerator.IsSameProcess(hwnd, window.Pid))
            return null;

        // Window and class icons are borrowed, never destroyed by the caller.
        foreach (var kind in new nuint[] { 1, 0, 2 }) // ICON_BIG, ICON_SMALL, ICON_SMALL2
        {
            if (SendMessageTimeout(hwnd, 0x007F, kind, 0, 0x0002, 100, out var icon) != 0 &&
                TryEncodeBorrowed(icon) is { } png)
                return WindowEnumerator.IsSameProcess(hwnd, window.Pid) ? png : null;
        }
        foreach (var index in new[] { -14, -34 }) // GCLP_HICON, GCLP_HICONSM
        {
            if (TryEncodeBorrowed(GetClassLongPtr(hwnd, index)) is { } png)
                return WindowEnumerator.IsSameProcess(hwnd, window.Pid) ? png : null;
        }
        try
        {
            using var process = Process.GetProcessById(window.Pid);
            if (process.MainModule?.FileName is not { } path)
                return null;
            using var icon = Icon.ExtractAssociatedIcon(path);
            return icon is not null && WindowEnumerator.IsSameProcess(hwnd, window.Pid) ? Encode(icon) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception
            or ExternalException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static byte[]? TryEncodeBorrowed(nint handle)
    {
        if (handle == 0)
            return null;
        var copy = CopyIcon(handle);
        if (copy == 0)
            return null;
        try
        {
            using var icon = Icon.FromHandle(copy);
            return Encode(icon);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException) { return null; }
        finally { DestroyIcon(copy); }
    }

    private static byte[] Encode(Icon icon)
    {
        using var source = icon.ToBitmap();
        using var target = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(target))
        {
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(source, new Rectangle(0, 0, 32, 32));
        }
        using var stream = new MemoryStream();
        target.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendMessageTimeout(nint hwnd, uint message, nuint wParam, nint lParam, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] private static extern nint GetClassLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern nint CopyIcon(nint handle);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint handle);
}
