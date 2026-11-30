using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace RemoteDesktop.Agent;

// PoshanSetu + ReachGrid design system (theme "poshansetu"), shared with the phone apps:
// a retro desktop OS. Grey windows with ink borders and hard offset shadows on pink,
// Inter Tight for text, JetBrains Mono for data and buttons, VT323 for window titles.
// Square corners, no gradients, no soft shadows.
static class Theme
{
    public static readonly Color Ink = Color.FromArgb(0x1f, 0x1b, 0x1d);
    public static readonly Color Ink2 = Color.FromArgb(0x3a, 0x32, 0x36);
    public static readonly Color Paper = Color.White;
    public static readonly Color Win = Color.FromArgb(0xec, 0xec, 0xec);
    public static readonly Color Win2 = Color.FromArgb(0xdc, 0xdc, 0xdc);
    public static readonly Color Pink = Color.FromArgb(0xf3, 0x87, 0x9f);
    public static readonly Color Pink2 = Color.FromArgb(0xf6, 0xa3, 0xb7);
    public static readonly Color Hot = Color.FromArgb(0xe9, 0x4f, 0xbf);
    public static readonly Color Sky = Color.FromArgb(0xd3, 0xe8, 0xfb);
    public static readonly Color TintPink = Color.FromArgb(0xff, 0xf4, 0xfa);

    // Names used by the forms.
    public static readonly Color Bg = Win;
    public static readonly Color Card = Paper;
    public static readonly Color CardBorder = Ink;
    public static readonly Color Input = Paper;
    public static readonly Color Text = Ink;
    public static readonly Color Muted = Color.FromArgb(0x6d, 0x62, 0x66);
    public static readonly Color Blue = Hot;
    public static readonly Color Violet = Hot;
    public static readonly Color Cyan = Ink2;
    public static readonly Color Ok = Color.FromArgb(0x1f, 0x7d, 0x5b);
    public static readonly Color Warn = Color.FromArgb(0xb8, 0x65, 0x1a);
    public static readonly Color Danger = Color.FromArgb(0xc8, 0x10, 0x2e);

    // ---------- fonts (embedded, from the design system) ----------

    static readonly PrivateFontCollection Fonts = new();
    static readonly Dictionary<string, FontFamily> Families = [];

    [DllImport("gdi32.dll")]
    static extern IntPtr AddFontMemResourceEx(IntPtr pbFont, uint cbFont, IntPtr pdv, ref uint pcFonts);

    static Theme()
    {
        foreach (var name in new[] { "inter_tight_regular", "inter_tight_bold", "inter_tight_extrabold", "jetbrains_mono_regular", "jetbrains_mono_bold", "vt323_regular" })
        {
            try
            {
                using var s = typeof(Theme).Assembly.GetManifestResourceStream($"RemoteDesktop.Agent.Fonts.{name}.ttf");
                if (s is null) continue;
                var bytes = new byte[s.Length];
                s.ReadExactly(bytes);
                var mem = Marshal.AllocCoTaskMem(bytes.Length); // kept for the life of the app
                Marshal.Copy(bytes, 0, mem, bytes.Length);
                Fonts.AddMemoryFont(mem, bytes.Length);
                uint count = 0;
                AddFontMemResourceEx(mem, (uint)bytes.Length, IntPtr.Zero, ref count); // so TextRenderer (GDI) can use it too
            }
            catch (Exception)
            {
                // fall back to system fonts
            }
        }
        foreach (var f in Fonts.Families) Families[f.Name] = f;
    }

    static Font Make(string family, string fallback, float size, FontStyle style) =>
        Families.TryGetValue(family, out var f) && f.IsStyleAvailable(style) ? new Font(f, size, style) : new Font(fallback, size, style);

    public static Font Font(float size, FontStyle style = FontStyle.Regular) => Make("Inter Tight", "Segoe UI", size, style);
    public static Font Mono(float size, FontStyle style = FontStyle.Regular) => Make("JetBrains Mono", "Consolas", size, style);
    public static Font Pixel(float size) => Make("VT323", "Consolas", size, FontStyle.Regular);

