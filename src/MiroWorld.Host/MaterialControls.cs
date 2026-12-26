using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;

namespace MiroWorld.Host;

internal static class MaterialTheme
{
    internal static readonly Color Surface = Color.FromArgb(17, 19, 24);
    internal static readonly Color SurfaceContainerLowest = Color.FromArgb(12, 14, 19);
    internal static readonly Color SurfaceContainerLow = Color.FromArgb(25, 28, 34);
    internal static readonly Color SurfaceContainer = Color.FromArgb(30, 33, 40);
    internal static readonly Color SurfaceContainerHigh = Color.FromArgb(40, 43, 52);
    internal static readonly Color SurfaceContainerHighest = Color.FromArgb(51, 55, 66);
    internal static readonly Color Primary = Color.FromArgb(168, 199, 250);
    internal static readonly Color OnPrimary = Color.FromArgb(6, 46, 111);
    internal static readonly Color SecondaryContainer = Color.FromArgb(0, 74, 119);
    internal static readonly Color OnSecondaryContainer = Color.FromArgb(194, 231, 255);
    internal static readonly Color TertiaryContainer = Color.FromArgb(59, 45, 92);
    internal static readonly Color OnTertiaryContainer = Color.FromArgb(233, 221, 255);
    internal static readonly Color Outline = Color.FromArgb(142, 144, 153);
    internal static readonly Color OutlineVariant = Color.FromArgb(68, 71, 79);
    internal static readonly Color OnSurface = Color.FromArgb(226, 226, 233);
    internal static readonly Color OnSurfaceVariant = Color.FromArgb(196, 198, 208);
    internal static readonly Color StatusOnline = Color.FromArgb(129, 201, 149);
    internal static readonly Color StatusConnecting = Color.FromArgb(125, 211, 252);
    internal static readonly Color StatusWarning = Color.FromArgb(253, 214, 99);
    internal static readonly Color StatusOffline = Outline;
    internal static readonly Color StatusError = Color.FromArgb(242, 184, 181);

    internal static GraphicsPath CreateRoundedRectPath(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return path;

        radius = Math.Clamp(radius, 0, Math.Min(bounds.Width, bounds.Height) / 2f);
        if (!(radius > 0))
        {
            path.AddRectangle(bounds);
            return path;
        }

        var diameter = radius * 2;
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static void PaintRoundedSurface(Graphics graphics, RectangleF bounds, float radius, Color fill, Color? border)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = CreateRoundedRectPath(bounds, radius);
        if (fill.A != 0)
        {
            using var brush = new SolidBrush(fill);
            graphics.FillPath(brush, path);
        }
        if (border is { } stroke)
        {
            using var pen = new Pen(stroke);
            graphics.DrawPath(pen, path);
        }
    }

    internal static RectangleF StrokeBounds(Size size) => new(.5f, .5f, size.Width - 1f, size.Height - 1f);

    internal static Image? LoadBrandIcon()
    {
        try
        {
            using var source = Image.FromFile(Path.Combine(AppContext.BaseDirectory, "assets", "miroworld-icon.png"));
            return new Bitmap(source);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            // GDI+ can report corrupt or unsupported images as out-of-memory errors.
            return null;
        }
    }

    internal static void SetWindowAttribute(IntPtr handle, int attribute, int value)
    {
        try { _ = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int)); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);
}

internal enum MaterialButtonVariant { Filled, FilledTonal, Outlined, Text }

internal sealed class MaterialButton : Button
{
    private const TextFormatFlags TextFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
        TextFormatFlags.PreserveGraphicsClipping;
    private readonly Font labelFont = new("Segoe UI Semibold", 9.5f);
    private MaterialButtonVariant variant = MaterialButtonVariant.Outlined;
    private bool hovered;
    private bool mousePressed;
    private bool keyPressed;

    internal MaterialButton()
    {
        FlatStyle = FlatStyle.Flat;
        UseVisualStyleBackColor = false;
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = true;
        Cursor = Cursors.Hand;
        Font = labelFont;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        AutoSize = true;
        Margin = new Padding(0, 0, 10, 8);
        Size = GetPreferredSize(Size.Empty);
    }

