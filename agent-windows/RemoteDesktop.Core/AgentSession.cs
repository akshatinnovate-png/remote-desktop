using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace RemoteDesktop.Core;

// One phone connection: handshake, then screen frames out and requests in.
// Owners can do everything; guests (from a share link) only see the screen and,
// with "control" permission, use mouse and keyboard.
sealed class AgentSession : IAsyncDisposable, IAssistantUi, ISessionSink
{
    const int MaxFramesInFlight = 3;
    const int FileChunk = 256 * 1024;
    const int FileWindow = 8;
    const long MaxUpload = 4L * 1024 * 1024 * 1024;
    static readonly TimeSpan AuthTimeout = TimeSpan.FromMinutes(2);

    readonly AgentClient _agent;
    readonly IAgentHost _host;
    readonly string? _ip;
    readonly ClientWebSocket _ws = new();
    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly SemaphoreSlim _wake = new(0, 1);
    readonly ConcurrentDictionary<uint, Download> _downloads = new();
    readonly ConcurrentDictionary<uint, Upload> _uploads = new();
    readonly ConcurrentDictionary<uint, CancellationTokenSource> _searches = new();
    readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _confirms = new();
    readonly CancellationTokenSource _cts = new();
    SecureChannel? _channel;
    int _framesInFlight;
    int _forceFrame = 1;
    uint _frameId;
    uint _offerId = 0x80000000; // ids for downloads the PC starts (assistant), apart from the phone's
    string? _lastDesktop;
    volatile bool _streaming = true;
    string _role = "owner";
    string _perm = "control";
    string? _guestId;
    string? _device;
    Assistant? _assistant;
    int _aiBusy;
    CancellationToken _ct;

    volatile View _view = new(0, 1280, 0.6);

    sealed record View(int Screen, int MaxW, double Quality);

    sealed class Download
    {
        public readonly SemaphoreSlim Window = new(FileWindow, FileWindow);
        public readonly CancellationTokenSource Cancel = new();
    }

    sealed class Upload(FileStream stream, string path, long size)
    {
        public FileStream Stream { get; } = stream;
        public string Path { get; } = path;
        public long Size { get; } = size;
        public long Received;
    }

    public AgentSession(AgentClient agent, string? ip)
    {
        _agent = agent;
        _host = agent.Host;
        _ip = ip;
    }

