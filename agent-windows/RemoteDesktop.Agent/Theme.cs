using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace RemoteDesktop.Agent;

// Dark, gradient look shared with the phone app.
static class Theme
{
    public static readonly Color Bg = Color.FromArgb(10, 12, 20);
    public static readonly Color Card = Color.FromArgb(20, 23, 36);
    public static readonly Color CardBorder = Color.FromArgb(40, 44, 64);
    public static readonly Color Input = Color.FromArgb(14, 16, 26);
    public static readonly Color Text = Color.FromArgb(242, 244, 251);
    public static readonly Color Muted = Color.FromArgb(154, 163, 187);
    public static readonly Color Blue = Color.FromArgb(91, 140, 255);
    public static readonly Color Violet = Color.FromArgb(155, 92, 255);
    public static readonly Color Cyan = Color.FromArgb(34, 211, 238);
    public static readonly Color Ok = Color.FromArgb(52, 226, 160);
    public static readonly Color Warn = Color.FromArgb(255, 191, 71);
    public static readonly Color Danger = Color.FromArgb(255, 93, 115);

    public static Font Font(float size, FontStyle style = FontStyle.Regular) => new("Segoe UI", size, style);
    public static Font Mono(float size, FontStyle style = FontStyle.Regular) => new("Consolas", size, style);

    public static LinearGradientBrush AccentBrush(RectangleF r, float angle = 0f)
    {
        var b = new LinearGradientBrush(r.Width < 1 ? new RectangleF(r.X, r.Y, 1, Math.Max(1, r.Height)) : r, Blue, Cyan, angle);
        b.InterpolationColors = new ColorBlend
        {
            Colors = [Blue, Violet, Cyan],
            Positions = [0f, 0.55f, 1f],
        };
        return b;
    }

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void Smooth(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
    }