    [DefaultValue(MaterialButtonVariant.Outlined)]
    internal MaterialButtonVariant Variant
    {
        get => variant;
        set
        {
            if (variant == value)
                return;
            variant = value;
            Size = GetPreferredSize(Size.Empty);
            Invalidate();
        }
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var textSize = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFlags);
        var scale = DeviceDpi / 96f;
        int padX = (int)Math.Round(20 * scale);
        int padY = (int)Math.Round(10 * scale);
        int minH = (int)Math.Round(38 * scale);
        int minW = (int)Math.Round(88 * scale);
        return new Size(Math.Max(minW, textSize.Width + padX * 2), Math.Max(minH, textSize.Height + padY * 2));
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Parent?.PerformLayout(this, nameof(PreferredSize));
    }

    protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hovered = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { mousePressed = true; Invalidate(); }
        base.OnMouseDown(e);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (mousePressed && hovered != ClientRectangle.Contains(e.Location))
        {
            hovered = !hovered;
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { mousePressed = false; Invalidate(); }
        base.OnMouseUp(e);
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) { mousePressed = false; Invalidate(); }
        base.OnMouseCaptureChanged(e);
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space) { keyPressed = true; Invalidate(); }
        base.OnKeyDown(e);
    }
    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space) { keyPressed = false; Invalidate(); }
        base.OnKeyUp(e);
    }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { keyPressed = false; Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e)
    {
        if (!Enabled) hovered = mousePressed = keyPressed = false;
        Invalidate();
        base.OnEnabledChanged(e);
    }
    protected override void OnChangeUICues(UICuesEventArgs e) { Invalidate(); base.OnChangeUICues(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        // ButtonBase can skip OnPaintBackground, so paint the pill corners here.
        using var background = new SolidBrush(Parent?.BackColor ?? MaterialTheme.Surface);
        e.Graphics.FillRectangle(background, ClientRectangle);

        var (fill, text, border) = variant switch
        {
            MaterialButtonVariant.Filled => (MaterialTheme.Primary, MaterialTheme.OnPrimary, (Color?)null),
            MaterialButtonVariant.FilledTonal => (MaterialTheme.SecondaryContainer, MaterialTheme.OnSecondaryContainer, null),
            MaterialButtonVariant.Outlined => (Color.Transparent, MaterialTheme.Primary, MaterialTheme.OutlineVariant),
            _ => (Color.Transparent, MaterialTheme.Primary, null)
        };
        var layer = Color.Transparent;
        if (!Enabled)
        {
            fill = fill.A == 0 ? Color.Transparent : Color.FromArgb(102, MaterialTheme.SurfaceContainerHigh);
            text = MaterialTheme.Outline;
            if (border.HasValue)
                border = Color.FromArgb(128, MaterialTheme.OutlineVariant);
        }
        else if (hovered || keyPressed)
        {
            var pressed = keyPressed || mousePressed;
            layer = fill.A == 0 ? Color.FromArgb(pressed ? 36 : 22, MaterialTheme.Primary)
                : Color.FromArgb(pressed ? 31 : 20, Color.White);
        }

        var bounds = MaterialTheme.StrokeBounds(ClientSize);
        var radius = Height / 2f;
        var showFocus = Focused && ShowFocusCues;
        var pillBounds = showFocus ? RectangleF.Inflate(bounds, -3f, -3f) : bounds;
        if (layer.A != 0 && fill.A != 0)
        {
            int Blend(int background, int foreground) => (background * (255 - layer.A) + foreground * layer.A + 127) / 255;
            fill = Color.FromArgb(Blend(fill.R, layer.R), Blend(fill.G, layer.G), Blend(fill.B, layer.B));
            layer = Color.Transparent;
        }
        MaterialTheme.PaintRoundedSurface(e.Graphics, pillBounds, radius, layer.A != 0 ? layer : fill, border);

        if (showFocus)
        {
            var focusBounds = RectangleF.Inflate(bounds, -.5f, -.5f);
            using var path = MaterialTheme.CreateRoundedRectPath(focusBounds, radius);
            using var pen = new Pen(Color.FromArgb(140, MaterialTheme.Primary), 1.5f);
            e.Graphics.DrawPath(pen, path);
        }

        var flags = TextFlags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        if (!UseMnemonic) flags |= TextFormatFlags.NoPrefix;
        else if (!ShowKeyboardCues) flags |= TextFormatFlags.HidePrefix;
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, text, flags);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) labelFont?.Dispose();
    }
}

