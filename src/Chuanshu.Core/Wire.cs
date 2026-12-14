using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Chuanshu;

sealed class Wire(IProtocolHost host, TcpClient client, int version) : IDisposable
{
    const int PacketSize = 102400, PayloadSize = 101376;
    readonly NetworkStream stream = client.GetStream();
    readonly Settings cfg = host.Config;
    readonly byte[] packet = new byte[PacketSize];
    readonly string ip = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString();
    static readonly object commitGate = new();
    Peer peer = null!;
    byte[] Read(int n) { var bytes = new byte[n]; stream.ReadExactly(bytes); return bytes; }
    string ReadText(int n) => Encoding.UTF8.GetString(Read(n));
    void Write(string s) => stream.Write(Encoding.UTF8.GetBytes(s));
    long Length() => long.Parse(ReadText(9), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
    static string Hex(long n) => n is >= 0 and <= 0xfffffffff ? n.ToString("x9") : throw new IOException("超出 v1 长度限制");
    string Name() => ReadText((int)LengthChecked(16384));
    long LengthChecked(long max) { var n = Length(); return n <= max ? n : throw new InvalidDataException("字段过长"); }
    long MaxBytes => cfg.Number("receive", "max_file_mb", 0) * 1048576L;
    void CheckSize(long size) { if (size < 0 || MaxBytes > 0 && size > MaxBytes) throw new IOException("接收大小超过限制"); }

    void Handshake(bool outgoing)
    {
        if (outgoing) Write("A0B1" + cfg.Signature);
        if (ReadText(4) != (outgoing ? "B0B1" : "A0B1")) throw new InvalidDataException("v1 握手失败");
        // The signature has no length. A legitimate sender waits for B0B1 before sending its first frame.
        var bytes = new List<byte>();
        while (bytes.Count < 4096)
        {
            bytes.Add(Read(1)[0]);
            if (bytes.Count < 20 || stream.DataAvailable) continue;
            var fields = Encoding.UTF8.GetString(bytes.ToArray()).Split(' ');
            if (fields.Length < 5 || fields[4].Length == 0) continue;
            if (client.Client.Poll(50_000, SelectMode.SelectRead) && stream.DataAvailable) continue;
            if (fields.Length != 5 || fields[0] != "kylin-ipmsg") break;
            peer = host.Remember(new("v1", fields[3], fields[1], ip, cfg.Port(1, "tcp"), fields[4], fields[2], Family: "chuanshu"));
            if (!outgoing) Write("B0B1" + cfg.Signature);
            return;
        }
        throw new InvalidDataException("无效的 v1 身份签名");
    }
    public void Send(Peer target, string? text, string[] paths)
    {
        peer = target;
        client.ReceiveTimeout = checked(cfg.Number("transfer", "ack_timeout", 120) * 1000);
        client.SendTimeout = client.ReceiveTimeout;
        if (version == 1) Handshake(true);
        if (text != null)
        {
            var body = Encoding.UTF8.GetBytes(text);
            if (version == 1) { Write("A0A1" + Hex(body.Length)); stream.Write(body); Write("A0A9"); }
            else SendPacket(0, cfg.Flag("transfer", "v2_text_base64") ? Encoding.ASCII.GetBytes(Convert.ToBase64String(body)) : body);
            host.Record(peer, "out", "text", text);
        }
        if (paths.Length == 0) return;
        if (version == 1) SendV1Files(paths);
        else foreach (var path in paths) SendV2File(path);
    }
    static IEnumerable<string> Walk(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) yield break;
        yield return path;
        if (Directory.Exists(path))
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
                foreach (var entry in Walk(child)) yield return entry;
    }
    void SendV1Files(string[] paths)
    {
        var items = paths.SelectMany(root => Walk(root).Select(path => (Path: path, Name: Path.GetRelativePath(Path.GetDirectoryName(root)!, path).Replace(Path.DirectorySeparatorChar, '/')))).ToArray();
        long total = items.Where(x => File.Exists(x.Path)).Sum(x => new FileInfo(x.Path).Length);
        foreach (var item in items)
        {
            bool dir = Directory.Exists(item.Path);
            var size = dir ? 0 : new FileInfo(item.Path).Length;
            Write((dir ? "A0A3" : "A0A2" + Hex(total) + Hex(size)) + Hex(Encoding.UTF8.GetByteCount(item.Name)) + item.Name);
            if (!dir) { using var f = File.OpenRead(item.Path); Copy(f, stream, size); }
            if (ReadText(4) != (dir ? "A0A8" : "A0A7")) throw new IOException("v1 确认失败");
            if (!dir || paths.Contains(item.Path)) host.Record(peer, "out", "file", path: item.Path, size: size);
        }
        Write("A0A9");
    }
    void SendPacket(int type, ReadOnlySpan<byte> body, string extra = "")
    {
        Array.Clear(packet);
        var h = Encoding.UTF8.GetBytes($"uuid:{cfg.Uuid}\r\ntype:{type}\r\nbody_size:{body.Length}\r\n{extra}\r\n");
        if (h.Length + body.Length > PacketSize) throw new IOException("v2 消息超过单包长度");
        h.CopyTo(packet, 0); body.CopyTo(packet.AsSpan(h.Length));
        stream.Write(packet);
        Thread.Sleep(Math.Max(0, cfg.Number("transfer", "packet_delay_ms", 50)));
    }
    void SendV2File(string path)
    {
        bool dir = Directory.Exists(path);
        var name = Path.GetFileName(path) + (dir ? ".tar.gz" : "");
        if (name.IndexOfAny(['\r', '\n']) >= 0) throw new IOException("文件名含换行符");
        string? temporary = null;
        try
        {
            if (dir)
            {
                temporary = Path.GetTempFileName();
                using var archive = File.Create(temporary);
                using var gzip = new GZipStream(archive, CompressionLevel.Fastest);
                using var tar = new TarWriter(gzip);
                foreach (var item in Walk(path)) tar.WriteEntry(item, Path.GetRelativePath(Path.GetDirectoryName(path)!, item).Replace(Path.DirectorySeparatorChar, '/'));
            }
            using var f = File.OpenRead(temporary ?? path);
            int type = dir ? 2 : 1;
            var fsInfo = dir ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
            long ctimeTicks = fsInfo.CreationTimeUtc.Ticks;
            long mtimeTicks = fsInfo.LastWriteTimeUtc.Ticks;
            SendPacket(type, [], $"file_stat:info\r\nfile_type:{(dir ? "dir" : "file")}\r\nfile_name:{name}\r\nfile_total_size:{f.Length}\r\nfile_ctime:{ctimeTicks}\r\nfile_mtime:{mtimeTicks}\r\n");
            var block = new byte[PayloadSize];
            int n;
            while ((n = f.Read(block)) > 0) SendPacket(type, block.AsSpan(0, n), "file_stat:data\r\n");
            SendPacket(type, [], "file_stat:end\r\n");
            if (cfg.Flag("transfer", "tail_flush")) SendPacket(type, [], "file_stat:idle\r\n");
            host.Record(peer, "out", "file", path: path, size: f.Length);
        }
        finally { if (temporary != null) File.Delete(temporary); }
    }

