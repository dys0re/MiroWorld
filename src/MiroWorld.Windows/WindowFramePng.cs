using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using MiroWorld.Core;

namespace MiroWorld.Windows;

public static class WindowFramePng
{
    public static string Encode(FrameInfo frame, byte[] bgra)
    {
        if (!frame.TryGetByteCount(bgra.Length, out _))
            throw new InvalidDataException("Invalid BGRA frame.");
        using var bitmap = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppArgb);
        var bits = bitmap.LockBits(new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try
        {
            for (var row = 0; row < frame.Height; row++)
                Marshal.Copy(bgra, row * frame.Stride, bits.Scan0 + row * bits.Stride, frame.Width * 4);
        }
        finally { bitmap.UnlockBits(bits); }
        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        if (png.Length > RpcMessages.MaxPngBytes)
            throw new InvalidDataException("PNG exceeds the RPC screenshot limit.");
        return Convert.ToBase64String(png.GetBuffer(), 0, (int)png.Length);
    }
}
