using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace MiroWorld.Host;

internal sealed class StartupOverlayForm : Form
{
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int CornerRadius = 20;
    private readonly Image? brandImage = MaterialTheme.LoadBrandIcon();
    private Font titleFont = new("Segoe UI Semibold", 14f, GraphicsUnit.Pixel);
    private Font statusFont = new("Segoe UI", 9.5f * 96 / 72, GraphicsUnit.Pixel);
    private int fontDpi = 96;
    private readonly System.Windows.Forms.Timer animation = new() { Interval = 30 };
    private readonly Stopwatch elapsed = new();
    private string status = "正在启动 Agent 工作区...";

    public StartupOverlayForm()
    {
        Text = "MiroWorld";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = MaterialTheme.SurfaceContainerHigh;
        DoubleBuffered = true;
        ApplyDpiLayout();
        PositionInWorkingArea(Screen.PrimaryScreen?.WorkingArea ?? SystemInformation.WorkingArea);
        animation.Tick += (_, _) => Invalidate(ProgressBounds);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= WsExNoActivate | WsExToolWindow;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (fontDpi != DeviceDpi)
        {
            ApplyDpiLayout();
            PositionInWorkingArea(Screen.FromHandle(Handle).WorkingArea);
        }
        MaterialTheme.SetWindowAttribute(Handle, 33, 2); // DWMWA_WINDOW_CORNER_PREFERENCE: DWMWCP_ROUND
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (!e.Cancel)
            ApplyDpiLayout();
    }

    private float ScaledCornerRadius => CornerRadius * (DeviceDpi / 96f);

    private void ApplyDpiLayout()
    {
        if (fontDpi != DeviceDpi)
        {
            // Use device pixels so font sizing follows this monitor, not the system DPI.
            titleFont.Dispose();
            statusFont.Dispose();
            titleFont = new Font("Segoe UI Semibold", 10.5f * DeviceDpi / 72, GraphicsUnit.Pixel);
            statusFont = new Font("Segoe UI", 9.5f * DeviceDpi / 72, GraphicsUnit.Pixel);
            fontDpi = DeviceDpi;
        }
        ClientSize = LogicalToDeviceUnits(new Size(360, 92));
        UpdateWindowRegion();
        Invalidate();
    }

    private void PositionInWorkingArea(Rectangle area)
    {
        var inset = LogicalToDeviceUnits(24);
        Location = new Point(area.Right - Width - inset, area.Bottom - Height - inset);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateWindowRegion();
    }

    private void UpdateWindowRegion()
    {
        using var outline = MaterialTheme.CreateRoundedRectPath(ClientRectangle, ScaledCornerRadius);
        Region = new Region(outline);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        elapsed.Start();
        animation.Start();
    }

    public void UpdateStatus(string message)
    {
        if (IsDisposed || Disposing)
            return;
        status = message;
        Invalidate();
    }

    private Rectangle ProgressBounds
    {
        get
        {
            var inset = LogicalToDeviceUnits(16);
            return new Rectangle(inset, ClientSize.Height - inset, ClientSize.Width - inset * 2, LogicalToDeviceUnits(4));
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var graphics = e.Graphics;
        MaterialTheme.PaintRoundedSurface(graphics, MaterialTheme.StrokeBounds(ClientSize), ScaledCornerRadius,
            MaterialTheme.SurfaceContainerHigh, MaterialTheme.OutlineVariant);

        var track = ProgressBounds;
        if (track.Width <= 0 || track.Height <= 0)
            return;

        var inset = track.Left;
        var contentTop = LogicalToDeviceUnits(12);
        var contentHeight = track.Top - LogicalToDeviceUnits(10) - contentTop;
        var iconSize = LogicalToDeviceUnits(36);
        if (brandImage is not null && contentHeight >= iconSize)
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(brandImage, new Rectangle(inset, contentTop + (contentHeight - iconSize) / 2, iconSize, iconSize));
        }

        var textLeft = brandImage is null ? inset : inset + iconSize + LogicalToDeviceUnits(12);
        var textWidth = ClientSize.Width - textLeft - inset;
        if (textWidth > 0 && contentHeight > 0)
        {
            const TextFormatFlags measureFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
            const TextFormatFlags drawFlags = measureFlags | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping;
            var titleHeight = TextRenderer.MeasureText(graphics, Text, titleFont, Size.Empty, measureFlags).Height;
            var statusHeight = TextRenderer.MeasureText(graphics, status, statusFont, Size.Empty, measureFlags).Height;
            var gap = LogicalToDeviceUnits(4);
            var textTop = contentTop + Math.Max(0, (contentHeight - titleHeight - gap - statusHeight) / 2);
            TextRenderer.DrawText(graphics, Text, titleFont, new Rectangle(textLeft, textTop, textWidth, titleHeight),
                MaterialTheme.OnSurface, drawFlags);
            TextRenderer.DrawText(graphics, status, statusFont, new Rectangle(textLeft, textTop + titleHeight + gap, textWidth, statusHeight),
                MaterialTheme.OnSurfaceVariant, drawFlags);
        }

        var trackRadius = track.Height / 2f;
        MaterialTheme.PaintRoundedSurface(graphics, track, trackRadius, MaterialTheme.SurfaceContainerHighest, null);

        var segmentWidth = track.Width / 3f;
        var phase = (float)(elapsed.Elapsed.TotalMilliseconds % 1400 / 1400);
        var x = track.Left - segmentWidth + (track.Width + segmentWidth) * phase;
        var segment = new RectangleF(x, track.Top, segmentWidth, track.Height);
        var visibleSegment = RectangleF.Intersect(track, segment);
        if (visibleSegment.Width <= 0)
            return;

        using var indicator = MaterialTheme.CreateRoundedRectPath(visibleSegment, trackRadius);
        using var gradient = new LinearGradientBrush(segment, MaterialTheme.Primary,
            MaterialTheme.StatusConnecting, LinearGradientMode.Horizontal);
        graphics.FillPath(gradient, indicator);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            animation.Dispose();
            brandImage?.Dispose();
            titleFont.Dispose();
            statusFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
