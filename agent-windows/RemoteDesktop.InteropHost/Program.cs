// Usage: InteropHost --server ws://127.0.0.1:1234 --password PW --state FILE --files DIR [--ai-url URL]
// Prints "READY <code> <fingerprint>" once registered, then "EVENT <json>" per input.
using System.Text.Json.Nodes;
using RemoteDesktop.Core;

if (args.FirstOrDefault() == "--selftest") return SelfTest.Run();
if (args.FirstOrDefault() == "--phone") return await PhoneCli.Run(args);

var opts = new Dictionary<string, string>();
for (int i = 0; i + 1 < args.Length; i += 2) opts[args[i].TrimStart('-')] = args[i + 1];

Log.Sink = line => Console.Error.WriteLine(line);
var cfg = AgentConfig.LoadOrCreate(opts["state"]);
cfg.ServerUrl = opts["server"];
if (opts.TryGetValue("password", out var pw)) cfg.SetPassword(pw);
if (opts.TryGetValue("code", out var code)) cfg.Code = code;
if (opts.TryGetValue("ai-url", out var aiUrl))
{
    cfg.AiBaseUrl = aiUrl;
    cfg.GroqApiKey = "test-key";
}
cfg.Save(opts["state"]);

var host = new FakeHost(opts["files"], opts.TryGetValue("jpeg", out var jpegPath) ? File.ReadAllBytes(jpegPath) : null);
var ready = false;
var agent = new AgentClient(cfg, host, new FileService(opts["files"]), Path.GetDirectoryName(Path.GetFullPath(opts["state"]))!, s =>
{
    if (s.Online && !ready)
    {
        ready = true;
        Console.WriteLine($"READY {cfg.Code} {cfg.Fingerprint().Replace(' ', '-')}");
    }
    else if (!s.Online) Console.WriteLine($"STATUS {s.Message}");
});
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
_ = Task.Run(() => { Console.In.ReadToEnd(); cts.Cancel(); }); // exit when the test closes stdin
await agent.RunAsync(cts.Token);
return 0;

static class SelfTest
{
    // Checks TileDiff on a 200x150 image (tiles of 64: columns at x 0/64/128/192, rows at y 0/64/128).
    public static int Run()
    {
        const int w = 200, h = 150, stride = w * 4;
        var checks = new (string Name, (int X, int Y)[] Pixels, TileDiff.Rect[] Expected)[]
        {
            ("no change", [], []),
            ("one pixel", [(70, 10)], [new(64, 0, 64, 64)]),
            ("run of tiles", [(5, 5), (70, 5), (130, 5)], [new(0, 0, 192, 64)]),
            ("vertical merge", [(10, 10), (10, 80)], [new(0, 0, 64, 128)]),
            ("partial edge tile", [(199, 149)], [new(192, 128, 8, 22)]),
            ("separate areas", [(10, 10), (199, 149)], [new(0, 0, 64, 64), new(192, 128, 8, 22)]),
        };
        var failed = 0;
        foreach (var (name, pixels, expected) in checks)
        {
            var prev = new byte[stride * h];
            var cur = new byte[stride * h];
            foreach (var (x, y) in pixels) cur[y * stride + x * 4 + 1] = 200;
            var got = TileDiff.Find(prev, cur, w, h, stride);
            var ok = got.SequenceEqual(expected);
            Console.WriteLine($"{(ok ? "ok" : "FAIL")} {name}: {string.Join(" ", got)}");
            if (!ok) failed++;
        }
        Console.WriteLine(failed == 0 ? "SELFTEST OK" : $"SELFTEST FAILED ({failed})");
        return failed == 0 ? 0 : 1;
    }
}

sealed class FakeHost(string filesRoot, byte[]? image) : IAgentHost
{
    string _clipboard = "";
    // Smallest useful stand-in for a JPEG: SOI ... EOI markers.
    // A real picture when given (--jpeg, for browser tests), else just the JPEG start/end markers.
    byte[] Jpeg => image ?? [0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0xFF, 0xD9];
    int _changes = 1;
    string _desktop = "normal";

    public string Name => "INTEROP-PC";
    public IReadOnlyList<ScreenInfo> Screens() => [new(1920, 1080, true, "Fake 1"), new(1280, 1024, false, "Fake 2")];
    public string DesktopState() => _desktop;
    public int FrameDelayMs(bool lastChanged) => 30;

    public Task<CapturedFrame?> CaptureAsync(int screen, int maxW, double quality, bool force, CancellationToken ct)
    {
        var changed = Interlocked.Exchange(ref _changes, 0) == 1;
        if (!force && !changed) return Task.FromResult<CapturedFrame?>(null);
        var s = Screens()[screen];
        var w = Math.Min(maxW, s.W);
        var h = s.H * w / s.W;
        // Full image when forced, otherwise a partial update like a real screen change.
        FrameRect[] rects = force ? [new(0, 0, w, h, Jpeg)] : [new(64, 128, 192, 64, Jpeg), new(0, h - 64, w, 64, Jpeg)];
        return Task.FromResult<CapturedFrame?>(new CapturedFrame(w, h, rects));
    }

    void Emit(JsonObject o)
    {
        Interlocked.Exchange(ref _changes, 1);
        lock (this) Console.WriteLine("EVENT " + o.ToJsonString());
    }

