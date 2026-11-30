using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent.Features;

// Watches the PC for things the owner wants to hear about: USB drives, sign-ins and
// unlocks, newly installed apps, and wrong Windows passwords (which can also take an
// intruder photo). Everything goes in the activity log; alerts go to the phone when
// switched on (all on by default).
sealed class ActivityMonitor(WindowsFeatures f)
{
    readonly HashSet<string> _drives = [];
    HashSet<string>? _apps;
    string? _lastDesktop;
    DateTime _nextAppScan = DateTime.MinValue;
    EventLogWatcher? _failedLogons;

    public void Start(CancellationToken ct)
    {
        foreach (var d in RemovableDrives()) _drives.Add(d.Name);
        StartFailedLogonWatch();
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    Tick();
                }
                catch (Exception ex)
                {
                    Log.Write($"[activity] {ex.Message}");
                }
                await Task.Delay(3000, ct).ContinueWith(_ => { });
            }
            _failedLogons?.Dispose();
        }, ct);
    }

    bool On(string kind) => f.Store.Flag("alerts", kind, true);

    static IEnumerable<DriveInfo> RemovableDrives()
    {
        foreach (var d in DriveInfo.GetDrives())
        {
            bool ok;
            try
            {
                ok = d.DriveType == DriveType.Removable && d.IsReady;
            }
            catch (IOException)
            {
                ok = false;
            }
            if (ok) yield return d;
        }
    }

    void Tick()
    {
        // USB drives
        var now = RemovableDrives().ToList();
        foreach (var d in now.Where(d => !_drives.Contains(d.Name)))
        {
            string label;
            try
            {
                label = $"{d.Name.TrimEnd('\\')} \"{d.VolumeLabel}\" ({FileSize(d.TotalSize)})";
            }
            catch (IOException)
            {
                label = d.Name.TrimEnd('\\');
            }
            f.Event("usb", "USB drive plugged in", $"A USB drive was plugged into {Environment.MachineName}: {label}.", On("usb"));
        }
        _drives.Clear();
        foreach (var d in now) _drives.Add(d.Name);

        // Sign-in / unlock
        var desktop = f.Host.DesktopState();
        if (_lastDesktop is not null && desktop != _lastDesktop)
        {
            if (_lastDesktop is "locked" or "login" && desktop == "normal")
                f.Event("signin", "PC unlocked", $"Someone signed in to {Environment.MachineName} ({DateTime.Now:HH:mm}).", On("signin"));
            else if (desktop == "locked")
                f.Event("lock", "PC locked", $"{Environment.MachineName} was locked.", false);
        }
        _lastDesktop = desktop;

        // New apps (checked every couple of minutes)
        if (DateTime.UtcNow >= _nextAppScan)
        {
            _nextAppScan = DateTime.UtcNow.AddMinutes(2);
            var apps = InstalledApps();
            if (_apps is not null)
                foreach (var a in apps.Where(a => !_apps.Contains(a)).Take(5))
                    f.Event("install", "New app installed", $"\"{a}\" was installed on {Environment.MachineName}.", On("installs"));
            _apps = apps;
        }
    }

    static HashSet<string> InstalledApps()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Scan(RegistryKey root, string path)
        {
            using var key = root.OpenSubKey(path);
            if (key is null) return;
            foreach (var sub in key.GetSubKeyNames())
            {
                using var k = key.OpenSubKey(sub);
                if (k?.GetValue("DisplayName") is string n && n.Length > 0 && k.GetValue("SystemComponent") is not 1) names.Add(n);
            }
        }
        Scan(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
        Scan(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
        foreach (var sid in Registry.Users.GetSubKeyNames().Where(s => s.StartsWith("S-1-5-21-", StringComparison.Ordinal) && !s.EndsWith("_Classes", StringComparison.Ordinal)))
            Scan(Registry.Users, sid + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
        return names;
    }

    // Windows records a wrong sign-in password as Security event 4625 (the installer
    // switches on that audit policy).
    void StartFailedLogonWatch()
    {
        try
        {
            var query = new EventLogQuery("Security", PathType.LogName, "*[System[(EventID=4625)]]");
            _failedLogons = new EventLogWatcher(query);
            _failedLogons.EventRecordWritten += (_, e) =>
            {
                if (e.EventRecord is null) return;
                using var rec = e.EventRecord;
                string? user = null;
                try
                {
                    user = rec.Properties.Count > 5 ? rec.Properties[5].Value as string : null;
                }
                catch (Exception)
                {
                }
                _ = f.OnWrongWindowsPasswordAsync(user);
            };
            _failedLogons.Enabled = true;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            Log.Write($"[activity] can't watch sign-in failures: {ex.Message}");
        }
    }

    public static string FileSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        _ => $"{bytes / 1024.0:0} KB",
    };
}

