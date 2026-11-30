using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text.Json.Nodes;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent;

// "Find my phone" in the setup window: pair the Android Phone Finder app, then
// ring it, stop it, locate it and open the location on a map.
sealed class FindPhonePanel : FlowLayoutPanel
{
    readonly AgentConfig _config;
    readonly Func<int, int> _px;
    readonly int _width;
    readonly TextBox _message = new();

    public FindPhonePanel(AgentConfig config, Func<int, int> px, int width)
    {
        _config = config;
        _px = px;
        _width = width;
        FlowDirection = FlowDirection.TopDown;
        WrapContents = false;
        AutoSize = true;
        BackColor = Theme.Bg;
        Margin = new Padding(0);
        Rebuild();
    }

    void Rebuild()
    {
        SuspendLayout();
        Controls.Clear();
        if (_config.Phones.Count == 0)
        {
            Controls.Add(Note("Lost your phone? Install Phone Finder on your Android phone (from the Releases page on GitHub), then pair it here. You'll be able to make it ring loudly, even on silent, and see where it is."));
        }
        foreach (var phone in _config.Phones) Controls.Add(new PhoneCard(this, phone));

        var pair = new PillButton(_config.Phones.Count == 0 ? "Pair a phone…" : "Pair another phone…", primary: _config.Phones.Count == 0) { Margin = new Padding(0, _px(8), 0, 0) };
        pair.Click += async (_, _) => await PairAsync(pair);
        Controls.Add(pair);

        if (_config.Phones.Count > 0)
        {
            Controls.Add(Note("Message shown on the ringing phone (optional):"));
            Theme.StyleTextBox(_message);
            _message.Width = _px(_width);
            _message.PlaceholderText = "e.g. If found, please call 98765 43210";
            _message.Text = _config.FinderMessage;
            _message.Leave -= SaveMessage;
            _message.Leave += SaveMessage;
            Controls.Add(_message);
        }
        ResumeLayout();
    }

    void SaveMessage(object? sender, EventArgs e)
    {
        if (_config.FinderMessage == _message.Text.Trim()) return;
        _config.FinderMessage = _message.Text.Trim();
        _config.Save(AppPaths.ConfigFile);
    }

