using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using RemoteDesktop.Core;
using Windows.Devices.Bluetooth.Advertisement;

namespace RemoteDesktop.Agent.Features;

// The agent's always-on link to the phones paired with this PC (the Remote Desktop
// Android app). Through it the PC sends alerts (with intruder/motion photos) straight
// to the app, and receives the phone's notifications (shown on the PC, with reply)
// and photo backups. It also runs the Bluetooth "walk away and the PC locks" check.
sealed class PhoneHub(WindowsFeatures f, AgentConfig config) : IDisposable
{
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentDictionary<string, Backup> _backups = new();
    readonly ConcurrentDictionary<string, Near> _near = new();
    readonly NotificationPopups _popups = new();
    PhoneLink? _link;
    BluetoothLEAdvertisementWatcher? _ble;

    sealed class Backup(string id, string path, FileStream stream, string name)
    {
        public string Id { get; } = id;
        public string TempPath { get; } = path;
        public FileStream Stream { get; } = stream;
        public string Name { get; } = name;
        public int NextChunk;
    }

    sealed class Near
    {
        public DateTime LastSeen = DateTime.MinValue;
        public bool IsNear;
        public int Rssi;
    }

    IReadOnlyList<PairedPhone> Phones => AgentConfig.Load(AppPaths.ConfigFile)?.Phones ?? config.Phones;

    public void Start()
    {
        _popups.Reply = (phoneCode, key, text) => _ = ReplyAsync(phoneCode, key, text);
        _ = Task.Run(RunAsync);
        ApplyProximitySettings();
    }

