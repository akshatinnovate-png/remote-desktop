using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RemoteDesktop.Core;

public sealed record AgentStatus(bool Online, string Message, int Sessions);

public sealed class AgentFatalException(string message) : Exception(message);

// Keeps the PC registered with the server and serves phone sessions.
// C# port of tools/agent-core.js.
public sealed class AgentClient
{
    const int FreeAttempts = 5;
    static readonly TimeSpan MaxLockout = TimeSpan.FromHours(1);

    readonly AgentConfig _config;
    readonly IAgentHost _host;
    readonly FileService _files;
    readonly Action<AgentStatus> _onStatus;
    readonly ECDsa _identity;
    readonly byte[] _idKey;
    readonly object _lock = new();
    int _failures;
    DateTime _lockedUntil = DateTime.MinValue;
    int _sessions;
    ClientWebSocket? _control;
    readonly SemaphoreSlim _controlSend = new(1, 1);
    readonly Queue<DateTime> _recentAlerts = new();

    public string Fingerprint { get; }
    public string WsUrl { get; }
    public GuestStore Guests { get; }
    public PushStore Push { get; }
    public HttpClient Http { get; } = new() { Timeout = TimeSpan.FromSeconds(90) };

    // dataDir holds guests.json and alerts.json next to the config.
    public AgentClient(AgentConfig config, IAgentHost host, FileService files, string dataDir, Action<AgentStatus>? onStatus = null)
    {
        if (!config.HasPassword) throw new InvalidOperationException("Set a password first.");
        if (string.IsNullOrWhiteSpace(config.ServerUrl)) throw new InvalidOperationException("Set the server address first.");
        _config = config;
        _host = host;
        _files = files;
        _onStatus = onStatus ?? (_ => { });
        _identity = config.LoadIdentity();
        _idKey = Protocol.ExportRawPublic(_identity.ExportParameters(false));
        Fingerprint = Protocol.Fingerprint(_idKey);
        WsUrl = AgentConfig.ToWebSocketUrl(config.ServerUrl);
        Guests = new GuestStore(Path.Combine(dataDir, "guests.json"));
        Push = new PushStore(Path.Combine(dataDir, "alerts.json"));
    }

    internal AgentConfig Config => _config;
    internal IAgentHost Host => _host;
    internal FileService Files => _files;
    internal ECDsa Identity => _identity;
    internal byte[] IdKey => _idKey;

