using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RemoteDesktop.Core;

// Time-limited guest access. The link holds a random secret; the PC stores only
// SHA-256(secret), which the guest's phone uses in place of the password key.
public sealed class GuestStore(string path)
{
    public sealed record Guest(string Id, string KeyHash, string Perm, DateTime ExpiresUtc, DateTime CreatedUtc, string Label);

    readonly object _lock = new();
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    List<Guest> Load()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<Guest>>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    void Save(List<Guest> list)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(list, Json));
        File.Move(tmp, path, overwrite: true);
    }

    public (Guest Guest, string Secret) Create(TimeSpan lifetime, string perm, string label)
    {
        var secretBytes = RandomNumberGenerator.GetBytes(16);
        var secret = Base64Url(secretBytes);
        var guest = new Guest(
            Base64Url(RandomNumberGenerator.GetBytes(6)),
            Convert.ToBase64String(SHA256.HashData(secretBytes)),
            perm == "control" ? "control" : "view",
            DateTime.UtcNow + lifetime,
            DateTime.UtcNow,
            label.Length > 40 ? label[..40] : label);
        lock (_lock)
        {
            var list = Load().Where(g => g.ExpiresUtc > DateTime.UtcNow).ToList();
            list.Add(guest);
            Save(list);
        }
        return (guest, secret);
    }

    public List<Guest> Active()
    {
        lock (_lock) return Load().Where(g => g.ExpiresUtc > DateTime.UtcNow).ToList();
    }

    public Guest? Find(string id) => Active().FirstOrDefault(g => g.Id == id);

    public bool Revoke(string id)
    {
        lock (_lock)
        {
            var list = Load();
            var removed = list.RemoveAll(g => g.Id == id) > 0;
            if (removed) Save(list);
            return removed;
        }
    }

    public static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }
}

// Phones that asked for security alerts: device id -> Web Push subscription.
public sealed class PushStore(string path)
{
    readonly object _lock = new();

    Dictionary<string, JsonObject> Load()
    {
        try
        {
            if (!File.Exists(path)) return [];
            var obj = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? [];
            return obj.Where(kv => kv.Value is JsonObject).ToDictionary(kv => kv.Key, kv => (JsonObject)kv.Value!.DeepClone());
        }
        catch (JsonException)
        {
            return [];
        }
    }

    void Save(Dictionary<string, JsonObject> subs)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var obj = new JsonObject();
        foreach (var (k, v) in subs) obj[k] = v.DeepClone();
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, obj.ToJsonString());
        File.Move(tmp, path, overwrite: true);
    }

    public void Set(string device, JsonObject? subscription)
    {
        lock (_lock)
        {
            var subs = Load();
            if (subscription is null) subs.Remove(device);
            else subs[device] = subscription;
            Save(subs);
        }
    }

    public bool Has(string device)
    {
        lock (_lock) return Load().ContainsKey(device);
    }

    public List<(string Device, JsonObject Subscription)> All()
    {
        lock (_lock) return Load().Select(kv => (kv.Key, kv.Value)).ToList();
    }

    public void RemoveEndpoint(string endpoint)
    {
        lock (_lock)
        {
            var subs = Load();
            var gone = subs.Where(kv => (string?)kv.Value["endpoint"] == endpoint).Select(kv => kv.Key).ToList();
            foreach (var k in gone) subs.Remove(k);
            if (gone.Count > 0) Save(subs);
        }
    }
}