    readonly string _id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));

    // ---------- ISessionSink (for features) ----------

    string ISessionSink.Id => _id;
    CancellationToken ISessionSink.Closed => _cts.Token;
    Task ISessionSink.SendJsonAsync(JsonObject msg) => SendJsonAsync(msg, _ct);
    Task ISessionSink.SendMediaAsync(byte channel, uint seq, byte flags, ReadOnlyMemory<byte> payload) =>
        SendAsync(Protocol.EncodeMedia(channel, seq, flags, payload.Span), _ct);
    Task<bool> ISessionSink.ConfirmAsync(string title, string detail) => ConfirmAsync(title, detail);

    bool IsOwner => _role == "owner";
    bool CanControl => IsOwner || _perm == "control";

    public async Task RunAsync(string relayUrl, CancellationToken outer)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outer, _cts.Token);
        var ct = linked.Token;
        _ct = ct;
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
                var plain = _channel!.Open(data);
                if (plain.Length > 0 && plain[0] == Protocol.MsgFileChunk)
                {
                    await UploadChunkAsync(plain, ct);
                    continue;
                }
                var msg = Protocol.DecodeJson(plain) ?? throw new InvalidDataException("Unexpected message type");
                await HandleAsync(msg, ct);
            }
        }
        finally
        {
            _cts.Cancel();
            foreach (var c in _confirms.Values) c.TrySetResult(false);
            foreach (var up in _uploads.Values)
            {
                // A half-finished upload is useless: remove it.
                await up.Stream.DisposeAsync();
                TryDelete(up.Path);
            }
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

        // Owner: key from the password. Guest: key from the share link's secret.
        byte[] pwKey;
        GuestStore.Guest? guest = null;
        if ((string?)auth["guest"] is { } guestId)
        {
            guest = _agent.Guests.Find(guestId);
            if (guest is null)
            {
                await DenyAsync("guest-expired", TimeSpan.Zero, ct);
                return false;
            }
            pwKey = Convert.FromBase64String(guest.KeyHash);
        }
        else
        {
            pwKey = Convert.FromBase64String(cfg.PasswordKey!);
        }

        var phoneEph = Convert.FromBase64String((string)auth["eph"]!);
        var key = Protocol.DeriveSessionKey(eph, phoneEph, pwKey, nonce, ephRaw, phoneEph);
        var channel = new SecureChannel(key, Protocol.DirAgent);
        CryptographicOperations.ZeroMemory(key);
        JsonObject? proof = null;
        try
        {
            proof = Protocol.DecodeJson(channel.Open(Convert.FromBase64String((string)auth["proof"]!)));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or System.Text.Json.JsonException)
        {
        }
        var ok = (string?)proof?["t"] == "auth" && (string?)proof?["proof"] == Protocol.AuthProofText;

        if (!ok)
        {
            channel.Dispose();
            var failures = _agent.RecordFailure();
            Log.Write($"[session] wrong password from {_ip ?? "unknown"} ({failures} in a row)");
            _agent.Activity?.Invoke("wrongpw", $"Wrong app password typed{(_ip is null ? "" : $" from {_ip}")}.");
            _ = _agent.NotifyAsync("Wrong password", $"Someone typed a wrong password for {_host.Name}{(_ip is null ? "" : $" from {_ip}")}.");
            await DenyAsync(guest is null ? "password" : "guest-expired", _agent.LockoutRemaining(), ct);
            return false;
        }

        _channel = channel;
        _agent.RecordSuccess();
        if (guest is not null)
        {
            _role = "guest";
            _perm = guest.Perm;
            _guestId = guest.Id;
        }
        _device = (string?)proof?["device"];
        Log.Write($"[session] {_role} connected from {_ip ?? "unknown"}");
        _agent.Activity?.Invoke("connect", guest is null ? $"A phone connected{(_ip is null ? "" : $" from {_ip}")}." : $"Guest link \"{guest.Label}\" connected ({guest.Perm}).");
        _ = _agent.NotifyAsync(
            guest is null ? "Phone connected" : "Guest connected",
            guest is null ? $"A phone connected to {_host.Name}{(_ip is null ? "" : $" from {_ip}")}." : $"Guest link \"{guest.Label}\" is being used ({guest.Perm}).",
            _device);

        var screens = new JsonArray();
        foreach (var s in _host.Screens())
            screens.Add(new JsonObject { ["w"] = s.W, ["h"] = s.H, ["primary"] = s.Primary, ["name"] = s.Name });
        var primary = _host.Screens().Select((s, i) => (s, i)).FirstOrDefault(p => p.s.Primary).i;
        _view = _view with { Screen = primary };
        _lastDesktop = _host.DesktopState();
        var welcome = new JsonObject
        {
            ["t"] = "welcome",
            ["v"] = Protocol.Version,
            ["name"] = _host.Name,
            ["screens"] = screens,
            ["status"] = new JsonObject { ["desktop"] = _lastDesktop },
            ["role"] = _role,
            ["perm"] = _perm,
            ["features"] = IsOwner
                ? new JsonArray("screen", "files", "search", "upload", "clipboard", "actions", "status", "apps", "guests", "alerts", "ai", "ai-voice", "ai-agent", "x")
                : new JsonArray("screen"),
            ["ops"] = IsOwner && _host.Features is { } fh ? new JsonArray(fh.Ops.Select(o => (JsonNode)o).ToArray()) : new JsonArray(),
            ["ai"] = IsOwner && cfg.HasAi,
            ["alerts"] = IsOwner && _device is not null && _agent.Push.Has(_device),
        };
        if (guest is not null) welcome["expires"] = new DateTimeOffset(guest.ExpiresUtc).ToUnixTimeMilliseconds();
        await SendJsonAsync(welcome, ct);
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
            // Not looking at the screen (dashboard, files, assistant): don't use data on it.
            if (!_streaming || Volatile.Read(ref _framesInFlight) >= MaxFramesInFlight)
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
        var t = (string?)msg["t"];
        // Everyone: screen viewing.
        switch (t)
        {
            case "ping":
                await SendJsonAsync(new JsonObject { ["t"] = "pong", ["ts"] = Num(msg["ts"], 0) }, ct);
                return;
            case "ack":
                if (Interlocked.Decrement(ref _framesInFlight) < 0) Interlocked.Exchange(ref _framesInFlight, 0);
                Wake();
                return;
            case "stream":
                _streaming = msg["on"] is JsonValue v && v.TryGetValue<bool>(out var on) && on;
                if (_streaming)
                {
                    Interlocked.Exchange(ref _framesInFlight, 0);
                    Interlocked.Exchange(ref _forceFrame, 1);
                }
                Wake();
                return;
            case "view":
            {
                var count = _host.Screens().Count;
                var screen = Int(msg["screen"], _view.Screen);
                if (screen < 0 || screen >= count) screen = _view.Screen;
                _view = new View(screen, (int)Math.Clamp(Num(msg["maxW"], _view.MaxW), 320, 3840), Math.Clamp(Num(msg["quality"], _view.Quality), 0.1, 0.95));
                Interlocked.Exchange(ref _forceFrame, 1);
                Wake();
                return;
            }
        }

        // A guest link may have been revoked or expired while in use.
        if (!IsOwner && _agent.Guests.Find(_guestId!) is null)
        {
            Log.Write("[session] guest access ended");
            _cts.Cancel();
            return;
        }

        // Owners and guests with control: mouse and keyboard.
        if (CanControl)
        {
            switch (t)
            {
                case "mouse":
                {
                    var k = (string?)msg["k"];
                    if (k is "move" or "down" or "up")
                    {
                        var b = Int(msg["b"], 0);
                        _host.Mouse(k, Math.Clamp(Num(msg["x"], 0), 0, 1), Math.Clamp(Num(msg["y"], 0), 0, 1), b is >= 0 and <= 2 ? b : 0, _view.Screen);
                        Wake();
                    }
                    return;
                }
                case "wheel":
                    _host.Wheel(Math.Clamp(Num(msg["dx"], 0), -10000, 10000), Math.Clamp(Num(msg["dy"], 0), -10000, 10000));
                    Wake();
                    return;
                case "key":
                {
                    var key = (string?)msg["key"];
                    if (key is { Length: > 0 and <= 32 })
                    {
                        var mods = (msg["mods"] as JsonArray)?.Select(m => (string?)m).Where(m => m is "ctrl" or "alt" or "shift" or "win").Select(m => m!).ToList() ?? [];
                        _host.Key(key, mods);
                        Wake();
                    }
                    return;
                }
                case "text":
                    if (msg["s"] is JsonValue sv && sv.TryGetValue<string>(out var s) && s.Length <= 4096)
                    {
                        _host.Text(s);
                        Wake();
                    }
                    return;
                case "sas":
                    _host.SecureAttention();
                    return;
            }
        }

        if (!IsOwner) return; // everything below is for the owner only

        var rid = Rid(msg);
        switch (t)
        {
            // ----- files -----
            case "fs-drives":
                await SendJsonAsync(new JsonObject { ["t"] = "fs", ["rid"] = rid, ["ok"] = true, ["path"] = null, ["parent"] = null, ["entries"] = _agent.Files.Drives() }, ct);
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
                reply["rid"] = rid;
                await SendJsonAsync(reply, ct);
                break;
            }
            case "fs-get":
            {
                var path = (string?)msg["path"] ?? "";
                if (_downloads.TryAdd(rid, new Download())) _ = Task.Run(() => DownloadAsync(rid, path, ct), ct);
                break;
            }
            case "fs-ack":
                if (_downloads.TryGetValue(rid, out var d1))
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
                if (_downloads.TryGetValue(rid, out var d2)) d2.Cancel.Cancel();
                break;
            case "fs-search":
            {
                var q = ((string?)msg["q"] ?? "").Trim();
                if (q.Length == 0 || q.Length > 100) break;
                var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                if (_searches.TryAdd(rid, cts)) _ = Task.Run(() => SearchAsync(rid, q, cts), ct);
                break;
            }
            case "fs-search-cancel":
                if (_searches.TryGetValue(rid, out var sc)) sc.Cancel();
                break;
            case "up-start":
                await UploadStartAsync(rid, msg, ct);
                break;
            case "up-end":
                await UploadEndAsync(rid, ct);
                break;
            case "up-cancel":
                if (_uploads.TryRemove(rid, out var cancelled))
                {
                    await cancelled.Stream.DisposeAsync();
                    TryDelete(cancelled.Path);
                }
                break;

            // ----- dashboard -----
            case "action":
            {
                var name = (string?)msg["name"] ?? "";
                await ReplyAsync(rid, async () => await _host.RunActionAsync(name), ct);
                break;
            }
            case "sysinfo":
            {
                JsonObject reply;
                try
                {
                    reply = await _host.SystemInfoAsync();
                    reply["ok"] = true;
                }
                catch (Exception ex)
                {
                    reply = new JsonObject { ["ok"] = false, ["error"] = ex.Message };
                }
                reply["t"] = "sysinfo";
                reply["rid"] = rid;
                await SendJsonAsync(reply, ct);
                break;
            }
            case "apps":
                await SendJsonAsync(new JsonObject { ["t"] = "apps", ["rid"] = rid, ["apps"] = _host.RunningApps() }, ct);
                break;
            case "app-close":
                await ReplyAsync(rid, () =>
                {
                    _host.CloseApp(Int(msg["pid"], -1));
                    return Task.CompletedTask;
                }, ct);
                break;
            case "clip-get":
            {
                string text;
                try
                {
                    text = await _host.GetClipboardAsync();
                }
                catch (Exception ex)
                {
                    await SendJsonAsync(new JsonObject { ["t"] = "result", ["rid"] = rid, ["ok"] = false, ["error"] = ex.Message }, ct);
                    break;
                }
                await SendJsonAsync(new JsonObject { ["t"] = "clip", ["rid"] = rid, ["text"] = text.Length > 100_000 ? text[..100_000] : text }, ct);
                break;
            }
            case "clip-set":
            {
                var text = (string?)msg["text"] ?? "";
                if (text.Length > 100_000) text = text[..100_000];
                await ReplyAsync(rid, () => _host.SetClipboardAsync(text), ct);
                break;
            }

            // ----- security -----
            case "guest-create":
            {
                var hours = Math.Clamp(Num(msg["hours"], 1), 0.25, 24 * 7);
                var label = ((string?)msg["label"] ?? "Guest").Trim();
                var (guest, secret) = _agent.Guests.Create(TimeSpan.FromHours(hours), (string?)msg["perm"] ?? "view", label.Length == 0 ? "Guest" : label);
                await SendJsonAsync(new JsonObject
                {
                    ["t"] = "guest",
                    ["rid"] = rid,
                    ["id"] = guest.Id,
                    ["secret"] = secret,
                    ["perm"] = guest.Perm,
                    ["label"] = guest.Label,
                    ["expires"] = new DateTimeOffset(guest.ExpiresUtc).ToUnixTimeMilliseconds(),
                }, ct);
                break;
            }
            case "guest-list":
            {
                var list = new JsonArray(_agent.Guests.Active().Select(g => (JsonNode)new JsonObject
                {
                    ["id"] = g.Id,
                    ["perm"] = g.Perm,
                    ["label"] = g.Label,
                    ["expires"] = new DateTimeOffset(g.ExpiresUtc).ToUnixTimeMilliseconds(),
                }).ToArray());
                await SendJsonAsync(new JsonObject { ["t"] = "guests", ["rid"] = rid, ["guests"] = list }, ct);
                break;
            }
            case "guest-revoke":
                await ReplyAsync(rid, () =>
                {
                    if (!_agent.Guests.Revoke((string?)msg["id"] ?? "")) throw new InvalidOperationException("That link no longer exists.");
                    return Task.CompletedTask;
                }, ct);
                break;
            case "alerts":
            {
                // Turn security alerts on (with a Web Push subscription) or off for this phone.
                if (_device is null)
                {
                    await SendJsonAsync(new JsonObject { ["t"] = "result", ["rid"] = rid, ["ok"] = false, ["error"] = "Update the phone page and reconnect." }, ct);
                    break;
                }
                var sub = msg["sub"] as JsonObject;
                await ReplyAsync(rid, () =>
                {
                    if (sub is not null && ((string?)sub["endpoint"] is not { Length: > 0 and < 2000 } ep || !ep.StartsWith("https://", StringComparison.Ordinal)))
                        throw new ArgumentException("Invalid subscription.");
                    _agent.Push.Set(_device, (JsonObject?)sub?.DeepClone());
                    return Task.CompletedTask;
                }, ct);
                break;
            }

            // ----- assistant -----
            case "ai":
            case "ai-voice":
            {
                var text = ((string?)msg["text"] ?? "").Trim();
                byte[]? audio = null;
                if (t == "ai-voice")
                {
                    try
                    {
                        audio = Convert.FromBase64String((string?)msg["audio"] ?? "");
                    }
                    catch (FormatException)
                    {
                    }
                    if (audio is not { Length: > 100 and < 8 * 1024 * 1024 }) break;
                }
                else if (text.Length == 0 || text.Length > 2000) break;
                if (!_agent.Config.HasAi)
                {
                    await SendJsonAsync(new JsonObject { ["t"] = "ai-error", ["rid"] = rid, ["error"] = "The assistant is off. Add a Groq API key in the PC app." }, ct);
                    break;
                }
                if (Interlocked.Exchange(ref _aiBusy, 1) == 1)
                {
                    await SendJsonAsync(new JsonObject { ["t"] = "ai-error", ["rid"] = rid, ["error"] = "Still working on the last request." }, ct);
                    break;
                }
                _assistant ??= new Assistant(_agent.Config, _host, _agent.Files, _agent.Http);
                var agentMode = msg["agent"] is JsonValue av && av.TryGetValue<bool>(out var am) && am;
                var mime = (string?)msg["mime"];
                _ = Task.Run(() => AskAssistantAsync(rid, text, ct, agentMode, audio, mime), ct);
                break;
            }
            case "ai-stop":
                _aiStop?.Cancel();
                break;
            case "ai-confirm":
                if ((string?)msg["cid"] is { } cid && _confirms.TryRemove(cid, out var tcs))
                    tcs.TrySetResult(msg["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var yes) && yes);
                break;
            case "ai-reset":
                _assistant?.Reset();
                break;

            // ----- extra features (see IFeatureHost) -----
            case "vack":
                _host.Features?.VideoAck((uint)Math.Clamp(Num(msg["seq"], 0), 0, uint.MaxValue));
                break;
            case "x":
            {
                var op = (string?)msg["op"] ?? "";
                var args = msg["args"] as JsonObject ?? [];
                _ = Task.Run(() => FeatureAsync(rid, op, (JsonObject)args.DeepClone(), ct), ct);
                break;
            }
        }
    }

    async Task FeatureAsync(uint rid, string op, JsonObject args, CancellationToken ct)
    {
        JsonObject reply;
        var features = _host.Features;
        try
        {
            if (features is null || !features.Ops.Contains(op)) throw new FeatureException("Update the app on your PC to use this.");
            reply = await features.CallAsync(op, args, this, ct);
            reply["ok"] = true;
        }
        catch (FeatureException ex)
        {
            reply = new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.Write($"[session] {op} failed: {ex}");
            reply = new JsonObject { ["ok"] = false, ["error"] = $"That didn't work on the PC ({ex.GetType().Name}: {ex.Message})." };
        }
        reply["t"] = "x";
        reply["rid"] = rid;
        reply["op"] = op;
        try
        {
            await SendJsonAsync(reply, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
        }
    }

    async Task ReplyAsync(uint rid, Func<Task> action, CancellationToken ct)
    {
        JsonObject reply;
        try
        {
            await action();
            reply = new JsonObject { ["ok"] = true };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Write($"[session] request failed: {ex.Message}");
            reply = new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
        reply["t"] = "result";
        reply["rid"] = rid;
        await SendJsonAsync(reply, ct);
    }

    // ---------- search ----------

    async Task SearchAsync(uint rid, string q, CancellationTokenSource cts)
    {
        var timedOut = false;
        try
        {
            await _agent.Files.SearchAsync(_host.SearchRoots(), q, 200, async hits =>
                await SendJsonAsync(new JsonObject
                {
                    ["t"] = "fs-hits",
                    ["rid"] = rid,
                    ["items"] = new JsonArray(hits.Select(h => (JsonNode)h.ToJson()).ToArray()),
                }, _ct), cts.Token);
        }
        catch (OperationCanceledException) when (!_ct.IsCancellationRequested)
        {
            timedOut = true;
        }
        finally
        {
            _searches.TryRemove(rid, out _);
            cts.Dispose();
        }
        if (!_ct.IsCancellationRequested) await SendJsonAsync(new JsonObject { ["t"] = "fs-hits", ["rid"] = rid, ["items"] = new JsonArray(), ["done"] = true, ["partial"] = timedOut }, _ct);
    }

    // ---------- downloads (PC -> phone) ----------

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

    // ---------- uploads (phone -> PC) ----------

    async Task UploadStartAsync(uint rid, JsonObject msg, CancellationToken ct)
    {
        var size = (long)Num(msg["size"], -1);
        var name = (string?)msg["name"] ?? "upload";
        var folder = (string?)msg["folder"];
        try
        {
            if (size < 0 || size > MaxUpload) throw new IOException("File is too large.");
            var target = string.IsNullOrWhiteSpace(folder) ? _host.UploadFolder() : folder;
            var stream = _agent.Files.CreateUpload(target, name, out var finalPath);
            _uploads[rid] = new Upload(stream, finalPath, size);
            await SendJsonAsync(new JsonObject { ["t"] = "up-ready", ["rid"] = rid, ["path"] = finalPath, ["window"] = FileWindow }, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            await SendJsonAsync(new JsonObject { ["t"] = "up-error", ["rid"] = rid, ["error"] = ex is UnauthorizedAccessException ? "Access denied" : ex.Message }, ct);
        }
    }

    async Task UploadChunkAsync(byte[] plain, CancellationToken ct)
    {
        if (!IsOwner || plain.Length < 5) return;
        var rid = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(1));
        if (!_uploads.TryGetValue(rid, out var up)) return;
        var len = plain.Length - 5;
        if (up.Received + len > up.Size)
        {
            _uploads.TryRemove(rid, out _);
            await up.Stream.DisposeAsync();
            TryDelete(up.Path);
            await SendJsonAsync(new JsonObject { ["t"] = "up-error", ["rid"] = rid, ["error"] = "More data than announced." }, ct);
            return;
        }
        await up.Stream.WriteAsync(plain.AsMemory(5), ct);
        up.Received += len;
        await SendJsonAsync(new JsonObject { ["t"] = "up-ack", ["rid"] = rid }, ct);
    }

    async Task UploadEndAsync(uint rid, CancellationToken ct)
    {
        if (!_uploads.TryRemove(rid, out var up)) return;
        await up.Stream.DisposeAsync();
        if (up.Received != up.Size)
        {
            TryDelete(up.Path);
            await SendJsonAsync(new JsonObject { ["t"] = "up-error", ["rid"] = rid, ["error"] = "The upload was incomplete." }, ct);
            return;
        }
        Log.Write($"[session] received {up.Path}");
        await SendJsonAsync(new JsonObject { ["t"] = "up-done", ["rid"] = rid, ["path"] = up.Path }, ct);
    }

    static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ---------- assistant ----------

    async Task AskAssistantAsync(uint rid, string text, CancellationToken ct, bool agent = false, byte[]? audio = null, string? mime = null)
    {
        _aiRid = rid;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _aiStop = stop;
        try
        {
            if (audio is not null)
            {
                await ((IAssistantUi)this).StepAsync("Listening to your recording");
                text = await Assistant.TranscribeAsync(_agent.Config, _agent.Http, audio, mime ?? "audio/webm", stop.Token);
                if (text.Length == 0) throw new AssistantException("I couldn't hear anything in that recording.");
                await SendJsonAsync(new JsonObject { ["t"] = "ai-heard", ["rid"] = rid, ["text"] = text }, ct);
            }
            var answer = await _assistant!.AskAsync(text, this, stop.Token, agent);
            await SendJsonAsync(new JsonObject { ["t"] = "ai-reply", ["rid"] = rid, ["text"] = answer }, ct);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            await SendJsonAsync(new JsonObject { ["t"] = "ai-reply", ["rid"] = rid, ["text"] = "Stopped." }, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Write($"[ai] {ex.GetType().Name}: {ex.Message}");
            var error = ex switch
            {
                AssistantException => ex.Message,
                HttpRequestException or TaskCanceledException => "Couldn't reach the AI service. Check the PC's internet connection.",
                _ => "Something went wrong while working on that.",
            };
            await SendJsonAsync(new JsonObject { ["t"] = "ai-error", ["rid"] = rid, ["error"] = error }, ct);
        }
        finally
        {
            _aiStop = null;
            Interlocked.Exchange(ref _aiBusy, 0);
        }
    }

    uint _aiRid;
    CancellationTokenSource? _aiStop;

    // A yes/no question for the phone user (features, e.g. a risky agent step).
    async Task<bool> ConfirmAsync(string title, string detail)
    {
        var cid = GuestStore.Base64Url(RandomNumberGenerator.GetBytes(6));
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirms[cid] = tcs;
        await SendJsonAsync(new JsonObject { ["t"] = "x-ask", ["cid"] = cid, ["title"] = title, ["text"] = detail }, _ct);
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(2), _ct));
        _confirms.TryRemove(cid, out _);
        return done == tcs.Task && tcs.Task.Result;
    }

    Task IAssistantUi.StepAsync(string label) =>
        SendJsonAsync(new JsonObject { ["t"] = "ai-step", ["rid"] = _aiRid, ["label"] = label }, _ct);

    async Task<bool> IAssistantUi.ConfirmAsync(string question)
    {
        var cid = GuestStore.Base64Url(RandomNumberGenerator.GetBytes(6));
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirms[cid] = tcs;
        await SendJsonAsync(new JsonObject { ["t"] = "ai-ask", ["rid"] = _aiRid, ["cid"] = cid, ["text"] = question }, _ct);
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(2), _ct));
        _confirms.TryRemove(cid, out _);
        return done == tcs.Task && tcs.Task.Result;
    }

    async Task IAssistantUi.OfferFileAsync(string path)
    {
        // The PC starts the download itself, with an id the phone never uses.
        var rid = Interlocked.Increment(ref _offerId);
        await SendJsonAsync(new JsonObject { ["t"] = "file-offer", ["rid"] = rid, ["name"] = Path.GetFileName(path) }, _ct);
        if (_downloads.TryAdd(rid, new Download())) _ = Task.Run(() => DownloadAsync(rid, path, _ct), _ct);
    }

    // ---------- helpers ----------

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
