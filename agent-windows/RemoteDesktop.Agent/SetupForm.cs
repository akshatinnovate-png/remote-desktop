using System.Diagnostics;
using System.Drawing;
using System.ServiceProcess;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent;

// The window you see when you open the app: shows the code, sets the password
// and server, installs the background service.
sealed class SetupForm : Form
{
    readonly AgentConfig _config;
    readonly Label _code = new();
    readonly Label _fingerprint = new();
    readonly Label _status = new();
    readonly TextBox _server = new();
    readonly Label _passwordState = new();
    readonly Button _password = new();
    readonly Button _install = new();
    readonly Button _uninstall = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };

    static readonly Font Base = new("Segoe UI", 10f);

    public SetupForm()
    {
        AppPaths.EnsureDataDir();
        _config = AgentConfig.LoadOrCreate(AppPaths.ConfigFile);

        Text = "Remote Desktop";
        Font = Base;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(20);
        try
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        }
        catch (Exception)
        {
        }

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        Controls.Add(layout);

        layout.Controls.Add(Heading("Your PC code"));
        _code.Font = new Font("Segoe UI", 28f, FontStyle.Bold);
        _code.AutoSize = true;
        _code.Text = Protocol.FormatCode(_config.Code);
        var copy = new Button { Text = "Copy", AutoSize = true, Anchor = AnchorStyles.Left };
        copy.Click += (_, _) => Clipboard.SetText(_config.Code);
        layout.Controls.Add(Row(_code, copy));
        layout.Controls.Add(Note("Write this code down. On your phone you'll also need the password below."));

        _fingerprint.AutoSize = true;
        _fingerprint.Font = new Font("Consolas", 11f);
        _fingerprint.Text = $"Fingerprint: {_config.Fingerprint()}";
        layout.Controls.Add(_fingerprint);
        layout.Controls.Add(Note("The first time a phone connects, it shows this fingerprint. Check they match."));

        _status.AutoSize = true;
        _status.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
        _status.Margin = new Padding(3, 14, 3, 6);
        layout.Controls.Add(_status);

        layout.Controls.Add(Heading("Server address"));
        _server.Width = 360;
        _server.Text = _config.ServerUrl;
        _server.PlaceholderText = "https://your-server.example.com";
        var saveServer = new Button { Text = "Save", AutoSize = true };
        saveServer.Click += (_, _) => SaveServer();
        layout.Controls.Add(Row(_server, saveServer));

        layout.Controls.Add(Heading("Password"));
        _passwordState.AutoSize = true;
        _password.AutoSize = true;
        _password.Click += (_, _) => ChangePassword();
        layout.Controls.Add(Row(_password, _passwordState));

        layout.Controls.Add(Heading("Background service"));
        layout.Controls.Add(Note("Installs a service that starts with Windows, so this PC can be reached even when it is locked or nobody is signed in."));
        _install.AutoSize = true;
        _install.Click += (_, _) => Busy(DoInstall);
        _uninstall.Text = "Uninstall";
        _uninstall.AutoSize = true;
        _uninstall.Click += (_, _) => Busy(DoUninstall);
        layout.Controls.Add(Row(_install, _uninstall));

        var awake = new Button { Text = "Keep this PC awake when plugged in", AutoSize = true, Margin = new Padding(3, 14, 3, 3) };
        awake.Click += (_, _) => Busy(() =>
        {
            Installer.KeepAwakeOnPower();
            MessageBox.Show(this, "Done. While plugged in, this PC will no longer sleep or hibernate, even with the lid closed. You can change this back in Windows power settings.", Text);
        });
        layout.Controls.Add(awake);

        var logs = new LinkLabel { Text = "Open log files", AutoSize = true, Margin = new Padding(3, 10, 3, 3) };
        logs.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.LogDir) { UseShellExecute = true });
        layout.Controls.Add(logs);

        _timer.Tick += (_, _) => RefreshState();
        _timer.Start();
        RefreshState();
    }

    static Label Heading(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = new Font("Segoe UI", 10f, FontStyle.Bold),
        Margin = new Padding(3, 12, 3, 3),
    };

    static Label Note(string text) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(440, 0),
        ForeColor = SystemColors.GrayText,
    };

    static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        foreach (var c in controls)
        {
            c.Anchor = AnchorStyles.Left;
            row.Controls.Add(c);
        }
        return row;
    }

    void RefreshState()
    {
        _passwordState.Text = _config.HasPassword ? "Password is set" : "No password yet";
        _passwordState.ForeColor = _config.HasPassword ? Color.SeaGreen : Color.Firebrick;
        _password.Text = _config.HasPassword ? "Change password…" : "Set password…";

        var svc = Installer.ServiceStatus();
        _install.Text = svc is null ? "Install and start" : "Reinstall / restart";
        _uninstall.Enabled = svc is not null;

        if (svc is null)
        {
            SetStatus("● Not installed yet", Color.Gray);
        }
        else if (svc != ServiceControllerStatus.Running)
        {
            SetStatus($"● Service {svc.ToString()!.ToLowerInvariant()}", Color.DarkOrange);
        }
        else
        {
            var st = StatusInfo.Read();
            if (st is null || DateTime.UtcNow - st.Updated > TimeSpan.FromMinutes(10) && !st.Online)
                SetStatus("● Starting…", Color.DarkOrange);
            else if (st.Online)
                SetStatus(st.Sessions > 0 ? $"● Online · {st.Sessions} phone(s) connected" : "● Online · ready for your phone", Color.SeaGreen);
            else
                SetStatus($"● Offline · {st.Message}", Color.Firebrick);
        }
    }

    void SetStatus(string text, Color color)
    {
        _status.Text = text;
        _status.ForeColor = color;
    }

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
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);
        AutoScaleMode = AutoScaleMode.Dpi;

        var ok = new Button { Text = "Save", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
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
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(3, 10, 3, 3),
        });
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 10, 0, 0) };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        t.Controls.Add(buttons);
        Controls.Add(t);
    }
}