    // Dark title bar on Windows 10 (20H1+) and 11.
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void DarkTitleBar(IntPtr hwnd)
    {
        try
        {
            var on = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    public static void StyleTextBox(TextBox t)
    {
        t.BackColor = Input;
        t.ForeColor = Text;
        t.BorderStyle = BorderStyle.FixedSingle;
        t.Font = Font(11f);
    }
}

// Rounded button: gradient when primary, dark glass otherwise.
sealed class PillButton : Control
{
    bool _hover;
    bool _down;

    public bool Primary { get; set; }
    public bool Danger { get; set; }

    public PillButton(string text, bool primary = false)
    {
        Text = text;
        Primary = primary;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        Font = Theme.Font(10.5f, FontStyle.Bold);
        Cursor = Cursors.Hand;
        TabStop = true;
        Margin = new Padding(0, 0, 10, 0);
        AutoSize = true;
    }

    public override Size GetPreferredSize(Size proposed)
    {
        var s = TextRenderer.MeasureText(Text, Font);
        return new Size(s.Width + LogicalToDeviceUnits(36), s.Height + LogicalToDeviceUnits(18));
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        if (AutoSize) Size = GetPreferredSize(Size.Empty);
        Invalidate();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (AutoSize) Size = GetPreferredSize(Size.Empty);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Focus(); Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Enter or Keys.Space)
        {
            OnClick(EventArgs.Empty);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Smooth(g);
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        if (_down) r.Inflate(-1.5f, -1.5f);
        using var path = Theme.Rounded(r, r.Height / 2);

        if (Primary && Enabled)
        {
            using var brush = Theme.AccentBrush(r, 0f);
            if (Danger)
            {
                brush.InterpolationColors = new ColorBlend { Colors = [Theme.Danger, Color.FromArgb(255, 138, 76)], Positions = [0f, 1f] };
            }
            g.FillPath(brush, path);
            if (_hover)
            {
                using var glow = new SolidBrush(Color.FromArgb(40, Color.White));
                g.FillPath(glow, path);
            }
        }
        else
        {
            using var fill = new SolidBrush(_hover && Enabled ? Color.FromArgb(44, 48, 70) : Color.FromArgb(30, 33, 50));
            using var pen = new Pen(Theme.CardBorder, 1f);
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(Theme.Cyan, 2f);
            g.DrawPath(focus, path);
        }

        var color = !Enabled ? Color.FromArgb(110, 116, 136) : Primary ? Color.White : Danger ? Theme.Danger : Theme.Text;
        TextRenderer.DrawText(g, Text, Font, Rectangle.Round(r), color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}

// Gradient header band with the app name.
sealed class HeaderPanel : Panel
{
    readonly Image? _icon;

    public HeaderPanel(Image? icon)
    {
        _icon = icon;
        DoubleBuffered = true;
        Dock = DockStyle.Top;
        Height = LogicalToDeviceUnits(104);
        ResizeRedraw = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Smooth(g);
        var r = new RectangleF(0, 0, Width, Height);
        using (var brush = Theme.AccentBrush(r, 15f)) g.FillRectangle(brush, r);
        // soft glow blobs
        using (var glow = new GraphicsPath())
        {
            glow.AddEllipse(Width * 0.55f, -Height * 0.8f, Width * 0.7f, Height * 2f);
            using var pg = new PathGradientBrush(glow) { CenterColor = Color.FromArgb(90, 255, 255, 255), SurroundColors = [Color.FromArgb(0, 255, 255, 255)] };
            g.FillPath(pg, glow);
        }
        // fade into the window background
        using (var fade = new LinearGradientBrush(new RectangleF(0, Height - 30, Width, 31), Color.FromArgb(0, Theme.Bg), Theme.Bg, 90f))
            g.FillRectangle(fade, 0, Height - 30, Width, 31);

        var pad = LogicalToDeviceUnits(24);
        var iconSize = LogicalToDeviceUnits(52);
        var top = (Height - iconSize) / 2 - LogicalToDeviceUnits(6);
        if (_icon is not null) g.DrawImage(_icon, pad, top, iconSize, iconSize);
        using var title = Theme.Font(18f, FontStyle.Bold);
        using var sub = Theme.Font(10f);
        var x = pad + iconSize + LogicalToDeviceUnits(14);
        TextRenderer.DrawText(g, "Remote Desktop", title, new Point(x, top - LogicalToDeviceUnits(2)), Color.White);
        TextRenderer.DrawText(g, "Control this PC from your phone", sub, new Point(x + LogicalToDeviceUnits(2), top + LogicalToDeviceUnits(32)), Color.FromArgb(225, 255, 255, 255));
    }
}

// Card showing the code in big gradient digits plus the fingerprint.
sealed class CodeCard : Panel
{
    string _code = "";
    string _fingerprint = "";

    public CodeCard()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Theme.Bg;
        Margin = new Padding(0, 0, 0, 14);
    }

    public void SetValues(string code, string fingerprint)
    {
        _code = code;
        _fingerprint = fingerprint;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Smooth(g);
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        using (var path = Theme.Rounded(r, LogicalToDeviceUnits(18)))
        {
            using var fill = new SolidBrush(Theme.Card);
            g.FillPath(fill, path);
            using var border = new Pen(Theme.AccentBrush(r, 0f), 1.6f);
            g.DrawPath(border, path);
        }
        var pad = LogicalToDeviceUnits(22);
        using var label = Theme.Font(8.5f, FontStyle.Bold);
        TextRenderer.DrawText(g, "YOUR PC CODE", label, new Point(pad, LogicalToDeviceUnits(16)), Theme.Cyan);

        using var big = Theme.Mono(34f, FontStyle.Bold);
        var codeRect = new RectangleF(pad - 4, LogicalToDeviceUnits(36), Width - pad * 2, LogicalToDeviceUnits(62));
        using (var brush = Theme.AccentBrush(codeRect, 0f))
        using (var fmt = new StringFormat { LineAlignment = StringAlignment.Center })
            g.DrawString(_code, big, brush, codeRect, fmt);

        using var mono = Theme.Mono(10.5f);
        TextRenderer.DrawText(g, $"Fingerprint  {_fingerprint}", mono, new Point(pad, Height - LogicalToDeviceUnits(36)), Theme.Muted);
    }
}

// Rounded status pill with a coloured dot.
sealed class StatusPill : Control
{
    Color _color = Theme.Muted;

    public StatusPill()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Font = Theme.Font(10.5f, FontStyle.Bold);
        Margin = new Padding(0, 0, 0, 6);
    }

    public void Set(string text, Color color)
    {
        if (Text == text && _color == color) return;
        Text = text;
        _color = color;
        var s = TextRenderer.MeasureText(text, Font);
        Size = new Size(s.Width + LogicalToDeviceUnits(46), s.Height + LogicalToDeviceUnits(16));
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Smooth(g);
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        using (var path = Theme.Rounded(r, r.Height / 2))
        {
            using var fill = new SolidBrush(Color.FromArgb(38, _color));
            using var pen = new Pen(Color.FromArgb(110, _color), 1f);
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        var dot = LogicalToDeviceUnits(10);
        var dx = LogicalToDeviceUnits(14);
        var dy = (Height - dot) / 2f;
        using (var glow = new SolidBrush(Color.FromArgb(70, _color))) g.FillEllipse(glow, dx - 4, dy - 4, dot + 8, dot + 8);
        using (var b = new SolidBrush(_color)) g.FillEllipse(b, dx, dy, dot, dot);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(dx + dot + LogicalToDeviceUnits(10), 0, Width, Height), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}