    // Kept for older callers: a flat brush (the design has no gradients).
    public static LinearGradientBrush AccentBrush(RectangleF r, float angle = 0f) =>
        new(r.Width < 1 ? new RectangleF(r.X, r.Y, 1, Math.Max(1, r.Height)) : r, Hot, Hot, angle);

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        p.AddRectangle(r); // square corners everywhere
        return p;
    }

    public static void Smooth(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.None;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.PixelOffsetMode = PixelOffsetMode.Half;
    }

    // Ink title bar on Windows 10 (20H1+) and 11, like the design's windows.
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void DarkTitleBar(IntPtr hwnd)
    {
        try
        {
            var on = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
            var ink = 0x1d1b1f; // COLORREF is 0x00BBGGRR
            DwmSetWindowAttribute(hwnd, 35, ref ink, sizeof(int)); // caption colour (Windows 11)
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
        t.BackColor = Paper;
        t.ForeColor = Ink;
        t.BorderStyle = BorderStyle.FixedSingle;
        t.Font = Font(11.5f);
    }

    /// Hard offset shadow + 2px ink border around a rectangle.
    public static void Frame(Graphics g, Rectangle r, int shadow, Color fill)
    {
        using (var sh = new SolidBrush(Ink)) g.FillRectangle(sh, r.X + shadow, r.Y + shadow, r.Width, r.Height);
        using (var b = new SolidBrush(fill)) g.FillRectangle(b, r);
        using var pen = new Pen(Ink, 2f) { Alignment = PenAlignment.Inset };
        g.DrawRectangle(pen, r);
    }

    /// The pink desktop with a halftone dot screen (7px pitch).
    public static void Desk(Graphics g, Rectangle r, int pitch)
    {
        using (var pink = new SolidBrush(Pink)) g.FillRectangle(pink, r);
        using var dot = new SolidBrush(Color.FromArgb(150, 0x2a, 0x20, 0x24));
        var size = Math.Max(1, pitch / 5f);
        for (float y = r.Top + pitch / 2f; y < r.Bottom; y += pitch)
            for (float x = r.Left + pitch / 2f; x < r.Right; x += pitch)
            {
                // Dots grow towards the bottom-right corner: a "planet" in halftone.
                var d = Math.Sqrt(Math.Pow((x - r.Right) / r.Width, 2) + Math.Pow((y - r.Bottom) / (double)(r.Height * 2.2), 2));
                var v = Math.Max(0, 1 - d / 0.85);
                var s = size + (float)(v * pitch * 0.55);
                g.FillRectangle(dot, x - s / 2, y - s / 2, s, s);
            }
    }
}

// Square button from the design system: ink (normal), hot pink (primary) or red (danger),
// mono label, hard offset shadow that disappears when pressed.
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
        Font = Theme.Mono(10f);
        Cursor = Cursors.Hand;
        TabStop = true;
        Margin = new Padding(0, 0, 10, 0);
        AutoSize = true;
    }

    public override Size GetPreferredSize(Size proposed)
    {
        var s = TextRenderer.MeasureText(Text, Font);
        return new Size(s.Width + LogicalToDeviceUnits(32), s.Height + LogicalToDeviceUnits(20));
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
        var sh = LogicalToDeviceUnits(3);
        var r = new Rectangle(0, 0, Width - sh - 1, Height - sh - 1);
        if (_down) r.Offset(sh, sh);
        Color fill, text;
        if (!Enabled) (fill, text) = (Theme.Win2, Theme.Muted);
        else if (Danger) (fill, text) = (Theme.Danger, Color.White);
        else if (Primary) (fill, text) = (_hover ? Color.FromArgb(0xff, 0x3e, 0xa5) : Theme.Hot, Theme.Ink);
        else (fill, text) = (_hover ? Theme.Sky : Theme.Paper, Theme.Ink);
        if (_down || !Enabled)
        {
            using var b = new SolidBrush(fill);
            g.FillRectangle(b, r);
            using var pen = new Pen(Theme.Ink, 2f) { Alignment = PenAlignment.Inset };
            g.DrawRectangle(pen, r);
        }
        else
        {
            Theme.Frame(g, r, sh, fill);
        }
        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(Theme.Hot, 3f);
            g.DrawRectangle(focus, r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2);
        }
        TextRenderer.DrawText(g, Text, Font, r, text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}

