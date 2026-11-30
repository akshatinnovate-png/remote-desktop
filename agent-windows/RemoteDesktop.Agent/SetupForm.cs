using System.Diagnostics;
using System.Drawing;
using System.ServiceProcess;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent;

// The window you see when you open the app: shows the code, sets the password
// and server, installs the background service.
sealed class SetupForm : Form
{
    const int ContentWidth = 470;

    readonly AgentConfig _config;
    readonly CodeCard _codeCard = new();
    readonly StatusPill _status = new();
    readonly TextBox _server = new();
    readonly TextBox _groqKey = new();
    readonly Label _aiState = new();
    readonly Label _passwordState = new();
    readonly PillButton _password = new("Set password…");
    readonly PillButton _install = new("Install and start", primary: true);
    readonly PillButton _uninstall = new("Uninstall") { Danger = true };
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };

    public SetupForm()
    {
        AppPaths.EnsureDataDir();
        _config = AgentConfig.LoadOrCreate(AppPaths.ConfigFile);

        Text = "Remote Desktop";
        Font = Theme.Font(10f);
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        // Sizes are scaled explicitly with LogicalToDeviceUnits (the app is per-monitor DPI aware).
        AutoScaleMode = AutoScaleMode.None;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Icon? appIcon = null;
        try
        {
            appIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
            Icon = appIcon;
        }
        catch (Exception)
        {
        }

        var header = new HeaderPanel(appIcon is null ? null : new Icon(appIcon, 64, 64).ToBitmap());
        Controls.Add(header);
        var layout = new TableLayoutPanel
        {
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Location = new Point(0, header.Height),
            Padding = new Padding(Px(24), Px(6), Px(24), Px(22)),
            BackColor = Theme.Bg,
        };
        Controls.Add(layout);

        _codeCard.Size = new Size(Px(ContentWidth), Px(150));
        _codeCard.SetValues(Protocol.FormatCode(_config.Code), _config.Fingerprint());
        layout.Controls.Add(_codeCard);

        var copy = new PillButton("Copy code");
        copy.Click += (_, _) =>
        {
            Clipboard.SetText(_config.Code);
            copy.Text = "Copied ✓";
        };
        layout.Controls.Add(Row(_status, copy));
        layout.Controls.Add(Note("Write the code down. Your phone also needs the password. The first time it connects, it shows the fingerprint above: check they match."));

        layout.Controls.Add(Heading("SERVER.CFG"));
        Theme.StyleTextBox(_server);
        _server.Width = Px(340);
        _server.Text = _config.ServerUrl;
        _server.PlaceholderText = "https://your-server.onrender.com";
        var saveServer = new PillButton("Save");
        saveServer.Click += (_, _) =>
        {
            if (SaveServer()) Flash(saveServer, "Saved ✓");
        };
        layout.Controls.Add(Row(_server, saveServer));

        layout.Controls.Add(Heading("PASSWORD.KEY"));
        _passwordState.AutoSize = true;
        _passwordState.Font = Theme.Font(10f, FontStyle.Bold);
        _password.Click += (_, _) => ChangePassword();
        layout.Controls.Add(Row(_password, _passwordState));

        layout.Controls.Add(Heading("ASSISTANT.AI"));
        layout.Controls.Add(Note("Lets you tell your PC what to do in plain words from your phone. Paste a Groq API key (free at console.groq.com → API Keys). Requests go from this PC straight to Groq."));
        Theme.StyleTextBox(_groqKey);
        _groqKey.Width = Px(340);
        _groqKey.UseSystemPasswordChar = true;
        _groqKey.PlaceholderText = _config.HasAi ? "Key saved · paste a new one to replace it" : "gsk_…";
        var saveKey = new PillButton("Save");
        saveKey.Click += (_, _) => SaveGroqKey();
        layout.Controls.Add(Row(_groqKey, saveKey));
        _aiState.AutoSize = true;
        _aiState.Font = Theme.Font(9.5f, FontStyle.Bold);
        layout.Controls.Add(_aiState);

        layout.Controls.Add(Heading("FIND-PHONE.SYS"));
        layout.Controls.Add(new FindPhonePanel(_config, Px, ContentWidth));

        layout.Controls.Add(Heading("SERVICE.SYS"));
        layout.Controls.Add(Note("Starts with Windows, so this PC can be reached even when it is locked or nobody is signed in."));
        _install.Click += (_, _) => Busy(DoInstall);
        _uninstall.Click += (_, _) => Busy(DoUninstall);
        layout.Controls.Add(Row(_install, _uninstall));

        layout.Controls.Add(Heading("EXTRAS.APP"));
        var awake = new PillButton("Keep awake when plugged in");
        awake.Click += (_, _) => Busy(() =>
        {
            Installer.KeepAwakeOnPower();
            MessageBox.Show(this, "Done. While plugged in, this PC will no longer sleep or hibernate, even with the lid closed. You can change this back in Windows power settings.", Text);
        });
        var help = new PillButton("Get help (one-time code)");
        help.Click += (_, _) => new QuickSupportForm(_config.ServerUrl).Show(this);
        var logs = new PillButton("Open logs");
        logs.Click += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.LogDir) { UseShellExecute = true });
        layout.Controls.Add(Row(awake, logs));
        layout.Controls.Add(Row(help));
        layout.Controls.Add(Note("Get help: someone you trust controls this PC from their phone until you close that window."));

        _timer.Tick += (_, _) => RefreshState();
        _timer.Start();
        RefreshState();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(Handle);
    }

    // Taller than the screen (small laptops): fix the height and scroll instead.
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromControl(this).WorkingArea;
        if (Height > area.Height * 0.92)
        {
            var width = Width + SystemInformation.VerticalScrollBarWidth;
            AutoSize = false;
            AutoScroll = true;
            Size = new Size(width, (int)(area.Height * 0.92));
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
        }
    }

    int Px(int logical) => LogicalToDeviceUnits(logical);

    Label Heading(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = Theme.Pixel(18f),
        ForeColor = Theme.Ink,
        Margin = new Padding(0, Px(16), 0, Px(6)),
    };

    Label Note(string text) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(Px(ContentWidth), 0),
        ForeColor = Theme.Muted,
        Margin = new Padding(0, Px(4), 0, Px(4)),
    };

    FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, Px(4)), BackColor = Theme.Bg };
        foreach (var c in controls)
        {
            c.Anchor = AnchorStyles.Left;
            c.Margin = new Padding(0, 0, Px(10), 0);
            row.Controls.Add(c);
        }
        return row;
    }

    void RefreshState()
    {
        _passwordState.Text = _config.HasPassword ? "✓ Password is set" : "No password yet";
        _passwordState.ForeColor = _config.HasPassword ? Theme.Ok : Theme.Danger;
        _password.Text = _config.HasPassword ? "Change password…" : "Set password…";
        _password.Primary = !_config.HasPassword;
        _password.Invalidate();

        _aiState.Text = _config.HasAi ? $"✓ Assistant on · {_config.AiModel}" : "Assistant off (no key)";
        _aiState.ForeColor = _config.HasAi ? Theme.Ok : Theme.Muted;

        var svc = Installer.ServiceStatus();
        _install.Text = svc is null ? "Install and start" : "Reinstall / restart";
        _uninstall.Enabled = svc is not null;

        if (svc is null)
        {
            _status.Set("Not installed yet", Theme.Muted);
        }
        else if (svc != ServiceControllerStatus.Running)
        {
            _status.Set($"Service {svc.ToString()!.ToLowerInvariant()}", Theme.Warn);
        }
        else
        {
            var st = StatusInfo.Read();
            if (st is null || DateTime.UtcNow - st.Updated > TimeSpan.FromMinutes(10) && !st.Online)
                _status.Set("Starting…", Theme.Warn);
            else if (st.Online)
                _status.Set(st.Sessions > 0 ? $"Online · {st.Sessions} phone(s) connected" : "Online · ready for your phone", Theme.Ok);
            else
                _status.Set(Shorten($"Offline · {st.Message}", 60), Theme.Danger);
        }
    }

    static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    bool SaveServer()
    {
        var url = _server.Text.Trim();
        if (!Uri.TryCreate(url.Contains("://") ? url : "https://" + url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            MessageBox.Show(this, "Enter the server address, for example https://my-remote-server.onrender.com", Text);
            return false;
        }
        _config.ServerUrl = uri.GetLeftPart(UriPartial.Authority);
        _server.Text = _config.ServerUrl;
        _config.Save(AppPaths.ConfigFile);
        RestartIfRunning();
        return true;
    }

    void SaveGroqKey()
    {
        var key = _groqKey.Text.Trim();
        if (key.Length > 0 && key.Length < 20)
        {
            MessageBox.Show(this, "That doesn't look like a Groq API key. It usually starts with gsk_.", Text);
            return;
        }
        if (key.Length == 0 && _config.HasAi &&
            MessageBox.Show(this, "Turn the assistant off and forget the saved key?", Text, MessageBoxButtons.OKCancel) != DialogResult.OK)
            return;
        _config.GroqApiKey = key;
        _config.Save(AppPaths.ConfigFile);
        _groqKey.Text = "";
        _groqKey.PlaceholderText = _config.HasAi ? "Key saved · paste a new one to replace it" : "gsk_…";
        RestartIfRunning();
        RefreshState();
    }

    // Brief confirmation on a button, e.g. "Saved ✓".
    static void Flash(PillButton button, string text)
    {
        var original = button.Text;
        button.Text = text;
        var t = new System.Windows.Forms.Timer { Interval = 1800 };
        t.Tick += (_, _) =>
        {
            t.Dispose();
            if (!button.IsDisposed) button.Text = original;
        };
        t.Start();
    }

    void ChangePassword()
    {
        using var dlg = new PasswordDialog();
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _config.SetPassword(dlg.Password);
        _config.Save(AppPaths.ConfigFile);
        RestartIfRunning();
        RefreshState();
    }

    void RestartIfRunning()
    {
        if (Installer.ServiceStatus() == ServiceControllerStatus.Running) Busy(Installer.RestartService);
    }

    void DoInstall()
    {
        if (!_config.HasPassword)
        {
            MessageBox.Show(this, "Set a password first.", Text);
            return;
        }
        if (string.IsNullOrWhiteSpace(_config.ServerUrl) && !SaveServer()) return;
        Installer.Install();
        MessageBox.Show(this, $"Installed. This PC will now start the remote access service with Windows.\n\nOn your phone, open your server's address and enter code {Protocol.FormatCode(_config.Code)}.", Text);
    }

    void DoUninstall()
    {
        if (MessageBox.Show(this, "Remove the background service? This PC will no longer be reachable from your phone. Your code is kept in case you reinstall.", Text, MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        Installer.Uninstall();
    }

    void Busy(Action action)
    {
        UseWaitCursor = true;
        Enabled = false;
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Write($"[setup] {ex}");
            MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            Enabled = true;
            UseWaitCursor = false;
            RefreshState();
        }
    }
}

sealed class PasswordDialog : Form
{
    readonly TextBox _a = new() { UseSystemPasswordChar = true, Width = 280 };
    readonly TextBox _b = new() { UseSystemPasswordChar = true, Width = 280 };
    public string Password => _a.Text;

    public PasswordDialog()
    {
        Text = "Set password";
        Font = Theme.Font(10f);
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);
        AutoScaleMode = AutoScaleMode.None;
        _a.Width = _b.Width = LogicalToDeviceUnits(280);

        Theme.StyleTextBox(_a);
        Theme.StyleTextBox(_b);
        var ok = FlatButton("Save", primary: true);
        var cancel = FlatButton("Cancel", primary: false);
        cancel.DialogResult = DialogResult.Cancel;
        ok.Click += (_, _) =>
        {
            if (_a.Text.Length < 8) MessageBox.Show(this, "Use at least 8 characters. Longer is safer: this password protects full control of your PC.", Text);
            else if (_a.Text != _b.Text) MessageBox.Show(this, "The two passwords don't match.", Text);
            else DialogResult = DialogResult.OK;
        };
        AcceptButton = ok;
        CancelButton = cancel;

        var t = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        t.Controls.Add(new Label { Text = "New password (at least 8 characters)", AutoSize = true });
        t.Controls.Add(_a);
        t.Controls.Add(new Label { Text = "Type it again", AutoSize = true, Margin = new Padding(3, 10, 3, 3) });
        t.Controls.Add(_b);
        t.Controls.Add(new Label
        {
            Text = "Your phone will ask for this. It is never sent anywhere, not even to the server.",
            AutoSize = true,
            MaximumSize = new Size(300, 0),
            ForeColor = Theme.Muted,
            Margin = new Padding(3, 10, 3, 3),
        });
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 10, 0, 0) };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        t.Controls.Add(buttons);
        Controls.Add(t);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(Handle);
    }

    static Button FlatButton(string text, bool primary)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Theme.Hot : Theme.Paper,
            ForeColor = Theme.Ink,
            Font = Theme.Mono(10f),
            Padding = new Padding(14, 4, 14, 4),
            Cursor = Cursors.Hand,
        };
        b.FlatAppearance.BorderSize = 2;
        b.FlatAppearance.BorderColor = Theme.CardBorder;
        return b;
    }
}
