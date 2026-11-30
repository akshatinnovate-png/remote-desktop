using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent.Features;

// Everything beyond screen, files and the basic dashboard: the phone calls these with
// { t: "x", op, args } (see docs/PROTOCOL.md, "Extra features").
sealed class WindowsFeatures : IFeatureHost, IDisposable
{
    public WindowsHost Host { get; }
    public ExtrasStore Store { get; }
    public ActivityLog Activity { get; }
    public Macros Macros { get; }
    public Security Security { get; }
    public Terminal Terminal { get; } = new();
    public Curtain Curtain { get; }
    public GameStream Game { get; }
    public UiAgent Agent { get; }
    public PhoneHub? Phones { get; set; }
    public AgentClient? Client { get; set; }
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentDictionary<string, CancellationTokenSource> _streams = new();
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public WindowsFeatures(WindowsHost host, string dataDir)
    {
        Host = host;
        Store = new ExtrasStore(dataDir);
        Activity = new ActivityLog(dataDir);
        Macros = new Macros(this);
        Security = new Security(this);
        Curtain = new Curtain(host);
        Game = new GameStream(host);
        Agent = new UiAgent(this);
    }

    public void Start()
    {
        new ActivityMonitor(this).Start(_stop.Token);
        new Scheduler(this).Start(_stop.Token);
        Security.RestoreArmed();
    }

    public IAiTools AiTools => Agent;

    public void VideoAck(uint seq) => Game.Ack(seq);

    public IReadOnlyCollection<string> Ops { get; } = new HashSet<string>
    {
        "curtain", "open", "print", "keyx",
        "term-start", "term-in", "term-break", "term-stop",
        "macro-list", "macro-save", "macro-delete", "macro-run", "macro-cancel",
        "sched-list", "sched-save", "sched-delete", "limit-save", "limit-delete",
        "activity", "alert-settings",
        "cam-list", "cam-start", "cam-stop", "cam-snap", "cctv", "captures", "capture-get", "capture-delete",
        "locate", "lost",
        "video-start", "video-stop", "video-key",
        "prox", "phones",
        "ui-snapshot",
    };

    // An event: logged, and sent to the phone(s) as an alert when 'notify'.
    public void Event(string kind, string title, string body, bool notify, byte[]? photo = null)
    {
        Activity.Add(kind, body);
        Log.Write($"[event] {kind}: {body}");
        if (!notify) return;
        if (Client is { } c) _ = c.NotifyAsync(title, body, null, photo);
        else if (Phones is { } p) _ = p.AlertAsync(title, body, photo, null);
    }

    public async Task OnWrongWindowsPasswordAsync(string? user)
    {
        var who = string.IsNullOrWhiteSpace(user) || user == "-" ? "" : $" for {user}";
        (string Id, byte[] Jpeg)? photo = Store.Flag("alerts", "intruder", true) ? await Security.CaptureAsync("intruder") : null;
        Event("intruder", "Wrong Windows password", $"Someone typed a wrong Windows password{who} on {Environment.MachineName} at {DateTime.Now:HH:mm}.{(photo is null ? "" : " Photo taken.")}",
            Store.Flag("alerts", "wrongpw", true), photo?.Jpeg);
    }

    static string S(JsonObject a, string key, int max = 4000)
    {
        var v = ((string?)a[key] ?? "").Trim();
        if (v.Length > max) throw new FeatureException($"'{key}' is too long.");
        return v;
    }

