using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent.Features;

// PowerShell from the phone. Each terminal is one PowerShell reading commands from its
// input; output streams back as { t: "xs", op: "term", id, data }. After each command a
// marker line reports that it finished and the current folder. Owner only; it runs as
// the signed-in user, or as administrator when the phone asks for it.
sealed class Terminal
{
    const string Marker = "\u0001RD-DONE\u0001";
    readonly ConcurrentDictionary<string, Shell> _shells = new();

    sealed class Shell(RunAs.Started proc, ISessionSink session, bool admin) : IDisposable
    {
        public RunAs.Started Proc { get; } = proc;
        public ISessionSink Session { get; } = session;
        public bool Admin { get; } = admin;
        public readonly SemaphoreSlim InputLock = new(1, 1);

        public void Dispose()
        {
            try
            {
                if (!Proc.Process.HasExited) Proc.Process.Kill(true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            Proc.Dispose();
        }
    }

    public JsonObject Start(bool admin, ISessionSink session)
    {
        if (_shells.Values.Count(s => s.Session.Id == session.Id) >= 3) throw new FeatureException("Close a terminal first (3 at most).");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var proc = RunAs.Start("powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -Command -", capture: true, asAdmin: admin,
            cwd: admin ? Environment.SystemDirectory : null);
        var id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var shell = new Shell(proc, session, admin);
        _shells[id] = shell;
        _ = Task.Run(() => PumpAsync(id, shell));
        session.Closed.Register(() => Stop(id));
        _ = SendLineAsync(shell, $"$OutputEncoding = [Console]::OutputEncoding = [Text.Encoding]::UTF8; Set-Location ~; '{Marker}' + (Get-Location).Path");
        Log.Write($"[term] started {(admin ? "administrator" : "user")} terminal {id}");
        return new JsonObject { ["id"] = id, ["admin"] = admin };
    }

    public async Task<JsonObject> InputAsync(string id, string command)
    {
        if (!_shells.TryGetValue(id, out var shell)) throw new FeatureException("That terminal has closed. Open a new one.");
        command = command.Replace("\r", "").Trim();
        if (command.Length == 0 || command.Length > 8000) throw new FeatureException("Type a command.");
        // One line per statement keeps PowerShell's "-Command -" input happy.
        var oneLine = string.Join("; ", command.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        await SendLineAsync(shell, $"try {{ {oneLine} }} catch {{ Write-Output (\"ERROR: \" + $_.Exception.Message) }}; '{Marker}' + (Get-Location).Path");
        return [];
    }

    public JsonObject Interrupt(string id)
    {
        // There's no Ctrl+C through a pipe: restart the shell in the same place instead.
        if (!_shells.TryRemove(id, out var shell)) throw new FeatureException("That terminal has closed.");
        var session = shell.Session;
        var admin = shell.Admin;
        shell.Dispose();
        var fresh = Start(admin, session);
        return new JsonObject { ["id"] = (string?)fresh["id"], ["restarted"] = true };
    }

    public void Stop(string id)
    {
        if (_shells.TryRemove(id, out var shell)) shell.Dispose();
    }

    static async Task SendLineAsync(Shell shell, string line)
    {
        await shell.InputLock.WaitAsync();
        try
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            await shell.Proc.Input!.WriteAsync(bytes);
            await shell.Proc.Input.FlushAsync();
        }
        catch (IOException)
        {
            throw new FeatureException("That terminal has closed. Open a new one.");
        }
        finally
        {
            shell.InputLock.Release();
        }
    }

    async Task PumpAsync(string id, Shell shell)
    {
        var buf = new byte[8192];
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[8192];
        var pending = new StringBuilder();
        try
        {
            while (true)
            {
                var n = await shell.Proc.Output!.ReadAsync(buf);
                if (n == 0) break;
                var c = decoder.GetChars(buf, 0, n, chars, 0);
                pending.Append(chars, 0, c);
                // Send whole lines; a marker line becomes a "done" event with the folder.
                var text = pending.ToString();
                var lastNl = text.LastIndexOf('\n');
                if (lastNl < 0 && pending.Length < 4096) continue;
                var ready = lastNl < 0 ? text : text[..(lastNl + 1)];
                pending.Remove(0, ready.Length);
                var output = new StringBuilder();
                foreach (var line in ready.Split('\n'))
                {
                    var i = line.IndexOf(Marker, StringComparison.Ordinal);
                    if (i >= 0)
                    {
                        if (output.Length > 0) await Emit(shell, id, output.ToString());
                        output.Clear();
                        await shell.Session.SendJsonAsync(new JsonObject { ["t"] = "xs", ["op"] = "term", ["id"] = id, ["done"] = true, ["cwd"] = line[(i + Marker.Length)..].Trim() });
                        continue;
                    }
                    output.Append(line).Append('\n');
                }
                var rest = output.ToString();
                if (rest.EndsWith("\n\n", StringComparison.Ordinal) || rest == "\n") rest = rest[..^1];
                if (rest.Length > 0) await Emit(shell, id, rest);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or System.Net.WebSockets.WebSocketException)
        {
        }
        _shells.TryRemove(id, out _);
        try
        {
            await shell.Session.SendJsonAsync(new JsonObject { ["t"] = "xs", ["op"] = "term", ["id"] = id, ["exit"] = true });
        }
        catch (Exception)
        {
        }
    }

    static Task Emit(Shell shell, string id, string data) =>
        shell.Session.SendJsonAsync(new JsonObject { ["t"] = "xs", ["op"] = "term", ["id"] = id, ["data"] = data.Length > 60_000 ? data[..60_000] + "\n…(output cut)\n" : data });
}
