using System.Net;

namespace Chuanshu;

interface IProtocolHost
{
    Settings Config { get; }
    Peer Remember(Peer peer);
    void MarkOffline(string proto, string key);
    void Record(Peer peer, string direction, string kind, string body = "", string path = "", long size = 0);
    void Notify(string message);
}

interface IProtocol : IDisposable
{
    string Id { get; }
    string Family { get; }
    string DisplayName { get; }
    bool IsEnabled { get; }
    int DefaultPort { get; }
    int Priority { get; }
    void Start(IProtocolHost host, IPAddress bindAddress, CancellationToken ct);
    void Announce(IEnumerable<IPEndPoint> targets, bool goodbye = false);
    Task SendAsync(Peer peer, string? text, string[] paths, CancellationToken ct);
    string EndpointSummary();
}

abstract class ProtocolBase(Settings settings) : IProtocol
{
    protected static readonly object CommitGate = new();
    protected Settings Config { get; } = settings;
    protected IProtocolHost? Host { get; set; }

    public abstract string Id { get; }
    public abstract string Family { get; }
    public abstract string DisplayName { get; }
    public abstract bool IsEnabled { get; }
    public abstract int DefaultPort { get; }
    public abstract int Priority { get; }

    public abstract void Start(IProtocolHost host, IPAddress bindAddress, CancellationToken ct);
    public abstract void Announce(IEnumerable<IPEndPoint> targets, bool goodbye = false);
    public abstract Task SendAsync(Peer peer, string? text, string[] paths, CancellationToken ct);
    public abstract string EndpointSummary();
    public virtual void Dispose() { }

    protected long MaxBytes => Config.Number("receive", "max_file_mb", 0) * 1048576L;

    protected void CheckSize(long size)
    {
        if (size < 0 || MaxBytes > 0 && size > MaxBytes)
            throw new IOException("接收大小超过限制");
    }

