using System.Collections.Concurrent;
using System.Net;

namespace Chuanshu;

sealed class Node : IProtocolHost, IDisposable
{
    public Settings Config { get; }
    public History History { get; }
    public IReadOnlyList<IProtocol> Protocols { get; }
    readonly Dictionary<string, IProtocol> protocolById;
    readonly ConcurrentDictionary<(string Proto, string Key, string Ip), Peer> peers = new();
    readonly CancellationTokenSource stop = new();
    readonly List<Task> workers = [];
    readonly object lifecycle = new();
    int started;
    public event Action<Entry>? Message;
    public event Action<string>? Notice;
    public long Revision;
    readonly object groupGate = new();
    long groupRevision = -1;
    long groupNextExpirySecond = long.MaxValue;
    HashSet<(string Proto, string Key, string Ip)> groupOnlineKeys = [];
    Peer[][] groups = [];
    public string[] ExtraPeers = [];
    public string[] EnabledProtocolIds { get; }

    public Node(Settings settings, bool persist = true, IProtocol[]? protocols = null)
    {
        Config = settings;
        Protocols = protocols ?? CreateDefaultProtocols(settings);
        protocolById = Protocols.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        EnabledProtocolIds = Protocols.Where(p => p.IsEnabled).Select(p => p.Id).ToArray();
        History = new(settings, persist && settings.Flag("history", "enabled"));
        foreach (var p in History.Contacts())
            peers[(p.Proto, p.Key, p.Ip)] = p with { Family = ResolveFamily(p.Proto, p.Family) };
    }

    public static IProtocol[] CreateDefaultProtocols(Settings settings) =>
    [
        new FastTransferProtocol(settings),
        new ChuanshuV1Protocol(settings),
        new ChuanshuV2Protocol(settings),
        new IptuxProtocol(settings),
        new FeiqProtocol(settings)
    ];

    public IProtocol? GetProtocol(string id) => protocolById.GetValueOrDefault(id);

    string ResolveFamily(string proto, string family) =>
        family.Length > 0 ? family : protocolById.TryGetValue(proto, out var p) ? p.Family : Peer.DefaultFamily(proto);

    int ProtocolPriority(string proto) =>
        protocolById.TryGetValue(proto, out var p) ? p.Priority : 0;

    bool IsProtocolEnabled(string proto) =>
        protocolById.TryGetValue(proto, out var p) && p.IsEnabled;

    public void AddOfflineContacts(IEnumerable<Peer> contacts)
    {
        foreach (var peer in contacts)
            peers.TryAdd((peer.Proto, peer.Key, peer.Ip), peer with { Family = ResolveFamily(peer.Proto, peer.Family) });
        Interlocked.Increment(ref Revision);
    }

    public void RemoveContacts(IEnumerable<Peer> contacts)
    {
        var keys = contacts.Select(p => (p.Proto, p.Key)).ToHashSet();
        foreach (var key in peers.Keys)
            if (keys.Contains((key.Proto, key.Key))) peers.TryRemove(key, out _);
        Interlocked.Increment(ref Revision);
    }