    static bool B(JsonObject a, string key, bool fallback = false) => a[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    static int I(JsonObject a, string key, int fallback) => a[key] is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? (int)d : fallback;

    public async Task<JsonObject> CallAsync(string op, JsonObject a, ISessionSink session, CancellationToken ct)
    {
        switch (op)
        {
            // ----- desk -----
            case "curtain":
                if (B(a, "on")) Curtain.Show(session);
                else Curtain.Hide();
                return new JsonObject { ["on"] = Curtain.On };
            case "open":
            {
                var target = S(a, "target", 2000);
                var isUrl = Uri.TryCreate(target, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "mailto" or "tel";
                if (!isUrl && !File.Exists(target) && !Directory.Exists(target)) throw new FeatureException("That isn't a web address or a file on the PC.");
                RunAs.Open(target);
                Activity.Add("open", $"Opened {target} from the phone.");
                return [];
            }
            case "print":
            {
                var path = S(a, "path", 1000);
                if (!File.Exists(path)) throw new FeatureException("That file isn't on the PC.");
                var outp = await RunAs.PowerShellAsync($"Start-Process -FilePath {RunAs.Quote(path)} -Verb Print -WindowStyle Hidden; 'ok'", TimeSpan.FromSeconds(30));
                if (!outp.Contains("ok")) throw new FeatureException("The PC couldn't print that file (no app for printing it, or no printer).");
                Activity.Add("print", $"Printed {Path.GetFileName(path)} from the phone.");
                return [];
            }
            case "keyx":
            {
                var key = S(a, "key", 32);
                if (key.Length == 0) throw new FeatureException("No key.");
                if (key == "*release") Host.ReleaseHeld();
                else Host.KeyState(key, B(a, "down"));
                if (_released.TryAdd(session.Id, true)) session.Closed.Register(Host.ReleaseHeld);
                return [];
            }

            // ----- terminal -----
            case "term-start":
                Activity.Add("terminal", $"A terminal was opened from the phone{(B(a, "admin") ? " (administrator)" : "")}.");
                return Terminal.Start(B(a, "admin"), session);
            case "term-in":
                return await Terminal.InputAsync(S(a, "id", 20), (string?)a["cmd"] ?? "");
            case "term-break":
                return Terminal.Interrupt(S(a, "id", 20));
            case "term-stop":
                Terminal.Stop(S(a, "id", 20));
                return [];

            // ----- macros -----
            case "macro-list":
                return new JsonObject { ["macros"] = Store.List("macros"), ["running"] = Macros.Running(), ["presets"] = Macros.Presets.DeepClone() };
            case "macro-save":
                return new JsonObject { ["macro"] = Store.Upsert("macros", Macros.Validate(a["macro"] as JsonObject ?? []), 50) };
            case "macro-delete":
                Store.Remove("macros", S(a, "id", 20));
                return [];
            case "macro-run":
                return new JsonObject { ["run"] = Macros.Start(S(a, "id", 20), session) };
            case "macro-cancel":
                if (!Macros.Cancel(S(a, "run", 20))) throw new FeatureException("That macro already finished.");
                return [];

            // ----- schedules and limits -----
            case "sched-list":
                return new JsonObject { ["schedules"] = Store.List("schedules"), ["limits"] = Store.List("limits") };
            case "sched-save":
            {
                var s = a["schedule"] as JsonObject ?? [];
                if (!TimeOnly.TryParse((string?)s["time"] ?? "", out var t)) throw new FeatureException("Pick a time.");
                var action = (string?)s["action"] ?? "";
                if (action is not ("lock" or "sleep" or "restart" or "shutdown" or "macro")) throw new FeatureException("Pick what should happen.");
                var item = new JsonObject
                {
                    ["id"] = (string?)s["id"],
                    ["name"] = ((string?)s["name"] ?? "").Trim() is { Length: > 0 } n ? n[..Math.Min(n.Length, 60)] : $"{action} at {t:HH\\:mm}",
                    ["time"] = t.ToString("HH\\:mm"),
                    ["days"] = new JsonArray(((s["days"] as JsonArray) ?? []).Select(d => (int?)d ?? -1).Where(d => d is >= 0 and <= 6).Distinct().Select(d => (JsonNode)d).ToArray()),
                    ["action"] = action,
                    ["macro"] = (string?)s["macro"],
                    ["enabled"] = s["enabled"] is not JsonValue ev || !ev.TryGetValue<bool>(out var e) || e,
                };
                return new JsonObject { ["schedule"] = Store.Upsert("schedules", item, 30) };
            }
            case "sched-delete":
                Store.Remove("schedules", S(a, "id", 20));
                return [];
            case "limit-save":
            {
                var l = a["limit"] as JsonObject ?? [];
                var app = ((string?)l["app"] ?? "").Trim();
                if (app.Length is 0 or > 80 || app.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new FeatureException("Type the app's program name, e.g. chrome.exe.");
                if (!app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) app += ".exe";
                if (app.Equals("RemoteDesktop.exe", StringComparison.OrdinalIgnoreCase) || app.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) || app.Equals("winlogon.exe", StringComparison.OrdinalIgnoreCase))
                    throw new FeatureException("That one can't be blocked.");
                string? from = null, to = null;
                if (TimeOnly.TryParse((string?)l["from"] ?? "", out var f1) && TimeOnly.TryParse((string?)l["to"] ?? "", out var t1))
                {
                    from = f1.ToString("HH\\:mm");
                    to = t1.ToString("HH\\:mm");
                }
                return new JsonObject { ["limit"] = Store.Upsert("limits", new JsonObject { ["id"] = (string?)l["id"], ["app"] = app, ["from"] = from, ["to"] = to }, 50) };
            }
            case "limit-delete":
                Store.Remove("limits", S(a, "id", 20));
                return [];

            // ----- activity -----
            case "activity":
                return new JsonObject { ["events"] = Activity.Recent(I(a, "count", 200)), ["alerts"] = AlertSettings() };
            case "alert-settings":
            {
                var s = AlertSettings();
                foreach (var (k, v) in a)
                    if (s.ContainsKey(k) && v is JsonValue jv && jv.TryGetValue<bool>(out var on)) s[k] = on;
                Store.Set("alerts", s);
                return new JsonObject { ["alerts"] = s };
            }

            // ----- camera -----
            case "cam-list":
                return new JsonObject { ["cameras"] = await Camera.ListAsync(), ["cctv"] = Security.Armed, ["sensitivity"] = (int?)Store.Obj("cctv")["sensitivity"] ?? 3 };
            case "cam-start":
            {
                StopStream(session, "cam");
                var cts = new CancellationTokenSource();
                _streams[session.Id + "cam"] = cts;
                Activity.Add("camera", "The camera was watched from the phone.");
                return await Security.StartLiveAsync(session, (string?)a["id"], I(a, "fps", 6), cts);
            }
            case "cam-stop":
                StopStream(session, "cam");
                return [];
            case "cam-snap":
            {
                var shot = await Security.CaptureAsync("photo") ?? throw new FeatureException("The camera didn't take a photo.");
                return new JsonObject { ["id"] = shot.Id, ["jpeg"] = Convert.ToBase64String(shot.Jpeg) };
            }
            case "cctv":
                Security.Arm(B(a, "on"), I(a, "sensitivity", 3));
                Activity.Add("camera", Security.Armed ? "Motion alarm switched on." : "Motion alarm switched off.");
                return new JsonObject { ["on"] = Security.Armed };
            case "captures":
                return new JsonObject { ["items"] = Security.Captures() };
            case "capture-get":
                return new JsonObject { ["jpeg"] = Convert.ToBase64String(Security.Capture(S(a, "id", 60))) };
            case "capture-delete":
                Security.DeleteCapture(S(a, "id", 60));
                return [];

            // ----- find my laptop -----
            case "locate":
                return await LocateAsync(ct);
            case "lost":
                return await LostModeAsync(B(a, "on"), S(a, "message", 300), B(a, "alarm"));

            // ----- game mode -----
            case "video-start":
            {
                StopStream(session, "video");
                var cts = new CancellationTokenSource();
                _streams[session.Id + "video"] = cts;
                return await Game.StartAsync(session, I(a, "screen", 0), I(a, "maxW", 1280), I(a, "fps", 30), I(a, "kbps", 4000), cts);
            }
            case "video-stop":
                StopStream(session, "video");
                return [];
            case "video-key":
                Game.RequestKeyFrame();
                return [];

            // ----- phones (proximity lock) -----
            case "prox":
            {
                var s = Store.Obj("prox");
                if (a["on"] is JsonValue) s["on"] = B(a, "on");
                if (a["seconds"] is JsonValue) s["seconds"] = Math.Clamp(I(a, "seconds", 60), 20, 600);
                Store.Set("prox", s);
                Phones?.ApplyProximitySettings();
                return new JsonObject { ["prox"] = s };
            }
            case "phones":
                return Phones?.Status() ?? new JsonObject { ["phones"] = new JsonArray() };

            case "ui-snapshot":
                return new JsonObject { ["text"] = await Agent.SnapshotTextAsync() };
        }
        throw new FeatureException("Update the app on your PC to use this.");
    }

    readonly ConcurrentDictionary<string, bool> _released = new();

    void StopStream(ISessionSink session, string kind)
    {
        if (_streams.TryRemove(session.Id + kind, out var c))
        {
            c.Cancel();
            c.Dispose();
        }
    }

    JsonObject AlertSettings()
    {
        var s = Store.Obj("alerts");
        foreach (var k in new[] { "usb", "signin", "installs", "limits", "intruder", "wrongpw" })
            if (s[k] is not JsonValue) s[k] = true;
        return s;
    }

    // ----- location -----

    async Task<JsonObject> LocateAsync(CancellationToken ct)
    {
        try
        {
            var geo = new Windows.Devices.Geolocation.Geolocator { DesiredAccuracy = Windows.Devices.Geolocation.PositionAccuracy.High };
            var pos = await geo.GetGeopositionAsync(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(12)).AsTask(ct);
            var c = pos.Coordinate;
            return new JsonObject
            {
                ["lat"] = c.Point.Position.Latitude,
                ["lon"] = c.Point.Position.Longitude,
                ["acc"] = Math.Round(c.Accuracy),
                ["source"] = c.PositionSource.ToString(),
                ["at"] = c.Timestamp.ToUnixTimeMilliseconds(),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Write($"[locate] Windows location unavailable: {ex.Message}");
        }
        // Fallback: the internet connection's approximate place (city level).
        try
        {
            var j = JsonNode.Parse(await _http.GetStringAsync("https://ipwho.is/", ct));
            if ((bool?)j?["success"] == true)
                return new JsonObject
                {
                    ["lat"] = (double?)j["latitude"],
                    ["lon"] = (double?)j["longitude"],
                    ["acc"] = 5000,
                    ["source"] = "internet",
                    ["city"] = $"{j["city"]}, {j["region"]}",
                    ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ["note"] = "Windows location is off, so this is only the area of the PC's internet connection.",
                };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
        }
        throw new FeatureException("The PC couldn't work out where it is. Turn on location in Windows settings.");
    }

    // ----- lost mode -----

    const string PolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";

    async Task<JsonObject> LostModeAsync(bool on, string message, bool alarm)
    {
        using var key = Registry.LocalMachine.CreateSubKey(PolicyKey, true);
        var saved = Store.Obj("lost");
        if (on)
        {
            if (message.Length == 0) message = "This laptop is lost. Please contact its owner.";
            if (!B(saved, "on"))
            {
                saved["prevCaption"] = key.GetValue("legalnoticecaption") as string;
                saved["prevText"] = key.GetValue("legalnoticetext") as string;
            }
            // Shown on the sign-in screen before anyone can sign in.
            key.SetValue("legalnoticecaption", "LOST LAPTOP");
            key.SetValue("legalnoticetext", message);
            saved["on"] = true;
            saved["message"] = message;
            Store.Set("lost", saved);
            await Host.RunActionAsync("lock");
            if (alarm) await Host.RunActionAsync("alarm-start");
            Event("lost", "Lost mode on", $"Lost mode was switched on for {Environment.MachineName}.", false);
        }
        else
        {
            if ((string?)saved["prevCaption"] is { } c) key.SetValue("legalnoticecaption", c);
            else key.DeleteValue("legalnoticecaption", false);
            if ((string?)saved["prevText"] is { } t) key.SetValue("legalnoticetext", t);
            else key.DeleteValue("legalnoticetext", false);
            Store.Set("lost", new JsonObject { ["on"] = false });
            await Host.RunActionAsync("alarm-stop");
            Event("lost", "Lost mode off", $"Lost mode was switched off for {Environment.MachineName}.", false);
        }
        return new JsonObject { ["on"] = on, ["message"] = on ? message : null };
    }

    public void Dispose()
    {
        _stop.Cancel();
        Curtain.Hide();
        Security.Cam.Dispose();
        Game.Dispose();
        _http.Dispose();
    }
}