internal sealed class MaterialCard : Panel
{
    private int cornerRadius = 16;
    private Color cardBorderColor = MaterialTheme.OutlineVariant;
    private bool showBorder = true;

    internal MaterialCard()
    {
        BackColor = MaterialTheme.SurfaceContainer;
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    [DefaultValue(16)]
    internal int CornerRadius { get => cornerRadius; set { cornerRadius = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color CardFillColor { get => BackColor; set => BackColor = value; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color CardBorderColor { get => cardBorderColor; set { cardBorderColor = value; Invalidate(); } }
    [DefaultValue(true)]
    internal bool ShowBorder { get => showBorder; set { showBorder = value; Invalidate(); } }

    public override Size GetPreferredSize(Size proposedSize)
    {
        // Measure a wrapping, top-docked child against the width available inside the card.
        if (AutoSize && Controls.Count == 1 && Controls[0] is { Dock: DockStyle.Top, AutoSize: true } child)
        {
            var availableWidth = proposedSize.Width > 0 ? proposedSize.Width : (Parent?.DisplayRectangle.Width ?? 0) - Margin.Horizontal;
            var contentWidth = availableWidth > 0 ? Math.Max(1, availableWidth - Padding.Horizontal) : 0;
            var preferred = child.GetPreferredSize(new Size(contentWidth, 0));
            return preferred + Padding.Size;
        }
        return base.GetPreferredSize(proposedSize);
    }

    protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(Parent?.BackColor ?? MaterialTheme.Surface);

    protected override void OnPaint(PaintEventArgs e)
    {
        MaterialTheme.PaintRoundedSurface(e.Graphics, MaterialTheme.StrokeBounds(ClientSize), CornerRadius * (DeviceDpi / 96f),
            CardFillColor, ShowBorder ? CardBorderColor : null);
        base.OnPaint(e);
    }
}

internal sealed class MaterialStatusChip : Control
{
    private const TextFormatFlags TextFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
        TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping;
    private Color dotColor = MaterialTheme.StatusOffline;
    private Color chipFillColor = MaterialTheme.SurfaceContainerHigh;
    private Color chipTextColor = MaterialTheme.OnSurface;

    internal MaterialStatusChip()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        Size = GetPreferredSize(Size.Empty);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color DotColor { get => dotColor; set { dotColor = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color ChipFillColor { get => chipFillColor; set { chipFillColor = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color ChipTextColor { get => chipTextColor; set { chipTextColor = value; Invalidate(); } }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var textSize = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFlags);
        var scale = DeviceDpi / 96f;
        int padX = (int)Math.Round(14 * scale);
        int padY = (int)Math.Round(7 * scale);
        int dotSize = (int)Math.Round(8 * scale);
        int gap = (int)Math.Round(8 * scale);
        int minH = (int)Math.Round(32 * scale);
        return new Size(padX * 2 + dotSize + gap + textSize.Width, Math.Max(minH, textSize.Height + padY * 2));
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Size = GetPreferredSize(Size.Empty);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        Size = GetPreferredSize(Size.Empty);
        AccessibleName = Text;
        Invalidate();
        base.OnTextChanged(e);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        Size = GetPreferredSize(Size.Empty);
    }

    protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(Parent?.BackColor ?? MaterialTheme.Surface);

    protected override void OnPaint(PaintEventArgs e)
    {
        MaterialTheme.PaintRoundedSurface(e.Graphics, MaterialTheme.StrokeBounds(ClientSize), Height / 2f,
            ChipFillColor, MaterialTheme.OutlineVariant);
        using var halo = new SolidBrush(Color.FromArgb(48, DotColor));
        using var dot = new SolidBrush(DotColor);
        var padX = LogicalToDeviceUnits(14);
        var dotSize = LogicalToDeviceUnits(8);
        var gap = LogicalToDeviceUnits(8);
        var haloSize = LogicalToDeviceUnits(14);
        var y = Height / 2f;
        e.Graphics.FillEllipse(halo, padX + (dotSize - haloSize) / 2f, y - haloSize / 2f, haloSize, haloSize);
        e.Graphics.FillEllipse(dot, padX, y - dotSize / 2f, dotSize, dotSize);
        var textLeft = padX + dotSize + gap;
        TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(textLeft, 0, Math.Max(0, Width - textLeft - padX), Height),
            ChipTextColor, TextFlags | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        base.OnPaint(e);
    }
}
