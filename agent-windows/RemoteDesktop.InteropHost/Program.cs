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

    public IFeatureHost? Features { get; } = new FakeFeatures();
}

// A few of the Windows app's extra features, faked, so the phone side and the protocol can be tested.
sealed class FakeFeatures : IFeatureHost
{
    readonly List<JsonObject> _macros = [];
    bool _curtain;
    public readonly List<string> Keys = [];

    public IReadOnlyCollection<string> Ops { get; } = new HashSet<string>
    {
        "curtain", "open", "keyx", "term-start", "term-in", "term-stop", "term-break", "macro-list", "macro-save", "macro-run", "macro-delete", "macro-cancel",
        "sched-list", "activity", "alert-settings", "cam-list", "cam-start", "cam-stop", "captures", "locate", "phones", "prox", "ask",
    };

    public async Task<JsonObject> CallAsync(string op, JsonObject a, ISessionSink session, CancellationToken ct)
    {
        switch (op)
        {
            case "curtain":
                _curtain = (bool?)a["on"] ?? false;
                return new JsonObject { ["on"] = _curtain };
            case "open":
                if (((string?)a["target"] ?? "").Length == 0) throw new FeatureException("Nothing to open.");
                return [];
            case "keyx":
                Keys.Add($"{a["key"]}:{a["down"]}");
                return new JsonObject { ["count"] = Keys.Count };
            case "term-start":
                return new JsonObject { ["id"] = "t1", ["admin"] = (bool?)a["admin"] ?? false };
            case "term-in":
            {
                var cmd = (string?)a["cmd"] ?? "";
                _ = Task.Run(async () =>
                {
                    await session.SendJsonAsync(new JsonObject { ["t"] = "xs", ["op"] = "term", ["id"] = "t1", ["data"] = $"you typed: {cmd}\n" });
                    await session.SendJsonAsync(new JsonObject { ["t"] = "xs", ["op"] = "term", ["id"] = "t1", ["done"] = true, ["cwd"] = @"C:\Users\test" });
                }, ct);
                return [];
            }
            case "term-stop":
            case "term-break":
            case "macro-delete":
            case "macro-cancel":
            case "alert-settings":
            case "cam-stop":
            case "prox":
                return new JsonObject { ["id"] = "t1", ["prox"] = new JsonObject { ["on"] = (bool?)a["on"] ?? false } };
            case "macro-list":
                return new JsonObject { ["macros"] = new JsonArray(_macros.Select(m => (JsonNode)m.DeepClone()).ToArray()), ["running"] = new JsonArray(), ["presets"] = new JsonArray(new JsonObject { ["name"] = "Show desktop", ["steps"] = new JsonArray(new JsonObject { ["kind"] = "keys", ["combo"] = "win+d" }) }) };
            case "macro-save":
            {
                var m = (JsonObject)a["macro"]!.DeepClone();
                m["id"] = $"m{_macros.Count + 1}";
                _macros.Add(m);
                return new JsonObject { ["macro"] = m.DeepClone() };
            }
            case "macro-run":
                _ = Task.Run(async () =>
                {
                    await Task.Delay(100, ct);
                    await session.SendJsonAsync(new JsonObject { ["t"] = "xs", ["op"] = "macro", ["run"] = "r1", ["done"] = true });
                }, ct);
                return new JsonObject { ["run"] = "r1" };
            case "sched-list":
                return new JsonObject { ["schedules"] = new JsonArray(new JsonObject { ["id"] = "s1", ["time"] = "23:00", ["days"] = new JsonArray(1, 2, 3, 4, 5), ["action"] = "lock" }), ["limits"] = new JsonArray(new JsonObject { ["id"] = "l1", ["app"] = "game.exe", ["from"] = "21:00", ["to"] = "07:00" }) };
            case "activity":
                return new JsonObject
                {
                    ["events"] = new JsonArray(
                        new JsonObject { ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["kind"] = "usb", ["text"] = "A USB drive was plugged in: E: \"KINGSTON\" (29 GB)." },
                        new JsonObject { ["at"] = DateTimeOffset.UtcNow.AddMinutes(-40).ToUnixTimeMilliseconds(), ["kind"] = "intruder", ["text"] = "Someone typed a wrong Windows password. Photo taken." },
                        new JsonObject { ["at"] = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds(), ["kind"] = "connect", ["text"] = "A phone connected." }),
                    ["alerts"] = new JsonObject { ["usb"] = true, ["signin"] = true, ["installs"] = false, ["limits"] = true, ["intruder"] = true, ["wrongpw"] = true },
                };
            case "cam-list":
                return new JsonObject { ["cameras"] = new JsonArray(new JsonObject { ["id"] = "c1", ["name"] = "Integrated Camera" }), ["cctv"] = false, ["sensitivity"] = 3 };
            case "cam-start":
                _ = Task.Run(async () =>
                {
                    for (uint i = 1; i <= 3 && !session.Closed.IsCancellationRequested; i++)
                    {
                        await session.SendMediaAsync(Protocol.MediaCamera, i, 0, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
                        await Task.Delay(50, ct);
                    }
                }, ct);
                return new JsonObject { ["w"] = 640, ["h"] = 360 };
            case "captures":
                return new JsonObject { ["items"] = new JsonArray() };
            case "locate":
                return new JsonObject { ["lat"] = 12.9716, ["lon"] = 77.5946, ["acc"] = 25, ["source"] = "WiFi", ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            case "phones":
                return new JsonObject { ["phones"] = new JsonArray(new JsonObject { ["code"] = "ABCD", ["name"] = "Pixel 8", ["near"] = true, ["rssi"] = -58 }), ["prox"] = new JsonObject { ["on"] = false, ["seconds"] = 60 } };
            case "ask":
                return new JsonObject { ["allowed"] = await session.ConfirmAsync("Allow this?", "The test asks a question.") };
        }
        throw new FeatureException("Unknown op.");
    }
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
            else if (op == "agent")
            {
                // The PC's assistant operates the phone (fake AI at --ai).
                var phone = cfg.Phones.Single(p => p.Code == PhoneLink.NormalizeCode(opts["device"]));
                cfg.GroqApiKey = "test";
                cfg.AiBaseUrl = opts["ai"];
                await using var session = await link.StartScreenAsync(phone, (_, _, _) => { });
                var steps = new JsonArray();
                var asked = new JsonArray();
                using var http = new HttpClient();
                var agent = new PhoneAgent(cfg, http, session);
                var answer = await agent.AskAsync("Send the message", s => { steps.Add(s); return Task.CompletedTask; }, q => { asked.Add(q); return Task.FromResult(true); }, CancellationToken.None);
                await session.StopAsync();
                result = new JsonObject { ["ok"] = true, ["answer"] = answer, ["steps"] = steps, ["asked"] = asked };
            }
            else if (op == "events")
            {
                // Waits for one event from the paired phone, then sends it an alert with a photo.
                var phone = cfg.Phones.Single(p => p.Code == PhoneLink.NormalizeCode(opts["device"]));
                var got = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                link.FindPhone = code => cfg.Phones.FirstOrDefault(p => p.Code == code);
                link.PhoneEvent += (p, ev) => got.TrySetResult(ev);
                await link.SubscribeAsync(phone.Code);
                Console.WriteLine("SUBSCRIBED");
                var done = await Task.WhenAny(got.Task, Task.Delay(10_000));
                var alert = await link.CommandAsync(phone, "alert", new JsonObject { ["title"] = "Test alert", ["body"] = "body", ["photo"] = Convert.ToBase64String(new byte[50_000]) });
                result = new JsonObject { ["ok"] = true, ["event"] = done == got.Task ? got.Task.Result.DeepClone() : null, ["alert"] = alert };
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
