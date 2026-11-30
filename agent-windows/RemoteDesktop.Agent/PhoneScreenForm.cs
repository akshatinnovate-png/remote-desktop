using System.Diagnostics;
using System.Drawing;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent;

// Live view of a paired phone's screen (a few frames a second), with tap, swipe,
// scroll and the Back / Home / Recents / Notifications buttons.
sealed class PhoneScreenForm : Form
{
    readonly AgentConfig _config;
    readonly PairedPhone _phone;
    readonly PictureBox _view = new() { SizeMode = PictureBoxSizeMode.Zoom, Dock = DockStyle.Fill, BackColor = Color.Black, Cursor = Cursors.Hand };
    readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    PhoneLink? _link;
    ScreenSession? _session;
    Point? _downAt;
    long _downTicks;
    int _frames;
    readonly Stopwatch _fpsClock = Stopwatch.StartNew();
    bool _closing;

    public PhoneScreenForm(AgentConfig config, PairedPhone phone)
    {
        _config = config;
        _phone = phone;
        Text = $"{phone.Name} · screen";
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Font(10f);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(LogicalToDeviceUnits(400), LogicalToDeviceUnits(820));
        MinimumSize = new Size(LogicalToDeviceUnits(260), LogicalToDeviceUnits(420));
        try
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        }
        catch (Exception)
        {
        }

        var bar = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(52), ColumnCount = 4, BackColor = Theme.Card, Padding = new Padding(LogicalToDeviceUnits(6)) };
        for (int i = 0; i < 4; i++) bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        foreach (var (label, key) in new[] { ("◁  Back", "back"), ("○  Home", "home"), ("▢  Apps", "recents"), ("⌄  Alerts", "notifications") })
        {
            var b = new PillButton(label) { Dock = DockStyle.Fill, AutoSize = false, Margin = new Padding(LogicalToDeviceUnits(3)) };
            b.Click += async (_, _) => await Do(s => s.GlobalAsync(key));
            bar.Controls.Add(b);
        }
        var top = new Panel { Dock = DockStyle.Top, Height = LogicalToDeviceUnits(34), BackColor = Theme.Bg, Padding = new Padding(LogicalToDeviceUnits(10), 0, LogicalToDeviceUnits(10), 0) };
        _status.ForeColor = Theme.Muted;
        _status.Text = "Connecting to the phone…";
        top.Controls.Add(_status);

        Controls.Add(_view);
        Controls.Add(top);
        Controls.Add(bar);

        _view.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            _downAt = e.Location;
            _downTicks = Environment.TickCount64;
        };
        _view.MouseUp += async (_, e) =>
        {
            if (_downAt is not { } start || e.Button != MouseButtons.Left) return;
            _downAt = null;
            var a = ToPhone(start);
            var b = ToPhone(e.Location);
            if (a is null || b is null) return;
            var moved = Math.Abs(start.X - e.X) + Math.Abs(start.Y - e.Y);
            if (moved < LogicalToDeviceUnits(8)) await Do(s => s.TapAsync(a.Value.X, a.Value.Y));
            else await Do(s => s.SwipeAsync(a.Value.X, a.Value.Y, b.Value.X, b.Value.Y, (int)Math.Clamp(Environment.TickCount64 - _downTicks, 100, 1500)));
        };
        _view.MouseWheel += async (_, e) =>
        {
            // Wheel down = content moves up, like scrolling with a finger.
            var up = e.Delta > 0;
            await Do(s => s.SwipeAsync(0.5, up ? 0.35 : 0.65, 0.5, up ? 0.65 : 0.35, 220));
        };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(Handle);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            _link = await PhoneLink.ConnectAsync(_config);
            _session = await _link.StartScreenAsync(_phone, OnFrame);
            SetStatus("Waiting for the first picture…", Theme.Muted);
        }
        catch (Exception ex) when (ex is PhoneException or System.Net.WebSockets.WebSocketException or HttpRequestException or InvalidOperationException)
        {
            SetStatus(ex.Message, Theme.Danger);
        }
    }

    void OnFrame(int w, int h, byte[] jpeg)
    {
        if (_closing || IsDisposed) return;
        Image img;
        try
        {
            img = Image.FromStream(new MemoryStream(jpeg));
        }
        catch (ArgumentException)
        {
            return; // not a picture
        }
        void Show()
        {
            if (_closing)
            {
                img.Dispose();
                return;
            }
            var old = _view.Image;
            _view.Image = img;
            old?.Dispose();
            _frames++;
            var secs = _fpsClock.Elapsed.TotalSeconds;
            if (secs >= 2)
            {
                SetStatus($"● Live · {_frames / secs:0.0} pictures/s · click to tap, drag to swipe, wheel to scroll", Theme.Ok);
                _frames = 0;
                _fpsClock.Restart();
            }
        }
        try
        {
            BeginInvoke(Show);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            img.Dispose(); // window closed meanwhile
        }
    }

    // Mouse point on the (letterboxed) picture -> 0..1 on the phone screen.
    (double X, double Y)? ToPhone(Point p)
    {
        if (_view.Image is not { } img) return null;
        var ratio = Math.Min((double)_view.Width / img.Width, (double)_view.Height / img.Height);
        var w = img.Width * ratio;
        var h = img.Height * ratio;
        var x = (p.X - (_view.Width - w) / 2) / w;
        var y = (p.Y - (_view.Height - h) / 2) / h;
        if (x < 0 || x > 1 || y < 0 || y > 1) return null;
        return (x, y);
    }

    async Task Do(Func<ScreenSession, Task> action)
    {
        if (_session is null) return;
        try
        {
            await action(_session);
        }
        catch (Exception ex) when (ex is PhoneException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
            SetStatus(ex.Message, Theme.Warn);
        }
    }

    void SetStatus(string text, Color color)
    {
        if (IsDisposed) return;
        _status.Text = text;
        _status.ForeColor = color;
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        _closing = true;
        base.OnFormClosing(e);
        var session = _session;
        var link = _link;
        _session = null;
        _link = null;
        try
        {
            if (session is not null) await session.StopAsync();
        }
        catch (Exception)
        {
            // best effort
        }
        if (link is not null) await link.DisposeAsync();
        _view.Image?.Dispose();
    }
}