    public async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            var registered = false;
            try
            {
                await RunControlAsync(() => registered = true, ct);
                Report(false, "Disconnected from the server. Reconnecting…");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (AgentFatalException ex)
            {
                Report(false, ex.Message);
                Log.Write($"[agent] {ex.Message}");
                backoff = TimeSpan.FromMinutes(1);
            }
            catch (Exception ex)
            {
                Report(false, $"Cannot reach the server: {ex.Message}");
                Log.Write($"[agent] connection failed: {ex.Message}");
            }
            if (registered) backoff = TimeSpan.FromSeconds(1);
            try
            {
                await Task.Delay(backoff, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (backoff < TimeSpan.FromSeconds(30)) backoff *= 2;
        }
    }

    void Report(bool online, string message) => _onStatus(new AgentStatus(online, message, Volatile.Read(ref _sessions)));

    async Task RunControlAsync(Action onRegistered, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await ws.ConnectAsync(new Uri($"{WsUrl}/ws/agent"), ct);
        _control = ws;
        while (ws.State == WebSocketState.Open)
        {
            var (type, data) = await WsUtil.ReceiveAsync(ws, 64 * 1024, ct);
            if (type == WebSocketMessageType.Close) break;
            if (type != WebSocketMessageType.Text) continue;
            if (JsonNode.Parse(data) is not JsonObject msg) continue;
            switch ((string?)msg["t"])
            {
                case "challenge":
                {
                    var nonce = Convert.FromBase64String((string)msg["nonce"]!);
                    var sig = Protocol.Sign(_identity, Protocol.RegisterSignedData(nonce, _config.Code));
                    await _controlSend.WaitAsync(ct);
                    try
                    {
                    await WsUtil.SendTextAsync(ws, new JsonObject
                    {
                        ["t"] = "register",
                        ["code"] = _config.Code,
                        ["idKey"] = Convert.ToBase64String(_idKey),
                        ["sig"] = Convert.ToBase64String(sig),
                    }, ct);
                    }
                    finally
                    {
                        _controlSend.Release();
                    }
                    break;
                }
                case "registered":
                    onRegistered();
                    Log.Write($"[agent] online with code {Protocol.FormatCode(_config.Code)}");
                    Report(true, "Online");
                    break;
                case "register-failed":
                    throw new AgentFatalException((string?)msg["reason"] switch
                    {
                        "code-taken" => "This code belongs to a different PC on this server. Reset the code in the app.",
                        "rate-limited" => "The server is limiting new registrations. Trying again later.",
                        _ => "The server rejected this PC.",
                    });
                case "notify-gone":
                    // the phone unsubscribed or the subscription expired
                    if ((string?)msg["endpoint"] is { } endpoint) Push.RemoveEndpoint(endpoint);
                    break;
                case "session":
                {
                    var sid = (string?)msg["sid"];
                    var token = (string?)msg["token"];
                    var ip = (string?)msg["ip"];
                    if (sid is null || token is null) break;
                    _ = Task.Run(() => RunSessionAsync(sid, token, ip, ct), ct);
                    break;
                }
            }
        }
    }

    async Task RunSessionAsync(string sid, string token, string? ip, CancellationToken ct)
    {
        Interlocked.Increment(ref _sessions);
        try
        {
            await using var session = new AgentSession(this, ip);
            await session.RunAsync($"{WsUrl}/ws/relay?sid={Uri.EscapeDataString(sid)}&token={Uri.EscapeDataString(token)}", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Write($"[session] ended: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _sessions);
            Report(true, "Online");
        }
    }

    // Also delivers alerts some other way (the Windows app: straight to the paired phone app).
    // Arguments: title, body, photo (or null), the device the alert is about (or null).
    public Action<string, string, byte[]?, string?>? NativeAlert { get; set; }

    // Records what happened (the Windows app keeps an activity log): kind, text.
    public Action<string, string>? Activity { get; set; }

    // Security alert to every phone that asked for them (except the one this is about).
    public async Task NotifyAsync(string title, string body, string? exceptDevice = null, byte[]? photo = null)
    {
        lock (_recentAlerts)
        {
            while (_recentAlerts.Count > 0 && DateTime.UtcNow - _recentAlerts.Peek() > TimeSpan.FromHours(1)) _recentAlerts.Dequeue();
            if (_recentAlerts.Count >= 30) return; // don't flood the phone during an attack
            _recentAlerts.Enqueue(DateTime.UtcNow);
        }
        try
        {
            NativeAlert?.Invoke(title, body, photo, exceptDevice);
        }
        catch (Exception ex)
        {
            Log.Write($"[alert] {ex.Message}");
        }
        var ws = _control;
        if (ws is null || ws.State != WebSocketState.Open) return;
        foreach (var (device, sub) in Push.All())
        {
            if (device == exceptDevice) continue;
            await _controlSend.WaitAsync();
            try
            {
                await WsUtil.SendTextAsync(ws, new JsonObject { ["t"] = "notify", ["sub"] = sub.DeepClone(), ["title"] = title, ["body"] = body }, CancellationToken.None);
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            finally
            {
                _controlSend.Release();
            }
        }
    }

    internal TimeSpan LockoutRemaining()
    {
        lock (_lock)
        {
            var left = _lockedUntil - DateTime.UtcNow;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    internal int RecordFailure()
    {
        lock (_lock)
        {
            _failures++;
            if (_failures >= FreeAttempts)
            {
                var ms = Math.Min(30_000 * Math.Pow(2, _failures - FreeAttempts), MaxLockout.TotalMilliseconds);
                _lockedUntil = DateTime.UtcNow.AddMilliseconds(ms);
            }
            return _failures;
        }
    }

    internal void RecordSuccess()
    {
        lock (_lock) _failures = 0;
        Report(true, "Phone connected");
    }
}

static class WsUtil
{
    public static async Task<(WebSocketMessageType Type, byte[] Data)> ReceiveAsync(WebSocket ws, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return (r.MessageType, Array.Empty<byte>());
            ms.Write(buffer, 0, r.Count);
            if (ms.Length > maxBytes) throw new InvalidDataException("Message too large");
            if (r.EndOfMessage) return (r.MessageType, ms.ToArray());
        }
    }

    public static Task SendTextAsync(WebSocket ws, JsonNode msg, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(msg.ToJsonString()), WebSocketMessageType.Text, true, ct);
}
