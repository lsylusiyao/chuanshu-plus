using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Chuanshu;

/// <summary>
/// Shared UDP/TCP port hub so multiple IPMSG-family protocols (e.g. iptux and FeiQ)
/// can share port 2425 simultaneously without bind conflicts, while still supporting
/// separate ports if configured differently.
/// </summary>
sealed class IpmsgPortHub : IDisposable
{
    static readonly object RegistryGate = new();
    static readonly Dictionary<(IPAddress Bind, int Port), IpmsgPortHub> Hubs = new();

    readonly (IPAddress Bind, int Port) key;
    readonly List<IpmsgProtocolBase> handlers = [];
    readonly object handlerGate = new();
    readonly ConcurrentDictionary<TcpClient, byte> connections = new();
    readonly List<Task> workers = [];
    readonly object lifecycle = new();
    readonly CancellationTokenSource stop = new();
    UdpClient? udp;
    TcpListener? listener;
    bool started;

    public int BoundUdpPort { get; private set; }
    public int BoundTcpPort { get; private set; }

    IpmsgPortHub(IPAddress bind, int port) => key = (bind, port);

    public static IpmsgPortHub Attach(IPAddress bind, int port, IpmsgProtocolBase handler, IProtocolHost host)
    {
        lock (RegistryGate)
        {
            if (!Hubs.TryGetValue((bind, port), out var hub))
            {
                hub = new IpmsgPortHub(bind, port);
                Hubs[(bind, port)] = hub;
            }
            hub.AddHandler(handler, host);
            return hub;
        }
    }

    public static void Detach(IpmsgPortHub? hub, IpmsgProtocolBase handler)
    {
        if (hub == null) return;
        bool shouldDispose = false;
        lock (RegistryGate)
        {
            lock (hub.handlerGate)
            {
                hub.handlers.Remove(handler);
                if (hub.handlers.Count == 0)
                {
                    Hubs.Remove(hub.key);
                    shouldDispose = true;
                }
            }
        }
        if (shouldDispose) hub.Dispose();
    }

    void AddHandler(IpmsgProtocolBase handler, IProtocolHost host)
    {
        lock (handlerGate)
        {
            if (!handlers.Contains(handler))
                handlers.Add(handler);
        }
        if (!started)
        {
            started = true;
            StartListeners(host);
        }
    }

