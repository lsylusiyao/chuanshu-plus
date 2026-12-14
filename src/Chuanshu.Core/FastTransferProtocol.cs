using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Chuanshu;

/// <summary>
/// High-speed binary TCP streaming protocol ("fast") for 传书plus-to-传书plus transfers.
/// Features zero artificial packet delay, zero tar/gzip overhead for directories,
/// large pooled buffers, pipelined multi-file/directory streaming with a single end-of-batch ACK,
/// and exact UTC creation/modification timestamp synchronization for files and folders.
/// Falls back seamlessly to v2 / v1 / iptux / feiq when talking to other clients.
/// </summary>
sealed class FastTransferProtocol(Settings settings) : ProtocolBase(settings)
{
    static readonly byte[] Magic = "CSFT"u8.ToArray();
    static readonly byte[] AckOkay = "OKAY"u8.ToArray();
    const byte WireVersion = 1;

    const byte FrameText = 0x01;
    const byte FrameFile = 0x02;
    const byte FrameDirBegin = 0x03;
    const byte FrameDirSubDir = 0x04;
    const byte FrameDirFile = 0x05;
    const byte FrameDirEnd = 0x06;
    const byte FrameEnd = 0xFF;

    readonly ConcurrentDictionary<TcpClient, byte> connections = new();
    readonly List<Task> workers = [];
    readonly object lifecycle = new();
    UdpClient? udp;
    TcpListener? listener;
    CancellationToken stopToken;

    public override string Id => "fast";
    public override string Family => "chuanshu";
    public override string DisplayName => "高速传输";
    public override bool IsEnabled => Config.Flag("fast", "enabled", true);
    public override int DefaultPort => Config.Number("fast", "tcp_port", 39903);
    public int UdpPort => Config.Number("fast", "udp_port", 39902);
    public override int Priority => 30;
    public override string EndpointSummary() => $"UDP {UdpPort} / TCP {DefaultPort}";

    int BufferSize => Math.Clamp(Config.Number("fast", "buffer_kb", 256), 64, 4096) * 1024;