    public void Receive()
    {
        if (version == 1) { Handshake(false); ReceiveV1(); }
        else ReceiveV2();
    }
    static string Safe(string root, string relative)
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
    string Available(string path, bool dir)
    {
        if (!Path.Exists(path) || (!dir && File.Exists(path) && cfg.Flag("receive", "overwrite", false))) return path;
        var ext = dir ? "" : Path.GetExtension(path);
        string stem = path[..(path.Length - ext.Length)];
        for (int n = 2; ; n++) { var result = $"{stem} ({n}){ext}"; if (!Path.Exists(result)) return result; }
    }
    static void Copy(Stream source, Stream target, long size)
    {
        var block = new byte[65536];
        while (size > 0) { int n = source.Read(block, 0, (int)Math.Min(size, block.Length)); if (n == 0) throw new EndOfStreamException(); target.Write(block, 0, n); size -= n; }
    }
    void ReceiveV1()
    {
        var roots = new Dictionary<string, string>();
        while (true)
        {
            string tag = ReadText(4);
            if (tag is "A0A9" or "A0FF") { roots.Clear(); continue; }
            if (tag == "A0A1") { host.Record(peer, "in", "text", ReadText((int)LengthChecked(16 * 1024 * 1024))); continue; }
            if (tag != "A0A2" && tag != "A0A3") throw new InvalidDataException("未知 v1 帧");
            bool dir = tag == "A0A3";
            long size = 0;
            if (!dir) { Length(); size = Length(); CheckSize(size); }
            var name = Name().Replace('\\', '/');
            var parts = name.Split('/', 2);
            if (parts.Length == 2 && roots.TryGetValue(parts[0], out var root)) name = root + "/" + parts[1];
            var path = Safe(cfg.Inbox, name);
            if (dir)
            {
                lock (commitGate)
                {
                    path = Available(path, true);
                    Directory.CreateDirectory(path);
                    if (parts.Length == 1) roots[name] = Path.GetFileName(path);
                }
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = Path.Combine(cfg.Inbox, ".cs_" + Guid.NewGuid() + ".part");
                try
                {
                    using (var f = new FileStream(temp, FileMode.CreateNew)) Copy(stream, f, size);
                    lock (commitGate) { path = Available(path, false); File.Move(temp, path, cfg.Flag("receive", "overwrite", false)); }
                }
                finally { File.Delete(temp); }
            }
            host.Record(peer, "in", "file", path: path, size: size);
            Write(dir ? "A0A8" : "A0A7");
        }
    }
    void ReceiveV2()
    {
        FileStream? file = null;
        string temp = "", name = "";
        bool dir = false;
        long total = 0;
        long ctimeTicks = 0, mtimeTicks = 0;
        try
        {
            while (true)
            {
                stream.ReadExactly(packet);
                int split = packet.AsSpan().IndexOf("\r\n\r\n"u8);
                if (split < 0) throw new InvalidDataException("v2 缺少包头");
                var headers = Encoding.UTF8.GetString(packet, 0, split).Split("\r\n").Select(l => l.Split(':', 2)).ToDictionary(a => a[0], a => a[1]);
                int size = int.Parse(headers["body_size"]);
                var body = packet.AsSpan(split + 4, size);
                peer ??= host.Remember(new("v2", headers["uuid"], ip, ip, cfg.Port(2, "tcp"), Family: "chuanshu", AppId: headers["uuid"]));
                if (headers["type"] == "0")
                {
                    string text = Encoding.UTF8.GetString(body);
                    if (cfg.Flag("transfer", "v2_text_base64"))
                        try { text = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(text)); } catch (FormatException) { } catch (DecoderFallbackException) { }
                    host.Record(peer, "in", "text", text);
                    continue;
                }
                switch (headers.GetValueOrDefault("file_stat"))
                {
                    case "info":
                        if (file != null) throw new InvalidDataException("文件尚未结束");
                        name = headers["file_name"]; dir = headers["file_type"] == "dir";
                        if (name.Contains('/') || name.Contains('\\')) throw new InvalidDataException("非法文件名");
                        Safe(cfg.Inbox, name);
                        total = long.Parse(headers["file_total_size"]); CheckSize(total);
                        ctimeTicks = headers.TryGetValue("file_ctime", out var ctRaw) && long.TryParse(ctRaw, out var ctVal) ? ctVal : 0;
                        mtimeTicks = headers.TryGetValue("file_mtime", out var mtRaw) && long.TryParse(mtRaw, out var mtVal) ? mtVal : 0;
                        temp = Path.Combine(cfg.Inbox, ".cs_" + Guid.NewGuid() + ".part");
                        file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        break;
                    case "data":
                        if (file == null || size > total - file.Position) throw new InvalidDataException("数据长度不符");
                        file.Write(body);
                        break;
                    case "end":
                        if (file == null || file.Position != total) throw new InvalidDataException("文件不完整");
                        file.Dispose(); file = null;
                        if (dir) Extract(temp, name, ctimeTicks, mtimeTicks);
                        else
                        {
                            string path;
                            lock (commitGate) { path = Available(Safe(cfg.Inbox, name), false); File.Move(temp, path, cfg.Flag("receive", "overwrite", false)); }
                            ProtocolBase.ApplyTimestampsTicks(path, isDir: false, ctimeTicks, mtimeTicks);
                            host.Record(peer, "in", "file", path: path, size: total);
                        }
                        File.Delete(temp); temp = "";
                        ctimeTicks = 0; mtimeTicks = 0;
                        break;
                }
            }
        }
        finally { file?.Dispose(); if (temp.Length > 0) File.Delete(temp); }
    }
    void Extract(string archive, string name, long rootCtimeTicks = 0, long rootMtimeTicks = 0)
    {
        var stage = Directory.CreateDirectory(Path.Combine(cfg.Inbox, ".cs_dir_" + Guid.NewGuid()));
        try
        {
            using var f = File.OpenRead(archive);
            using var gzip = new GZipStream(f, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            long expanded = 0;
            var dirTimes = new List<(string RelPath, DateTime MtimeUtc)>();
            while (tar.GetNextEntry() is { } entry)
            {
                var relative = entry.Name.TrimEnd('/');
                if (relative.StartsWith("./")) relative = relative[2..];
                if (relative is "" or ".") continue;
                var path = Safe(stage.FullName, relative);
                var entryMtime = entry.ModificationTime.UtcDateTime;
                if (entry.EntryType == TarEntryType.Directory)
                {
                    Directory.CreateDirectory(path);
                    dirTimes.Add((relative, entryMtime));
                    continue;
                }
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) throw new InvalidDataException("不支持的归档条目");
                expanded = checked(expanded + entry.Length); CheckSize(expanded);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var output = new FileStream(path, FileMode.CreateNew))
                {
                    if (entry.DataStream != null) Copy(entry.DataStream, output, entry.Length);
                }
                ProtocolBase.ApplyTimestamps(path, isDir: false, entryMtime, entryMtime);
            }
            var items = stage.GetFileSystemInfos();
            if (items.Length != 1 || items[0] is not DirectoryInfo) throw new InvalidDataException("目录归档应包含一个根目录：" + name);
            string rootOrigName = items[0].Name;
            string dst;
            lock (commitGate) { dst = Available(Safe(cfg.Inbox, rootOrigName), true); Directory.Move(items[0].FullName, dst); }
            // Apply directory timestamps bottom-up (deepest children first) after moving to final path.
            foreach (var (rel, mtime) in dirTimes.OrderByDescending(d => d.RelPath.Length))
            {
                string mapped = rel == rootOrigName
                    ? dst
                    : rel.StartsWith(rootOrigName + "/", StringComparison.Ordinal)
                        ? Path.Combine(dst, rel[(rootOrigName.Length + 1)..].Replace('/', Path.DirectorySeparatorChar))
                        : "";
                if (mapped.Length > 0 && Directory.Exists(mapped))
                    ProtocolBase.ApplyTimestamps(mapped, isDir: true, mtime, mtime);
            }
            if (rootCtimeTicks > 0 || rootMtimeTicks > 0)
                ProtocolBase.ApplyTimestampsTicks(dst, isDir: true, rootCtimeTicks, rootMtimeTicks);
            host.Record(peer, "in", "file", path: dst, size: expanded);
        }
        finally { stage.Delete(true); }
    }
    public void Dispose() => stream.Dispose();
}