    Label Note(string text) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(_px(_width), 0),
        ForeColor = Theme.Muted,
        Margin = new Padding(0, _px(6), 0, _px(4)),
    };

    async Task PairAsync(Control button)
    {
        var code = Prompt.Show(FindForm(), "Pair a phone", "Type the pairing code shown in the Phone Finder app on your phone:", "ABCD-EFGH-JKLM");
        if (code is null) return;
        button.Enabled = false;
        try
        {
            await using var link = await PhoneLink.ConnectAsync(_config);
            var phone = await link.PairAsync(code);
            _config.Phones.RemoveAll(p => p.Code == phone.Code);
            _config.Phones.Add(phone);
            _config.Save(AppPaths.ConfigFile);
            MessageBox.Show(FindForm(), $"Paired with {phone.Name}. You can now ring and locate it from here.", "Remote Desktop");
            Rebuild();
        }
        catch (Exception ex) when (ex is PhoneException or System.Net.WebSockets.WebSocketException or HttpRequestException or InvalidOperationException)
        {
            MessageBox.Show(FindForm(), ex.Message, "Remote Desktop", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            button.Enabled = true;
        }
    }

    internal void Unpair(PairedPhone phone)
    {
        _config.Phones.RemoveAll(p => p.Code == phone.Code);
        _config.Save(AppPaths.ConfigFile);
        Rebuild();
    }

    // ---------- one phone ----------

    // A FlowLayoutPanel itself (no docked inner panel), so it always grows to fit every row.
    sealed class PhoneCard : FlowLayoutPanel
    {
        readonly FindPhonePanel _owner;
        readonly PairedPhone _phone;
        readonly Label _status = new();
        readonly PillButton _map = new("Map");
        (double Lat, double Lon)? _where;

        public PhoneCard(FindPhonePanel owner, PairedPhone phone)
        {
            _owner = owner;
            _phone = phone;
            var px = owner._px;
            BackColor = Theme.Card;
            FlowDirection = FlowDirection.TopDown;
            WrapContents = false;
            Padding = new Padding(px(14));
            Margin = new Padding(0, px(4), 0, px(6));
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            MinimumSize = new Size(px(owner._width), 0);
            var title = new Label { Text = $"📱  {phone.Name}", AutoSize = true, Font = Theme.Font(11.5f, FontStyle.Bold), ForeColor = Theme.Text };
            var code = new Label { Text = PhoneLink.FormatCode(phone.Code), AutoSize = true, Font = Theme.Mono(9f), ForeColor = Theme.Muted, Margin = new Padding(3, 0, 3, px(8)) };
            _status.AutoSize = true;
            _status.MaximumSize = new Size(px(owner._width - 30), 0);
            _status.ForeColor = Theme.Text;
            _status.Text = "Tap Locate to see where it is.";

            var ring = new PillButton("Ring", primary: true) { Danger = true };
            var stop = new PillButton("Stop");
            var locate = new PillButton("Locate");
            var screen = new PillButton("📱  View and control screen", primary: true);
            _map.Enabled = false;
            var unpair = new LinkLabel { Text = "Unpair", AutoSize = true, LinkColor = Theme.Muted, ActiveLinkColor = Theme.Danger, Margin = new Padding(3, px(10), 3, 3) };
            ring.Click += async (_, _) => await Run("ring", ring);
            stop.Click += async (_, _) => await Run("stop", stop);
            locate.Click += async (_, _) => await Run("locate", locate);
            _map.Click += (_, _) => OpenMap();
            screen.Click += (_, _) => new PhoneScreenForm(owner._config, phone).Show(FindForm());
            unpair.LinkClicked += async (_, _) =>
            {
                if (MessageBox.Show(FindForm(), $"Unpair {phone.Name}? This PC won't be able to ring or find it any more.", "Remote Desktop", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
                try
                {
                    await using var link = await PhoneLink.ConnectAsync(owner._config);
                    await link.CommandAsync(phone, "unpair");
                }
                catch (Exception ex) when (ex is PhoneException or System.Net.WebSockets.WebSocketException)
                {
                    // offline: unpair here anyway; the phone can unpair itself too
                }
                owner.Unpair(phone);
            };

            var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Card, Margin = new Padding(0, px(10), 0, 0) };
            foreach (var b in new Control[] { ring, stop, locate, _map })
            {
                b.Margin = new Padding(0, 0, px(8), 0);
                buttons.Controls.Add(b);
            }
            screen.Margin = new Padding(0, px(10), 0, 0);
            Controls.AddRange([title, code, _status, buttons, screen, unpair]);
        }

        async Task Run(string op, PillButton button)
        {
            button.Enabled = false;
            _status.ForeColor = Theme.Muted;
            _status.Text = op switch { "ring" => "Ringing…", "stop" => "Stopping…", _ => "Asking the phone where it is (up to 20 seconds)…" };
            try
            {
                await using var link = await PhoneLink.ConnectAsync(_owner._config);
                var extra = op == "ring" && _owner._config.FinderMessage.Length > 0 ? new JsonObject { ["message"] = _owner._config.FinderMessage } : null;
                var r = await link.CommandAsync(_phone, op, extra);
                Show(op, r);
            }
            catch (Exception ex) when (ex is PhoneException or System.Net.WebSockets.WebSocketException or HttpRequestException or InvalidOperationException)
            {
                _status.ForeColor = Theme.Danger;
                _status.Text = ex.Message;
            }
            finally
            {
                button.Enabled = true;
            }
        }

        void Show(string op, JsonObject r)
        {
            if ((bool?)r["ok"] == true)
            {
                _status.ForeColor = Theme.Ok;
                if (op == "ring") _status.Text = "🔊 Ringing at full volume. It stops after 5 minutes, or press Stop.";
                else if (op == "stop") _status.Text = "Stopped.";
                else _status.Text = Describe(r, live: true);
                return;
            }
            _status.ForeColor = Theme.Warn;
            var text = PhoneLink.ErrorText((string?)r["error"]);
            if (r["last"] is JsonObject last) text += "\n" + Describe(last, live: false);
            _status.Text = text;
        }

        string Describe(JsonObject r, bool live)
        {
            var parts = new List<string>();
            if (r["lat"] is not null && r["lon"] is not null)
            {
                var lat = (double)r["lat"]!;
                var lon = (double)r["lon"]!;
                _where = (lat, lon);
                _map.Enabled = true;
                var acc = (double?)r["acc"];
                parts.Add($"📍 {lat.ToString("F5", CultureInfo.InvariantCulture)}, {lon.ToString("F5", CultureInfo.InvariantCulture)}{(acc is null ? "" : $" (±{Math.Round(acc.Value)} m)")}");
                if ((long?)r["at"] is { } at) parts.Add(Ago(at));
            }
            else if (r["last"] is JsonObject last && last["lat"] is not null)
            {
                return (live ? "Location is off on the phone. " : "") + "Last known: " + Describe(last, live: false);
            }
            else
            {
                parts.Add(live && (bool?)r["locOn"] == false ? "Location is switched off on the phone, and it has no earlier position." : "No location available.");
            }
            if ((int?)r["battery"] is { } battery) parts.Add($"battery {battery}%{((bool?)r["charging"] == true ? " (charging)" : "")}");
            var text = string.Join(" · ", parts);
            if (live && (bool?)r["locOn"] == false) text = "Location is off on the phone. " + text;
            return live ? text : "last seen " + text;
        }

        static string Ago(long unixMs)
        {
            var when = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime();
            var span = DateTimeOffset.Now - when;
            var ago = span.TotalMinutes < 1 ? "just now" : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min ago" : span.TotalDays < 1 ? $"{(int)span.TotalHours} h ago" : when.ToString("d MMM HH:mm");
            return $"{when:HH:mm} ({ago})";
        }

        void OpenMap()
        {
            if (_where is not { } w) return;
            var q = $"{w.Lat.ToString(CultureInfo.InvariantCulture)},{w.Lon.ToString(CultureInfo.InvariantCulture)}";
            Process.Start(new ProcessStartInfo($"https://www.google.com/maps/search/?api=1&query={q}") { UseShellExecute = true });
        }
    }
}

// Small text-input dialog in the app's style.
static class Prompt
{
    public static string? Show(IWin32Window? owner, string title, string text, string placeholder)
    {
        using var form = new Form
        {
            Text = title,
            Font = Theme.Font(10f),
            BackColor = Theme.Bg,
            ForeColor = Theme.Text,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false,
            StartPosition = FormStartPosition.CenterParent,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(16),
        };
        form.HandleCreated += (_, _) => Theme.DarkTitleBar(form.Handle);
        var input = new TextBox { Width = form.LogicalToDeviceUnits(300), PlaceholderText = placeholder, CharacterCasing = CharacterCasing.Upper };
        Theme.StyleTextBox(input);
        input.Font = Theme.Mono(13f);
        var ok = new Button { Text = "Pair", AutoSize = true, DialogResult = DialogResult.OK, FlatStyle = FlatStyle.Flat, BackColor = Theme.Violet, ForeColor = Color.White };
        ok.FlatAppearance.BorderSize = 0;
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel, FlatStyle = FlatStyle.Flat, BackColor = Theme.Card, ForeColor = Theme.Text };
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        var t = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        t.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(form.LogicalToDeviceUnits(320), 0), Margin = new Padding(3, 3, 3, 10) });
        t.Controls.Add(input);
        var row = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
        row.Controls.Add(ok);
        row.Controls.Add(cancel);
        t.Controls.Add(row);
        form.Controls.Add(t);
        return form.ShowDialog(owner) == DialogResult.OK && input.Text.Trim().Length > 0 ? input.Text.Trim() : null;
    }
}