    public override void Start(IProtocolHost host, IPAddress bindAddress, CancellationToken ct)
    {
        Host = host;
        stopToken = ct;

        var sock = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        if (OperatingSystem.IsWindows())
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            try { sock.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, [0, 0, 0, 0], null); } catch { }
        }
        try
        {
            sock.Client.Bind(new IPEndPoint(bindAddress, UdpPort));
            udp = sock;
            lock (lifecycle) workers.Add(Task.Run(() => ReceiveHelloAsync(sock, ct)));
        }
        catch (SocketException ex)
        {
            sock.Dispose();
            host.Notify($"{Id} UDP {UdpPort} · {ex.Message}");
        }

        var server = new TcpListener(bindAddress, DefaultPort);
        try
        {
            server.Start();
            listener = server;
            lock (lifecycle) workers.Add(Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    var client = await server.AcceptTcpClientAsync(ct);
                    lock (lifecycle)
                    {
                        if (ct.IsCancellationRequested) { client.Dispose(); break; }
                        connections.TryAdd(client, 0);
                        workers.RemoveAll(t => t.IsCompleted);
                        workers.Add(Task.Run(() => ReceiveTcp(client)));
                    }
                }
            }));
        }
        catch (SocketException ex)
        {
            server.Stop();
            host.Notify($"{Id} TCP {DefaultPort} · {ex.Message}");
        }
    }

    async Task ReceiveHelloAsync(UdpClient sock, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try { packet = await sock.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex) when (!ct.IsCancellationRequested)
            {
                if (ex.SocketErrorCode != SocketError.ConnectionReset)
                    try { await Task.Delay(50, ct); } catch (OperationCanceledException) { break; }
                continue;
            }
            if (packet.Buffer.Length < 2) continue;
            byte type = packet.Buffer[0];
            var parts = Encoding.UTF8.GetString(packet.Buffer, 1, packet.Buffer.Length - 1)
                .Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < (type == 4 ? 2 : 6) || parts[0] != "chuanshu-fast")
                continue;
            var key = parts[1];
            if (key == Config.Uuid) continue;
            if (type == 4)
            {
                Host?.MarkOffline(Id, key);
                continue;
            }
            if (type != 1) continue;
            if (!int.TryParse(parts[3], out int port) || port is < 1 or > 65535) continue;
            var ip = packet.RemoteEndPoint.Address.ToString();
            var peer = Host!.Remember(new(
                Id, key, parts[4], ip, port,
                parts[5], "",
                Family: Family, AppId: key));
            if (IPAddress.TryParse(parts[2], out var advertised) &&
                advertised.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(advertised) && !advertised.Equals(IPAddress.Any) && parts[2] != ip)
            {
                Host.Remember(peer with { Ip = parts[2] });
            }
        }
    }

    void SendHello(IPEndPoint endpoint, byte type)
    {
        try
        {
            using var route = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            route.EnableBroadcast = true;
            route.Connect(endpoint);
            var ip = ((IPEndPoint)route.LocalEndPoint!).Address;
            var sig = type == 4
                ? $"chuanshu-fast {Config.Uuid}"
                : $"chuanshu-fast {Config.Uuid} {ip} {DefaultPort} {Config.Name} {Config.Platform}";
            byte[] packet = [type, .. Encoding.UTF8.GetBytes(sig)];
            if (udp != null) udp.Send(packet, endpoint);
            else route.Send(packet);
        }
        catch (SocketException ex)
        {
            Host?.Notify(ex.Message);
        }
    }

    public override void Announce(IEnumerable<IPEndPoint> targets, bool goodbye = false)
    {
        if (goodbye && udp == null) return;
        byte type = (byte)(goodbye ? 4 : 1);
        foreach (var ep in targets)
            SendHello(new IPEndPoint(ep.Address, ep.Port == 0 ? UdpPort : ep.Port), type);
    }

    static void ConfigureSocket(TcpClient client)
    {
        client.NoDelay = true;
        try
        {
            client.SendBufferSize = 1024 * 1024;
            client.ReceiveBufferSize = 1024 * 1024;
        }
        catch { }
    }

    public override async Task SendAsync(Peer peer, string? text, string[] paths, CancellationToken ct)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        ConfigureSocket(client);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Config.Number("transfer", "connect_timeout", 8)));
        await client.ConnectAsync(peer.Ip, peer.Port > 0 ? peer.Port : DefaultPort, timeout.Token);

        if (peer.Key.StartsWith("ip:", StringComparison.Ordinal))
            peer = Host!.Remember(peer);

        int ioTimeout = checked(Config.Number("transfer", "ack_timeout", 120) * 1000);
        client.ReceiveTimeout = ioTimeout;
        client.SendTimeout = ioTimeout;

        using var registration = ct.Register(client.Dispose);
        await Task.Run(() => SendCore(client, peer, text, paths, ct), ct);
    }

    void SendCore(TcpClient client, Peer peer, string? text, string[] paths, CancellationToken ct)
    {
        using var net = client.GetStream();
        using var buffered = new BufferedStream(net, 65536);
        int bufSize = BufferSize;
        byte[] poolBuf = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            // Session header
            buffered.Write(Magic);
            buffered.WriteByte(WireVersion);
            WriteShortString(buffered, Config.Uuid);
            WriteShortString(buffered, Config.Name);
            WriteShortString(buffered, Config.Platform);
            WriteUInt16(buffered, (ushort)DefaultPort);

            if (text != null)
            {
                var utf8 = Encoding.UTF8.GetBytes(text);
                buffered.WriteByte(FrameText);
                WriteInt32(buffered, utf8.Length);
                buffered.Write(utf8);
                Host!.Record(peer, "out", "text", text);
            }

            foreach (var rawPath in paths)
            {
                ct.ThrowIfCancellationRequested();
                if (Directory.Exists(rawPath))
                    SendDirectory(buffered, peer, rawPath, poolBuf, ct);
                else
                    SendFile(buffered, peer, rawPath, poolBuf, ct);
            }

            buffered.WriteByte(FrameEnd);
            buffered.Flush();

            Span<byte> ack = stackalloc byte[4];
            net.ReadExactly(ack);
            if (!ack.SequenceEqual(AckOkay))
                throw new IOException("高速传输确认失败");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(poolBuf);
        }
    }

    void SendFile(Stream output, Peer peer, string filePath, byte[] buffer, CancellationToken ct)
    {
        var info = new FileInfo(filePath);
        long size = info.Length;
        output.WriteByte(FrameFile);
        WriteShortString(output, info.Name);
        WriteInt64(output, size);
        WriteInt64(output, info.CreationTimeUtc.Ticks);
        WriteInt64(output, info.LastWriteTimeUtc.Ticks);

        using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            buffer.Length, FileOptions.SequentialScan))
        {
            CopyExact(fs, output, size, buffer, ct);
        }
        Host!.Record(peer, "out", "file", path: filePath, size: size);
    }

    void SendDirectory(Stream output, Peer peer, string dirPath, byte[] buffer, CancellationToken ct)
    {
        var rootInfo = new DirectoryInfo(dirPath);
        output.WriteByte(FrameDirBegin);
        WriteShortString(output, rootInfo.Name);
        WriteInt64(output, rootInfo.CreationTimeUtc.Ticks);
        WriteInt64(output, rootInfo.LastWriteTimeUtc.Ticks);

        long totalBytes = 0;
        foreach (var entry in WalkFiles(dirPath))
        {
            ct.ThrowIfCancellationRequested();
            if (string.Equals(entry, dirPath, StringComparison.Ordinal)) continue;
            string rel = Path.GetRelativePath(dirPath, entry).Replace(Path.DirectorySeparatorChar, '/');
            if (Directory.Exists(entry))
            {
                var sub = new DirectoryInfo(entry);
                output.WriteByte(FrameDirSubDir);
                WriteShortString(output, rel);
                WriteInt64(output, sub.CreationTimeUtc.Ticks);
                WriteInt64(output, sub.LastWriteTimeUtc.Ticks);
            }
            else if (File.Exists(entry))
            {
                var fi = new FileInfo(entry);
                long size = fi.Length;
                totalBytes += size;
                output.WriteByte(FrameDirFile);
                WriteShortString(output, rel);
                WriteInt64(output, size);
                WriteInt64(output, fi.CreationTimeUtc.Ticks);
                WriteInt64(output, fi.LastWriteTimeUtc.Ticks);
                using var fs = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read,
                    buffer.Length, FileOptions.SequentialScan);
                CopyExact(fs, output, size, buffer, ct);
            }
        }

        output.WriteByte(FrameDirEnd);
        Host!.Record(peer, "out", "file", path: dirPath, size: totalBytes);
    }

    void ReceiveTcp(TcpClient client)
    {
        byte[]? poolBuf = null;
        DirectoryInfo? activeStage = null;
        try
        {
            ConfigureSocket(client);
            int ioTimeout = checked(Config.Number("transfer", "ack_timeout", 120) * 1000);
            client.ReceiveTimeout = ioTimeout;
            client.SendTimeout = ioTimeout;

            string ip = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString();
            using var net = client.GetStream();
            using var input = new BufferedStream(net, 65536);

            Span<byte> magic = stackalloc byte[4];
            input.ReadExactly(magic);
            if (!magic.SequenceEqual(Magic)) throw new InvalidDataException("无效的高速传输协议头");
            int version = input.ReadByte();
            if (version != WireVersion) throw new InvalidDataException($"不支持的高速传输版本：{version}");

            string uuid = ReadShortString(input, 256);
            string name = ReadShortString(input, 256);
            string platform = ReadShortString(input, 128);
            int senderPort = ReadUInt16(input);
            var peer = Host!.Remember(new(
                Id, uuid.Length > 0 ? uuid : "ip:" + ip,
                name.Length > 0 ? name : ip, ip,
                senderPort > 0 ? senderPort : DefaultPort,
                platform, "", Family: Family, AppId: uuid));

            int bufSize = BufferSize;
            poolBuf = ArrayPool<byte>.Shared.Rent(bufSize);

            string activeRootName = "";
            long activeRootCtime = 0, activeRootMtime = 0;
            long activeDirBytes = 0;
            var activeDirTimes = new List<(string RelPath, long Ctime, long Mtime)>();

            while (true)
            {
                int frame = input.ReadByte();
                if (frame < 0) throw new EndOfStreamException();

                switch ((byte)frame)
                {
                    case FrameText:
                    {
                        int len = ReadInt32(input);
                        if (len is < 0 or > 16 * 1024 * 1024) throw new InvalidDataException("文本消息过长");
                        var bytes = new byte[len];
                        input.ReadExactly(bytes);
                        Host.Record(peer, "in", "text", Encoding.UTF8.GetString(bytes));
                        break;
                    }
                    case FrameFile:
                    {
                        string fileName = ReadShortString(input, 4096);
                        if (fileName.Contains('/') || fileName.Contains('\\')) throw new InvalidDataException("非法文件名");
                        SafePath(Config.Inbox, fileName);
                        long size = ReadInt64(input);
                        CheckSize(size);
                        long ctime = ReadInt64(input);
                        long mtime = ReadInt64(input);

                        string temp = Path.Combine(Config.Inbox, ".cs_" + Guid.NewGuid() + ".part");
                        try
                        {
                            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                bufSize, FileOptions.SequentialScan))
                            {
                                CopyExact(input, fs, size, poolBuf, stopToken);
                            }
                            string dst;
                            lock (CommitGate)
                            {
                                dst = AvailablePath(SafePath(Config.Inbox, fileName), false);
                                File.Move(temp, dst, Config.Flag("receive", "overwrite", false));
                            }
                            ApplyTimestampsTicks(dst, isDir: false, ctime, mtime);
                            Host.Record(peer, "in", "file", path: dst, size: size);
                        }
                        finally
                        {
                            if (File.Exists(temp)) File.Delete(temp);
                        }
                        break;
                    }
                    case FrameDirBegin:
                    {
                        if (activeStage != null) throw new InvalidDataException("上一个目录传输尚未结束");
                        activeRootName = ReadShortString(input, 4096);
                        if (activeRootName.Contains('/') || activeRootName.Contains('\\'))
                            throw new InvalidDataException("非法目录名");
                        SafePath(Config.Inbox, activeRootName);
                        activeRootCtime = ReadInt64(input);
                        activeRootMtime = ReadInt64(input);
                        activeDirBytes = 0;
                        activeDirTimes.Clear();
                        activeStage = Directory.CreateDirectory(Path.Combine(Config.Inbox, ".cs_dir_" + Guid.NewGuid()));
                        Directory.CreateDirectory(SafePath(activeStage.FullName, activeRootName));
                        break;
                    }
                    case FrameDirSubDir:
                    {
                        if (activeStage == null) throw new InvalidDataException("缺少目录开始帧");
                        string rel = ReadShortString(input, 16384);
                        long ctime = ReadInt64(input);
                        long mtime = ReadInt64(input);
                        string dirPath = SafePath(Path.Combine(activeStage.FullName, activeRootName), rel);
                        Directory.CreateDirectory(dirPath);
                        activeDirTimes.Add((rel.Replace('\\', '/'), ctime, mtime));
                        break;
                    }
                    case FrameDirFile:
                    {
                        if (activeStage == null) throw new InvalidDataException("缺少目录开始帧");
                        string rel = ReadShortString(input, 16384);
                        long size = ReadInt64(input);
                        activeDirBytes = checked(activeDirBytes + size);
                        CheckSize(activeDirBytes);
                        long ctime = ReadInt64(input);
                        long mtime = ReadInt64(input);
                        string filePath = SafePath(Path.Combine(activeStage.FullName, activeRootName), rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                        using (var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                            bufSize, FileOptions.SequentialScan))
                        {
                            CopyExact(input, fs, size, poolBuf, stopToken);
                        }
                        ApplyTimestampsTicks(filePath, isDir: false, ctime, mtime);
                        break;
                    }
                    case FrameDirEnd:
                    {
                        if (activeStage == null) throw new InvalidDataException("缺少目录开始帧");
                        string stagedRoot = Path.Combine(activeStage.FullName, activeRootName);
                        string dst;
                        lock (CommitGate)
                        {
                            dst = AvailablePath(SafePath(Config.Inbox, activeRootName), true);
                            Directory.Move(stagedRoot, dst);
                        }
                        // Apply directory timestamps bottom-up (deepest children first, root last).
                        foreach (var (rel, ctTicks, mtTicks) in activeDirTimes.OrderByDescending(d => d.RelPath.Length))
                        {
                            string subPath = Path.Combine(dst, rel.Replace('/', Path.DirectorySeparatorChar));
                            if (Directory.Exists(subPath))
                                ApplyTimestampsTicks(subPath, isDir: true, ctTicks, mtTicks);
                        }
                        ApplyTimestampsTicks(dst, isDir: true, activeRootCtime, activeRootMtime);
                        Host.Record(peer, "in", "file", path: dst, size: activeDirBytes);
                        try { activeStage.Delete(true); } catch { }
                        activeStage = null;
                        activeDirTimes.Clear();
                        break;
                    }
                    case FrameEnd:
                    {
                        net.Write(AckOkay);
                        net.Flush();
                        return;
                    }
                    default:
                        throw new InvalidDataException($"未知的高速传输帧类型：0x{frame:X2}");
                }
            }
        }
        catch (EndOfStreamException) { }
        catch (Exception e) when (!stopToken.IsCancellationRequested)
        {
            Host?.Notify($"{DisplayName} · {e.Message}");
        }
        finally
        {
            if (poolBuf != null) ArrayPool<byte>.Shared.Return(poolBuf);
            if (activeStage is { Exists: true })
            {
                try { activeStage.Delete(true); } catch { }
            }
            connections.TryRemove(client, out _);
            client.Dispose();
        }
    }

    static void CopyExact(Stream source, Stream target, long remaining, byte[] buffer, CancellationToken ct)
    {
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int n = source.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
            if (n == 0) throw new EndOfStreamException();
            target.Write(buffer, 0, n);
            remaining -= n;
        }
    }

    static void WriteUInt16(Stream s, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buf, value);
        s.Write(buf);
    }

    static void WriteInt32(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    static void WriteInt64(Stream s, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, value);
        s.Write(buf);
    }

    static void WriteShortString(Stream s, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > ushort.MaxValue) throw new IOException("字段过长");
        WriteUInt16(s, (ushort)bytes.Length);
        s.Write(bytes);
    }

    static ushort ReadUInt16(Stream s)
    {
        Span<byte> buf = stackalloc byte[2];
        s.ReadExactly(buf);
        return BinaryPrimitives.ReadUInt16LittleEndian(buf);
    }

    static int ReadInt32(Stream s)
    {
        Span<byte> buf = stackalloc byte[4];
        s.ReadExactly(buf);
        return BinaryPrimitives.ReadInt32LittleEndian(buf);
    }

    static long ReadInt64(Stream s)
    {
        Span<byte> buf = stackalloc byte[8];
        s.ReadExactly(buf);
        return BinaryPrimitives.ReadInt64LittleEndian(buf);
    }

    static string ReadShortString(Stream s, int maxBytes)
    {
        int len = ReadUInt16(s);
        if (len > maxBytes) throw new InvalidDataException("字段过长");
        if (len == 0) return "";
        var buf = new byte[len];
        s.ReadExactly(buf);
        return Encoding.UTF8.GetString(buf);
    }

    public override void Dispose()
    {
        listener?.Stop();
        udp?.Dispose();
        Task[] pending;
        lock (lifecycle)
        {
            foreach (var c in connections.Keys) c.Dispose();
            pending = workers.ToArray();
        }
        try { Task.WaitAll(pending, TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
    }
}
