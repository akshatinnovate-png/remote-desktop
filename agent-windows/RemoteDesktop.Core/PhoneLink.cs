using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RemoteDesktop.Core;

// A phone paired for "find my phone" (Android companion app).
public sealed record PairedPhone(string Code, string SignPub, string BoxPub, string Name);

// A live screen-sharing session. Dispose (or StopAsync) to stop.
public sealed class ScreenSession(PhoneLink link, PairedPhone phone) : IAsyncDisposable
{
    bool _stopped;

    // Each returns the phone's answer: { ok: true } or { ok: false, error: "refused" | "offline" | ... }.
    public Task<JsonObject> TapAsync(double x, double y) => link.CommandAsync(phone, "tap", new JsonObject { ["x"] = x, ["y"] = y });
    public Task<JsonObject> SwipeAsync(double x1, double y1, double x2, double y2, int ms = 250) =>
        link.CommandAsync(phone, "swipe", new JsonObject { ["x1"] = x1, ["y1"] = y1, ["x2"] = x2, ["y2"] = y2, ["ms"] = ms });
    // key: "back", "home", "recents", "notifications", "lock".
    public Task<JsonObject> GlobalAsync(string key) => link.CommandAsync(phone, "global", new JsonObject { ["key"] = key });
    // Turns the phone's display on (the lock screen stays; unlock by tapping the PIN on the picture).
    public Task<JsonObject> WakeAsync() => link.CommandAsync(phone, "wake");
    // For the assistant: what's on the phone's screen ({ app, w, h, nodes: [{ id, text, desc, cls, click, edit, b }] }).
    public Task<JsonObject> UiTreeAsync() => link.CommandAsync(phone, "ui-tree");
    // act: click | type | scroll | back | home | recents | notifications | open; plus id, text, dir, app.
    public Task<JsonObject> UiActAsync(JsonObject action) => link.CommandAsync(phone, "ui-act", action);

    public async Task StopAsync()
    {
        if (_stopped) return;
        _stopped = true;
        await link.StopScreenAsync(phone);
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}

public sealed class PhoneException(string message) : Exception(message);

// PC side of find-my-phone (docs/FIND-MY-PHONE.md): connects to the server as the
// owner of this PC's code and sends encrypted, signed commands to paired phones.
public sealed class PhoneLink : IAsyncDisposable
{
    static readonly byte[] LabelDevice = Encoding.ASCII.GetBytes("prd-device-v1");
    static readonly byte[] LabelOwner = Encoding.ASCII.GetBytes("prd-owner-v1");
    static readonly byte[] LabelCmdSig = Encoding.ASCII.GetBytes("prd-cmd-sig-v1");
    const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    readonly AgentConfig _config;
    readonly ClientWebSocket _ws = new();
    readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _pending = new();
    readonly SemaphoreSlim _send = new(1, 1);
    readonly CancellationTokenSource _cts = new();
    int _req;
    Task? _loop;
    byte[]? _screenKey;
    Action<int, int, byte[]>? _onFrame;
    Action<string>? _onStatus;

    PhoneLink(AgentConfig config) => _config = config;

    // ---------- events from phones (notifications, photo backup) ----------

    static readonly byte[] LabelEventSig = Encoding.ASCII.GetBytes("prd-event-sig-v1");
    readonly HashSet<string> _seenEvents = [];

    // Paired phones whose events are accepted (others are ignored).
    public Func<string, PairedPhone?>? FindPhone { get; set; }

    // A verified, decrypted event from a paired phone (read-loop thread).
    public event Action<PairedPhone, JsonObject>? PhoneEvent;

    // Finishes when the connection to the server ends.
    public Task Completion => _loop ?? Task.CompletedTask;

    // Ask the server to pass this phone's events to this connection.
    public Task SubscribeAsync(string device) => SendAsync(new JsonObject { ["t"] = "subscribe", ["device"] = device }, _cts.Token);