// Runs schedules ("lock at 23:00 on school nights") and app limits ("no games after 21:00").
sealed class Scheduler(WindowsFeatures f)
{
    readonly Dictionary<string, DateTime> _lastRun = [];
    readonly Dictionary<string, DateTime> _lastBlockAlert = new(StringComparer.OrdinalIgnoreCase);

    public void Start(CancellationToken ct) => _ = Task.Run(async () =>
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync();
            }
            catch (Exception ex)
            {
                Log.Write($"[schedule] {ex.Message}");
            }
            await Task.Delay(3000, ct).ContinueWith(_ => { });
        }
    }, ct);

    static bool InWindow(string? from, string? to, DateTime now)
    {
        if (!TimeOnly.TryParse(from ?? "", out var a) || !TimeOnly.TryParse(to ?? "", out var b)) return true; // no window: always
        var t = TimeOnly.FromDateTime(now);
        return a <= b ? t >= a && t < b : t >= a || t < b; // e.g. 21:00 to 07:00 crosses midnight
    }

    async Task TickAsync()
    {
        var now = DateTime.Now;
        foreach (var s in f.Store.List("schedules").OfType<JsonObject>())
        {
            if (s["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var en) && !en) continue;
            var id = (string?)s["id"] ?? "";
            if (!TimeOnly.TryParse((string?)s["time"] ?? "", out var at)) continue;
            var days = (s["days"] as JsonArray)?.Select(d => (int?)d ?? -1).ToHashSet() ?? [];
            if (days.Count > 0 && !days.Contains((int)now.DayOfWeek)) continue;
            if (now.Hour != at.Hour || now.Minute != at.Minute) continue;
            if (_lastRun.TryGetValue(id, out var last) && (now - last).TotalMinutes < 1.5) continue;
            _lastRun[id] = now;
            var action = (string?)s["action"] ?? "lock";
            var name = (string?)s["name"] ?? action;
            f.Event("schedule", "Schedule ran", $"\"{name}\" ran at {now:HH:mm}.", false);
            if (action == "macro") await f.Macros.RunAsync((string?)s["macro"] ?? "", null, CancellationToken.None);
            else if (action is "lock" or "sleep" or "restart" or "shutdown") await f.Host.RunActionAsync(action);
        }

        foreach (var l in f.Store.List("limits").OfType<JsonObject>())
        {
            var exe = ((string?)l["app"] ?? "").Trim();
            if (exe.Length == 0) continue;
            if (!InWindow((string?)l["from"], (string?)l["to"], now)) continue;
            var procName = Path.GetFileNameWithoutExtension(exe);
            foreach (var p in Process.GetProcessesByName(procName))
            {
                try
                {
                    p.Kill(true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
                finally
                {
                    p.Dispose();
                }
                if (!_lastBlockAlert.TryGetValue(exe, out var t) || (now - t).TotalMinutes > 30)
                {
                    _lastBlockAlert[exe] = now;
                    f.Event("limit", "App blocked", $"{exe} was closed on {Environment.MachineName} (blocked {(l["from"] is null ? "always" : $"{l["from"]}–{l["to"]}")}).", f.Store.Flag("alerts", "limits", true));
                }
            }
        }
    }
}
