using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace RemoteDesktop.Core;

// One phone connection: handshake, then screen frames out and input/file requests in.
sealed class AgentSession : IAsyncDisposable
{
    const int MaxFramesInFlight = 3;
    const int FileChunk = 256 * 1024;
    const int FileWindow = 8;
    static readonly TimeSpan AuthTimeout = TimeSpan.FromMinutes(2);

    readonly AgentClient _agent;
    readonly IAgentHost _host;
    readonly string? _ip;
    readonly ClientWebSocket _ws = new();
    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly SemaphoreSlim _wake = new(0, 1);
    readonly ConcurrentDictionary<uint, Download> _downloads = new();
    readonly CancellationTokenSource _cts = new();
    SecureChannel? _channel;
    int _framesInFlight;
    int _forceFrame = 1;
    uint _frameId;
    string? _lastDesktop;

    volatile View _view = new(0, 1280, 0.6);

    sealed record View(int Screen, int MaxW, double Quality);

    sealed class Download
    {
        public readonly SemaphoreSlim Window = new(FileWindow, FileWindow);
        public readonly CancellationTokenSource Cancel = new();
    }

    public AgentSession(AgentClient agent, string? ip)
    {
        _agent = agent;
        _host = agent.Host;
        _ip = ip;
    }

    public async Task RunAsync(string relayUrl, CancellationToken outer)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outer, _cts.Token);
        var ct = linked.Token;
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await _ws.ConnectAsync(new Uri(relayUrl), ct);

        if (!await HandshakeAsync(ct)) return;

        var frames = Task.Run(() => FrameLoopAsync(ct), ct);
        try
        {
            while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var (type, data) = await WsUtil.ReceiveAsync(_ws, 1024 * 1024, ct);
                if (type == WebSocketMessageType.Close) break;
                if (type != WebSocketMessageType.Binary) throw new InvalidDataException("Unencrypted message after sign-in");
                var msg = Protocol.DecodeJson(_channel!.Open(data)) ?? throw new InvalidDataException("Unexpected message type");
                await HandleAsync(msg, ct);
            }
        }
        finally
        {
            _cts.Cancel();
            try
            {
                await frames;
            }
            catch
            {
                // frame loop ends with the session
            }
            Log.Write("[session] ended");
        }
    }

    // ---------- handshake ----------

    async Task<bool> HandshakeAsync(CancellationToken ct)
    {
        var cfg = _agent.Config;
        var salt = Convert.FromBase64String(cfg.PasswordSalt!);
        var pwKey = Convert.FromBase64String(cfg.PasswordKey!);
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ephRaw = Protocol.ExportRawPublic(eph.ExportParameters(false));
        var nonce = RandomNumberGenerator.GetBytes(32);
        var sig = Protocol.Sign(_agent.Identity, Protocol.HelloSignedData(ephRaw, nonce, salt, cfg.PasswordIterations));
        await WsUtil.SendTextAsync(_ws, new JsonObject
        {
            ["t"] = "hello",
            ["v"] = Protocol.Version,
            ["name"] = _host.Name,
            ["idKey"] = Convert.ToBase64String(_agent.IdKey),
            ["eph"] = Convert.ToBase64String(ephRaw),
            ["nonce"] = Convert.ToBase64String(nonce),
            ["salt"] = cfg.PasswordSalt,
            ["iterations"] = cfg.PasswordIterations,
            ["sig"] = Convert.ToBase64String(sig),
        }, ct);

        using var authTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        authTimeout.CancelAfter(AuthTimeout);
        var (type, data) = await WsUtil.ReceiveAsync(_ws, 64 * 1024, authTimeout.Token);
        if (type != WebSocketMessageType.Text || JsonNode.Parse(data) is not JsonObject auth || (string?)auth["t"] != "auth")
            return false;

        var wait = _agent.LockoutRemaining();
        if (wait > TimeSpan.Zero)
        {
            await DenyAsync("locked-out", wait, ct);
            return false;
        }

        var phoneEph = Convert.FromBase64String((string)auth["eph"]!);
        var key = Protocol.DeriveSessionKey(eph, phoneEph, pwKey, nonce, ephRaw, phoneEph);
        var channel = new SecureChannel(key, Protocol.DirAgent);
        CryptographicOperations.ZeroMemory(key);
        bool ok;
        try
        {
            var proof = Protocol.DecodeJson(channel.Open(Convert.FromBase64String((string)auth["proof"]!)));
            ok = (string?)proof?["t"] == "auth" && (string?)proof?["proof"] == Protocol.AuthProofText;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or System.Text.Json.JsonException)
        {
            ok = false;
        }

        if (!ok)
        {
            channel.Dispose();
            var failures = _agent.RecordFailure();
            Log.Write($"[session] wrong password from {_ip ?? "unknown"} ({failures} in a row)");
            await DenyAsync("password", _agent.LockoutRemaining(), ct);
            return false;
        }

        _channel = channel;
        _agent.RecordSuccess();
        Log.Write($"[session] phone connected from {_ip ?? "unknown"}");
        var screens = new JsonArray();
        foreach (var s in _host.Screens())
            screens.Add(new JsonObject { ["w"] = s.W, ["h"] = s.H, ["primary"] = s.Primary, ["name"] = s.Name });
        var primary = _host.Screens().Select((s, i) => (s, i)).FirstOrDefault(p => p.s.Primary).i;
        _view = _view with { Screen = primary };
        _lastDesktop = _host.DesktopState();
        await SendJsonAsync(new JsonObject
        {
            ["t"] = "welcome",
            ["v"] = Protocol.Version,
            ["name"] = _host.Name,
            ["screens"] = screens,
            ["status"] = new JsonObject { ["desktop"] = _lastDesktop },
        }, ct);
        return true;
    }

    async Task DenyAsync(string reason, TimeSpan retryAfter, CancellationToken ct)
    {
        await WsUtil.SendTextAsync(_ws, new JsonObject
        {
            ["t"] = "denied",
            ["reason"] = reason,
            ["retryAfter"] = (int)Math.Ceiling(retryAfter.TotalSeconds),
        }, ct);
        try
        {
            await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        }
        catch (WebSocketException)
        {
        }
    }

    // ---------- sending ----------

    async Task SendAsync(byte[] plain, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            var rec = _channel!.Seal(plain);
            await _ws.SendAsync(rec, WebSocketMessageType.Binary, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    Task SendJsonAsync(JsonObject msg, CancellationToken ct) => SendAsync(Protocol.EncodeJson(msg), ct);

    void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    // ---------- screen ----------

    async Task FrameLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // Status goes out even while frames are backed up.
            var desktop = _host.DesktopState();
            if (desktop != _lastDesktop)
            {
                _lastDesktop = desktop;
                Interlocked.Exchange(ref _forceFrame, 1);
                await SendJsonAsync(new JsonObject { ["t"] = "status", ["desktop"] = desktop }, ct);
            }
            if (Volatile.Read(ref _framesInFlight) >= MaxFramesInFlight)
            {
                await _wake.WaitAsync(1000, ct);
                continue;
            }
            var view = _view;
            var force = Interlocked.Exchange(ref _forceFrame, 0) == 1;
            CapturedFrame? frame = null;
            try
            {
                frame = await _host.CaptureAsync(view.Screen, view.MaxW, view.Quality, force, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Write($"[session] capture failed: {ex.Message}");
            }
            if (frame is not null)
            {
                Interlocked.Increment(ref _framesInFlight);
                var id = ++_frameId;
                await SendAsync(Protocol.EncodeFrameRects(id, frame.StreamW, frame.StreamH, frame.Rects), ct);
            }
            await _wake.WaitAsync(_host.FrameDelayMs(frame is not null), ct);
        }
    }

    // ---------- phone requests ----------

    async Task HandleAsync(JsonObject msg, CancellationToken ct)
    {
        switch ((string?)msg["t"])
        {
            case "ping":
                await SendJsonAsync(new JsonObject { ["t"] = "pong", ["ts"] = Num(msg["ts"], 0) }, ct);
                break;
            case "ack":
                if (Interlocked.Decrement(ref _framesInFlight) < 0) Interlocked.Exchange(ref _framesInFlight, 0);
                Wake();
                break;
            case "view":
            {
                var count = _host.Screens().Count;
                var screen = Int(msg["screen"], _view.Screen);
                if (screen < 0 || screen >= count) screen = _view.Screen;
                _view = new View(screen, (int)Math.Clamp(Num(msg["maxW"], _view.MaxW), 320, 3840), Math.Clamp(Num(msg["quality"], _view.Quality), 0.1, 0.95));
                Interlocked.Exchange(ref _forceFrame, 1);
                Wake();
                break;
            }
            case "mouse":
            {
                var k = (string?)msg["k"];
                if (k is "move" or "down" or "up")
                {
                    var b = Int(msg["b"], 0);
                    _host.Mouse(k, Math.Clamp(Num(msg["x"], 0), 0, 1), Math.Clamp(Num(msg["y"], 0), 0, 1), b is >= 0 and <= 2 ? b : 0, _view.Screen);
                    Wake();
                }
                break;
            }
            case "wheel":
                _host.Wheel(Math.Clamp(Num(msg["dx"], 0), -10000, 10000), Math.Clamp(Num(msg["dy"], 0), -10000, 10000));
                Wake();
                break;
            case "key":
            {
                var key = (string?)msg["key"];
                if (key is { Length: > 0 and <= 32 })
                {
                    var mods = (msg["mods"] as JsonArray)?.Select(m => (string?)m).Where(m => m is "ctrl" or "alt" or "shift" or "win").Select(m => m!).ToList() ?? [];
                    _host.Key(key, mods);
                    Wake();
                }
                break;
            }
            case "text":
                if (msg["s"] is JsonValue sv && sv.TryGetValue<string>(out var s) && s.Length <= 4096)
                {
                    _host.Text(s);
                    Wake();
                }
                break;
            case "sas":
                _host.SecureAttention();
                break;
            case "fs-drives":
                await SendJsonAsync(new JsonObject { ["t"] = "fs", ["rid"] = Rid(msg), ["ok"] = true, ["path"] = null, ["parent"] = null, ["entries"] = _agent.Files.Drives() }, ct);
                break;
            case "fs-list":
            {
                JsonObject reply;
                try
                {
                    reply = _agent.Files.List((string?)msg["path"] ?? "");
                    reply["ok"] = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
                {
                    reply = new JsonObject { ["ok"] = false, ["error"] = ex is UnauthorizedAccessException ? "Access denied" : ex.Message };
                }
                reply["t"] = "fs";
                reply["rid"] = Rid(msg);
                await SendJsonAsync(reply, ct);
                break;
            }
            case "fs-get":
            {
                var rid = Rid(msg);
                var path = (string?)msg["path"] ?? "";
                if (_downloads.TryAdd(rid, new Download())) _ = Task.Run(() => DownloadAsync(rid, path, ct), ct);
                break;
            }
            case "fs-ack":
                if (_downloads.TryGetValue(Rid(msg), out var d1))
                {
                    try
                    {
                        d1.Window.Release();
                    }
                    catch (SemaphoreFullException)
                    {
                    }
                }
                break;
            case "fs-cancel":
                if (_downloads.TryGetValue(Rid(msg), out var d2)) d2.Cancel.Cancel();
                break;
        }
    }

    async Task DownloadAsync(uint rid, string path, CancellationToken ct)
    {
        var d = _downloads[rid];
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, d.Cancel.Token);
        try
        {
            await using var file = _agent.Files.OpenRead(path);
            await SendJsonAsync(new JsonObject { ["t"] = "file-start", ["rid"] = rid, ["name"] = Path.GetFileName(file.Name), ["size"] = file.Length }, ct);
            var buffer = new byte[FileChunk];
            while (true)
            {
                await d.Window.WaitAsync(linked.Token);
                var n = await file.ReadAsync(buffer, linked.Token);
                if (n == 0) break;
                await SendAsync(Protocol.EncodeFileChunk(rid, buffer.AsSpan(0, n)), ct);
            }
            await SendJsonAsync(new JsonObject { ["t"] = "file-end", ["rid"] = rid }, ct);
        }
        catch (OperationCanceledException) when (d.Cancel.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            await SendJsonAsync(new JsonObject { ["t"] = "file-error", ["rid"] = rid, ["error"] = "cancelled" }, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            await SendJsonAsync(new JsonObject { ["t"] = "file-error", ["rid"] = rid, ["error"] = ex is UnauthorizedAccessException ? "Access denied" : ex.Message }, ct);
        }
        finally
        {
            _downloads.TryRemove(rid, out _);
        }
    }

    static uint Rid(JsonObject msg) => (uint)Math.Clamp(Num(msg["rid"], 0), 0, uint.MaxValue);

    static double Num(JsonNode? n, double fallback) =>
        n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : fallback;

    static int Int(JsonNode? n, int fallback) =>
        n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? (int)d : fallback;

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_ws.State == WebSocketState.Open)
        {
            try
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, t.Token);
            }
            catch
            {
                // already gone
            }
        }
        _ws.Dispose();
        _channel?.Dispose();
        _cts.Dispose();
    }
}
