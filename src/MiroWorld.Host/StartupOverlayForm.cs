using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace MiroWorld.Host;

internal sealed class StartupOverlayForm : Form
{
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private static readonly Color Cyan = Color.FromArgb(56, 189, 248);
    private static readonly Color Violet = Color.FromArgb(139, 92, 246);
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
        Size = new Size(340, 84);
        BackColor = Color.FromArgb(18, 22, 34);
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

    private Rectangle ProgressBounds => new(1, ClientSize.Height - 4, ClientSize.Width - 2, 3);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var graphics = e.Graphics;
        var accent = new Rectangle(1, 1, ClientSize.Width - 2, 3);
        using var border = new Pen(Color.FromArgb(42, 51, 71));
        using var gradient = new LinearGradientBrush(accent, Cyan, Violet, LinearGradientMode.Horizontal);
        graphics.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        graphics.FillRectangle(gradient, accent);

        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        TextRenderer.DrawText(graphics, "MiroWorld", titleFont, new Rectangle(16, 14, ClientSize.Width - 32, 24),
            Color.FromArgb(248, 250, 252), flags);
        TextRenderer.DrawText(graphics, status, statusFont, new Rectangle(16, 42, ClientSize.Width - 32, 23),
            Color.FromArgb(148, 163, 184), flags);

        var track = ProgressBounds;
        using var trackBrush = new SolidBrush(Color.FromArgb(42, 51, 71));
        graphics.FillRectangle(trackBrush, track);
        var segmentWidth = track.Width / 3;
        var x = track.Left - segmentWidth + (int)((track.Width + segmentWidth) * (elapsed.Elapsed.TotalMilliseconds % 1400 / 1400));
        var segment = new Rectangle(x, track.Top, segmentWidth, track.Height);
        using var progress = new LinearGradientBrush(segment, Cyan, Violet, LinearGradientMode.Horizontal);
        graphics.FillRectangle(progress, Rectangle.Intersect(track, segment));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            animation.Dispose();
            titleFont.Dispose();
            statusFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
