using System.Text.Json.Nodes;

namespace Chuanshu;

sealed class ContactNames
{
    public const string Ungrouped = "未分组";
    const string GroupsMetaKey = "__groups";
    const string CollapsedMetaKey = "__collapsed";

    readonly string path;
    JsonObject data;
    public long Version { get; private set; }

    public ContactNames(string? customPath = null)
    {
        path = customPath ?? Settings.DataPath("contacts.json");
        data = Settings.ReadConfig(path);
    }

    static string Key(Peer peer) => $"{peer.Proto}:{peer.Key}";
    static bool IsMetaKey(string key) => key.StartsWith("__", StringComparison.Ordinal);

    public string Nickname(IEnumerable<Peer> peers) =>
        peers.Select(p => data[Key(p)]?["nickname"]?.ToString()).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? "";

    public IEnumerable<Peer> SavedContacts()
    {
        foreach (var kv in data)
        {
            if (IsMetaKey(kv.Key) || kv.Value is not JsonObject entry) continue;
            string proto = entry["proto"]?.ToString()
                ?? ((int?)entry["version"] == 1 ? "v1" : "v2");
            yield return new(proto, (string)entry["key"]!, (string)entry["name"]!,
                (string)entry["ip"]!, (int)entry["port"]!, (string)entry["platform"]!, (string)entry["host"]!);
        }
    }

    public bool Pinned(IEnumerable<Peer> peers) => peers.Any(p => (bool?)data[Key(p)]?["pinned"] == true);
    public bool Hidden(IEnumerable<Peer> peers) => peers.All(p => (bool?)data[Key(p)]?["hidden"] == true);

    public IReadOnlyList<string> Groups()
    {
        var result = new List<string>();
        if (data[GroupsMetaKey] is JsonArray arr)
        {
            foreach (var node in arr)
            {
                var name = node?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(name) &&
                    !string.Equals(name, Ungrouped, StringComparison.OrdinalIgnoreCase) &&
                    !result.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(name);
                }
            }
        }
        return result;
    }

    public string GroupOf(IEnumerable<Peer> peers)
    {
        var customGroups = Groups();
        foreach (var p in peers)
        {
            var g = data[Key(p)]?["group"]?.ToString()?.Trim();
            if (!string.IsNullOrEmpty(g))
            {
                var match = customGroups.FirstOrDefault(x => x.Equals(g, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }
        }
        return Ungrouped;
    }

    public bool CreateGroup(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || string.Equals(name, Ungrouped, StringComparison.OrdinalIgnoreCase))
            return false;

        var updated = Settings.ReadConfig(path);
        var groups = ReadStringArray(updated, GroupsMetaKey);
        if (groups.Contains(name, StringComparer.OrdinalIgnoreCase))
            return false;

        groups.Add(name);
        WriteStringArray(updated, GroupsMetaKey, groups);
        SaveObject(updated);
        return true;
    }

    public bool DeleteGroup(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || string.Equals(name, Ungrouped, StringComparison.OrdinalIgnoreCase))
            return false;

        var updated = Settings.ReadConfig(path);
        var groups = ReadStringArray(updated, GroupsMetaKey);
        int removed = groups.RemoveAll(g => g.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return false;

        WriteStringArray(updated, GroupsMetaKey, groups);

        var collapsed = ReadStringArray(updated, CollapsedMetaKey);
        collapsed.RemoveAll(g => g.Equals(name, StringComparison.OrdinalIgnoreCase));
        WriteStringArray(updated, CollapsedMetaKey, collapsed);

        foreach (var kv in updated)
        {
            if (IsMetaKey(kv.Key) || kv.Value is not JsonObject record) continue;
            var current = record["group"]?.ToString()?.Trim();
            if (!string.IsNullOrEmpty(current) && current.Equals(name, StringComparison.OrdinalIgnoreCase))
                record["group"] = null;
        }
        SaveObject(updated);
        return true;
    }

    public void SetGroup(Peer[] peers, string? groupName)
    {
        var normalized = string.IsNullOrWhiteSpace(groupName) || string.Equals(groupName.Trim(), Ungrouped, StringComparison.OrdinalIgnoreCase)
            ? null
            : groupName.Trim();

        var updated = Settings.ReadConfig(path);
        if (normalized != null)
        {
            var groups = ReadStringArray(updated, GroupsMetaKey);
            var existing = groups.FirstOrDefault(g => g.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            if (existing != null) normalized = existing;
            else
            {
                groups.Add(normalized);
                WriteStringArray(updated, GroupsMetaKey, groups);
            }
        }
        ApplyField(updated, peers, "group", normalized == null ? null : JsonValue.Create(normalized));
        SaveObject(updated);
    }

    public bool IsCollapsed(string groupName)
    {
        if (data[CollapsedMetaKey] is not JsonArray arr) return false;
        foreach (var node in arr)
            if (string.Equals(node?.ToString(), groupName, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    public bool ToggleCollapsed(string groupName)
    {
        var updated = Settings.ReadConfig(path);
        var collapsed = ReadStringArray(updated, CollapsedMetaKey);
        bool nowCollapsed;
        if (collapsed.RemoveAll(g => g.Equals(groupName, StringComparison.OrdinalIgnoreCase)) > 0)
            nowCollapsed = false;
        else
        {
            collapsed.Add(groupName);
            nowCollapsed = true;
        }
        WriteStringArray(updated, CollapsedMetaKey, collapsed);
        SaveObject(updated);
        return nowCollapsed;
    }

    public void Save(Peer[] peers, string nickname) => Update(peers, "nickname", JsonValue.Create(nickname.Length == 0 ? null : nickname));
    public void Pin(Peer[] peers, bool value) => Update(peers, "pinned", JsonValue.Create(value));
    public void Hide(Peer[] peers) => Update(peers, "hidden", JsonValue.Create(true));

    void Update(Peer[] peers, string field, JsonNode? value)
    {
        var updated = Settings.ReadConfig(path);
        ApplyField(updated, peers, field, value);
        SaveObject(updated);
    }

    static void ApplyField(JsonObject updated, Peer[] peers, string field, JsonNode? value)
    {
        foreach (var p in peers.Reverse())
        {
            var key = Key(p);
            var record = updated[key] as JsonObject ?? new JsonObject();
            record["proto"] = p.Proto;
            if (p.Proto is "v1" or "v2") record["version"] = p.Proto == "v1" ? 1 : 2;
            record["key"] = p.Key;
            record["name"] = p.Name;
            record["ip"] = p.Ip;
            record["port"] = p.Port;
            record["platform"] = p.Platform;
            record["host"] = p.Host;
            record[field] = value?.DeepClone();
            updated[key] = record;
        }
    }

    void SaveObject(JsonObject updated)
    {
        Settings.WriteConfig(path, updated);
        data = updated;
        Version++;
    }

    static List<string> ReadStringArray(JsonObject obj, string key)
    {
        var list = new List<string>();
        if (obj[key] is JsonArray arr)
        {
            foreach (var n in arr)
            {
                var s = n?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(s)) list.Add(s);
            }
        }
        return list;
    }

    static void WriteStringArray(JsonObject obj, string key, List<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create(v));
        obj[key] = arr;
    }
}
