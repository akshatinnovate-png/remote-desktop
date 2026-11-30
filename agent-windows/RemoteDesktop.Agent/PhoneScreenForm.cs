using System.Diagnostics;
using System.Drawing;
using System.Text.Json.Nodes;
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
    PhoneAgent? _agent;
    static readonly HttpClient AgentHttp = new() { Timeout = TimeSpan.FromSeconds(90) };
    Point? _downAt;
    long _downTicks;
    int _frames;
    readonly Stopwatch _fpsClock = Stopwatch.StartNew();
    bool _closing;
    // What the status line shows, most important first: a short-lived message (e.g. a
    // refused tap), a note from the phone (screen off, ...), the lock banner, the live rate.
    string? _flash;
    long _flashUntil;
    string? _note;
    bool _locked;
    string _live = "Waiting for the first picture…";
    bool _gotFrame;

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
        var top = new Panel { Dock = DockStyle.Top, Height = LogicalToDeviceUnits(48), BackColor = Theme.Bg, Padding = new Padding(LogicalToDeviceUnits(10), LogicalToDeviceUnits(6), LogicalToDeviceUnits(8), LogicalToDeviceUnits(6)) };
        _status.ForeColor = Theme.Muted;
        _status.Text = "Connecting to the phone…";
        var wake = new PillButton("☀ Wake screen") { Dock = DockStyle.Right, AutoSize = false, Width = LogicalToDeviceUnits(130) };
        wake.Click += async (_, _) =>
        {
            Flash("Waking the phone's screen…", 3000);
            await Do(s => s.WakeAsync());
        };
        top.Controls.Add(_status);
        top.Controls.Add(wake);

        // "AI drives the phone": type a task, the PC's assistant does it on the phone.
        var ai = new Panel { Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(46), BackColor = Theme.Win2, Padding = new Padding(LogicalToDeviceUnits(6)) };
        var ask = new TextBox { Dock = DockStyle.Fill, PlaceholderText = config.HasAi ? "Tell the phone what to do… e.g. open WhatsApp and read my last message" : "Add a Groq API key in the PC app to let the AI use the phone" };
        Theme.StyleTextBox(ask);
        ask.Enabled = config.HasAi;
        var go = new PillButton("⚡ Do it", primary: true) { Dock = DockStyle.Right, AutoSize = false, Width = LogicalToDeviceUnits(96), Enabled = config.HasAi };
        async Task Run()
        {
            var text = ask.Text.Trim();
            if (text.Length == 0 || _session is null) return;
            go.Enabled = false;
            ask.Enabled = false;
            _agent ??= new PhoneAgent(config, AgentHttp, _session);
            try
            {
                Flash("AI: starting…", 60_000);
                var answer = await _agent.AskAsync(text,
                    step => { BeginInvoke(() => Flash("AI: " + step, 60_000)); return Task.CompletedTask; },
                    question => Task.FromResult((bool)Invoke(() => MessageBox.Show(this, question, "The assistant asks", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)),
                    CancellationToken.None);
                Flash("AI: " + answer, 15_000);
                ask.Text = "";
            }
            catch (Exception ex) when (ex is AssistantException or HttpRequestException or TaskCanceledException or PhoneException)
            {
                Flash("AI: " + ex.Message, 10_000);
            }
            finally
            {
                go.Enabled = true;
                ask.Enabled = true;
            }
        }
        go.Click += async (_, _) => await Run();
        ask.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await Run();
        };
        ai.Controls.Add(ask);
        ai.Controls.Add(go);

        Controls.Add(_view);
        Controls.Add(top);
        Controls.Add(bar);
        Controls.Add(ai);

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
            _session = await _link.StartScreenAsync(_phone, OnFrame, OnNote);
            Render();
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
            _note = null; // a picture means the screen is on and capturable again
            _frames++;
            var secs = _fpsClock.Elapsed.TotalSeconds;
            if (!_gotFrame || secs >= 2)
            {
                _live = _gotFrame
                    ? $"● Live · {_frames / secs:0.0} pictures/s · click to tap, drag to swipe, wheel to scroll"
                    : "● Live · click to tap, drag to swipe, wheel to scroll";
                _gotFrame = true;
                _frames = 0;
                _fpsClock.Restart();
            }
            Render();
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

    // A note from the phone instead of a picture (read-loop thread).
    void OnNote(string note)
    {
        if (_closing || IsDisposed) return;
        void Apply()
        {
            switch (note)
            {
                case "locked":
                    _locked = true;
                    break;
                case "unlocked":
                    _locked = false;
                    break;
                case "screen-off":
                    _note = "The phone's screen is off. Click Wake screen.";
                    break;
                case "secure":
                    _note = "This app blocks screen capture, so the picture stays black. Press Back or Home to leave it.";
                    break;
                default:
                    _note = note.StartsWith("error:") ? $"The phone couldn't take a picture ({note[6..]}). Trying again…" : null;
                    break;
            }
            Render();
        }
        try
        {
            BeginInvoke(Apply);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    async Task Do(Func<ScreenSession, Task<JsonObject>> action)
    {
        if (_session is null) return;
        try
        {
            var reply = await action(_session);
            if ((bool?)reply["ok"] == true) return;
            Flash((string?)reply["error"] == "refused"
                ? "The phone ignored that. Check that Phone Finder's screen sharing is still on in the phone's Accessibility settings."
                : PhoneLink.ErrorText((string?)reply["error"]), 6000);
        }
        catch (Exception ex) when (ex is PhoneException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
            Flash(ex.Message, 6000);
        }
    }

    void Flash(string text, int ms)
    {
        _flash = text;
        _flashUntil = Environment.TickCount64 + ms;
        Render();
        var timer = new System.Windows.Forms.Timer { Interval = ms + 50 };
        timer.Tick += (_, _) =>
        {
            timer.Dispose();
            Render();
        };
        timer.Start();
    }

    void Render()
    {
        if (_flash is not null && Environment.TickCount64 < _flashUntil) SetStatus(_flash, Theme.Warn);
        else if (_note is not null) SetStatus(_note, Theme.Warn);
        else if (_locked) SetStatus("🔒 The phone is locked. Tap your PIN or pattern on the picture to unlock it.", Theme.Warn);
        else SetStatus(_live, _gotFrame ? Theme.Ok : Theme.Muted);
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