    public void Mouse(string kind, double x, double y, int button, int screen) =>
        Emit(new JsonObject { ["type"] = "mouse", ["k"] = kind, ["x"] = x, ["y"] = y, ["b"] = button, ["screen"] = screen });
    public void Wheel(double dx, double dy) => Emit(new JsonObject { ["type"] = "wheel", ["dx"] = dx, ["dy"] = dy });
    public void Key(string key, IReadOnlyList<string> mods) =>
        Emit(new JsonObject { ["type"] = "key", ["key"] = key, ["mods"] = new JsonArray(mods.Select(m => (JsonNode)m).ToArray()) });
    public void Text(string text) => Emit(new JsonObject { ["type"] = "text", ["s"] = text });
    public void SecureAttention()
    {
        _desktop = _desktop == "normal" ? "locked" : "normal";
        Emit(new JsonObject { ["type"] = "sas" });
    }

    public Task RunActionAsync(string name)
    {
        string[] known = ["lock", "sleep", "restart", "shutdown", "vol-up", "vol-down", "mute", "play-pause", "next", "prev", "alarm-start", "alarm-stop"];
        if (!known.Contains(name)) throw new InvalidOperationException($"Unknown action '{name}'.");
        Emit(new JsonObject { ["type"] = "action", ["name"] = name });
        return Task.CompletedTask;
    }

    public Task<JsonObject> SystemInfoAsync() => Task.FromResult(new JsonObject
    {
        ["battery"] = new JsonObject { ["percent"] = 76, ["charging"] = true },
        ["cpu"] = 12.5,
        ["memory"] = new JsonObject { ["used"] = 6L << 30, ["total"] = 16L << 30 },
        ["disks"] = new JsonArray(new JsonObject { ["name"] = "C:", ["free"] = 120L << 30, ["total"] = 512L << 30 }),
        ["uptime"] = 3600 * 5,
        ["user"] = "tester",
        ["os"] = "Fake Windows",
        ["volume"] = new JsonObject { ["level"] = 40, ["muted"] = false },
    });

    public JsonArray RunningApps() =>
    [
        new JsonObject { ["pid"] = 101, ["name"] = "notepad", ["title"] = "notes.txt - Notepad", ["mem"] = 20L << 20 },
        new JsonObject { ["pid"] = 202, ["name"] = "chrome", ["title"] = "News - Google Chrome", ["mem"] = 900L << 20 },
    ];

    public void CloseApp(int pid)
    {
        if (pid is not (101 or 202)) throw new InvalidOperationException("That app is not running.");
        Emit(new JsonObject { ["type"] = "close", ["pid"] = pid });
    }

    public Task<string> GetClipboardAsync() => Task.FromResult(_clipboard);

    public Task SetClipboardAsync(string text)
    {
        _clipboard = text;
        Emit(new JsonObject { ["type"] = "clipboard", ["text"] = text });
        return Task.CompletedTask;
    }

    public string UploadFolder() => Path.Combine(filesRoot, "uploads");

    public IReadOnlyList<string> SearchRoots() => [filesRoot];
}

// Find-my-phone from the PC side, for tests:
//   --phone <pair|ring|stop|locate|last> --state FILE --device CODE  (the state's PC must be registered)
static class PhoneCli
{
    public static async Task<int> Run(string[] args)
    {
        var op = args[1];
        var opts = new Dictionary<string, string>();
        for (int i = 2; i + 1 < args.Length; i += 2) opts[args[i].TrimStart('-')] = args[i + 1];
        var cfg = AgentConfig.Load(opts["state"])!;
        try
        {
            await using var link = await PhoneLink.ConnectAsync(cfg);
            JsonNode? result;
            if (op == "pair")
            {
                var phone = await link.PairAsync(opts["device"]);
                cfg.Phones.RemoveAll(p => p.Code == phone.Code);
                cfg.Phones.Add(phone);
                cfg.Save(opts["state"]);
                result = new JsonObject { ["ok"] = true, ["code"] = phone.Code, ["name"] = phone.Name };
            }
            else if (op == "screen")
            {
                var phone = cfg.Phones.Single(p => p.Code == PhoneLink.NormalizeCode(opts["device"]));
                var frames = 0;
                var first = (W: 0, H: 0, Len: 0);
                var notes = new System.Collections.Concurrent.ConcurrentQueue<string>();
                await using var session = await link.StartScreenAsync(phone, (w, h, jpeg) =>
                {
                    if (Interlocked.Increment(ref frames) == 1) first = (w, h, jpeg.Length);
                }, notes.Enqueue);
                var tap = await session.TapAsync(0.5, 0.25);
                await session.GlobalAsync("home");
                var wake = await session.WakeAsync();
                await Task.Delay(500);
                await session.StopAsync();
                result = new JsonObject
                {
                    ["ok"] = true, ["frames"] = frames, ["w"] = first.W, ["h"] = first.H, ["jpegLen"] = first.Len,
                    ["tap"] = tap, ["wake"] = wake, ["notes"] = new JsonArray(notes.Select(n => (JsonNode)n).ToArray()),
                };
            }
            else
            {
                var phone = cfg.Phones.Single(p => p.Code == PhoneLink.NormalizeCode(opts["device"]));
                result = op == "last" ? await link.LastSeenAsync(phone) : await link.CommandAsync(phone, op);
            }
            cfg.Save(opts["state"]); // keeps the generated report key
            Console.WriteLine("RESULT " + (result?.ToJsonString() ?? "null"));
            return 0;
        }
        catch (PhoneException ex)
        {
            Console.WriteLine("RESULT " + new JsonObject { ["ok"] = false, ["exception"] = ex.Message }.ToJsonString());
            return 0;
        }
    }
}
