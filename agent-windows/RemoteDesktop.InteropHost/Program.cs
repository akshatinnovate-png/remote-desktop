// Usage: InteropHost --server ws://127.0.0.1:1234 --password PW --state FILE --files DIR
// Prints "READY <code> <fingerprint>" once registered, then "EVENT <json>" per input.
using System.Text.Json.Nodes;
using RemoteDesktop.Core;

var opts = new Dictionary<string, string>();
for (int i = 0; i + 1 < args.Length; i += 2) opts[args[i].TrimStart('-')] = args[i + 1];

Log.Sink = line => Console.Error.WriteLine(line);
var cfg = AgentConfig.LoadOrCreate(opts["state"]);
cfg.ServerUrl = opts["server"];
if (opts.TryGetValue("password", out var pw)) cfg.SetPassword(pw);
if (opts.TryGetValue("code", out var code)) cfg.Code = code;
cfg.Save(opts["state"]);

var host = new FakeHost();
var ready = false;
var agent = new AgentClient(cfg, host, new FileService(opts["files"]), s =>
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

sealed class FakeHost : IAgentHost
{
    // Smallest useful stand-in for a JPEG: SOI ... EOI markers.
    static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0xFF, 0xD9];
    int _changes = 1;
    string _desktop = "normal";

    public string Name => "INTEROP-PC";
    public IReadOnlyList<ScreenInfo> Screens() => [new(1920, 1080, true, "Fake 1"), new(1280, 1024, false, "Fake 2")];
    public string DesktopState() => _desktop;
    public int FrameDelayMs(bool lastChanged) => 30;

    public Task<CapturedFrame?> CaptureAsync(int screen, int maxW, double quality, bool force, CancellationToken ct)
    {
        if (!force && Interlocked.Exchange(ref _changes, 0) == 0) return Task.FromResult<CapturedFrame?>(null);
        var s = Screens()[screen];
        var w = Math.Min(maxW, s.W);
        return Task.FromResult<CapturedFrame?>(new CapturedFrame(w, s.H * w / s.W, Jpeg));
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
}
