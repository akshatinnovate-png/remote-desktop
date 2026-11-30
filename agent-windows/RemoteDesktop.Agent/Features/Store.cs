using System.Text.Json.Nodes;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent.Features;

// Settings and lists for the extra features (macros, schedules, app limits, camera,
// proximity, lost mode), kept in one JSON file next to the config (admin-only folder).
sealed class ExtrasStore
{
    readonly string _path;
    readonly object _lock = new();
    JsonObject _data;

    public ExtrasStore(string dir)
    {
        _path = Path.Combine(dir, "extras.json");
        try
        {
            _data = JsonNode.Parse(File.ReadAllText(_path)) as JsonObject ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _data = [];
        }
    }

    public JsonNode? Get(string key)
    {
        lock (_lock) return _data[key]?.DeepClone();
    }

    public JsonArray List(string key) => Get(key) as JsonArray ?? [];

    public JsonObject Obj(string key) => Get(key) as JsonObject ?? [];

    public bool Flag(string obj, string key, bool fallback = false) =>
        Obj(obj)[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    public void Set(string key, JsonNode? value)
    {
        lock (_lock)
        {
            _data[key] = value?.DeepClone();
            try
            {
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, _data.ToJsonString());
                File.Move(tmp, _path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Write($"[extras] could not save: {ex.Message}");
            }
        }
    }

    // Adds or replaces an item (matched by "id") in a list; returns the saved item.
    public JsonObject Upsert(string key, JsonObject item, int max = 100)
    {
        var list = List(key);
        var id = (string?)item["id"];
        if (string.IsNullOrEmpty(id))
        {
            id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(5)).ToLowerInvariant();
            item["id"] = id;
        }
        var existing = list.OfType<JsonObject>().FirstOrDefault(x => (string?)x["id"] == id);
        if (existing is not null) list[list.IndexOf(existing)] = item.DeepClone();
        else
        {
            if (list.Count >= max) throw new FeatureException($"You can keep up to {max} of these.");
            list.Add(item.DeepClone());
        }
        Set(key, list);
        return item;
    }

    public bool Remove(string key, string id)
    {
        var list = List(key);
        var item = list.OfType<JsonObject>().FirstOrDefault(x => (string?)x["id"] == id);
        if (item is null) return false;
        list.Remove(item);
        Set(key, list);
        return true;
    }
}

// What happened on the PC (sign-ins, USB drives, new apps, connections, wrong passwords...).
sealed class ActivityLog
{
    const int Max = 500;
    readonly string _path;
    readonly object _lock = new();
    readonly List<JsonObject> _events = [];

    public ActivityLog(string dir)
    {
        _path = Path.Combine(dir, "activity.json");
        try
        {
            if (JsonNode.Parse(File.ReadAllText(_path)) is JsonArray a) _events.AddRange(a.OfType<JsonObject>().Select(e => (JsonObject)e.DeepClone()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
        }
    }

    public void Add(string kind, string text)
    {
        lock (_lock)
        {
            _events.Add(new JsonObject { ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["kind"] = kind, ["text"] = text });
            if (_events.Count > Max) _events.RemoveRange(0, _events.Count - Max);
            try
            {
                File.WriteAllText(_path, new JsonArray(_events.Select(e => (JsonNode)e.DeepClone()).ToArray()).ToJsonString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    // Newest first.
    public JsonArray Recent(int count = 200, DateTimeOffset? since = null)
    {
        lock (_lock)
        {
            var min = since?.ToUnixTimeMilliseconds() ?? 0;
            return new JsonArray(_events.Where(e => (long?)e["at"] >= min).Reverse().Take(count).Select(e => (JsonNode)e.DeepClone()).ToArray());
        }
    }
}