    void StartListeners(IProtocolHost host)
    {
        var sock = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        if (OperatingSystem.IsWindows())
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            try { sock.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, [0, 0, 0, 0], null); } catch { }
        }
        try
        {
            sock.Client.Bind(new IPEndPoint(key.Bind, key.Port));
            BoundUdpPort = ((IPEndPoint)sock.Client.LocalEndPoint!).Port;
            udp = sock;
            lock (lifecycle) workers.Add(Task.Run(() => ReceiveUdpAsync(sock, stop.Token)));
        }
        catch (SocketException ex)
        {
            sock.Dispose();
            host.Notify($"IPMSG UDP {key.Port} · {ex.Message}");
        }

        var server = new TcpListener(key.Bind, key.Port);
        try
        {
            server.Start();
            BoundTcpPort = ((IPEndPoint)server.LocalEndpoint).Port;
            listener = server;
            lock (lifecycle) workers.Add(Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var client = await server.AcceptTcpClientAsync(stop.Token);
                    lock (lifecycle)
                    {
                        if (stop.IsCancellationRequested) { client.Dispose(); break; }
                        connections.TryAdd(client, 0);
                        workers.RemoveAll(t => t.IsCompleted);
                        workers.Add(Task.Run(() => HandleTcpClient(client)));
                    }
                }
            }));
        }
        catch (SocketException ex)
        {
            server.Stop();
            host.Notify($"IPMSG TCP {key.Port} · {ex.Message}");
        }
    }

    public bool HasUdp => udp != null;

    public void SendUdp(byte[] data, IPEndPoint endpoint, IProtocolHost? host)
    {
        try
        {
            if (udp != null) udp.Send(data, endpoint);
            else
            {
                using var temp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
                temp.Send(data, endpoint);
            }
        }
        catch (SocketException ex)
        {
            host?.Notify($"IPMSG · {ex.Message}");
        }
    }

    IpmsgProtocolBase[] SnapshotHandlers()
    {
        lock (handlerGate) return handlers.ToArray();
    }

    async Task ReceiveUdpAsync(UdpClient sock, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try { result = await sock.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex) when (!ct.IsCancellationRequested)
            {
                if (ex.SocketErrorCode != SocketError.ConnectionReset)
                    try { await Task.Delay(50, ct); } catch (OperationCanceledException) { break; }
                continue;
            }
            try { DispatchUdp(result.Buffer, result.RemoteEndPoint); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                SnapshotHandlers().FirstOrDefault()?.NotifyHost($"IPMSG · {ex.Message}");
            }
        }
    }

    void DispatchUdp(byte[] buffer, IPEndPoint remote)
    {
        var current = SnapshotHandlers();
        if (current.Length == 0 || buffer.Length == 0) return;

        int colon = Array.IndexOf(buffer, (byte)':');
        if (colon <= 0) return;
        string version = Encoding.UTF8.GetString(buffer, 0, colon);

        // Parse command to see if this is an ACK (RECVMSG = 0x21)
        if (IpmsgProtocolBase.TryPeekMode(buffer, out uint mode) && mode == IpmsgProtocolBase.IPMSG_RECVMSG)
        {
            foreach (var h in current) h.ProcessUdpPacket(buffer, remote);
            return;
        }

        // Route to the best-matching protocol handler on this shared port
        var chosen = current
            .OrderByDescending(h => h.MatchVersionScore(version))
            .ThenByDescending(h => h.Id.Equals(h.DefaultConfiguredProtocol, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(h => h.Priority)
            .First();
        chosen.ProcessUdpPacket(buffer, remote);
    }

    void HandleTcpClient(TcpClient client)
    {
        try
        {
            var current = SnapshotHandlers();
            if (current.Length == 0) return;
            int timeoutMs = current[0].AckTimeoutMs;
            client.ReceiveTimeout = timeoutMs;
            client.SendTimeout = timeoutMs;
            using var stream = client.GetStream();
            var reqBytes = IpmsgProtocolBase.ReadTcpRequest(stream, 8192);
            if (reqBytes.Length == 0) return;
            string req = Encoding.UTF8.GetString(reqBytes);
            var parts = req.Split(':', 6);
            if (parts.Length < 6 || !uint.TryParse(parts[4], out uint command)) return;
            uint mode = command & 0xFFu;
            var args = parts[5].Split(':');
            if (args.Length < 2) return;
            if (!IpmsgProtocolBase.TryParseHexOrDecUInt(args[0], out uint packetNo)) return;
            if (!IpmsgProtocolBase.TryParseHexOrDecUInt(args[1], out uint fileId)) return;
            long offset = args.Length >= 3 && IpmsgProtocolBase.TryParseHexOrDecLong(args[2], out long o) ? o : 0;

            foreach (var h in current)
            {
                if (h.TryServeTcpFile(stream, mode, packetNo, fileId, offset))
                    return;
            }
        }
        catch (EndOfStreamException) { }
        catch (Exception ex) when (!stop.IsCancellationRequested)
        {
            SnapshotHandlers().FirstOrDefault()?.NotifyHost($"IPMSG TCP · {ex.Message}");
        }
        finally
        {
            connections.TryRemove(client, out _);
            client.Dispose();
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener?.Stop();
        udp?.Dispose();
        Task[] pending;
        lock (lifecycle)
        {
            foreach (var c in connections.Keys) c.Dispose();
            pending = workers.ToArray();
        }
        try { Task.WaitAll(pending, TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        stop.Dispose();
    }
}

/// <summary>
/// Shared IPMSG protocol base class for iptux, FeiQ (飞秋), and future IPMSG-compatible protocols.
/// </summary>
abstract class IpmsgProtocolBase(Settings settings) : ProtocolBase(settings)
{
    protected const uint IPMSG_BR_ENTRY = 0x00000001u;
    protected const uint IPMSG_BR_EXIT = 0x00000002u;
    protected const uint IPMSG_ANSENTRY = 0x00000003u;
    protected const uint IPMSG_BR_ABSENCE = 0x00000004u;
    protected const uint IPMSG_SENDMSG = 0x00000020u;
    internal const uint IPMSG_RECVMSG = 0x00000021u;
    protected const uint IPMSG_GETFILEDATA = 0x00000060u;
    protected const uint IPMSG_GETDIRFILES = 0x00000062u;
    protected const uint IPTUX_SENDMSG = 0x000000FBu;

    protected const uint IPMSG_ABSENCEOPT = 0x00000100u;
    protected const uint IPMSG_SENDCHECKOPT = 0x00000100u;
    protected const uint IPMSG_DIALUPOPT = 0x00010000u;
    protected const uint IPMSG_FILEATTACHOPT = 0x00200000u;
    protected const uint IPMSG_UTF8OPT = 0x00800000u;

    protected const uint IPMSG_FILE_REGULAR = 0x00000001u;
    protected const uint IPMSG_FILE_DIR = 0x00000002u;
    protected const uint IPMSG_FILE_RETPARENT = 0x00000003u;
    protected const uint IPMSG_FILE_MTIME = 0x00000014u;
    protected const uint IPMSG_FILE_CREATETIME = 0x00000016u;

    protected const string AppIdMarkerPrefix = "csplus=";

    static readonly Encoding Gb18030;
    static IpmsgProtocolBase()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Gb18030 = ResolveEncoding("gb18030", fallbackToUtf8: false)
            ?? ResolveEncoding("gbk", fallbackToUtf8: false)
            ?? new UTF8Encoding(false);
    }

    sealed record OfferedFile(string FullPath, bool IsDirectory, long Size, long CreatedAt, Encoding Encoding);
    sealed record IncomingFileInfo(uint FileId, string Name, long Size, uint Attr, long Mtime = 0, long Ctime = 0);

    readonly ConcurrentDictionary<uint, TaskCompletionSource<bool>> pendingAcks = new();
    readonly ConcurrentDictionary<(uint PacketNo, uint FileId), OfferedFile> offeredFiles = new();
    readonly ConcurrentDictionary<string, Queue<uint>> recentPackets = new();
    readonly ConcurrentDictionary<string, Encoding> peerEncodings = new();
    readonly ConcurrentDictionary<string, string> knownNames = new();
    readonly List<Task> receiveWorkers = [];
    readonly object workerGate = new();
    IpmsgPortHub? hub;
    CancellationToken stopToken;
    // Seed with Unix timestamp so restarts never produce smaller packet numbers ignored by peers.
    int nextPacketNo = (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() & 0x3FFFFFFF) + Random.Shared.Next(1, 1000);

    protected abstract string ConfigSection { get; }
    protected abstract string MyVersion { get; }
    protected abstract string DefaultPlatformName { get; }
    internal abstract int MatchVersionScore(string version);
    protected virtual string ExtractAppId(string version, List<(int Offset, int Length)> segments, byte[] buffer)
    {
        // Section 4 carries optional "csplus=<uuid>" marker for ChuanshuPlus peer identification
        if (segments.Count >= 5 && segments[4].Length > AppIdMarkerPrefix.Length)
        {
            var tag = Encoding.ASCII.GetString(buffer, segments[4].Offset, segments[4].Length).Trim();
            if (tag.StartsWith(AppIdMarkerPrefix, StringComparison.Ordinal))
                return tag[AppIdMarkerPrefix.Length..];
        }
        return "";
    }

    internal string? LastReceiveError { get; private set; }
    internal string DefaultConfiguredProtocol => Config.DefaultProtocol;
    internal int AckTimeoutMs => Config.Number("transfer", "ack_timeout", 120) * 1000;
    internal void NotifyHost(string msg) => Host?.Notify(msg);

    public override bool IsEnabled => Config.Flag(ConfigSection, "enabled", true);
    public override int DefaultPort => Config.Number(ConfigSection, "port", 2425);
    protected string MyGroup => Config.Value(ConfigSection, "group", "");
    /// <summary>
    /// 本机发送报文所用编码。默认跟随配置；飞秋/iptux 覆写为「系统 ANSI 代码页（中文 Windows 为 GBK）」，
    /// 因为它们的老版本按本地 ANSI 收发中文，而不是 UTF-8。
    /// </summary>
    protected virtual Encoding MyEncoding
    {
        get
        {
            string configured = Config.Value(ConfigSection, "encoding", "utf-8");
            return ResolveEncoding(configured);
        }
    }

    /// <summary>
    /// 对端（未声明编码时）的默认解码编码。
    /// </summary>
    protected Encoding DefaultPeerEncoding => MyEncoding;

    protected int RetryIntervalMs => Math.Clamp(Config.Number(ConfigSection, "retry_interval_ms", 1000), 100, 10000);
    protected int RetryCount => Math.Clamp(Config.Number(ConfigSection, "retry_count", 4), 1, 10);

    public override string EndpointSummary() => $"UDP {DefaultPort} / TCP {DefaultPort}";

    protected static Encoding? ResolveEncoding(string name, bool fallbackToUtf8)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || name.Equals("utf8", StringComparison.OrdinalIgnoreCase))
            return new UTF8Encoding(false);
        try
        {
            var enc = Encoding.GetEncoding(name);
            // 宽松编解码：飞秋/iptux 对端数据可能夹杂非目标编码字节，不能用 ExceptionFallback 抛异常
            return Encoding.GetEncoding(enc.CodePage, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
        }
        catch { return fallbackToUtf8 ? new UTF8Encoding(false) : null; }
    }

    /// <summary>
    /// 系统 ANSI 代码页（中文 Windows 为 936/GBK），用于未声明编码的飞秋等老客户端。
    /// </summary>
    protected static Encoding? SystemAnsiEncoding()
    {
        try
        {
            int cp = OperatingSystem.IsWindows() ? NativeAnsiCodePage() : 0;
            if (cp <= 0) return null;
            return Encoding.GetEncoding(cp, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
        }
        catch { return null; }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern int GetACP();

    static int NativeAnsiCodePage()
    {
        try { return GetACP(); }
        catch { return 0; }
    }

    protected static Encoding ResolveEncoding(string name) => ResolveEncoding(name, fallbackToUtf8: true)!;

    public override void Start(IProtocolHost host, IPAddress bindAddress, CancellationToken ct)
    {
        Host = host;
        stopToken = ct;
        hub = IpmsgPortHub.Attach(bindAddress, DefaultPort, this, host);
    }

    protected uint NextPacketNo() => (uint)Interlocked.Increment(ref nextPacketNo);

    protected byte[] BuildPacket(uint packetNo, uint command, string attach, bool includeEntryExtra = false, string? ipmsgExtra = null, Encoding? targetEncoding = null)
    {
        var enc = targetEncoding ?? MyEncoding;
        var header = $"{MyVersion}:{packetNo}:{Config.Name}:{Config.Host}:{command}:{attach}";
        using var ms = new MemoryStream();
        ms.Write(enc.GetBytes(header));
        ms.WriteByte(0);
        if (includeEntryExtra)
        {
            ms.Write(enc.GetBytes(MyGroup));
            ms.WriteByte(0);
            ms.Write(enc.GetBytes("icon-tux.png"));
            ms.WriteByte(0);
            // 第 4 段声明我们实际使用的编码，飞秋/iptux 据此切换解码
            ms.Write(Encoding.ASCII.GetBytes(enc.CodePage == Encoding.UTF8.CodePage ? "utf-8" : enc.WebName));
            ms.WriteByte(0);
            ms.Write(Encoding.ASCII.GetBytes(AppIdMarkerPrefix + Config.Uuid));
            ms.WriteByte(0);
        }
        else if (ipmsgExtra != null)
        {
            ms.Write(enc.GetBytes(ipmsgExtra));
            ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    void SendUdp(byte[] data, IPEndPoint endpoint)
    {
        if (hub != null) hub.SendUdp(data, endpoint, Host);
        else
        {
            try
            {
                using var temp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
                temp.Send(data, endpoint);
            }
            catch (SocketException ex) { Host?.Notify($"{DisplayName} · {ex.Message}"); }
        }
    }

    public override void Announce(IEnumerable<IPEndPoint> targets, bool goodbye = false)
    {
        if (goodbye && hub is not { HasUdp: true }) return;
        uint utf8Flag = MyEncoding.CodePage == Encoding.UTF8.CodePage ? IPMSG_UTF8OPT : 0u;
        uint cmd = goodbye
            ? (IPMSG_DIALUPOPT | IPMSG_BR_EXIT)
            : (IPMSG_ABSENCEOPT | utf8Flag | IPMSG_BR_ENTRY);
        var packet = BuildPacket(NextPacketNo(), cmd, goodbye ? "" : Config.Name, includeEntryExtra: !goodbye);
        foreach (var ep in targets)
            SendUdp(packet, new IPEndPoint(ep.Address, ep.Port == 0 ? DefaultPort : ep.Port));
    }

    string PeerKeyFor(IPEndPoint ep) =>
        ep.Port == DefaultPort ? $"{Id}:{ep.Address}" : $"{Id}:{ep.Address}:{ep.Port}";

    bool IsSelf(string appId, IPEndPoint remote)
    {
        if (appId.Length > 0 && appId == Config.Uuid) return true;
        if (hub is { BoundUdpPort: > 0 } && remote.Port == hub.BoundUdpPort &&
            Settings.Interfaces().Any(i => i.Address.Equals(remote.Address)))
            return true;
        return false;
    }

    bool IsDuplicatePacket(string peerKey, uint packetNo)
    {
        var queue = recentPackets.GetOrAdd(peerKey, _ => new Queue<uint>());
        lock (queue)
        {
            if (queue.Contains(packetNo)) return true;
            queue.Enqueue(packetNo);
            while (queue.Count > 32) queue.Dequeue();
            return false;
        }
    }

    internal static string DecodePayload(byte[] data, int offset, int count, Encoding? fallback, bool preferUtf8, out bool usedLegacyEncoding)
    {
        usedLegacyEncoding = false;
        if (count <= 0) return "";
        if (!preferUtf8 && fallback != null && fallback.CodePage != Encoding.UTF8.CodePage)
        {
            usedLegacyEncoding = HasNonAscii(data, offset, count);
            return TextEncoding(fallback.CodePage).GetString(data, offset, count);
        }
        try { return new UTF8Encoding(false, true).GetString(data, offset, count); }
        catch (DecoderFallbackException)
        {
            usedLegacyEncoding = true;
            var legacy = fallback != null && fallback.CodePage != Encoding.UTF8.CodePage ? fallback : Gb18030;
            return TextEncoding(legacy.CodePage).GetString(data, offset, count);
        }
    }

    internal static string DecodePayload(byte[] data, int offset, int count, Encoding? fallback, out bool usedLegacyEncoding) =>
        DecodePayload(data, offset, count, fallback, preferUtf8: true, out usedLegacyEncoding);

    static bool HasNonAscii(byte[] data, int offset, int count)
    {
        for (int i = 0; i < count; i++)
            if (data[offset + i] >= 0x80) return true;
        return false;
    }

    /// <summary>
    /// 以指定代码页创建的宽松编码（带 replacement fallback，永不抛异常），用于展示类解码。
    /// </summary>
    static Encoding TextEncoding(int codePage) =>
        Encoding.GetEncoding(codePage, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);

    static string DecodePayload(byte[] data, int offset, int count, Encoding? fallback, bool preferUtf8 = true) =>
        DecodePayload(data, offset, count, fallback, preferUtf8, out _);

    internal static bool TryPeekCommand(byte[] buffer, out uint command)
    {
        command = 0;
        int colons = 0, start = 0;
        for (int i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] == (byte)':')
            {
                colons++;
                if (colons == 4) start = i + 1;
                else if (colons == 5)
                    return uint.TryParse(Encoding.ASCII.GetString(buffer, start, i - start), out command);
            }
        }
        return false;
    }

    internal static bool TryPeekMode(byte[] buffer, out uint mode)
    {
        if (TryPeekCommand(buffer, out uint cmd))
        {
            mode = cmd & 0xFFu;
            return true;
        }
        mode = 0;
        return false;
    }

    internal void ProcessUdpPacket(byte[] buffer, IPEndPoint remote)
    {
        if (buffer.Length == 0 || Host == null) return;

        var segments = new List<(int Offset, int Length)>();
        int pos = 0;
        while (pos < buffer.Length)
        {
            int nul = Array.IndexOf(buffer, (byte)0, pos);
            if (nul < 0) { segments.Add((pos, buffer.Length - pos)); break; }
            segments.Add((pos, nul - pos));
            pos = nul + 1;
        }
        if (segments.Count == 0) return;

        Encoding? advertisedEnc = null;
        if (segments.Count >= 4 && segments[3].Length > 0)
        {
            var encName = Encoding.ASCII.GetString(buffer, segments[3].Offset, segments[3].Length).Trim();
            if (encName.Length > 0) advertisedEnc = ResolveEncoding(encName, fallbackToUtf8: false);
        }

        string peerKey = PeerKeyFor(remote);
        bool hasUtf8Opt = TryPeekCommand(buffer, out uint peekedCmd) && (peekedCmd & IPMSG_UTF8OPT) != 0;
        var preferredEnc = advertisedEnc ?? (hasUtf8Opt ? new UTF8Encoding(false) : peerEncodings.GetValueOrDefault(peerKey) ?? DefaultPeerEncoding);
        bool preferUtf8 = preferredEnc.CodePage == Encoding.UTF8.CodePage;
        string primary = DecodePayload(buffer, segments[0].Offset, segments[0].Length, preferredEnc, preferUtf8, out bool usedLegacy);
        var parts = primary.Split(':', 6);
        if (parts.Length < 5) return;

        string version = parts[0];
        if (!uint.TryParse(parts[1], out uint packetNo)) return;
        string user = parts[2];
        string host = parts[3];
        if (!uint.TryParse(parts[4], out uint command)) return;
        string attach = parts.Length >= 6 ? parts[5] : "";

        string appId = ExtractAppId(version, segments, buffer);
        if (IsSelf(appId, remote)) return;

        if (advertisedEnc != null)
            peerEncodings[peerKey] = advertisedEnc;
        else if (usedLegacy)
            peerEncodings[peerKey] = preferredEnc.CodePage != Encoding.UTF8.CodePage ? preferredEnc : Gb18030;
        else if (hasUtf8Opt)
            peerEncodings[peerKey] = new UTF8Encoding(false);

        var effectiveEnc = peerEncodings.GetValueOrDefault(peerKey, DefaultPeerEncoding);

        uint mode = command & 0xFFu;
        string ip = remote.Address.ToString();
        int port = remote.Port;

        if (mode == IPMSG_BR_EXIT)
        {
            Host.MarkOffline(Id, peerKey);
            return;
        }

        if (mode == IPMSG_RECVMSG)
        {
            if (uint.TryParse(attach.Trim(), out uint ackedNo) && pendingAcks.TryRemove(ackedNo, out var tcs))
                tcs.TrySetResult(true);
            return;
        }

        string displayName = mode is IPMSG_BR_ENTRY or IPMSG_ANSENTRY or IPMSG_BR_ABSENCE
            ? (string.IsNullOrWhiteSpace(attach) ? user : attach.Trim())
            : knownNames.GetValueOrDefault(peerKey, string.IsNullOrWhiteSpace(user) ? ip : user);

        if (mode is IPMSG_BR_ENTRY or IPMSG_ANSENTRY or IPMSG_BR_ABSENCE)
        {
            if (!string.IsNullOrWhiteSpace(displayName)) knownNames[peerKey] = displayName;
            Host.Remember(new(Id, peerKey, displayName, ip, port, DefaultPlatformName, host, Family: Family, AppId: appId));
            if (mode == IPMSG_BR_ENTRY)
            {
                uint utf8Flag = effectiveEnc.CodePage == Encoding.UTF8.CodePage ? IPMSG_UTF8OPT : 0u;
                var reply = BuildPacket(NextPacketNo(), IPMSG_ABSENCEOPT | utf8Flag | IPMSG_ANSENTRY, Config.Name, includeEntryExtra: true, targetEncoding: effectiveEnc);
                SendUdp(reply, remote);
            }
            return;
        }

        if (mode is IPMSG_SENDMSG or IPTUX_SENDMSG)
        {
            var peer = Host.Remember(new(Id, peerKey, displayName, ip, port, DefaultPlatformName, host, Family: Family, AppId: appId));
            if (mode == IPMSG_SENDMSG && (command & IPMSG_SENDCHECKOPT) != 0)
            {
                var ack = BuildPacket(NextPacketNo(), IPMSG_SENDCHECKOPT | IPMSG_RECVMSG, packetNo.ToString(CultureInfo.InvariantCulture), targetEncoding: effectiveEnc);
                SendUdp(ack, remote);
            }
            if (IsDuplicatePacket(peerKey, packetNo)) return;

            if (!string.IsNullOrEmpty(attach))
                Host.Record(peer, "in", "text", attach);

            if (mode == IPMSG_SENDMSG && (command & IPMSG_FILEATTACHOPT) != 0 && segments.Count >= 2 && segments[1].Length > 0)
            {
                bool extraPreferUtf8 = effectiveEnc.CodePage == Encoding.UTF8.CodePage;
                string extra = DecodePayload(buffer, segments[1].Offset, segments[1].Length, effectiveEnc, extraPreferUtf8, out bool extraUsedLegacy);
                if (extraUsedLegacy && effectiveEnc.CodePage == Encoding.UTF8.CodePage)
                {
                    effectiveEnc = Gb18030;
                    peerEncodings[peerKey] = Gb18030;
                }
                var items = DecodeFileInfos(extra);
                if (items.Count > 0)
                {
                    var receiveEnc = effectiveEnc;
                    lock (workerGate)
                    {
                        receiveWorkers.RemoveAll(t => t.IsCompleted);
                        receiveWorkers.Add(Task.Run(() => ReceiveAttachmentsAsync(peer, packetNo, items, receiveEnc, stopToken)));
                    }
                }
            }
        }
    }

    public override async Task SendAsync(Peer peer, string? text, string[] paths, CancellationToken ct)
    {
        var ip = IPAddress.Parse(peer.Ip);
        var targetEp = new IPEndPoint(ip, peer.Port > 0 ? peer.Port : DefaultPort);

        if (peer.Key.StartsWith("ip:", StringComparison.Ordinal))
            peer = Host!.Remember(peer with { Key = PeerKeyFor(targetEp), Family = Family });

        var targetEnc = peerEncodings.GetValueOrDefault(peer.Key, DefaultPeerEncoding);
        uint utf8Flag = targetEnc.CodePage == Encoding.UTF8.CodePage ? IPMSG_UTF8OPT : 0u;

        if (text != null)
        {
            uint packetNo = NextPacketNo();
            var data = BuildPacket(packetNo, IPMSG_SENDCHECKOPT | utf8Flag | IPMSG_SENDMSG, text, targetEncoding: targetEnc);
            await SendReliableUdpAsync(packetNo, data, targetEp, ct);
            Host!.Record(peer, "out", "text", text);
        }

        if (paths.Length > 0)
        {
            uint packetNo = NextPacketNo();
            var extraBuilder = new StringBuilder();
            var records = new List<(string Path, long Size)>();
            uint fileId = 0;
            foreach (var path in paths)
            {
                bool isDir = Directory.Exists(path);
                var info = isDir ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
                long size = isDir ? 0 : ((FileInfo)info).Length;
                long mtime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds();
                long ctime = new DateTimeOffset(info.CreationTimeUtc).ToUnixTimeSeconds();
                uint attr = isDir ? IPMSG_FILE_DIR : IPMSG_FILE_REGULAR;
                string name = Path.GetFileName(path).Replace(":", "::");

                offeredFiles[(packetNo, fileId)] = new OfferedFile(path, isDir, size, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), targetEnc);
                extraBuilder.Append($"{fileId}:{name}:{size:x}:{mtime:x}:{attr:x}:14={ctime:x}:\a:");
                records.Add((path, size));
                fileId++;
            }

            PruneExpiredOffers();
            var data = BuildPacket(packetNo, IPMSG_SENDCHECKOPT | IPMSG_FILEATTACHOPT | utf8Flag | IPMSG_SENDMSG, "", ipmsgExtra: extraBuilder.ToString(), targetEncoding: targetEnc);
            await SendReliableUdpAsync(packetNo, data, targetEp, ct);
            foreach (var (path, size) in records)
                Host!.Record(peer, "out", "file", path: path, size: size);
        }
    }

    async Task SendReliableUdpAsync(uint packetNo, byte[] data, IPEndPoint targetEp, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingAcks[packetNo] = tcs;
        try
        {
            for (int attempt = 0; attempt < RetryCount; attempt++)
            {
                SendUdp(data, targetEp);
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var completed = await Task.WhenAny(tcs.Task, Task.Delay(RetryIntervalMs, delayCts.Token));
                if (completed == tcs.Task && tcs.Task.IsCompletedSuccessfully)
                {
                    delayCts.Cancel();
                    return;
                }
                ct.ThrowIfCancellationRequested();
            }
            throw new IOException($"{DisplayName} 对方未响应消息确认，可能已离线");
        }
        finally
        {
            pendingAcks.TryRemove(packetNo, out _);
        }
    }

    void PruneExpiredOffers()
    {
        long cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1800;
        foreach (var kv in offeredFiles)
            if (kv.Value.CreatedAt < cutoff)
                offeredFiles.TryRemove(kv.Key, out _);
    }

    static List<IncomingFileInfo> DecodeFileInfos(string extra)
    {
        var list = new List<IncomingFileInfo>();
        int index = 0;
        while (index < extra.Length)
        {
            int bell = extra.IndexOf('\a', index);
            string entry = bell >= 0 ? extra[index..bell] : extra[index..];
            index = bell >= 0 ? bell + 1 : extra.Length;
            if (index < extra.Length && extra[index] == ':') index++;
            if (string.IsNullOrWhiteSpace(entry))
            {
                // 某些实现用多个 \a 或 "\a:" 连续分隔，跳过这些空条目
                while (index < extra.Length && (extra[index] == '\a' || extra[index] == ':' || char.IsWhiteSpace(extra[index])))
                    index++;
                continue;
            }
            if (TryParseFileInfoEntry(entry, out var info)) list.Add(info);
        }
        return list;
    }

    static bool TryParseFileInfoEntry(string entry, out IncomingFileInfo info)
    {
        info = null!;
        int p0 = entry.IndexOf(':');
        if (p0 <= 0 || !uint.TryParse(entry[..p0], out uint fileId)) return false;

        var nameBuilder = new StringBuilder();
        int i = p0 + 1;
        while (i < entry.Length)
        {
            if (entry[i] == ':')
            {
                if (i + 1 < entry.Length && entry[i + 1] == ':')
                {
                    nameBuilder.Append(':');
                    i += 2;
                    continue;
                }
                i++;
                break;
            }
            nameBuilder.Append(entry[i++]);
        }

        var rest = entry[i..].Split(':');
        if (rest.Length < 3) return false;
        if (!long.TryParse(rest[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long size)) return false;
        long mtime = long.TryParse(rest[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long mt) ? mt : 0;
        if (!uint.TryParse(rest[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint attr)) return false;
        long ctime = 0;
        for (int k = 3; k < rest.Length; k++)
        {
            if (rest[k].StartsWith("14=", StringComparison.Ordinal) &&
                long.TryParse(rest[k][3..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long ctVal))
                ctime = ctVal;
            else if (rest[k].StartsWith("11=", StringComparison.Ordinal) &&
                long.TryParse(rest[k][3..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long mtVal))
                mtime = mtVal;
        }

        info = new IncomingFileInfo(fileId, nameBuilder.ToString(), size, attr, mtime, ctime);
        return true;
    }

    async Task ReceiveAttachmentsAsync(Peer peer, uint packetNo, List<IncomingFileInfo> items, Encoding enc, CancellationToken ct)
    {
        foreach (var item in items)
        {
            try
            {
                uint mode = item.Attr & 0xFFu;
                if (mode == IPMSG_FILE_REGULAR)
                    await ReceiveRegularFileAsync(peer, packetNo, item, enc, ct);
                else if (mode == IPMSG_FILE_DIR)
                    await ReceiveDirectoryAsync(peer, packetNo, item, enc, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                string detail = $"{DisplayName} 接收 {item.Name} 失败 · {ex.Message}";
                Host?.Notify(detail);
                LastReceiveError = detail;
            }
        }
    }

    async Task ReceiveRegularFileAsync(Peer peer, uint packetNo, IncomingFileInfo item, Encoding enc, CancellationToken ct)
    {
        CheckSize(item.Size);
        SafePath(Config.Inbox, item.Name);

        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Config.Number("transfer", "connect_timeout", 8)));
        await client.ConnectAsync(peer.Ip, peer.Port > 0 ? peer.Port : DefaultPort, timeout.Token);

        using var stream = client.GetStream();
        stream.ReadTimeout = AckTimeoutMs;
        var req = BuildPacket(NextPacketNo(), IPMSG_FILEATTACHOPT | IPMSG_GETFILEDATA, $"{packetNo:x}:{item.FileId:x}:0", targetEncoding: enc);
        await stream.WriteAsync(req, ct);

        var temp = Path.Combine(Config.Inbox, ".cs_" + Guid.NewGuid() + ".part");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await Task.Run(() => CopyStream(stream, file, item.Size), ct);

            string dst;
            lock (CommitGate)
            {
                dst = AvailablePath(SafePath(Config.Inbox, item.Name), false);
                File.Move(temp, dst, Config.Flag("receive", "overwrite", false));
            }
            ApplyTimestampsUnixSeconds(dst, isDir: false, item.Ctime, item.Mtime);
            Host!.Record(peer, "in", "file", path: dst, size: item.Size);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    async Task ReceiveDirectoryAsync(Peer peer, uint packetNo, IncomingFileInfo item, Encoding enc, CancellationToken ct)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Config.Number("transfer", "connect_timeout", 8)));
        await client.ConnectAsync(peer.Ip, peer.Port > 0 ? peer.Port : DefaultPort, timeout.Token);
        using var stream = client.GetStream();
        stream.ReadTimeout = AckTimeoutMs;
        var req = BuildPacket(NextPacketNo(), IPMSG_FILEATTACHOPT | IPMSG_GETDIRFILES, $"{packetNo:x}:{item.FileId:x}:0", targetEncoding: enc);
        await stream.WriteAsync(req, ct);
        await ReceiveDirectoryStreamAsync(stream, peer, item.Name, enc, ct);
    }

    internal async Task ReceiveDirectoryStreamAsync(Stream stream, Peer peer, string itemName, Encoding enc, CancellationToken ct)
    {
        var stage = Directory.CreateDirectory(Path.Combine(Config.Inbox, ".cs_dir_" + Guid.NewGuid()));
        try
        {
            long expanded = 0;
            var dirTimes = new List<(string RelPath, long Ctime, long Mtime)>();
            await Task.Run(() =>
            {
                var dirStack = new Stack<string>();
                string currentDir = stage.FullName;
                int depth = 0;
                int totalRead = 0;
                var tail = new Queue<byte>();

                void Keep(byte[] data, int offset, int count)
                {
                    for (int q = 0; q < count; q++)
                    {
                        tail.Enqueue(data[offset + q]);
                        if (tail.Count > 48) tail.Dequeue();
                    }
                }

                byte[] ReadExact(int count, bool keepInTail)
                {
                    var data = new byte[count];
                    int n = 0;
                    while (n < count)
                    {
                        int r = stream.Read(data, n, count - n);
                        if (r <= 0) throw new EndOfStreamException();
                        if (keepInTail) Keep(data, n, r);
                        n += r;
                        totalRead += r;
                    }
                    return data;
                }

                void CopyExact(Stream target, long size)
                {
                    var block = new byte[65536];
                    long rem = size;
                    while (rem > 0)
                    {
                        int n = stream.Read(block, 0, (int)Math.Min(rem, block.Length));
                        if (n <= 0) throw new EndOfStreamException();
                        target.Write(block, 0, n);
                        totalRead += n;
                        rem -= n;
                    }
                }

                void Skip(long size)
                {
                    var block = new byte[8192];
                    long rem = size;
                    while (rem > 0)
                    {
                        int n = stream.Read(block, 0, (int)Math.Min(rem, block.Length));
                        if (n <= 0) throw new EndOfStreamException();
                        totalRead += n;
                        rem -= n;
                    }
                }

                string TailHex() => Convert.ToHexString(tail.ToArray());

                while (true)
                {
                    byte[] prefix;
                    try
                    {
                        prefix = ReadExact(5, true);
                    }
                    catch (EndOfStreamException)
                    {
                        throw new EndOfStreamException($"目录流提前结束（已读 {totalRead} 字节，最近数据 {TailHex()}）");
                    }
                    if (!IsHexChars(prefix, 0, 4) || prefix[4] != (byte)':')
                    {
                        throw new InvalidDataException(
                            $"{DisplayName} 目录头格式错误（已读 {totalRead} 字节，收到 {Convert.ToHexString(prefix)}，最近数据 {TailHex()}）");
                    }
                    int headSize = int.Parse(Encoding.ASCII.GetString(prefix, 0, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
                    if (headSize < 5 || headSize > 65536)
                        throw new InvalidDataException($"{DisplayName} 目录头长度无效（{headSize}，已读 {totalRead} 字节）");
                    var restBytes = ReadExact(headSize - 5, true);
                    string headerBody = DecodePayload(restBytes, 0, restBytes.Length, enc, preferUtf8: enc.CodePage == Encoding.UTF8.CodePage);
                    if (!TryProcessHeader(headerBody, ref currentDir, dirStack, ref depth, ref expanded, dirTimes, stage.FullName, CopyExact, Skip))
                        throw new InvalidDataException(
                            $"{DisplayName} 目录头格式错误（正文 {Convert.ToHexString(restBytes, 0, Math.Min(restBytes.Length, 48))}）");
                    if (depth <= 0) break;
                }
            }, ct);

            var roots = stage.GetFileSystemInfos();
            if (roots.Length != 1 || roots[0] is not DirectoryInfo)
                throw new InvalidDataException($"{DisplayName} 目录内容异常：{itemName}");
            string rootOrigName = roots[0].Name;
            string dst;
            lock (CommitGate)
            {
                dst = AvailablePath(SafePath(Config.Inbox, rootOrigName), true);
                Directory.Move(roots[0].FullName, dst);
            }
            foreach (var (rel, ctime, mtime) in dirTimes.OrderByDescending(d => d.RelPath.Length))
            {
                var norm = rel.Replace('\\', '/');
                string mapped = norm == rootOrigName
                    ? dst
                    : norm.StartsWith(rootOrigName + "/", StringComparison.Ordinal)
                        ? Path.Combine(dst, norm[(rootOrigName.Length + 1)..].Replace('/', Path.DirectorySeparatorChar))
                        : "";
                if (mapped.Length > 0 && Directory.Exists(mapped))
                    ApplyTimestampsUnixSeconds(mapped, isDir: true, ctime, mtime);
            }
            Host?.Record(peer, "in", "file", path: dst, size: expanded);
        }
        finally
        {
            if (stage.Exists) stage.Delete(true);
        }
    }

    static bool IsHexChars(byte[] data, int offset, int count)
    {
        for (int i = 0; i < count; i++)
        {
            byte b = data[offset + i];
            bool ok = b is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or >= (byte)'A' and <= (byte)'F';
            if (!ok) return false;
        }
        return true;
    }

    bool TryProcessHeader(string headerBody, ref string currentDir, Stack<string> dirStack, ref int depth,
        ref long expanded, List<(string RelPath, long Ctime, long Mtime)> dirTimes, string stageRoot,
        Action<Stream, long> copyExact, Action<long> skip)
    {
        var nameBuilder = new StringBuilder();
        int i = 0;
        while (i < headerBody.Length)
        {
            if (headerBody[i] == ':')
            {
                if (i + 1 < headerBody.Length && headerBody[i + 1] == ':')
                {
                    nameBuilder.Append(':');
                    i += 2;
                    continue;
                }
                i++;
                break;
            }
            nameBuilder.Append(headerBody[i++]);
        }
        var fields = headerBody[i..].Split(':');
        if (fields.Length < 2) return false;
        if (!long.TryParse(fields[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long size)) return false;
        if (!uint.TryParse(fields[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint attr)) return false;
        long entryMtime = 0, entryCtime = 0;
        for (int k = 2; k < fields.Length; k++)
        {
            if (fields[k].StartsWith("11=", StringComparison.Ordinal) &&
                long.TryParse(fields[k][3..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long mtVal))
                entryMtime = mtVal;
            else if (fields[k].StartsWith("14=", StringComparison.Ordinal) &&
                long.TryParse(fields[k][3..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long ctVal))
                entryCtime = ctVal;
        }
        uint mode = attr & 0xFFu;
        string name = nameBuilder.ToString();

        if (mode == IPMSG_FILE_RETPARENT)
        {
            if (dirStack.Count > 0) currentDir = dirStack.Pop();
            depth--;
            return true;
        }
        if (mode == IPMSG_FILE_DIR)
        {
            string nextDir = SafePath(currentDir, name);
            Directory.CreateDirectory(nextDir);
            dirTimes.Add((Path.GetRelativePath(stageRoot, nextDir), entryCtime, entryMtime));
            dirStack.Push(currentDir);
            currentDir = nextDir;
            depth++;
            return true;
        }
        if (mode == IPMSG_FILE_REGULAR)
        {
            expanded = checked(expanded + size);
            CheckSize(expanded);
            string filePath = SafePath(currentDir, name);
            using var f = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            copyExact(f, size);
            ApplyTimestampsUnixSeconds(filePath, isDir: false, entryCtime, entryMtime);
            return true;
        }
        if (size > 0) skip(size);
        return true;
    }

    internal bool TryServeTcpFile(NetworkStream stream, uint mode, uint packetNo, uint fileId, long offset)
    {
        if (!offeredFiles.TryGetValue((packetNo, fileId), out var offered))
            return false;

        if (mode == IPMSG_GETFILEDATA && !offered.IsDirectory && File.Exists(offered.FullPath))
        {
            using var f = File.OpenRead(offered.FullPath);
            if (offset > 0 && offset < f.Length) f.Seek(offset, SeekOrigin.Begin);
            CopyStream(f, stream, f.Length - f.Position);
            return true;
        }
        if (mode == IPMSG_GETDIRFILES && offered.IsDirectory && Directory.Exists(offered.FullPath))
        {
            SendDirectoryStream(stream, offered.FullPath, offered.Encoding);
            return true;
        }
        return false;
    }

    internal static bool TryParseHexOrDecUInt(string text, out uint value) =>
        uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value) ||
        uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseHexOrDecLong(string text, out long value) =>
        long.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value) ||
        long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    internal static byte[] ReadTcpRequest(NetworkStream stream, int max)
    {
        var list = new List<byte>(128);
        var one = new byte[1];
        int colons = 0;
        while (list.Count < max)
        {
            int n = stream.Read(one, 0, 1);
            if (n == 0) break;
            byte b = one[0];
            if (b == 0) break;
            list.Add(b);
            if (b == (byte)':') colons++;
            if (colons >= 7 && !stream.DataAvailable) break;
        }
        return list.ToArray();
    }

    void SendDirectoryStream(NetworkStream stream, string dirPath, Encoding enc)
    {
        void WriteHeader(string name, long size, uint attr, DateTime mtime, DateTime ctime)
        {
            long mt = new DateTimeOffset(mtime.ToUniversalTime()).ToUnixTimeSeconds();
            long ct = new DateTimeOffset(ctime.ToUniversalTime()).ToUnixTimeSeconds();
            string escaped = name.Replace(":", "::");
            string body = $":{escaped}:{size:x9}:{attr:x}:{IPMSG_FILE_MTIME:x}={mt:x}:{IPMSG_FILE_CREATETIME:x}={ct:x}:";
            byte[] bodyBytes = enc.GetBytes(body);
            int headSize = 4 + bodyBytes.Length;
            byte[] prefix = Encoding.ASCII.GetBytes($"{headSize:x4}");
            stream.Write(prefix);
            stream.Write(bodyBytes);
        }

        void SendDir(DirectoryInfo dir)
        {
            WriteHeader(dir.Name, 0, IPMSG_FILE_DIR, dir.LastWriteTimeUtc, dir.CreationTimeUtc);
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (entry is DirectoryInfo sub) SendDir(sub);
                else if (entry is FileInfo fi)
                {
                    WriteHeader(fi.Name, fi.Length, IPMSG_FILE_REGULAR, fi.LastWriteTimeUtc, fi.CreationTimeUtc);
                    using var f = fi.OpenRead();
                    CopyStream(f, stream, fi.Length);
                }
            }
            WriteHeader(".", 0, IPMSG_FILE_RETPARENT, dir.LastWriteTimeUtc, dir.CreationTimeUtc);
        }

        SendDir(new DirectoryInfo(dirPath));
    }

    public override void Dispose()
    {
        IpmsgPortHub.Detach(hub, this);
        hub = null;
        foreach (var tcs in pendingAcks.Values) tcs.TrySetCanceled();
        pendingAcks.Clear();
        Task[] pending;
        lock (workerGate) pending = receiveWorkers.ToArray();
        try { Task.WaitAll(pending, TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
    }
}