    void OnEvent(JsonObject msg)
    {
        if (FindPhone?.Invoke((string?)msg["device"] ?? "") is not { } phone) return;
        try
        {
            var blob = Convert.FromBase64String((string?)msg["blob"] ?? "");
            var sig = Convert.FromBase64String((string?)msg["sig"] ?? "");
            // Signed by the phone's own key: the server can't make these up.
            if (!Protocol.Verify(Convert.FromBase64String(phone.SignPub), sig, Protocol.Concat(LabelEventSig, blob))) return;
            var ephRaw = blob[..65];
            using var box = _config.LoadPhoneBoxKey();
            using var eph = ECDiffieHellman.Create(Protocol.ImportRawPublic(ephRaw));
            var shared = box.DeriveRawSecretAgreement(eph.PublicKey);
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, ephRaw, Encoding.ASCII.GetBytes("prd-event-v1"));
            CryptographicOperations.ZeroMemory(shared);
            var ev = JsonNode.Parse(Open(key, blob[65..])) as JsonObject;
            if (ev is null) return;
            var ts = (long?)ev["ts"] ?? 0;
            var nonce = (string?)ev["nonce"] ?? "";
            if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts) > 10 * 60 * 1000 || nonce.Length == 0) return;
            lock (_seenEvents)
            {
                if (!_seenEvents.Add(nonce)) return;
                if (_seenEvents.Count > 2000) _seenEvents.Clear();
            }
            PhoneEvent?.Invoke(phone, ev);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException or System.Text.Json.JsonException or IndexOutOfRangeException)
        {
            Log.Write($"[phone] unreadable event: {ex.Message}");
        }
    }

    public static async Task<PhoneLink> ConnectAsync(AgentConfig config, CancellationToken ct = default)
    {
        var link = new PhoneLink(config);
        await link.OpenAsync(ct);
        return link;
    }

    async Task OpenAsync(CancellationToken ct)
    {
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await _ws.ConnectAsync(new Uri($"{AgentConfig.ToWebSocketUrl(_config.ServerUrl)}/ws/owner"), ct);
        var challenge = await ReceiveAsync(ct);
        var nonce = Convert.FromBase64String((string)challenge["nonce"]!);
        using var id = _config.LoadIdentity();
        var sig = Protocol.Sign(id, Protocol.Concat(LabelOwner, nonce, Encoding.ASCII.GetBytes(_config.Code)));
        await SendAsync(new JsonObject { ["t"] = "auth", ["code"] = _config.Code, ["idKey"] = Convert.ToBase64String(_config.IdentityPublicRaw()), ["sig"] = Convert.ToBase64String(sig) }, ct);
        var res = await ReceiveAsync(ct);
        if ((string?)res["t"] != "ready")
            throw new PhoneException("The server doesn't recognise this PC yet. Make sure the background service is installed and online.");
        _loop = Task.Run(ReadLoopAsync);
    }

    async Task<JsonObject> ReceiveAsync(CancellationToken ct)
    {
        // Screen frames are the biggest messages: a base64 JPEG of up to ~700 KB.
        var (type, data) = await WsUtil.ReceiveAsync(_ws, 2 * 1024 * 1024, ct);
        if (type == WebSocketMessageType.Close) throw new PhoneException("The server closed the connection.");
        return JsonNode.Parse(data) as JsonObject ?? throw new PhoneException("Unexpected reply from the server.");
    }

    async Task SendAsync(JsonObject msg, CancellationToken ct)
    {
        await _send.WaitAsync(ct);
        try
        {
            await WsUtil.SendTextAsync(_ws, msg, ct);
        }
        finally
        {
            _send.Release();
        }
    }

    async Task ReadLoopAsync()
    {
        try
        {
            while (_ws.State == WebSocketState.Open)
            {
                var msg = await ReceiveAsync(_cts.Token);
                if ((string?)msg["t"] == "frame")
                {
                    OnFrame(msg);
                }
                else if ((string?)msg["t"] == "event")
                {
                    OnEvent(msg);
                }
                else if ((int?)msg["req"] is { } req && _pending.TryRemove(req, out var tcs))
                {
                    tcs.TrySetResult(msg);
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or PhoneException or ObjectDisposedException
                                       or InvalidDataException or System.Text.Json.JsonException)
        {
            if (ex is InvalidDataException or System.Text.Json.JsonException) Log.Write($"[phone] connection dropped: {ex.Message}");
        }
        foreach (var t in _pending.Values) t.TrySetException(new PhoneException("Lost the connection to the server."));
    }

    async Task<JsonObject> CallAsync(JsonObject msg, TimeSpan timeout)
    {
        var req = Interlocked.Increment(ref _req);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[req] = tcs;
        msg["req"] = req;
        await SendAsync(msg, _cts.Token);
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout));
        if (done != tcs.Task)
        {
            _pending.TryRemove(req, out _);
            throw new PhoneException("The server didn't answer in time.");
        }
        return await tcs.Task;
    }

    // ---------- pairing ----------

    // Looks the phone up by its pairing code, checks its keys really belong to that code,
    // and pairs it with this PC. The caller saves the result in the config.
    public async Task<PairedPhone> PairAsync(string pairingCode)
    {
        var code = NormalizeCode(pairingCode) ?? throw new PhoneException("That pairing code isn't valid. It has 12 letters and numbers, like ABCD-EFGH-JKLM.");
        var d = await CallAsync(new JsonObject { ["t"] = "lookup", ["device"] = code }, TimeSpan.FromSeconds(15));
        if ((string?)d["t"] == "error")
            throw new PhoneException((string?)d["error"] == "offline" ? "That phone isn't connected. Open the app on the phone and check it says Protected." : "Couldn't find that phone.");
        var signPub = Convert.FromBase64String((string)d["signPub"]!);
        var boxPub = Convert.FromBase64String((string)d["boxPub"]!);
        var name = (string?)d["name"] ?? "Phone";
        // Don't trust the server: the keys must match the code the user typed, and be signed by the phone.
        if (DeviceCode(signPub) != code) throw new PhoneException("The server returned keys that don't match this code. Not pairing.");
        var regData = Protocol.Concat(LabelDevice, Convert.FromBase64String((string)d["regNonce"]!), boxPub, Encoding.UTF8.GetBytes(name));
        if (!Protocol.Verify(signPub, Convert.FromBase64String((string)d["regSig"]!), regData)) throw new PhoneException("The phone's keys failed verification. Not pairing.");

        var phone = new PairedPhone(code, Convert.ToBase64String(signPub), Convert.ToBase64String(boxPub), name);
        var reply = await CommandAsync(phone, "pair", new JsonObject
        {
            ["pcName"] = Environment.MachineName,
            ["pcBox"] = Convert.ToBase64String(_config.PhoneBoxPublicRaw()),
        });
        if ((bool?)reply["ok"] != true) throw new PhoneException(ErrorText((string?)reply["error"]));
        return phone with { Name = (string?)reply["name"] ?? name };
    }

    // ---------- commands ----------

    // op: ring, stop, locate, unpair. Returns the phone's decrypted reply, or
    // { ok:false, error:"offline"|"timeout", last:{...} } with the last known location.
    public async Task<JsonObject> CommandAsync(PairedPhone phone, string op, JsonObject? extra = null)
    {
        var command = extra?.DeepClone() as JsonObject ?? [];
        command["op"] = op;
        command["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        command["nonce"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));

        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ephRaw = Protocol.ExportRawPublic(eph.ExportParameters(false));
        using var deviceBox = ECDiffieHellman.Create(Protocol.ImportRawPublic(Convert.FromBase64String(phone.BoxPub)));
        var shared = eph.DeriveRawSecretAgreement(deviceBox.PublicKey);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, ephRaw, Encoding.ASCII.GetBytes("prd-cmd-v1"));
        var replyKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, ephRaw, Encoding.ASCII.GetBytes("prd-reply-v1"));
        CryptographicOperations.ZeroMemory(shared);

        var blob = Protocol.Concat(ephRaw, Seal(key, Encoding.UTF8.GetBytes(command.ToJsonString())));
        using var id = _config.LoadIdentity();
        var sig = Protocol.Sign(id, Protocol.Concat(LabelCmdSig, blob));
        var res = await CallAsync(new JsonObject
        {
            ["t"] = "cmd",
            ["device"] = phone.Code,
            ["blob"] = Convert.ToBase64String(blob),
            ["sig"] = Convert.ToBase64String(sig),
            ["idKey"] = Convert.ToBase64String(_config.IdentityPublicRaw()),
        }, TimeSpan.FromSeconds(60));

        if ((string?)res["t"] == "reply")
        {
            var plain = Open(replyKey, Convert.FromBase64String((string)res["blob"]!));
            return JsonNode.Parse(plain) as JsonObject ?? throw new PhoneException("The phone sent an unreadable reply.");
        }
        var error = new JsonObject { ["ok"] = false, ["error"] = (string?)res["error"] ?? "failed" };
        if (res["last"] is JsonObject last && TryOpenReport(last) is { } report) error["last"] = report;
        return error;
    }

    // ---------- screen sharing ----------

    // Starts viewing the phone's screen. onFrame(w, h, jpeg) runs for each frame and
    // onStatus(note) for each note the phone sends instead of a picture ("screen-off",
    // "locked", "unlocked", "secure", "error:<code>"), both on the read-loop thread.
    // Returns a session for control and stopping, or throws if the phone can't
    // (accessibility off, not paired). Only one viewer per phone.
    public async Task<ScreenSession> StartScreenAsync(PairedPhone phone, Action<int, int, byte[]> onFrame, Action<string>? onStatus = null)
    {
        await SendAsync(new JsonObject { ["t"] = "watch", ["device"] = phone.Code }, _cts.Token);
        var command = new JsonObject { ["op"] = "screen", ["action"] = "start" };
        command["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        command["nonce"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));

        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ephRaw = Protocol.ExportRawPublic(eph.ExportParameters(false));
        using var deviceBox = ECDiffieHellman.Create(Protocol.ImportRawPublic(Convert.FromBase64String(phone.BoxPub)));
        var shared = eph.DeriveRawSecretAgreement(deviceBox.PublicKey);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, ephRaw, Encoding.ASCII.GetBytes("prd-cmd-v1"));
        var replyKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, ephRaw, Encoding.ASCII.GetBytes("prd-reply-v1"));
        var screenKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, ephRaw, Encoding.ASCII.GetBytes("prd-screen-v1"));
        CryptographicOperations.ZeroMemory(shared);

        var blob = Protocol.Concat(ephRaw, Seal(key, Encoding.UTF8.GetBytes(command.ToJsonString())));
        using var id = _config.LoadIdentity();
        var sig = Protocol.Sign(id, Protocol.Concat(LabelCmdSig, blob));

        _screenKey = screenKey;
        _onFrame = onFrame;
        _onStatus = onStatus;
        try
        {
            var res = await CallAsync(new JsonObject
            {
                ["t"] = "cmd",
                ["device"] = phone.Code,
                ["blob"] = Convert.ToBase64String(blob),
                ["sig"] = Convert.ToBase64String(sig),
                ["idKey"] = Convert.ToBase64String(_config.IdentityPublicRaw()),
            }, TimeSpan.FromSeconds(30));
            var reply = (string?)res["t"] == "reply" ? JsonNode.Parse(Open(replyKey, Convert.FromBase64String((string)res["blob"]!))) as JsonObject : null;
            if (reply is null || (bool?)reply["ok"] != true)
            {
                await StopScreenAsync(phone);
                throw new PhoneException(reply is null
                    ? ErrorText((string?)res["error"])
                    : (string?)reply["error"] == "no-screen"
                        ? "Screen sharing is off on the phone. Open Phone Finder → Screen sharing and turn it on."
                        : ErrorText((string?)reply["error"]));
            }
            return new ScreenSession(this, phone);
        }
        catch
        {
            _screenKey = null;
            _onFrame = null;
            _onStatus = null;
            throw;
        }
    }

    void OnFrame(JsonObject msg)
    {
        var key = _screenKey;
        var cb = _onFrame;
        if (key is null || cb is null || (string?)msg["blob"] is not { } b64) return;
        try
        {
            var plain = Open(key, Convert.FromBase64String(b64));
            if (plain.Length < 4) return;
            int w = (plain[0] << 8) | plain[1];
            int h = (plain[2] << 8) | plain[3];
            if (w == 0 && h == 0) _onStatus?.Invoke(Encoding.UTF8.GetString(plain, 4, plain.Length - 4));
            else cb(w, h, plain[4..]);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // a corrupt or stale frame: skip it
        }
    }

    internal async Task StopScreenAsync(PairedPhone phone)
    {
        _screenKey = null;
        _onFrame = null;
        _onStatus = null;
        try
        {
            await SendAsync(new JsonObject { ["t"] = "unwatch", ["device"] = phone.Code }, _cts.Token);
            await CommandAsync(phone, "screen", new JsonObject { ["action"] = "stop" });
        }
        catch (Exception ex) when (ex is PhoneException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
            // best effort; the phone also stops on its own when frames stop being watched
        }
    }

    // Last location the phone reported (it reports every 30 minutes), or null.
    public async Task<JsonObject?> LastSeenAsync(PairedPhone phone)
    {
        var res = await CallAsync(new JsonObject { ["t"] = "last", ["device"] = phone.Code }, TimeSpan.FromSeconds(15));
        var report = TryOpenReport(res);
        if (report is not null) report["online"] = (bool?)res["online"] ?? false;
        return report;
    }

    JsonObject? TryOpenReport(JsonObject stored)
    {
        if ((string?)stored["blob"] is not { Length: > 0 } b64) return null;
        try
        {
            var blob = Convert.FromBase64String(b64);
            var ephRaw = blob[..65];
            using var box = _config.LoadPhoneBoxKey();
            using var ephPub = ECDiffieHellman.Create(Protocol.ImportRawPublic(ephRaw));
            var shared = box.DeriveRawSecretAgreement(ephPub.PublicKey);
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, ephRaw, Encoding.ASCII.GetBytes("prd-report-v1"));
            var report = JsonNode.Parse(Open(key, blob[65..])) as JsonObject;
            if (report is not null && (long?)stored["at"] is { } at) report["received"] = at;
            return report;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or System.Text.Json.JsonException or ArgumentException)
        {
            return null;
        }
    }

    // ---------- crypto helpers ----------

    static byte[] Seal(byte[] key, byte[] plain)
    {
        var iv = RandomNumberGenerator.GetBytes(12);
        var outp = new byte[12 + plain.Length + 16];
        iv.CopyTo(outp, 0);
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(iv, plain, outp.AsSpan(12, plain.Length), outp.AsSpan(12 + plain.Length, 16));
        return outp;
    }

    static byte[] Open(byte[] key, byte[] ivAndCt)
    {
        if (ivAndCt.Length < 28) throw new CryptographicException("Too short");
        var len = ivAndCt.Length - 28;
        var plain = new byte[len];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(ivAndCt.AsSpan(0, 12), ivAndCt.AsSpan(12, len), ivAndCt.AsSpan(12 + len, 16), plain);
        return plain;
    }

    // First 60 bits of SHA-256(signPub) in Crockford base32 (12 characters).
    public static string DeviceCode(byte[] signPub)
    {
        var h = SHA256.HashData(signPub);
        var bits = BinaryPrimitives.ReadUInt64BigEndian(h) >> 4;
        var sb = new StringBuilder(12);
        for (int i = 11; i >= 0; i--) sb.Append(Crockford[(int)((bits >> (i * 5)) & 31)]);
        return sb.ToString();
    }

    public static string FormatCode(string c) => c.Length == 12 ? $"{c[..4]}-{c[4..8]}-{c[8..]}" : c;

    public static string? NormalizeCode(string input)
    {
        var c = new string(input.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray()).Replace('O', '0').Replace('I', '1').Replace('L', '1');
        return c.Length == 12 && c.All(Crockford.Contains) ? c : null;
    }

    public static string ErrorText(string? error) => error switch
    {
        "offline" => "The phone is offline (switched off, no internet, or the app was stopped).",
        "timeout" => "The phone didn't answer in time.",
        "not-paired" => "This phone is paired with a different PC. Unpair it in the phone app first.",
        "bad-signature" or "stale" => "The phone rejected the request. Check the phone's date and time.",
        "rate-limited" => "Too many requests. Wait a minute.",
        "no-permission" => "The phone app is missing a permission. Open it and fix the warning.",
        _ => "Something went wrong talking to the phone.",
    };

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, t.Token);
            }
        }
        catch
        {
            // already closed
        }
        if (_loop is not null) await Task.WhenAny(_loop, Task.Delay(1000));
        _ws.Dispose();
    }
}
