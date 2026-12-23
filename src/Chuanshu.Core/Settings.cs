using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Chuanshu;

sealed class Settings
{
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string DataDirectory { get; } = ResolveDataDirectory(AppContext.BaseDirectory);

    internal static string ResolveDataDirectory(string baseDir)
    {
        var env = Environment.GetEnvironmentVariable("CHUANSHU_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env);
        var trimmed = Path.TrimEndingDirectorySeparator(baseDir);
        if (string.Equals(Path.GetFileName(trimmed), "lib", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrEmpty(parent) &&
                (File.Exists(Path.Combine(parent, "config.json")) ||
                 File.Exists(Path.Combine(parent, "chuanshu")) ||
                 File.Exists(Path.Combine(parent, "chuanshu.cli"))))
                return parent;
        }
        return baseDir;
    }
    public static string Expand(string path) => Path.GetFullPath(path.StartsWith("~/") || path.StartsWith(@"~\") ? Path.Combine(Home, path[2..]) : path);
    public static string DataPath(string path) => path.StartsWith("~/") || path.StartsWith(@"~\")
        ? Expand(path)
        : Path.GetFullPath(path, DataDirectory);
    volatile JsonNode config;
    public string ConfigPath { get; }

    internal static JsonObject ReadConfig(string path) => File.Exists(path)
        ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
            { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject()
        : new JsonObject();

    internal static void WriteConfig(string path, JsonObject data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temporary))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
                { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                data.WriteTo(writer);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    public void SaveChanges(IEnumerable<(string Group, string Key, JsonNode? Value)> changes)
    {
        var input = File.Exists(ConfigPath) ? File.ReadAllBytes(ConfigPath) : ReadTemplate();
        bool bom = input.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf });
        if (bom) input = input[3..];
        foreach (var (group, key, value) in changes)
            input = ConfigDocument.Update(input, group, key, value);
        if (bom) input = [0xef, 0xbb, 0xbf, .. input];
        var temporary = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, input);
            File.Move(temporary, ConfigPath, true);
        }
        finally { File.Delete(temporary); }
        Reload();
    }

    public void Reload()
    {
        config = ReadConfig(ConfigPath);
        ApplyConfig();
    }

    void ApplyConfig()
    {
        string Identity(string key, string fallback) => string.Join("_", Value("identity", key, fallback).Replace(':', '_').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Name = Identity("name", Environment.UserName);
        Host = Identity("host", Environment.MachineName);
        Platform = Identity("platform", OperatingSystem.IsWindows() ? "Windows" : "Linux");
        Inbox = ResolvePath(Value("receive", "dir", ""), "ReceivedFiles", "文件接收目录", directory: true);
    }

    static byte[] ReadTemplate()
    {
        using var template = typeof(Settings).Assembly.GetManifestResourceStream("Chuanshu.ConfigTemplate")!;
        using var buffer = new MemoryStream();
        template.CopyTo(buffer);
        return buffer.ToArray();
    }

    public string Name { get; private set; } = "";
    public string Host { get; private set; } = "";
    public string Platform { get; private set; } = "";
    public string Mac { get; }
    public string Uuid { get; }
    public string Signature => $"kylin-ipmsg {Name} {Host} {Mac} {Platform}";
    public string Inbox { get; set; } = "";
    public string Database => ResolvePath(Value("history", "db", ""), "history.db", "历史数据库");
    public string LogPath => ResolvePath(Value("log", "file", ""), "chuanshu.log", "日志文件");

    public static string ResolvePath(string? value, string fallback, string label, bool directory = false, bool validate = false)
    {
        try
        {
            string path = DataPath(string.IsNullOrWhiteSpace(value) ? fallback : value.Trim());
            if (directory && File.Exists(path))
                throw new IOException("该路径指向文件");
            if (!directory && (Path.GetFileName(path).Length == 0 || Directory.Exists(path)))
                throw new IOException("该路径指向目录");
            if (validate)
            {
                string parent = directory ? path : Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(parent);
                if (!directory && File.Exists(path))
                {
                    using var file = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                }
                else
                {
                    using var probe = new FileStream(Path.Combine(parent, $".chuanshu-{Guid.NewGuid():N}.tmp"),
                        FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                }
            }
            return path;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            throw new IOException($"{label}路径无效（{value}）\n{ex.Message}", ex);
        }
    }
    public string Value(string group, string key, string fallback)
    {
        var value = config[group]?[key]?.ToString();
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }
    public bool Flag(string group, string key, bool fallback = true) => bool.Parse(Value(group, key, fallback.ToString()));
    public int Number(string group, string key, int fallback) => int.Parse(Value(group, key, fallback.ToString()));
    public int Port(int version, string transport) => Number("network", $"v{version}_{transport}_port", (version == 1 ? 9695 : 39900) + (transport == "tcp" ? 1 : 0));
    public string DefaultProtocol => Value("network", "default_protocol", "fast").ToLowerInvariant();
    public int FastUdpPort => Number("fast", "udp_port", 39902);
    public int FastTcpPort => Number("fast", "tcp_port", 39903);
    public int IptuxPort => Number("iptux", "port", 2425);
    public int FeiqPort => Number("feiq", "port", 2425);
    public string CloseAction => Value("ui", "close_action", "exit").ToLowerInvariant();
    public string[] Broadcasts => config["network"]?["broadcast_addresses"]?.AsArray().Select(n => n!.ToString()).ToArray() ?? [];
    public Settings(string? path = null)
    {
        ConfigPath = Path.GetFullPath(path ?? DataPath("config.json"));
        if (path != null && !File.Exists(ConfigPath)) throw new FileNotFoundException(ConfigPath);
        config = ReadConfig(ConfigPath);
        ApplyConfig();
        var mac = Value("identity", "mac", "auto");
        var uuid = Value("identity", "uuid", "auto");
        if (mac == "auto" || uuid == "auto")
        {
            var statePath = DataPath("state.json");
            using var mutex = new Mutex(false, "ChuanshuIdentityState");
            try { mutex.WaitOne(); } catch (AbandonedMutexException) { }
            try
            {
                var state = File.Exists(statePath) ? JsonNode.Parse(File.ReadAllText(statePath))!.AsObject() : new JsonObject();
                bool dirty = false;
                if (mac == "auto")
                {
                    var savedMac = state["mac"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(savedMac))
                    {
                        mac = savedMac;
                    }
                    else
                    {
                        var bytes = NetworkInterface.GetAllNetworkInterfaces().Select(n => n.GetPhysicalAddress().GetAddressBytes()).FirstOrDefault(b => b.Length == 6) ?? Guid.NewGuid().ToByteArray()[..6];
                        mac = BitConverter.ToString(bytes).Replace('-', ':').ToLowerInvariant();
                        state["mac"] = mac;
                        dirty = true;
                    }
                }
                if (uuid == "auto")
                {
                    var savedUuid = state["uuid"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(savedUuid))
                    {
                        uuid = savedUuid;
                    }
                    else
                    {
                        uuid = Guid.NewGuid().ToString();
                        state["uuid"] = uuid;
                        dirty = true;
                    }
                }
                if (dirty) WriteConfig(statePath, state);
            }
            finally { mutex.ReleaseMutex(); }
        }
        Mac = mac;
        Uuid = uuid;
    }

    static readonly object InterfaceCacheGate = new();
    static InterfaceAddress[] cachedInterfaces = [];
    static long interfaceCacheTicks;
    static bool interfaceChangeHooked;

    internal static void InvalidateInterfaceCache()
    {
        lock (InterfaceCacheGate) Volatile.Write(ref interfaceCacheTicks, 0);
    }

    public static InterfaceAddress[] Interfaces()
    {
        long now = Environment.TickCount64;
        var snapshot = cachedInterfaces;
        long cachedAt = Volatile.Read(ref interfaceCacheTicks);
        if (cachedAt > 0 && now - cachedAt < 15_000)
            return snapshot;

        lock (InterfaceCacheGate)
        {
            if (!interfaceChangeHooked)
            {
                interfaceChangeHooked = true;
                try { NetworkChange.NetworkAddressChanged += (_, _) => InvalidateInterfaceCache(); } catch { }
            }
            now = Environment.TickCount64;
            if (Volatile.Read(ref interfaceCacheTicks) > 0 && now - Volatile.Read(ref interfaceCacheTicks) < 15_000)
                return cachedInterfaces;

            var list = new List<InterfaceAddress>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && unicast.IPv4Mask != null)
                        list.Add(new InterfaceAddress(unicast.Address, unicast.IPv4Mask));
                }
            }
            cachedInterfaces = list.ToArray();
            Volatile.Write(ref interfaceCacheTicks, now == 0 ? 1 : now);
            return cachedInterfaces;
        }
    }
}
readonly record struct InterfaceAddress(IPAddress Address, IPAddress IPv4Mask)
{
    public uint AddressBits { get; } = BitConverter.ToUInt32(Address.GetAddressBytes(), 0);
    public uint MaskBits { get; } = BitConverter.ToUInt32(IPv4Mask.GetAddressBytes(), 0);

    public bool SameSubnet(uint ipBits) => ((AddressBits ^ ipBits) & MaskBits) == 0;
}
record Peer(
    string Proto,
    string Key,
    string Name,
    string Ip,
    int Port,
    string Platform = "",
    string Host = "",
    long Seen = 0,
    string Family = "",
    string AppId = "")
{
    public string EffectiveFamily => Family.Length > 0 ? Family : DefaultFamily(Proto);
    public string ProtoLabel => ProtocolDisplay.Label(Proto);
    public static string DefaultFamily(string proto) => proto is "fast" or "v1" or "v2" ? "chuanshu" : proto;
    public override string ToString() => $"{Name}   {Ip}   [{ProtoLabel}]";
}
record Entry(Peer Peer, string Direction, string Kind, string Body, string Path, long Size, double Time, long Id = 0)
{
    public string Display => $"{DateTimeOffset.FromUnixTimeSeconds((long)Time).LocalDateTime:MM-dd HH:mm}  {(Direction == "out" ? "我" : Peer.Name)}  {(Kind == "file" ? "▣ " + Path : Body)}";
}
