using System.Drawing;
using System.Security.Cryptography;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent;

// Help-a-friend: lets someone fix this PC from their phone without installing anything.
// Makes a throwaway code and password, runs the agent inside this window (as the signed-in
// user, so no lock screen or admin prompts), and forgets everything when the window closes.
sealed class QuickSupportForm : Form
{
    readonly TextBox _server = new();
    readonly Label _code = new() { AutoSize = true };
    readonly Label _password = new() { AutoSize = true };
    readonly Label _state = new() { AutoSize = true };
    readonly PillButton _start = new("Start ▸", primary: true);
    readonly string _dir = Path.Combine(Path.GetTempPath(), "RemoteDesktop-support-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)));
    CancellationTokenSource? _cts;
    WindowsHost? _host;

    public QuickSupportForm(string server)
    {
        Text = "Remote Desktop · get help";
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Font(10.5f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        var px = (int v) => LogicalToDeviceUnits(v);
        ClientSize = new Size(px(460), px(470));
        try
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        }
        catch (Exception)
        {
        }

        var header = new HeaderPanel(null);
        Controls.Add(header);
        var body = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, Location = new Point(px(22), header.Height + px(8)), Size = new Size(px(420), px(350)), BackColor = Theme.Bg };
        Controls.Add(body);
        Label L(string t, Font f, Color c) => new() { Text = t, AutoSize = true, MaximumSize = new Size(px(410), 0), Font = f, ForeColor = c, Margin = new Padding(0, px(4), 0, px(4)) };
        body.Controls.Add(L("HELP-A-FRIEND.EXE", Theme.Pixel(20f), Theme.Ink));
        body.Controls.Add(L("Lets someone you trust see and control this PC from their phone, until you close this window. Nothing is installed.", Theme.Font(10f), Theme.Muted));
        body.Controls.Add(L("Their server address", Theme.Mono(9f), Theme.Ink2));
        Theme.StyleTextBox(_server);
        _server.Width = px(410);
        _server.Text = server;
        _server.PlaceholderText = "https://their-server.onrender.com";
        body.Controls.Add(_server);
        _start.Margin = new Padding(0, px(10), 0, px(10));
        _start.Click += (_, _) => Start();
        body.Controls.Add(_start);
        _code.Font = Theme.Mono(26f, FontStyle.Bold);
        _password.Font = Theme.Mono(14f, FontStyle.Bold);
        _state.Font = Theme.Mono(9.5f);
        _state.ForeColor = Theme.Muted;
        body.Controls.Add(_code);
        body.Controls.Add(_password);
        body.Controls.Add(_state);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(Handle);
    }

    void Start()
    {
        var url = _server.Text.Trim();
        if (!Uri.TryCreate(url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : "https://" + url, UriKind.Absolute, out var uri))
        {
            _state.Text = "Type the server address your helper gives you.";
            return;
        }
        _start.Enabled = false;
        _server.Enabled = false;
        var config = AgentConfig.CreateNew();
        config.ServerUrl = uri.ToString().TrimEnd('/');
        // Easy to read out over the phone: three groups of four digits.
        var pw = string.Join("-", Enumerable.Range(0, 3).Select(_ => RandomNumberGenerator.GetInt32(0, 10000).ToString("D4")));
        config.SetPassword(pw);
        Directory.CreateDirectory(_dir);
        _code.Text = Protocol.FormatCode(config.Code);
        _password.Text = "PASSWORD  " + pw;
        _state.Text = "Connecting…";
        _cts = new CancellationTokenSource();
        _host = new WindowsHost(() => false);
        var client = new AgentClient(config, _host, new FileService(), _dir, s => BeginInvoke(() =>
            _state.Text = s.Online ? "ONLINE · give your helper the code and password above" : s.Message));
        _ = Task.Run(() => client.RunAsync(_cts.Token));
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _cts?.Cancel();
        _host?.Dispose();
        try
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
        base.OnFormClosed(e);
    }
}
