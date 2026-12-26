using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace MiroWorld.Host;

internal sealed class StartupOverlayForm : Form
{
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int CornerRadius = 20;
    private readonly Image? brandImage = MaterialTheme.LoadBrandIcon();
    private readonly Font titleFont = new("Segoe UI Semibold", 10.5f);
    private readonly Font statusFont = new("Segoe UI", 9.5f);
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
        ClientSize = new Size(360, 92);
        BackColor = MaterialTheme.SurfaceContainerHigh;
        DoubleBuffered = true;
        var area = Screen.PrimaryScreen?.WorkingArea ?? SystemInformation.WorkingArea;
        Location = new Point(area.Right - Width - 24, area.Bottom - Height - 24);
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
        MaterialTheme.SetWindowAttribute(Handle, 33, 2); // DWMWA_WINDOW_CORNER_PREFERENCE: DWMWCP_ROUND
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        using var outline = MaterialTheme.CreateRoundedRectPath(ClientRectangle, CornerRadius);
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

    private Rectangle ProgressBounds => new(16, ClientSize.Height - 16, ClientSize.Width - 32, 4);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var graphics = e.Graphics;
        MaterialTheme.PaintRoundedSurface(graphics, MaterialTheme.StrokeBounds(ClientSize), CornerRadius,
            MaterialTheme.SurfaceContainerHigh, MaterialTheme.OutlineVariant);

        if (brandImage is not null)
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(brandImage, new Rectangle(16, 17, 36, 36));
        }
        var textLeft = brandImage is null ? 16 : 64;
        var textWidth = Math.Max(0, ClientSize.Width - textLeft - 16);
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
            TextFormatFlags.PreserveGraphicsClipping;
        TextRenderer.DrawText(graphics, "MiroWorld", titleFont, new Rectangle(textLeft, 13, textWidth, 23),
            MaterialTheme.OnSurface, flags);
        TextRenderer.DrawText(graphics, status, statusFont, new Rectangle(textLeft, 36, textWidth, 21),
            MaterialTheme.OnSurfaceVariant, flags);

        var track = ProgressBounds;
        MaterialTheme.PaintRoundedSurface(graphics, track, 2, MaterialTheme.SurfaceContainerHighest, null);
        if (track.Width <= 0)
            return;

        var segmentWidth = track.Width / 3f;
        var phase = (float)(elapsed.Elapsed.TotalMilliseconds % 1400 / 1400);
        var x = track.Left - segmentWidth + (track.Width + segmentWidth) * phase;
        var segment = new RectangleF(x, track.Top, segmentWidth, track.Height);
        var visibleSegment = RectangleF.Intersect(track, segment);
        if (visibleSegment.Width <= 0)
            return;

        using var indicator = MaterialTheme.CreateRoundedRectPath(visibleSegment, 2);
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