    async Task RunAsync()
    {
        var delay = 5;
        while (!_stop.IsCancellationRequested)
        {
            if (Phones.Count == 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), _stop.Token).ContinueWith(_ => { });
                continue;
            }
            try
            {
                var fresh = AgentConfig.Load(AppPaths.ConfigFile) ?? config; // picks up the report key and new pairings
                await using var link = await PhoneLink.ConnectAsync(fresh, _stop.Token);
                link.FindPhone = code => Phones.FirstOrDefault(p => p.Code == code);
                link.PhoneEvent += OnPhoneEvent;
                _link = link;
                foreach (var p in Phones) await link.SubscribeAsync(p.Code);
                Log.Write($"[phones] linked ({Phones.Count} phone(s))");
                delay = 5;
                _ = Task.Run(SendProximityKeysAsync);
                await link.Completion;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !_stop.IsCancellationRequested)
            {
                Log.Write($"[phones] link failed: {ex.Message}");
            }
            _link = null;
            await Task.Delay(TimeSpan.FromSeconds(delay), _stop.Token).ContinueWith(_ => { });
            delay = Math.Min(delay * 2, 120);
        }
    }

    // ----- PC → phone -----

    // exceptDevice: "native:<phone code>" when the alert is about that phone itself (it just connected).
    public async Task AlertAsync(string title, string body, byte[]? photo, string? exceptDevice)
    {
        var link = _link;
        if (link is null) return;
        string? thumb = null;
        if (photo is not null)
        {
            try
            {
                using var ms = new MemoryStream(photo);
                using var img = System.Drawing.Image.FromStream(ms);
                var scale = Math.Min(1.0, 480.0 / img.Width);
                using var small = new System.Drawing.Bitmap(img, (int)(img.Width * scale), (int)(img.Height * scale));
                using var outp = new MemoryStream();
                small.Save(outp, System.Drawing.Imaging.ImageFormat.Jpeg);
                thumb = Convert.ToBase64String(outp.ToArray());
            }
            catch (Exception)
            {
            }
        }
        foreach (var p in Phones)
        {
            if (exceptDevice == "native:" + p.Code) continue;
            try
            {
                await link.CommandAsync(p, "alert", new JsonObject { ["title"] = title, ["body"] = body, ["photo"] = thumb, ["pc"] = Environment.MachineName });
            }
            catch (Exception ex) when (ex is PhoneException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
            {
            }
        }
    }

    async Task ReplyAsync(string phoneCode, string key, string text)
    {
        var phone = Phones.FirstOrDefault(p => p.Code == phoneCode);
        if (phone is null || _link is not { } link) return;
        try
        {
            var r = await link.CommandAsync(phone, "notif-reply", new JsonObject { ["key"] = key, ["text"] = text });
            if ((bool?)r["ok"] != true) _popups.Show(phoneCode, "", "Reply not sent", PhoneLink.ErrorText((string?)r["error"]), null, false);
        }
        catch (Exception ex) when (ex is PhoneException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
            _popups.Show(phoneCode, "", "Reply not sent", ex.Message, null, false);
        }
    }

    // ----- phone → PC -----

    void OnPhoneEvent(PairedPhone phone, JsonObject ev)
    {
        switch ((string?)ev["type"])
        {
            case "notif":
            {
                if (!f.Store.Flag("phone", "notifications", true)) return;
                var app = Trim((string?)ev["app"], 40);
                var title = Trim((string?)ev["title"], 120);
                var text = Trim((string?)ev["text"], 600);
                var key = (string?)ev["key"] ?? "";
                var canReply = (bool?)ev["reply"] ?? false;
                if (f.Host.DesktopState() == "normal") _popups.Show(phone.Code, key, $"{app} · {title}", text, phone.Name, canReply);
                break;
            }
            case "backup-start":
                StartBackup(phone, ev);
                break;
            case "backup-chunk":
                BackupChunk(ev);
                break;
            case "backup-end":
                _ = EndBackupAsync(phone, ev);
                break;
        }
    }

    static string Trim(string? s, int max)
    {
        s = (s ?? "").Trim();
        return s.Length > max ? s[..max] + "…" : s;
    }

    string BackupFolder()
    {
        var downloads = f.Host.UploadFolder();
        var profile = Path.GetDirectoryName(downloads.TrimEnd('\\')) ?? downloads;
        var dir = Path.Combine(profile, "Pictures", "Phone backup");
        Directory.CreateDirectory(dir);
        return dir;
    }

    void StartBackup(PairedPhone phone, JsonObject ev)
    {
        var id = (string?)ev["id"] ?? "";
        var name = Path.GetFileName((string?)ev["name"] ?? "");
        var size = (long?)ev["size"] ?? 0;
        if (id.Length is 0 or > 64 || name.Length == 0 || size is <= 0 or > 2L * 1024 * 1024 * 1024) return;
        if (!f.Store.Flag("phone", "backup", true)) return;
        var tmp = Path.Combine(AppPaths.DataDir, "backup-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(phone.Code + id)))[..16] + ".part");
        if (_backups.TryRemove(id, out var old)) old.Stream.Dispose();
        _backups[id] = new Backup(id, tmp, new FileStream(tmp, FileMode.Create, FileAccess.Write), name);
    }

    void BackupChunk(JsonObject ev)
    {
        if (!_backups.TryGetValue((string?)ev["id"] ?? "", out var b)) return;
        var idx = (int?)ev["idx"] ?? -1;
        if (idx != b.NextChunk) return; // out of order: the phone starts over
        try
        {
            var data = Convert.FromBase64String((string?)ev["data"] ?? "");
            b.Stream.Write(data);
            b.NextChunk++;
        }
        catch (Exception ex) when (ex is FormatException or IOException)
        {
            Log.Write($"[backup] {ex.Message}");
        }
    }

    async Task EndBackupAsync(PairedPhone phone, JsonObject ev)
    {
        var id = (string?)ev["id"] ?? "";
        if (!_backups.TryRemove(id, out var b)) return;
        var chunks = (int?)ev["chunks"] ?? -1;
        await b.Stream.DisposeAsync();
        if (chunks != b.NextChunk)
        {
            File.Delete(b.TempPath);
            return;
        }
        try
        {
            var dir = BackupFolder();
            var dest = Path.Combine(dir, b.Name);
            for (int n = 2; File.Exists(dest); n++) dest = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(b.Name)} ({n}){Path.GetExtension(b.Name)}");
            File.Move(b.TempPath, dest);
            if (_link is { } link) await link.CommandAsync(phone, "backup-done", new JsonObject { ["id"] = id });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PhoneException)
        {
            Log.Write($"[backup] {ex.Message}");
        }
    }

    // ----- walk-away lock (Bluetooth) -----

    // Each phone gets a secret; it broadcasts a short code made from it that changes every
    // 30 seconds, so the PC can tell it's nearby without anyone else being able to track it.
    async Task SendProximityKeysAsync()
    {
        var keys = f.Store.Obj("proxKeys");
        var on = f.Store.Flag("prox", "on");
        foreach (var p in Phones)
        {
            if (_link is not { } link) return;
            if ((string?)keys[p.Code] is not { } k)
            {
                k = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
                keys[p.Code] = k;
                f.Store.Set("proxKeys", keys);
            }
            try
            {
                await link.CommandAsync(p, "prox", new JsonObject { ["key"] = k, ["on"] = on });
            }
            catch (Exception ex) when (ex is PhoneException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
            {
            }
        }
    }

    public void ApplyProximitySettings()
    {
        var on = f.Store.Flag("prox", "on");
        if (on && _ble is null)
        {
            try
            {
                _ble = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive };
                _ble.Received += OnAdvert;
                _ble.Start();
                _ = Task.Run(ProximityLoopAsync);
                Log.Write("[prox] watching for paired phones");
            }
            catch (Exception ex)
            {
                Log.Write($"[prox] Bluetooth unavailable: {ex.Message}");
                _ble = null;
            }
        }
        else if (!on && _ble is not null)
        {
            _ble.Stop();
            _ble.Received -= OnAdvert;
            _ble = null;
            _near.Clear();
        }
        _ = Task.Run(SendProximityKeysAsync);
    }

    static byte[] Token(byte[] key, long window)
    {
        var msg = new byte[16];
        Encoding.ASCII.GetBytes("prd-prox").CopyTo(msg, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(msg.AsSpan(8), window);
        return HMACSHA256.HashData(key, msg)[..8];
    }

    void OnAdvert(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        foreach (var m in args.Advertisement.ManufacturerData)
        {
            if (m.CompanyId != 0xFFFF || m.Data.Length != 8) continue;
            var data = new byte[8];
            using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(m.Data)) reader.ReadBytes(data);
            var window = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
            var keys = f.Store.Obj("proxKeys");
            foreach (var p in Phones)
            {
                if ((string?)keys[p.Code] is not { } k) continue;
                var key = Convert.FromBase64String(k);
                if (new[] { window, window - 1, window + 1 }.Any(w => Token(key, w).AsSpan().SequenceEqual(data)))
                {
                    var n = _near.GetOrAdd(p.Code, _ => new Near());
                    n.LastSeen = DateTime.UtcNow;
                    n.Rssi = args.RawSignalStrengthInDBm;
                    if (!n.IsNear)
                    {
                        n.IsNear = true;
                        f.Activity.Add("prox", $"{p.Name} is near the PC.");
                    }
                }
            }
        }
    }

    async Task ProximityLoopAsync()
    {
        while (_ble is not null && !_stop.IsCancellationRequested)
        {
            await Task.Delay(5000).ContinueWith(_ => { });
            var seconds = (int?)f.Store.Obj("prox")["seconds"] ?? 60;
            foreach (var (code, n) in _near)
            {
                if (!n.IsNear || (DateTime.UtcNow - n.LastSeen).TotalSeconds < seconds) continue;
                n.IsNear = false;
                var name = Phones.FirstOrDefault(p => p.Code == code)?.Name ?? "Your phone";
                if (f.Host.DesktopState() == "normal")
                {
                    await f.Host.RunActionAsync("lock");
                    f.Event("prox", "PC locked", $"{name} walked away, so {Environment.MachineName} was locked.", f.Store.Flag("alerts", "prox", false));
                }
                else
                {
                    f.Activity.Add("prox", $"{name} left the PC.");
                }
            }
        }
    }

    public JsonObject Status() => new()
    {
        ["linked"] = _link is not null,
        ["prox"] = f.Store.Obj("prox"),
        ["phones"] = new JsonArray(Phones.Select(p => (JsonNode)new JsonObject
        {
            ["code"] = p.Code,
            ["name"] = p.Name,
            ["near"] = _near.TryGetValue(p.Code, out var n) && n.IsNear,
            ["seen"] = _near.TryGetValue(p.Code, out var m) && m.LastSeen > DateTime.MinValue ? new DateTimeOffset(m.LastSeen).ToUnixTimeMilliseconds() : null,
            ["rssi"] = _near.TryGetValue(p.Code, out var r) ? r.Rssi : null,
        }).ToArray()),
    };

    public void Dispose()
    {
        _stop.Cancel();
        _ble?.Stop();
        _popups.Dispose();
        foreach (var b in _backups.Values) b.Stream.Dispose();
    }
}
