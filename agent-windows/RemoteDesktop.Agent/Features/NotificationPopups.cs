using System.Drawing;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent.Features;

// Phone notifications shown at the bottom-right of the PC's screen, with a reply box
// for messages that can be answered. Runs its own UI thread on the visible desktop.
sealed class NotificationPopups : IDisposable
{
    readonly Thread _thread;
    readonly ManualResetEventSlim _ready = new();
    Form? _host;
    readonly List<Popup> _open = [];

    // (phone code, notification key, text)
    public Action<string, string, string>? Reply { get; set; }

    public NotificationPopups()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Popups" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    void Run()
    {
        try
        {
            var input = Native.OpenInputDesktop(0, false, Native.DESKTOP_ALL);
            if (input != IntPtr.Zero) Native.SetThreadDesktop(input);
            _host = new Form { ShowInTaskbar = false, Opacity = 0, FormBorderStyle = FormBorderStyle.None, Size = new Size(1, 1), StartPosition = FormStartPosition.Manual, Location = new Point(-2000, -2000) };
            _host.Load += (_, _) => _ready.Set();
            Application.Run(_host);
        }
        catch (Exception ex)
        {
            Log.Write($"[popups] {ex.Message}");
            _ready.Set();
        }
    }

    public void Show(string phone, string key, string title, string text, string? phoneName, bool canReply)
    {
        _ready.Wait(TimeSpan.FromSeconds(5));
        var host = _host;
        if (host is null || host.IsDisposed) return;
        try
        {
            host.BeginInvoke(() =>
            {
                var p = new Popup(title, text, phoneName, canReply);
                p.Replied += t => Reply?.Invoke(phone, key, t);
                p.FormClosed += (_, _) =>
                {
                    _open.Remove(p);
                    Arrange();
                };
                _open.Add(p);
                if (_open.Count > 4) _open[0].Close();
                p.Show();
                Arrange();
            });
        }
        catch (InvalidOperationException)
        {
        }
    }

    void Arrange()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        var y = area.Bottom - 12;
        for (int i = _open.Count - 1; i >= 0; i--)
        {
            var p = _open[i];
            y -= p.Height;
            p.Location = new Point(area.Right - p.Width - 12, y);
            y -= 10;
        }
    }

    public void Dispose()
    {
        try
        {
            _host?.BeginInvoke(() => Application.ExitThread());
        }
        catch (InvalidOperationException)
        {
        }
    }

    sealed class Popup : Form
    {
        static readonly Color Ink = Color.FromArgb(0x1f, 0x1b, 0x1d);
        static readonly Color Paper = Color.White;
        static readonly Color Pink = Color.FromArgb(0xf3, 0x87, 0x9f);
        static readonly Color Hot = Color.FromArgb(0xe9, 0x4f, 0xbf);
        readonly System.Windows.Forms.Timer _timer = new() { Interval = 12000 };
        public event Action<string>? Replied;

        public Popup(string title, string text, string? phoneName, bool canReply)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Ink; // the 2px border
            Padding = new Padding(2);
            Width = 360;
            var font = new Font("Segoe UI", 10f);
            var body = new Panel { Dock = DockStyle.Fill, BackColor = Paper, Padding = new Padding(10, 8, 10, 10) };
            var bar = new Panel { Dock = DockStyle.Top, Height = 26, BackColor = Ink };
            var barText = new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Color.White,
                Font = new Font("Consolas", 10f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft,
                Text = $"  ■ {(phoneName ?? "PHONE").ToUpperInvariant()}",
            };
            var close = new Label { Dock = DockStyle.Right, Width = 28, Text = "×", ForeColor = Color.White, Font = new Font("Consolas", 12f), TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand };
            close.Click += (_, _) => Close();
            bar.Controls.Add(barText);
            bar.Controls.Add(close);
            var head = new Label { Dock = DockStyle.Top, AutoSize = false, Height = 22, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), ForeColor = Ink, Text = title, AutoEllipsis = true };
            var msg = new Label { Dock = DockStyle.Top, AutoSize = false, Font = font, ForeColor = Color.FromArgb(0x3a, 0x32, 0x36), Text = text, AutoEllipsis = true };
            msg.Height = Math.Min(96, TextRenderer.MeasureText(text, font, new Size(330, 400), TextFormatFlags.WordBreak).Height + 4);
            body.Controls.Add(msg);
            body.Controls.Add(head);
            var height = 26 + 8 + 22 + msg.Height + 14;
            if (canReply)
            {
                var row = new Panel { Dock = DockStyle.Bottom, Height = 32 };
                var box = new TextBox { Dock = DockStyle.Fill, Font = font, BorderStyle = BorderStyle.FixedSingle, PlaceholderText = "Reply from the PC…" };
                var send = new Button { Dock = DockStyle.Right, Width = 64, Text = "Send", FlatStyle = FlatStyle.Flat, BackColor = Hot, ForeColor = Ink, Font = new Font("Consolas", 9.5f, FontStyle.Bold) };
                send.FlatAppearance.BorderColor = Ink;
                send.FlatAppearance.BorderSize = 2;
                void Send()
                {
                    var t = box.Text.Trim();
                    if (t.Length == 0) return;
                    Replied?.Invoke(t);
                    Close();
                }
                send.Click += (_, _) => Send();
                box.KeyDown += (_, e) =>
                {
                    if (e.KeyCode == Keys.Enter)
                    {
                        e.SuppressKeyPress = true;
                        Send();
                    }
                };
                box.Enter += (_, _) => _timer.Stop(); // typing: stay open
                row.Controls.Add(box);
                row.Controls.Add(send);
                body.Controls.Add(row);
                height += 38;
            }
            Controls.Add(body);
            Controls.Add(bar);
            Height = height + 4;
            _timer.Tick += (_, _) => Close();
            _timer.Start();
            var accent = new Panel { Dock = DockStyle.Left, Width = 6, BackColor = Pink };
            body.Controls.Add(accent);
        }

        protected override bool ShowWithoutActivation => true;

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
