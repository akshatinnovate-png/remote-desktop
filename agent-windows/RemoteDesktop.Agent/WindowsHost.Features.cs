using System.Diagnostics;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent;

// Dashboard features: power and media actions, find-my-laptop alarm, system
// status, running apps, clipboard, and the signed-in user's folders.
sealed partial class WindowsHost
{
    // Processes that must never be closed from the phone.
    static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "csrss", "winlogon", "wininit", "lsass", "services", "smss", "dwm", "fontdrvhost", "LogonUI", "sihost", "RemoteDesktop",
    };

    readonly object _alarmLock = new();
    SoundPlayer? _alarm;
    MemoryStream? _alarmSound;
    (float Level, bool Muted)? _volumeBeforeAlarm;
    CancellationTokenSource? _alarmCts;

    // ---------- actions ----------

    public async Task RunActionAsync(string name)
    {
        switch (name)
        {
            case "lock":
                var locked = await _desk.Invoke(Native.LockWorkStation);
                if (!locked && !Native.WTSDisconnectSession(IntPtr.Zero, Native.WTSGetActiveConsoleSessionId(), false))
                    throw new InvalidOperationException("Couldn't lock the PC.");
                break;
            case "sleep":
                Native.EnablePrivilege("SeShutdownPrivilege");
                // Give the reply time to reach the phone first.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500);
                    if (!Native.SetSuspendState(false, false, false)) Log.Write($"[action] sleep failed ({Marshal.GetLastWin32Error()})");
                });
                break;
            case "restart":
                Shutdown("/r");
                break;
            case "shutdown":
                Shutdown("/s");
                break;
            case "vol-up": MediaKey(0xAF); break;
            case "vol-down": MediaKey(0xAE); break;
            case "mute": MediaKey(0xAD); break;
            case "play-pause": MediaKey(0xB3); break;
            case "next": MediaKey(0xB0); break;
            case "prev": MediaKey(0xB1); break;
            case "alarm-start": StartAlarm(); break;
            case "alarm-stop": StopAlarm(); break;
            default: throw new InvalidOperationException($"Unknown action '{name}'.");
        }
    }

    static void Shutdown(string flag)
    {
        var psi = new ProcessStartInfo("shutdown.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { flag, "/t", "5", "/c", "Requested from your phone (Remote Desktop)" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit(5000);
        if (p.ExitCode != 0) throw new InvalidOperationException($"Windows refused ({p.ExitCode}).");
    }

    void MediaKey(ushort vk) => _desk.Post(() => Send(Chord([], vk, true)));

    // ---------- find my laptop ----------

    void StartAlarm()
    {
        lock (_alarmLock)
        {
            if (_alarm is not null) return;
            _volumeBeforeAlarm = AudioEndpoint.Get();
            AudioEndpoint.Set(1f, false);
            _alarmSound = new MemoryStream(Siren());
            _alarm = new SoundPlayer(_alarmSound);
            _alarm.PlayLooping();
            _alarmCts = new CancellationTokenSource();
            var ct = _alarmCts.Token;
            // Keep it loud even if someone turns the volume down; stop by itself after 3 minutes.
            _ = Task.Run(async () =>
            {
                var end = DateTime.UtcNow.AddMinutes(3);
                while (!ct.IsCancellationRequested && DateTime.UtcNow < end)
                {
                    AudioEndpoint.Set(1f, false);
                    await Task.Delay(1000, ct).ContinueWith(_ => { });
                }
                if (!ct.IsCancellationRequested) StopAlarm();
            });
            Log.Write("[alarm] started");
        }
    }

    void StopAlarm()
    {
        lock (_alarmLock)
        {
            if (_alarm is null) return;
            _alarmCts?.Cancel();
            _alarm.Stop();
            _alarm.Dispose();
            _alarmSound?.Dispose();
            _alarm = null;
            if (_volumeBeforeAlarm is { } v) AudioEndpoint.Set(v.Level, v.Muted);
            Log.Write("[alarm] stopped");
        }
    }

    // Two-tone siren, 16-bit mono WAV, 1.2 s (played on a loop).
    static byte[] Siren()
    {
        const int rate = 22050;
        var samples = (int)(rate * 1.2);
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + samples * 2);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(rate);
        w.Write(rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(samples * 2);
        double phase = 0;
        for (int i = 0; i < samples; i++)
        {
            var t = (double)i / samples;
            var freq = t < 0.5 ? 650 + 900 * (t * 2) : 1550 - 900 * ((t - 0.5) * 2); // sweep up then down
            phase += 2 * Math.PI * freq / rate;
            var s = Math.Sin(phase) + 0.3 * Math.Sin(3 * phase); // a little harsher than a pure tone
            w.Write((short)(Math.Clamp(s / 1.3, -1, 1) * 30000));
        }
        w.Flush();
        return ms.ToArray();
    }

    // ---------- status ----------

    public async Task<JsonObject> SystemInfoAsync()
    {
        var info = new JsonObject();

        if (Native.GetSystemPowerStatus(out var ps) && ps.BatteryFlag != 128 && ps.BatteryLifePercent <= 100)
            info["battery"] = new JsonObject { ["percent"] = ps.BatteryLifePercent, ["charging"] = ps.ACLineStatus == 1 };
        else
            info["battery"] = null; // desktop PC

        // CPU: busy share over a short interval.
        Native.GetSystemTimes(out var i1, out var k1, out var u1);
        await Task.Delay(250);
        Native.GetSystemTimes(out var i2, out var k2, out var u2);
        var total = (k2.Value - k1.Value) + (u2.Value - u1.Value);
        var idle = i2.Value - i1.Value;
        info["cpu"] = total == 0 ? 0 : Math.Round(100.0 * (total - idle) / total, 1);

        var mem = new Native.MEMORYSTATUSEX { dwLength = Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        if (Native.GlobalMemoryStatusEx(ref mem))
            info["memory"] = new JsonObject { ["used"] = (long)(mem.ullTotalPhys - mem.ullAvailPhys), ["total"] = (long)mem.ullTotalPhys };

        var disks = new JsonArray();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady && d.DriveType == DriveType.Fixed)
                    disks.Add(new JsonObject { ["name"] = d.Name.TrimEnd('\\'), ["free"] = d.AvailableFreeSpace, ["total"] = d.TotalSize });
            }
            catch (IOException)
            {
            }
        }
        info["disks"] = disks;
        info["uptime"] = Environment.TickCount64 / 1000;
        info["user"] = SessionUser(Native.WTSGetActiveConsoleSessionId()) ?? "";
        info["os"] = RuntimeInformation.OSDescription;
        var vol = AudioEndpoint.Get();
        info["volume"] = vol is { } v ? new JsonObject { ["level"] = (int)Math.Round(v.Level * 100), ["muted"] = v.Muted } : null;
        lock (_alarmLock) info["alarm"] = _alarm is not null;
        return info;
    }

    public JsonArray RunningApps()
    {
        var session = (int)Native.WTSGetActiveConsoleSessionId();
        var self = Environment.ProcessId;
        var apps = new List<JsonObject>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.SessionId != session || p.Id == self || Protected.Contains(p.ProcessName)) continue;
                    if (p.MainWindowHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(p.MainWindowTitle)) continue;
                    apps.Add(new JsonObject { ["pid"] = p.Id, ["name"] = p.ProcessName, ["title"] = p.MainWindowTitle, ["mem"] = p.WorkingSet64 });
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // exited or not accessible
                }
            }
        }
        return new JsonArray(apps.OrderByDescending(a => (long)a["mem"]!).Select(a => (JsonNode)a).ToArray());
    }

    public void CloseApp(int pid)
    {
        Process p;
        try
        {
            p = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("That app is no longer running.");
        }
        using (p)
        {
            if (p.SessionId != (int)Native.WTSGetActiveConsoleSessionId() || Protected.Contains(p.ProcessName))
                throw new InvalidOperationException("That app can't be closed from here.");
            // Ask nicely first (like clicking X), then force it.
            if (p.CloseMainWindow() && p.WaitForExit(4000)) return;
            p.Kill(entireProcessTree: true);
            p.WaitForExit(4000);
        }
    }

    // ---------- clipboard (needs an STA thread) ----------

    static Task<T> OnSta<T>(Func<T> fn)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(fn());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }) { IsBackground = true, Name = "Clipboard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    public Task<string> GetClipboardAsync() => OnSta(() => Clipboard.ContainsText() ? Clipboard.GetText() : "");

    public Task SetClipboardAsync(string text) => OnSta(() =>
    {
        if (text.Length == 0) Clipboard.Clear();
        else Clipboard.SetText(text);
        return true;
    });

    // ---------- the signed-in user's folders ----------

    static string? UserProfile()
    {
        if (!Native.WTSQueryUserToken(Native.WTSGetActiveConsoleSessionId(), out var token)) return null; // nobody signed in
        try
        {
            int size = 0;
            Native.GetUserProfileDirectory(token, null, ref size);
            var sb = new StringBuilder(size + 1);
            return Native.GetUserProfileDirectory(token, sb, ref size) ? sb.ToString() : null;
        }
        finally
        {
            Native.CloseHandle(token);
        }
    }

    public string UploadFolder()
    {
        var profile = UserProfile() ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(profile, "Downloads");
        if (Directory.Exists(downloads)) return downloads;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "..", "Downloads");
    }

    public IReadOnlyList<string> SearchRoots()
    {
        var roots = new List<string>();
        var profile = UserProfile();
        if (profile is not null)
        {
            foreach (var name in new[] { "Desktop", "Documents", "Downloads", "Pictures", "Videos", "Music" })
            {
                var dir = Path.Combine(profile, name);
                if (Directory.Exists(dir)) roots.Add(dir);
            }
            try
            {
                roots.AddRange(Directory.GetDirectories(profile, "OneDrive*"));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            roots.Add(profile);
        }
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable) roots.Add(d.RootDirectory.FullName);
            }
            catch (IOException)
            {
            }
        }
        return roots;
    }
}