    protected static IEnumerable<string> WalkFiles(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) yield break;
        yield return path;
        if (Directory.Exists(path))
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
                foreach (var entry in WalkFiles(child)) yield return entry;
    }

    protected static string SafePath(string root, string relative)
    {
        var current = root;
        foreach (var part in relative.Replace('\\', '/').Split('/'))
        {
            if (part is "" or "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':') || part.Any(char.IsControl))
                throw new InvalidDataException("无效的接收路径");
            if (OperatingSystem.IsWindows())
            {
                var device = part.Split('.')[0].ToUpperInvariant();
                if (part.EndsWith(' ') || part.EndsWith('.') || device is "CON" or "PRN" or "AUX" or "NUL" || device.Length == 4 && (device.StartsWith("COM") || device.StartsWith("LPT")) && char.IsDigit(device[3]))
                    throw new InvalidDataException("无效的 Windows 文件名");
            }
            current = Path.Combine(current, part);
            var attributes = new FileInfo(current).Attributes;
            if (attributes != (FileAttributes)(-1) && attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("接收路径包含链接");
        }
        return current;
    }

    protected string AvailablePath(string path, bool dir)
    {
        if (!Path.Exists(path) || (!dir && File.Exists(path) && Config.Flag("receive", "overwrite", false)))
            return path;
        var ext = dir ? "" : Path.GetExtension(path);
        string stem = path[..(path.Length - ext.Length)];
        for (int n = 2; ; n++)
        {
            var result = $"{stem} ({n}){ext}";
            if (!Path.Exists(result)) return result;
        }
    }

    protected static void CopyStream(Stream source, Stream target, long size)
    {
        var block = new byte[65536];
        while (size > 0)
        {
            int n = source.Read(block, 0, (int)Math.Min(size, block.Length));
            if (n == 0) throw new EndOfStreamException();
            target.Write(block, 0, n);
            size -= n;
        }
    }

    internal static void ApplyTimestamps(string path, bool isDir, DateTime? creationUtc, DateTime? lastWriteUtc)
    {
        if (creationUtc is { } c && c.Year >= 1970)
        {
            try
            {
                if (isDir) Directory.SetCreationTimeUtc(path, c);
                else File.SetCreationTimeUtc(path, c);
            }
            catch { }
        }
        if (lastWriteUtc is { } m && m.Year >= 1970)
        {
            try
            {
                if (isDir) Directory.SetLastWriteTimeUtc(path, m);
                else File.SetLastWriteTimeUtc(path, m);
            }
            catch { }
        }
    }

    internal static void ApplyTimestampsTicks(string path, bool isDir, long creationTicksUtc, long lastWriteTicksUtc)
    {
        DateTime? c = creationTicksUtc > 0 ? new DateTime(creationTicksUtc, DateTimeKind.Utc) : null;
        DateTime? m = lastWriteTicksUtc > 0 ? new DateTime(lastWriteTicksUtc, DateTimeKind.Utc) : null;
        ApplyTimestamps(path, isDir, c, m);
    }

    internal static void ApplyTimestampsUnixSeconds(string path, bool isDir, long creationUnixSeconds, long lastWriteUnixSeconds)
    {
        DateTime? c = creationUnixSeconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(creationUnixSeconds).UtcDateTime : null;
        DateTime? m = lastWriteUnixSeconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(lastWriteUnixSeconds).UtcDateTime : null;
        ApplyTimestamps(path, isDir, c, m);
    }
}

static class ProtocolDisplay
{
    public static readonly string[] BuiltInProtocols = ["v1", "v2", "iptux", "feiq"];
    public static readonly string[] TerminalGroupOptions = ["全部", "全协议", "传书", "iptux", "飞秋"];

    public static string Label(string proto) => proto switch
    {
        "fast" => "高速传输",
        "v1" => "传书 v1",
        "v2" => "传书 v2",
        "iptux" => "iptux",
        "feiq" => "飞秋",
        _ => proto
    };

    public static string ShortLabel(string proto) => proto switch
    {
        "fast" => "高速",
        "v1" => "传书v1",
        "v2" => "传书v2",
        "iptux" => "iptux",
        "feiq" => "飞秋",
        _ => proto
    };

    public static bool IsFullProtocols(IEnumerable<Peer> group, IEnumerable<string>? enabledProtocols = null)
    {
        var list = group as IList<Peer> ?? group.ToArray();
        if (list.Count == 0) return false;
        var protos = list.Select(p => p.Proto).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var families = list.Select(p => p.EffectiveFamily).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (BuiltInProtocols.All(protos.Contains) || families.Count >= 3)
            return true;
        if (enabledProtocols != null)
        {
            var enabled = enabledProtocols.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (enabled.Length >= 2 && families.Count >= 2 && enabled.All(protos.Contains))
                return true;
        }
        return false;
    }

    public static string TerminalGroup(IEnumerable<Peer> group, IEnumerable<string>? enabledProtocols = null)
    {
        var list = group as IList<Peer> ?? group.ToArray();
        if (list.Count == 0) return "传书";
        if (IsFullProtocols(list, enabledProtocols)) return "全协议";
        var families = list.Select(p => p.EffectiveFamily).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (families.Length > 1) return "全协议";
        return families[0].ToLowerInvariant() switch
        {
            "chuanshu" => "传书",
            "iptux" => "iptux",
            "feiq" => "飞秋",
            var other => other
        };
    }

    public static bool MatchesTerminalGroup(IEnumerable<Peer> group, string selectedGroup, IEnumerable<string>? enabledProtocols = null)
    {
        if (string.IsNullOrWhiteSpace(selectedGroup) || selectedGroup == "全部") return true;
        return TerminalGroup(group, enabledProtocols).Equals(selectedGroup, StringComparison.OrdinalIgnoreCase);
    }

    public static string Summary(IEnumerable<Peer> group, IEnumerable<string>? enabledProtocols = null)
    {
        var list = group as IList<Peer> ?? group.ToArray();
        var labels = list.Select(p => Label(p.Proto)).Distinct().ToArray();
        if (labels.Length == 0) return "";
        return IsFullProtocols(list, enabledProtocols)
            ? $"全协议（{string.Join(" / ", labels)}）"
            : string.Join(" / ", labels);
    }

    public static string ShortSummary(IEnumerable<Peer> group, IEnumerable<string>? enabledProtocols = null)
    {
        var list = group as IList<Peer> ?? group.ToArray();
        if (list.Count == 0) return "";
        if (IsFullProtocols(list, enabledProtocols)) return "全协议";
        var labels = list.Select(p => ShortLabel(p.Proto)).Distinct().ToArray();
        return string.Join("+", labels);
    }
}