    public Peer Remember(Peer p)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long timeout = Config.Number("network", "peer_timeout", 60);
        p = p with
        {
            Seen = now,
            Family = ResolveFamily(p.Proto, p.Family)
        };
        bool changed = false;
        var saved = peers.AddOrUpdate(
            (p.Proto, p.Key, p.Ip),
            _ => { changed = true; return p; },
            (_, old) =>
            {
                bool wasOnline = old.Seen > 0 && now - old.Seen < timeout;
                var next = p.Name == p.Ip && old.Name != old.Ip
                    ? old with { Seen = p.Seen, Port = p.Port > 0 ? p.Port : old.Port, AppId = p.AppId.Length > 0 ? p.AppId : old.AppId }
                    : p with { AppId = p.AppId.Length > 0 ? p.AppId : old.AppId };
                if (!wasOnline ||
                    next.Name != old.Name ||
                    next.Port != old.Port ||
                    next.Platform != old.Platform ||
                    next.Host != old.Host ||
                    next.Family != old.Family ||
                    next.AppId != old.AppId)
                {
                    changed = true;
                }
                return next;
            });
        if (changed) Interlocked.Increment(ref Revision);
        return saved;
    }

    public void MarkOffline(string proto, string key)
    {
        bool changed = false;
        foreach (var kv in peers.Where(k => k.Key.Proto.Equals(proto, StringComparison.OrdinalIgnoreCase) && k.Key.Key == key))
            if (kv.Value.Seen != 0 && peers.TryUpdate(kv.Key, kv.Value with { Seen = 0 }, kv.Value))
                changed = true;
        if (changed) Interlocked.Increment(ref Revision);
    }

    public void Notify(string message) => Notice?.Invoke(message);

    public bool Online(Peer p)
    {
        long seen = peers.TryGetValue((p.Proto, p.Key, p.Ip), out var live) ? live.Seen : p.Seen;
        return seen > 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seen < Config.Number("network", "peer_timeout", 60);
    }

    public Peer[][] Groups()
    {
        lock (groupGate)
        {
            long revision = Interlocked.Read(ref Revision);
            long second = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (groupRevision == revision && second < groupNextExpirySecond)
                return groups;

            long timeout = Config.Number("network", "peer_timeout", 60);
            if (groupRevision == revision)
            {
                // Re-check whether any previously-online peer actually expired or merely had its Seen refreshed.
                long nextExpiry = long.MaxValue;
                bool onlineStatusChanged = false;
                foreach (var kv in peers)
                {
                    bool isOnline = kv.Value.Seen > 0 && second - kv.Value.Seen < timeout;
                    if (isOnline)
                    {
                        long expiry = kv.Value.Seen + timeout;
                        if (expiry < nextExpiry) nextExpiry = expiry;
                        if (!groupOnlineKeys.Contains(kv.Key)) onlineStatusChanged = true;
                    }
                    else if (groupOnlineKeys.Contains(kv.Key))
                    {
                        onlineStatusChanged = true;
                    }
                }
                if (!onlineStatusChanged)
                {
                    groupNextExpirySecond = nextExpiry;
                    return groups;
                }
            }

            groups = BuildGroups(second, timeout, out var onlineKeys, out long earliestExpiry);
            groupRevision = revision;
            groupOnlineKeys = onlineKeys;
            groupNextExpirySecond = earliestExpiry;
            return groups;
        }
    }

    Peer[][] BuildGroups(long second, long timeout, out HashSet<(string Proto, string Key, string Ip)> onlineKeys, out long earliestExpiry)
    {
        var all = peers.Values.ToArray();
        onlineKeys = [];
        earliestExpiry = long.MaxValue;
        foreach (var p in all)
        {
            if (p.Seen > 0 && second - p.Seen < timeout)
            {
                onlineKeys.Add((p.Proto, p.Key, p.Ip));
                long expiry = p.Seen + timeout;
                if (expiry < earliestExpiry) earliestExpiry = expiry;
            }
        }
        // Resolve protocol keys and explicit instance IDs before considering address hints.
        var identities = all.GroupBy(p => (p.Proto, p.Key)).GroupBy(endpoints =>
        {
            var (proto, key) = endpoints.Key;
            var instance = endpoints.FirstOrDefault(p => p.AppId.Length > 0)?.AppId;
            if (instance != null && endpoints.Any(p => p.AppId.Length > 0 && p.AppId != instance))
                return (Instance: "", Proto: proto, Key: key);
            if (instance == null && proto is "fast" or "v2" && !key.StartsWith("ip:", StringComparison.Ordinal))
                instance = key; // Older databases did not store AppId for these UUID-based protocols.
            return instance is { Length: > 0 } ? (Instance: instance, Proto: "", Key: "") : (Instance: "", Proto: proto, Key: key);
        }).Select(g => g.SelectMany(endpoints => endpoints).ToArray()).ToArray();

        string defaultProto = Config.DefaultProtocol;
        return MergeAddressSessions(identities).Select(g => g
                .OrderByDescending(Online)
                .ThenByDescending(p => p.Proto.Equals(defaultProto, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p => ProtocolPriority(p.Proto))
                .ThenByDescending(p => LocalSubnet(p.Ip))
                .ThenByDescending(p => p.Seen)
                .ToArray())
            .OrderByDescending(g => Online(g[0]))
            .ThenBy(g => g[0].Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g[0].EffectiveFamily, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g[0].Key)
            .ToArray();
    }

    static IEnumerable<Peer[]> MergeAddressSessions(Peer[][] identities)
    {
        var byAddress = identities.Where(g => g.Any(p => p.EffectiveFamily == "chuanshu"))
            .SelectMany(g => g.Select(p => p.Ip).Where(ip => ip.Length > 0).Distinct().Select(ip => (Ip: ip, Group: g)))
            .ToLookup(e => e.Ip, e => e.Group);
        var assigned = new HashSet<Peer[]>();
        var legacyMatches = new Dictionary<Peer[], Peer[]?>();
        foreach (var address in byAddress)
        {
            var local = address.Where(g => g.All(p => p.Ip == address.Key)).ToArray();
            if (local.Length != address.Count())
            {
                // A standalone v1 identity may join a multi-address instance, but must never
                // choose between address owners or let a shared MAC connect other sessions.
                if (local is [var legacy] && address.Count() == 2 && legacy.All(p => p.Proto == "v1"))
                {
                    var owner = address.First(g => g != legacy);
                    if (owner.Any(p => p.Proto is "fast" or "v2") && !owner.Any(p => p.Proto == "v1"))
                        legacyMatches[owner] = legacyMatches.ContainsKey(owner) ? null : legacy;
                }
                local = local.Where(g => !g.Any(p => p.Proto == "v1") || g.Any(p => p.Proto != "v1")).ToArray();
            }
            assigned.UnionWith(local);
            foreach (var session in SessionsAtAddress(local)) yield return session;
        }
        foreach (var (owner, legacy) in legacyMatches)
        {
            if (legacy == null) continue;
            assigned.Add(owner);
            assigned.Add(legacy);
            yield return [.. owner, .. legacy];
        }
        foreach (var group in identities)
            if (!assigned.Contains(group)) yield return group;
    }

    static IEnumerable<Peer[]> SessionsAtAddress(Peer[][] groups)
    {
        if (groups.Length < 2) return groups;
        int fast = 0, v1 = 0, v2 = 0, instances = 0;
        foreach (var group in groups)
        {
            if (group.Any(p => p.Proto == "fast")) fast++;
            if (group.Any(p => p.Proto == "v1")) v1++;
            if (group.Any(p => p.Proto == "v2")) v2++;
            if (group.Any(p => p.Proto == "fast" && !p.Key.StartsWith("ip:", StringComparison.Ordinal)
                            || p.EffectiveFamily != "chuanshu" && p.AppId.Length > 0)) instances++;
        }
        if (instances > 1 || fast > 1 || v1 > 1 || (fast == 0 && v2 > 1)) return groups;

        // Official v2 clients use their own UUIDs even when they coexist with 传书plus.
        return [groups.SelectMany(g => g).ToArray()];
    }

    static bool LocalSubnet(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out _)) return false;
        uint ipBits = BitConverter.ToUInt32(bytes);
        foreach (var iface in Settings.Interfaces())
            if (iface.SameSubnet(ipBits)) return true;
        return false;
    }

    public void Record(Peer p, string dir, string kind, string body = "", string path = "", long size = 0)
    {
        var e = new Entry(p, dir, kind, body, path, size, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d);
        History.Add(e);
        Interlocked.Increment(ref Revision);
        Message?.Invoke(e);
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref started, 1) != 0) return;
        Directory.CreateDirectory(Config.Inbox);
        var bind = IPAddress.Parse(Config.Value("network", "bind_address", "0.0.0.0"));
        foreach (var protocol in Protocols.Where(p => p.IsEnabled))
            protocol.Start(this, bind, stop.Token);

        lock (lifecycle)
        {
            workers.Add(Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    if (Config.Flag("network", "announce")) Announce();
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, Config.Number("network", "hello_interval", 5))), stop.Token);
                }
            }));
        }
    }

    IEnumerable<IPEndPoint> BroadcastTargets()
    {
        var addresses = Settings.Interfaces()
            .Where(i => !IPAddress.IsLoopback(i.Address))
            .Select(i => new IPAddress(i.Address.GetAddressBytes().Zip(i.IPv4Mask.GetAddressBytes(), (a, b) => (byte)(a | ~b)).ToArray()).ToString());
        foreach (var addr in addresses.Concat(Config.Broadcasts).Concat(ExtraPeers).Append("255.255.255.255").Distinct())
            if (IPEndPoint.TryParse(addr, out var ep))
                yield return ep;
    }

    public void Announce(bool goodbye = false)
    {
        var targets = BroadcastTargets().ToArray();
        foreach (var protocol in Protocols.Where(p => p.IsEnabled))
            protocol.Announce(targets, goodbye);
    }

    public async Task SendToGroupAsync(Peer[] group, string protocol, string? text, string[] paths, CancellationToken ct = default)
    {
        if (text == null && paths.Length == 0) throw new ArgumentException("请选择文件或文件夹");
        paths = paths.Select(Settings.Expand).ToArray();
        foreach (var file in paths) if (!Path.Exists(file)) throw new FileNotFoundException(file);

        string defaultProto = Config.DefaultProtocol;
        var candidates = group
            .Where(p => IsProtocolEnabled(p.Proto) && (protocol == "auto" || p.Proto.Equals(protocol, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(Online)
            .ThenByDescending(p => protocol == "auto" && p.Proto.Equals(defaultProto, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => ProtocolPriority(p.Proto))
            .ThenByDescending(p => LocalSubnet(p.Ip))
            .ThenByDescending(p => p.Seen)
            .ToArray();

        if (candidates.Length == 0)
            throw new IOException($"所选会话不支持或未启用协议 {protocol}");

        await SendCandidatesAsync(candidates, null, group[0].Name, text, paths, ct);
    }

    public async Task Send(string target, string protocol, string? text, string[] paths, CancellationToken ct = default)
    {
        if (text == null && paths.Length == 0) throw new ArgumentException("请选择文件或文件夹");
        paths = paths.Select(Settings.Expand).ToArray();
        foreach (var file in paths) if (!Path.Exists(file)) throw new FileNotFoundException(file);

        bool direct = target.Contains('.') && IPEndPoint.TryParse(target, out _);
        if (!direct && !Groups().Any(g => g.Any(p => p.Key == target || p.Name == target)))
            await Task.Delay(700, ct);

        var currentGroups = Groups();
        var endpoint = direct ? IPEndPoint.Parse(target) : null;
        var matches = currentGroups.Where(g => g.Any(p =>
            p.Ip == endpoint?.Address.ToString() ||
            p.Name.Equals(target, StringComparison.OrdinalIgnoreCase) ||
            p.Key == target)).ToArray();

        if (matches.Length == 0 && int.TryParse(target, out int index) && index > 0 && index <= currentGroups.Length)
            matches = [currentGroups[index - 1]];
        if (matches.Length == 0 && !direct)
            matches = currentGroups.Where(g => g.Any(p => p.Name.Contains(target, StringComparison.OrdinalIgnoreCase))).ToArray();

        if (matches.Length > 1 && protocol != "auto")
            matches = matches.Where(g => g.Any(p => p.Proto.Equals(protocol, StringComparison.OrdinalIgnoreCase))).ToArray();

        if (matches.Length > 1 && !direct)
            throw new ArgumentException("好友名不唯一或存在多个协议会话，请指定 IP 或 --proto");
        if (matches.Length == 0 && !direct)
            throw new ArgumentException("未找到好友 " + target);

        string defaultProto = Config.DefaultProtocol;
        List<Peer> candidates;
        if (direct)
        {
            var ip = endpoint!.Address.ToString();
            candidates = matches.SelectMany(g => g).Where(p => p.Ip == ip).ToList();
            foreach (var proto in Protocols.Where(p => p.IsEnabled))
            {
                if (!candidates.Any(c => c.Proto.Equals(proto.Id, StringComparison.OrdinalIgnoreCase)))
                    candidates.Add(new(proto.Id, "ip:" + ip, ip, ip, proto.DefaultPort, Family: proto.Family));
            }
            candidates = candidates
                .Where(p => IsProtocolEnabled(p.Proto) && (protocol == "auto" || p.Proto.Equals(protocol, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(p => endpoint.Port > 0 && protocolById[p.Proto].DefaultPort == endpoint.Port)
                .ThenByDescending(p => protocol == "auto" && p.Proto.Equals(defaultProto, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(Online)
                .ThenByDescending(p => ProtocolPriority(p.Proto))
                .ToList();
        }
        else
        {
            candidates = matches[0]
                .Where(p => IsProtocolEnabled(p.Proto) && (protocol == "auto" || p.Proto.Equals(protocol, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(Online)
                .ThenByDescending(p => protocol == "auto" && p.Proto.Equals(defaultProto, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p => ProtocolPriority(p.Proto))
                .ThenByDescending(p => LocalSubnet(p.Ip))
                .ThenByDescending(p => p.Seen)
                .ToList();
        }

        if (candidates.Count == 0)
            throw new IOException("没有可用的已启用协议可连接 " + target);

        await SendCandidatesAsync(candidates, endpoint, target, text, paths, ct);
    }

    async Task SendCandidatesAsync(IEnumerable<Peer> candidates, IPEndPoint? endpoint, string label, string? text, string[] paths, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        Exception? last = null;
        foreach (var candidate in candidates)
        {
            if (!protocolById.TryGetValue(candidate.Proto, out var handler) || !handler.IsEnabled)
                continue;
            var p = candidate with { Port = endpoint?.Port > 0 ? endpoint.Port : candidate.Port };
            try
            {
                await handler.SendAsync(p, text, paths, linked.Token);
                return;
            }
            catch (Exception ex) when (!linked.IsCancellationRequested)
            {
                last = ex;
            }
        }
        throw new IOException("无法连接 " + label + " " + last?.Message);
    }

    public void Dispose()
    {
        Announce(true);
        stop.Cancel();
        foreach (var protocol in Protocols)
            protocol.Dispose();
        Task[] pending;
        lock (lifecycle) pending = workers.ToArray();
        try { Task.WaitAll(pending, TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        History.Dispose();
        stop.Dispose();
    }
}