// Ink menu bar with the hot brand mark over a strip of the pink halftone desktop.
sealed class HeaderPanel : Panel
{
    public HeaderPanel(Image? icon)
    {
        DoubleBuffered = true;
        Dock = DockStyle.Top;
        Height = LogicalToDeviceUnits(104);
        ResizeRedraw = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Smooth(g);
        var bar = LogicalToDeviceUnits(58);
        Theme.Desk(g, new Rectangle(0, bar, Width, Height - bar), LogicalToDeviceUnits(7));
        using (var ink = new SolidBrush(Theme.Ink)) g.FillRectangle(ink, 0, 0, Width, bar);
        using (var line = new SolidBrush(Theme.Ink)) g.FillRectangle(line, 0, Height - LogicalToDeviceUnits(2), Width, LogicalToDeviceUnits(2));
        var pad = LogicalToDeviceUnits(20);
        var mark = LogicalToDeviceUnits(18);
        var my = (bar - mark) / 2;
        using (var pink = new SolidBrush(Theme.Pink)) g.FillRectangle(pink, pad + 4, my + 4, mark, mark);
        using (var hot = new SolidBrush(Theme.Hot)) g.FillRectangle(hot, pad, my, mark, mark);
        using var title = Theme.Pixel(26f);
        using var sub = Theme.Mono(8.5f);
        var x = pad + mark + LogicalToDeviceUnits(16);
        TextRenderer.DrawText(g, "REMOTE DESKTOP", title, new Rectangle(x, 0, Width - x, bar), Color.White, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        var tag = "CONTROL THIS PC FROM YOUR PHONE";
        var ts = TextRenderer.MeasureText(tag, sub);
        var tr = new Rectangle(pad, bar + LogicalToDeviceUnits(12), ts.Width + LogicalToDeviceUnits(14), ts.Height + LogicalToDeviceUnits(8));
        Theme.Frame(g, tr, LogicalToDeviceUnits(3), Theme.Paper);
        TextRenderer.DrawText(g, tag, sub, tr, Theme.Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}

// A window with an ink title bar ("PC-CODE.ID") showing the code in big mono digits.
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
        var sh = LogicalToDeviceUnits(6);
        var r = new Rectangle(0, 0, Width - sh - 1, Height - sh - 1);
        Theme.Frame(g, r, sh, Theme.Paper);
        var tb = LogicalToDeviceUnits(28);
        using (var ink = new SolidBrush(Theme.Ink)) g.FillRectangle(ink, r.X, r.Y, r.Width, tb);
        using var pixel = Theme.Pixel(17f);
        TextRenderer.DrawText(g, "PC-CODE.ID", pixel, new Rectangle(r.X + LogicalToDeviceUnits(10), r.Y, r.Width, tb), Color.White, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        using var big = Theme.Mono(32f, FontStyle.Bold);
        TextRenderer.DrawText(g, _code, big, new Rectangle(r.X + LogicalToDeviceUnits(16), r.Y + tb + LogicalToDeviceUnits(6), r.Width, LogicalToDeviceUnits(64)), Theme.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        using var mono = Theme.Mono(9.5f);
        TextRenderer.DrawText(g, $"FINGERPRINT  {_fingerprint}", mono, new Point(r.X + LogicalToDeviceUnits(18), r.Bottom - LogicalToDeviceUnits(30)), Theme.Muted);
    }
}

// Status tag: square coloured pip and mono text in a bordered chip.
sealed class StatusPill : Control
{
    Color _color = Theme.Muted;

    public StatusPill()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Font = Theme.Mono(10f, FontStyle.Bold);
        Margin = new Padding(0, 0, 0, 6);
    }

    public void Set(string text, Color color)
    {
        if (Text == text && _color == color) return;
        Text = text;
        _color = color;
        var s = TextRenderer.MeasureText(text.ToUpperInvariant(), Font);
        Size = new Size(s.Width + LogicalToDeviceUnits(44), s.Height + LogicalToDeviceUnits(16));
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Smooth(g);
        var sh = LogicalToDeviceUnits(3);
        var r = new Rectangle(0, 0, Width - sh - 1, Height - sh - 1);
        Theme.Frame(g, r, sh, Theme.Paper);
        var dot = LogicalToDeviceUnits(10);
        var dx = LogicalToDeviceUnits(12);
        using (var b = new SolidBrush(_color)) g.FillRectangle(b, dx, (r.Height - dot) / 2, dot, dot);
        TextRenderer.DrawText(g, Text.ToUpperInvariant(), Font, new Rectangle(dx + dot + LogicalToDeviceUnits(8), 0, Width, r.Height), Theme.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}
