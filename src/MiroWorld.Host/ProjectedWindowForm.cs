using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using MiroWorld.Core;
using MiroWorld.Windows;

namespace MiroWorld.Host;

internal sealed class ProjectedWindowForm : Form
{
    private readonly IFrameTransport channel;
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 67 };
    private readonly FramePanel surface = new() { Dock = DockStyle.Fill };
    private readonly Label badge = new() { AutoSize = true, Padding = new Padding(8, 7, 8, 7) };
    private readonly Button toggle = new() { AutoSize = true };
    private byte[] scratch = [];
    private uint? sequence;
    public OwnerRole OwnerRole { get; private set; }
    public event Action? ToggleOwner;

    public ProjectedWindowForm(WindowInfo window, IFrameTransport channel)
    {
        this.channel = channel;
        Text = $"{window.Title} - MiroWorld Projection";
        ClientSize = new Size(Math.Clamp(window.Width, 450, 1080), Math.Clamp(window.Height, 260, 720));
        MinimumSize = new Size(420, 210);
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, BackColor = Color.WhiteSmoke };
        var caption = new Label { Text = window.Title, AutoEllipsis = true, Size = new Size(190, 28),
            TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0), UseMnemonic = false };
        var close = new Button { Text = "关闭投射", AutoSize = true };
        toolbar.Controls.AddRange([caption, badge, toggle, close]);
        Controls.Add(surface);
        Controls.Add(toolbar);
        toggle.Click += (_, _) => ToggleOwner?.Invoke();
        close.Click += (_, _) => Close();
        SetOwnerRole(window.Owner);
        refresh.Tick += (_, _) => ReadFrame();
        refresh.Start();
    }

    public void SetOwnerRole(OwnerRole role)
    {
        OwnerRole = role;
        badge.Text = role.ToString();
        badge.BackColor = role == OwnerRole.Human ? Color.PeachPuff : Color.LightCyan;
        toggle.Text = role == OwnerRole.Human ? "归还 Agent" : "接管";
    }

    private void ReadFrame()
    {
        if (channel.TryReadFrame(ref scratch, out var frame, ref sequence))
            surface.UpdateFrame(frame, scratch);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            refresh.Dispose();
            channel.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class FramePanel : Panel
    {
        private Bitmap? bitmap;

        public FramePanel()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Color.FromArgb(24, 27, 32);
        }

        public void UpdateFrame(FrameInfo frame, byte[] data)
        {
            if (bitmap is null || bitmap.Width != frame.Width || bitmap.Height != frame.Height)
            {
                var replacement = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppRgb);
                bitmap?.Dispose();
                bitmap = replacement;
            }
            var bits = bitmap.LockBits(new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
            try
            {
                if (bits.Stride == frame.Stride && bits.Stride == frame.Width * 4)
                    Marshal.Copy(data, 0, bits.Scan0, frame.Stride * frame.Height);
                else
                    for (var row = 0; row < frame.Height; row++)
                        Marshal.Copy(data, row * frame.Stride, bits.Scan0 + row * bits.Stride, frame.Width * 4);
            }
            finally { bitmap.UnlockBits(bits); }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (bitmap is null)
            {
                TextRenderer.DrawText(e.Graphics, "正在等待子会话窗口帧…", Font, ClientRectangle, Color.WhiteSmoke,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            if (ClientSize.Width == 0 || ClientSize.Height == 0)
                return;
            var scale = Math.Min((double)Width / bitmap.Width, (double)Height / bitmap.Height);
            var w = Math.Max(1, (int)(bitmap.Width * scale));
            var h = Math.Max(1, (int)(bitmap.Height * scale));
            e.Graphics.DrawImage(bitmap, new Rectangle((Width - w) / 2, (Height - h) / 2, w, h));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                bitmap?.Dispose();
                bitmap = null;
            }
            base.Dispose(disposing);
        }
    }
}
