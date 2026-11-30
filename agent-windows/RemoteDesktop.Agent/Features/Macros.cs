using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent.Features;

// One-tap macros: a named list of steps run in order on the PC.
//   { kind: "action", name }    lock, sleep, restart, shutdown, vol-up, mute, play-pause, alarm-start ...
//   { kind: "open", target }    a web address, file, folder or app (as the signed-in user)
//   { kind: "ps", script }      a PowerShell command (as the signed-in user)
//   { kind: "keys", combo }     a shortcut such as "win+d" or "ctrl+shift+Escape"
//   { kind: "text", text }      types text
//   { kind: "wait", sec }       pause (up to 24 hours, e.g. "shut down in 1 hour")
// A macro runs in the background; running ones can be cancelled.
sealed class Macros(WindowsFeatures f)
{
    readonly ConcurrentDictionary<string, (string Name, DateTime Started, CancellationTokenSource Cts)> _running = new();

    public static readonly JsonArray Presets = new(
        Preset("Shut down in 1 hour", Step("wait", "sec", 3600), Step("action", "name", "shutdown")),
        Preset("Show desktop", Step("keys", "combo", "win+d")),
        Preset("Study setup", Step("open", "target", "https://www.google.com"), Step("action", "name", "mute")),
        Preset("Lock in 5 minutes", Step("wait", "sec", 300), Step("action", "name", "lock")));

    static JsonNode Preset(string name, params JsonObject[] steps) => new JsonObject { ["name"] = name, ["steps"] = new JsonArray(steps.Select(s => (JsonNode)s).ToArray()) };

    static JsonObject Step(string kind, string key, JsonNode value) => new() { ["kind"] = kind, [key] = value };

    public JsonArray Running() => new(_running.Select(r => (JsonNode)new JsonObject
    {
        ["run"] = r.Key,
        ["name"] = r.Value.Name,
        ["started"] = new DateTimeOffset(r.Value.Started).ToUnixTimeMilliseconds(),
    }).ToArray());

    public static JsonObject Validate(JsonObject macro)
    {
        var name = ((string?)macro["name"] ?? "").Trim();
        if (name.Length is 0 or > 60) throw new FeatureException("Give the macro a name (up to 60 characters).");
        var steps = macro["steps"] as JsonArray ?? [];
        if (steps.Count is 0 or > 30) throw new FeatureException("A macro needs 1 to 30 steps.");
        foreach (var s in steps.OfType<JsonObject>())
        {
            var kind = (string?)s["kind"];
            if (kind is not ("action" or "open" or "ps" or "keys" or "text" or "wait")) throw new FeatureException($"Unknown step \"{kind}\".");
        }
        return new JsonObject { ["id"] = (string?)macro["id"], ["name"] = name, ["steps"] = steps.DeepClone() };
    }

    public string Start(string id, ISessionSink? session)
    {
        var macro = f.Store.List("macros").OfType<JsonObject>().FirstOrDefault(m => (string?)m["id"] == id)
                    ?? throw new FeatureException("That macro no longer exists.");
        var run = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var cts = new CancellationTokenSource();
        _running[run] = ((string?)macro["name"] ?? "Macro", DateTime.Now, cts);
        _ = Task.Run(async () =>
        {
            string? error = null;
            try
            {
                await RunStepsAsync(macro, cts.Token);
            }
            catch (OperationCanceledException)
            {
                error = "cancelled";
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            _running.TryRemove(run, out _);
            cts.Dispose();
            f.Event("macro", "Macro finished", $"\"{macro["name"]}\" {(error is null ? "finished" : $"stopped: {error}")}.", false);
            if (session is not null && !session.Closed.IsCancellationRequested)
            {
                try
                {
                    await session.SendJsonAsync(new JsonObject { ["t"] = "xs", ["op"] = "macro", ["run"] = run, ["done"] = true, ["error"] = error });
                }
                catch (Exception)
                {
                }
            }
        });
        return run;
    }

    // For schedules and the assistant: runs to the end (or until cancelled).
    public async Task RunAsync(string id, ISessionSink? session, CancellationToken ct)
    {
        var macro = f.Store.List("macros").OfType<JsonObject>().FirstOrDefault(m => (string?)m["id"] == id)
                    ?? throw new FeatureException("That macro no longer exists.");
        await RunStepsAsync(macro, ct);
    }

    public bool Cancel(string run)
    {
        if (!_running.TryGetValue(run, out var r)) return false;
        r.Cts.Cancel();
        return true;
    }

    async Task RunStepsAsync(JsonObject macro, CancellationToken ct)
    {
        foreach (var s in (macro["steps"] as JsonArray ?? []).OfType<JsonObject>())
        {
            ct.ThrowIfCancellationRequested();
            switch ((string?)s["kind"])
            {
                case "action":
                    await f.Host.RunActionAsync((string?)s["name"] ?? "");
                    break;
                case "open":
                    RunAs.Open((string?)s["target"] ?? "");
                    break;
                case "ps":
                    await RunAs.PowerShellAsync((string?)s["script"] ?? "", TimeSpan.FromMinutes(5));
                    break;
                case "keys":
                {
                    var parts = ((string?)s["combo"] ?? "").Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0) break;
                    f.Host.Key(parts[^1], parts[..^1].Select(p => p.ToLowerInvariant()).ToList());
                    await Task.Delay(150, ct);
                    break;
                }
                case "text":
                    f.Host.Text((string?)s["text"] ?? "");
                    break;
                case "wait":
                {
                    var sec = Math.Clamp((double?)s["sec"] ?? 1, 0, 24 * 3600);
                    await Task.Delay(TimeSpan.FromSeconds(sec), ct);
                    break;
                }
            }
        }
    }
}
