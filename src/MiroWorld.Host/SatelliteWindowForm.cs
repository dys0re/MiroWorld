using System.Drawing.Drawing2D;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.Host;

internal sealed class SatelliteWindowForm : Form
{
    private readonly ProjectedWindowForm root;
    private Bitmap? bitmap;
    private Point? localCursor;
    internal Size FrameSize => bitmap?.Size ?? Size.Empty;
    internal long GuestHwnd { get; }
    internal ulong AppliedContentVersion { get; private set; }
    internal int OffsetX;
    internal int OffsetY;

    internal SatelliteWindowForm(ProjectedWindowForm root, long hwnd)
    {
        this.root = root;
        GuestHwnd = hwnd;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        ResizeRedraw = true;
        Owner = root;
        MouseDown += (_, e) => Forward(InputEventKind.MouseDown, e);
        MouseMove += (_, e) => Forward(InputEventKind.MouseMove, e);
        MouseUp += (_, e) => Forward(InputEventKind.MouseUp, e);
        MouseWheel += (_, e) => Forward(InputEventKind.MouseWheel, e);
        MouseCaptureChanged += (_, _) => root.ReleaseLostButtons();
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle = (cp.ExStyle | 0x08000080) & ~0x40000;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x21) // WM_MOUSEACTIVATE
        {
            m.Result = 3; // MA_NOACTIVATE
            return;
        }
        base.WndProc(ref m);
    }

    internal void UpdateBitmap(ReadOnlySpan<byte> pixels, int width, int height, int stride, ulong version)
    {
        if (version == AppliedContentVersion && bitmap?.Size == new Size(width, height)) return;
        ProjectedWindowForm.Upload(ref bitmap, pixels, width, height, stride);
        AppliedContentVersion = version;
        Invalidate();
    }

    internal void UpdateCursor(CursorOverlay cursor, bool agentOwned)
    {
        var next = ProjectedWindowForm.MapAgentCursor(cursor, agentOwned, new(OffsetX, OffsetY), FrameSize);
        if (next == localCursor) return;
        localCursor = next;
        Invalidate();
    }

    internal static Rectangle ScreenBounds(Point origin, Size offset, Size size, Size client, Size frame)
    {
        int X(int x) => origin.X + (int)Math.Round(x * (double)client.Width / frame.Width);
        int Y(int y) => origin.Y + (int)Math.Round(y * (double)client.Height / frame.Height);
        var left = X(offset.Width);
        var top = Y(offset.Height);
        return new(left, top, Math.Max(1, X(offset.Width + size.Width) - left),
            Math.Max(1, Y(offset.Height + size.Height) - top));
    }

    internal void SyncPosition(Point rootScreenLocation, Size rootClientSize, Size rootFrameSize)
    {
        if (bitmap is null || rootClientSize.Width <= 0 || rootClientSize.Height <= 0) return;
        var target = ScreenBounds(rootScreenLocation, new(OffsetX, OffsetY), bitmap.Size, rootClientSize, rootFrameSize);
        if (Bounds == target) return;
        var flags = 0x0214u; // NOOWNERZORDER | NOACTIVATE | NOZORDER
        if (Size == target.Size) flags |= 1; // NOSIZE
        ProjectedWindowForm.SetWindowPos(Handle, 0, target.X, target.Y, target.Width, target.Height, flags);
    }

    internal static Point RootPoint(Point local, Size offset, Size client, Size frame) =>
        ProjectedWindowForm.ToMainWindowPoint(local, client, frame, new(-offset.Width, -offset.Height), clamp: false);

    internal void Forward(InputEventKind kind, MouseEventArgs e)
    {
        if (bitmap == null) return;
        if (kind == InputEventKind.MouseDown && !root.Focused) root.Activate();
        var point = RootPoint(e.Location, new(OffsetX, OffsetY), ClientSize, bitmap.Size);
        root.ForwardMouse(kind, e, this, point);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (bitmap == null) base.OnPaintBackground(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (bitmap == null) return;
        e.Graphics.CompositingMode = CompositingMode.SourceCopy;
        if (ClientSize == bitmap.Size) e.Graphics.DrawImageUnscaled(bitmap, 0, 0);
        else
        {
            e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            e.Graphics.DrawImage(bitmap, ClientRectangle);
        }
        if (root.OwnerRole == OwnerRole.Agent && localCursor is { } point)
            ProjectedWindowForm.PaintLocalCursor(e.Graphics, point, bitmap.Size, ClientSize);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) bitmap?.Dispose();
        base.Dispose(disposing);
    }
}
