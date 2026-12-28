using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace Chuanshu.Tests;

public sealed class ProtocolAndTransferTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("cs-proto-test-");

    public void Dispose()
    {
        if (root.Exists) root.Delete(true);
    }

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ChuanshuV1AndV2_TransferTextFileDirectoryAndAutoRename(int version)
    {
        var srcDir = Directory.CreateDirectory(Path.Combine(root.FullName, $"样本目录-v{version}"));
        Directory.CreateDirectory(Path.Combine(srcDir.FullName, "子空目录"));
        var payload = new byte[150_000];
        new Random(42 + version).NextBytes(payload);
        var srcFile = Path.Combine(srcDir.FullName, "报告.bin");
        File.WriteAllBytes(srcFile, payload);

        var cfgPath = Path.Combine(root.FullName, $"cfg-v{version}.json");
        File.WriteAllText(cfgPath, """{"identity":{"name":"tester","uuid":"u1","mac":"02:00:00:00:00:11"},"receive":{"overwrite":false},"transfer":{"packet_delay_ms":0}}""");
        var inbox = Directory.CreateDirectory(Path.Combine(root.FullName, $"inbox-v{version}")).FullName;
        var cfg = new Settings(cfgPath) { Inbox = inbox };

        using var node = new Node(cfg, persist: false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        void RunOnce()
        {
            var rx = Task.Run(() =>
            {
                using var c = listener.AcceptTcpClient();
                c.ReceiveTimeout = 10000;
                using var wire = new Wire(node, c, version);
                try { wire.Receive(); } catch (EndOfStreamException) { }
            });
            using (var client = new TcpClient())
            {
                client.Connect((IPEndPoint)listener.LocalEndpoint);
                using var wire = new Wire(node, client, version);
                wire.Send(new($"v{version}", "peer1", "peer1", "127.0.0.1", 0, Family: "chuanshu"), "321 你好", [srcFile, srcDir.FullName]);
            }
            rx.GetAwaiter().GetResult();
        }

        RunOnce();
        // Send same file again -> should auto-rename to "报告 (2).bin" when overwrite=false
        RunOnce();

        Assert.True(File.Exists(Path.Combine(inbox, "报告.bin")));
        Assert.True(File.Exists(Path.Combine(inbox, "报告 (2).bin")));
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(inbox, "报告.bin")));
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(inbox, srcDir.Name, "报告.bin")));
        Assert.True(Directory.Exists(Path.Combine(inbox, srcDir.Name, "子空目录")));
        Assert.Contains(node.History.Read(50), e => e.Direction == "in" && e.Body == "321 你好");
    }

    [Theory]
    [InlineData("iptux")]
    [InlineData("feiq")]
    public async Task IpmsgProtocols_SharedPort_DiscoveryTextFileAndDirectory(string proto)
    {
        var srcDir = Directory.CreateDirectory(Path.Combine(root.FullName, $"dir-{proto}"));
        Directory.CreateDirectory(Path.Combine(srcDir.FullName, "空目录"));
        var data = Encoding.UTF8.GetBytes($"hello-{proto}-" + new string('A', 4096));
        var file = Path.Combine(srcDir.FullName, "中文文件.txt");
        File.WriteAllBytes(file, data);

        int portA = FreePort(), portB = FreePort();
        var cfgPathA = Path.Combine(root.FullName, $"{proto}-a.json");
        var cfgPathB = Path.Combine(root.FullName, $"{proto}-b.json");
        File.WriteAllText(cfgPathA, $$$"""{"identity":{"name":"张三","uuid":"id-{{{proto}}}-a"},"network":{"v1_enabled":false,"v2_enabled":false,"bind_address":"127.0.0.1","announce":false,"default_protocol":"{{{proto}}}"},"iptux":{"enabled":true,"port":{{{portA}}},"retry_interval_ms":200,"retry_count":4},"feiq":{"enabled":true,"port":{{{portA}}},"retry_interval_ms":200,"retry_count":4}}""");
        File.WriteAllText(cfgPathB, $$$"""{"identity":{"name":"李四","uuid":"id-{{{proto}}}-b"},"network":{"v1_enabled":false,"v2_enabled":false,"bind_address":"127.0.0.1","announce":false,"default_protocol":"{{{proto}}}"},"iptux":{"enabled":true,"port":{{{portB}}},"retry_interval_ms":200,"retry_count":4},"feiq":{"enabled":true,"port":{{{portB}}},"retry_interval_ms":200,"retry_count":4}}""");

        var inboxA = Directory.CreateDirectory(Path.Combine(root.FullName, $"in-{proto}-a")).FullName;
        var inboxB = Directory.CreateDirectory(Path.Combine(root.FullName, $"in-{proto}-b")).FullName;
        using var nodeA = new Node(new Settings(cfgPathA) { Inbox = inboxA }, persist: false) { ExtraPeers = [$"127.0.0.1:{portB}"] };
        using var nodeB = new Node(new Settings(cfgPathB) { Inbox = inboxB }, persist: false) { ExtraPeers = [$"127.0.0.1:{portA}"] };
        nodeA.Start();
        nodeB.Start();
        nodeA.Announce();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !nodeA.Groups().Any(g => g[0].Name == "李四" && g.Any(p => p.Proto == proto)))
            await Task.Delay(50);

        var targetGroup = nodeA.Groups().FirstOrDefault(g => g[0].Name == "李四");
        Assert.NotNull(targetGroup);

        await nodeA.SendToGroupAsync(targetGroup!, proto, $"你好 {proto}", [file, srcDir.FullName]);

        deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && (
            !nodeB.History.Read(50).Any(e => e.Direction == "in" && e.Body == $"你好 {proto}") ||
            !File.Exists(Path.Combine(inboxB, "中文文件.txt")) ||
            !Directory.Exists(Path.Combine(inboxB, srcDir.Name, "空目录")) ||
            !File.Exists(Path.Combine(inboxB, srcDir.Name, "中文文件.txt"))))
            await Task.Delay(50);

        Assert.Contains(nodeB.History.Read(50), e => e.Direction == "in" && e.Body == $"你好 {proto}");
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(inboxB, "中文文件.txt")));
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(inboxB, srcDir.Name, "中文文件.txt")));
        Assert.True(Directory.Exists(Path.Combine(inboxB, srcDir.Name, "空目录")));
    }

    [Fact]
    public void FeiqProtocol_DecodesGbkChineseNicknameAndMessageWithoutGarbling()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding("gb18030");

        var cfgPath = Path.Combine(root.FullName, "feiq-gbk.json");
        File.WriteAllText(cfgPath, """{"identity":{"name":"本机","uuid":"local-uuid"},"network":{"v1_enabled":false,"v2_enabled":false,"announce":false}}""");
        var cfg = new Settings(cfgPath);
        using var node = new Node(cfg, persist: false);
        var feiq = (FeiqProtocol)node.GetProtocol("feiq")!;
        feiq.Start(node, IPAddress.Loopback, CancellationToken.None);

        var remote = new IPEndPoint(IPAddress.Parse("192.168.10.88"), 2425);
        // Simulate Windows FeiQ 2013 sending BR_ENTRY with GBK Chinese nickname & group (no utf-8 segment)
        byte[] entryPacket = [.. gbk.GetBytes("1_lbt4_10#32499#AABBCCDDEEFF#0#0#0#4001#9:10001:Admin:WIN-PC:257:王小明"), 0, .. gbk.GetBytes("研发部"), 0];
        feiq.ProcessUdpPacket(entryPacket, remote);

        var discovered = node.Groups().Single(g => g[0].Ip == "192.168.10.88");
        Assert.Equal("feiq", discovered[0].Proto);
        Assert.Equal("王小明", discovered[0].Name);

        // Simulate Windows FeiQ sending a GBK Chinese message -> must decode cleanly AND keep nickname "王小明"
        byte[] msgPacket = [.. gbk.GetBytes("1_lbt4_10#32499#AABBCCDDEEFF#0#0#0#4001#9:10002:Admin:WIN-PC:288:下午三点开会，请查收！"), 0];
        feiq.ProcessUdpPacket(msgPacket, remote);

        var peerAfterMsg = node.Groups().Single(g => g[0].Ip == "192.168.10.88")[0];
        Assert.Equal("王小明", peerAfterMsg.Name);
        var rows = node.History.Read(10);
        Assert.Single(rows);
        Assert.Equal("下午三点开会，请查收！", rows[0].Body);

        // Duplicate packetNo must be deduplicated
        feiq.ProcessUdpPacket(msgPacket, remote);
        Assert.Single(node.History.Read(10));
    }

    [Fact]
    public async Task FeiqProtocol_SendsGbkChineseTextAndFilenamesToFeiQ()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding("gb18030");
        var inbox = Directory.CreateDirectory(Path.Combine(root.FullName, "feiq-gbk-inbox")).FullName;
        var cfgPath = Path.Combine(root.FullName, "feiq-gbk-send.json");
        File.WriteAllText(cfgPath, """{"identity":{"name":"本机","uuid":"local-fe"},"network":{"v1_enabled":false,"v2_enabled":false,"bind_address":"127.0.0.1","announce":false,"default_protocol":"feiq"},"iptux":{"enabled":false},"feiq":{"enabled":true,"retry_interval_ms":100,"retry_count":1}}""");
        using var node = new Node(new Settings(cfgPath) { Inbox = inbox }, persist: false);
        var feiq = (FeiqProtocol)node.GetProtocol("feiq")!;
        var capPort = FreePort();
        feiq.Start(node, IPAddress.Loopback, CancellationToken.None);

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, capPort));
        var peer = node.Remember(new("feiq", $"feiq:127.0.0.1:{capPort}", "王小明", "127.0.0.1", capPort, "FeiQ", "WIN-PC", Family: "feiq"));

        var srcFile = Path.Combine(root.FullName, "中文文件.txt");
        File.WriteAllText(srcFile, "x");

        // SendAsync 在无回执时抛 IOException，但报文已经发出；在后台接收捕获到的 UDP 包
        var packets = new List<byte[]>();
        using var stop = new CancellationTokenSource();
        var cap = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var r = await udp.ReceiveAsync(stop.Token);
                    lock (packets) packets.Add(r.Buffer);
                }
                catch { break; }
            }
        });
        try { await feiq.SendAsync(peer, "中文消息测试", [], CancellationToken.None); }
        catch (IOException) { }
        try { await feiq.SendAsync(peer, null, [srcFile], CancellationToken.None); }
        catch (IOException) { }
        await Task.Delay(150);
        stop.Cancel();
        await cap;

        Assert.NotEmpty(packets);
        string dump = string.Join("\n---\n", packets.Select(p => gbk.GetString(p)));
        Assert.True(packets.Any(p => gbk.GetString(p).Contains("中文消息测试")), "未找到中文消息，捕获报文：\n" + dump);
        Assert.True(packets.Any(p => gbk.GetString(p).Contains("中文文件.txt")), "未找到文件清单，捕获报文：\n" + dump);
        // 负载必须是 GBK 而不是 UTF-8
        var msgPkt = packets.First(p => gbk.GetString(p).Contains("中文消息测试"));
        Assert.DoesNotContain("中文消息测试", Encoding.UTF8.GetString(msgPkt));
        var filePkt = packets.First(p => gbk.GetString(p).Contains("中文文件.txt"));
        Assert.DoesNotContain("中文文件.txt", Encoding.UTF8.GetString(filePkt));
    }

    [Fact]
    public async Task FeiqProtocol_DecodesAmbiguousGbkShortChineseAndDirectoryFilenames()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding("gb18030");
        var inbox = Directory.CreateDirectory(Path.Combine(root.FullName, "feiq-ambig-inbox")).FullName;
        var cfgPath = Path.Combine(root.FullName, "feiq-ambig.json");
        File.WriteAllText(cfgPath, """{"identity":{"name":"本机","uuid":"local-ambig"},"network":{"v1_enabled":false,"v2_enabled":false,"announce":false}}""");
        using var node = new Node(new Settings(cfgPath) { Inbox = inbox }, persist: false);
        var feiq = (FeiqProtocol)node.GetProtocol("feiq")!;
        feiq.Start(node, IPAddress.Loopback, CancellationToken.None);

        var remote = new IPEndPoint(IPAddress.Parse("192.168.10.99"), 2425);
        // "一小十" 在 GBK 中为 D2 BB D0 A1 CA AE，恰好全部是合法的 2 字节 UTF-8 序列！
        // 飞秋发包不带 IPMSG_UTF8OPT（command = 288 = 0x120），必须按 GBK 解码而不是误判为 UTF-8 乱码
        byte[] gbkAmbigMsg = [.. gbk.GetBytes("1_lbt4_10#32499#AABBCCDDEEFF#0#0#0#4001#9:20001:Admin:WIN-PC:288:一小十"), 0];
        feiq.ProcessUdpPacket(gbkAmbigMsg, remote);

        var rows = node.History.Read(10);
        Assert.Single(rows);
        Assert.Equal("一小十", rows[0].Body);

        // 目录流中的 GBK 中文目录名与文件名（含 "一小.txt"）也必须正确解码
        var peer = new Peer("feiq", "feiq:192.168.10.99", "Admin", "192.168.10.99", 2425, "FeiQ", "WIN-PC", Family: "feiq");
        using var ms = new MemoryStream();
        void WriteGbkEntry(string name, long size, uint attr)
        {
            string body = $"{name}:{size:x9}:{attr}:14=65c7a000:16=65c7a000:";
            byte[] bodyBytes = gbk.GetBytes(body);
            int total = 5 + bodyBytes.Length;
            ms.Write(Encoding.ASCII.GetBytes($"{total:x4}:"));
            ms.Write(bodyBytes);
        }
        byte[] fileData = Encoding.UTF8.GetBytes("content");
        WriteGbkEntry("一小目录", 0, 2);
        WriteGbkEntry("一小.txt", fileData.Length, 1);
        ms.Write(fileData);
        WriteGbkEntry(".", 0, 3);
        ms.Position = 0;

        await feiq.ReceiveDirectoryStreamAsync(ms, peer, "一小目录", gbk, CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(inbox, "一小目录", "一小.txt")));
    }

    [Fact]
    public void FeiqProtocol_AutoNegotiatesUtf8WhenPeerUsesUtf8Opt()
    {
        var cfgPath = Path.Combine(root.FullName, "feiq-utf8-peer.json");
        File.WriteAllText(cfgPath, """{"identity":{"name":"本机","uuid":"local-utf8-peer"},"network":{"v1_enabled":false,"v2_enabled":false,"announce":false}}""");
        using var node = new Node(new Settings(cfgPath), persist: false);
        var feiq = (FeiqProtocol)node.GetProtocol("feiq")!;
        feiq.Start(node, IPAddress.Loopback, CancellationToken.None);

        var remote = new IPEndPoint(IPAddress.Parse("192.168.10.100"), 2425);
        // 带 IPMSG_UTF8OPT (0x800000 | 0x120 = 8388896) 的 UTF-8 中文消息
        byte[] utf8Msg = [.. Encoding.UTF8.GetBytes("1_lbt4_10#32499#AABBCCDDEEFF#0#0#0#4001#9:30001:User:HOST:8388896:来自UTF8对端的你好"), 0];
        feiq.ProcessUdpPacket(utf8Msg, remote);

        var rows = node.History.Read(10);
        Assert.Single(rows);
        Assert.Equal("来自UTF8对端的你好", rows[0].Body);
    }

    sealed class FakeCustomProtocol(Settings settings) : ProtocolBase(settings)
    {
        public override string Id => "custom";
        public override string Family => "custom";
        public override string DisplayName => "自定义协议";
        public override bool IsEnabled => true;
        public override int DefaultPort => 55555;
        public override int Priority => 50;
        public string? LastSentText { get; private set; }
        public Peer? LastPeer { get; private set; }
        public override void Start(IProtocolHost host, IPAddress bindAddress, CancellationToken ct) => Host = host;
        public override void Announce(IEnumerable<IPEndPoint> targets, bool goodbye = false) { }
        public override string EndpointSummary() => "UDP 55555";
        public override Task SendAsync(Peer peer, string? text, string[] paths, CancellationToken ct)
        {
            LastSentText = text;
            LastPeer = peer;
            Host?.Record(peer, "out", "text", text ?? "");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Node_SupportsExtendingNewProtocolViaIProtocolInterface()
    {
        var cfgPath = Path.Combine(root.FullName, "custom.json");
        File.WriteAllText(cfgPath, """{"network":{"default_protocol":"custom"}}""");
        var cfg = new Settings(cfgPath);
        var custom = new FakeCustomProtocol(cfg);
        using var node = new Node(cfg, persist: false, protocols: [custom]);
        custom.Start(node, IPAddress.Loopback, CancellationToken.None);

        node.Remember(new("custom", "custom:1", "测试端", "10.1.2.3", 55555, "CustomOS", "h", Family: "custom"));
        await node.Send("测试端", "auto", "扩展协议你好", []);

        Assert.Equal("扩展协议你好", custom.LastSentText);
        Assert.Single(node.History.Read(10));
    }

    [Fact]
    public async Task Node_DirectSendUsesRequestedAddressEvenWhenInstanceHasOtherEndpoints()
    {
        var cfgPath = Path.Combine(root.FullName, "direct.json");
        File.WriteAllText(cfgPath, """{"identity":{"mac":"local-mac","uuid":"local-uuid"}}""");
        var cfg = new Settings(cfgPath);
        using var custom = new FakeCustomProtocol(cfg);
        using var node = new Node(cfg, persist: false, protocols: [custom]);
        node.Remember(new("custom", "instance", "对端", "10.0.0.1", 55555, AppId: "instance"));
        node.AddOfflineContacts([new("custom", "instance", "对端", "10.0.0.2", 55555)]);

        await node.Send("10.0.0.2:55556", "auto", "直连", []);

        Assert.Equal("10.0.0.2", custom.LastPeer?.Ip);
        Assert.Equal(55556, custom.LastPeer?.Port);
    }

    [Fact]
    public async Task FastTransferProtocol_TransfersTextFileDirectoryAndPreservesTimestamps()
    {
        var srcDir = Directory.CreateDirectory(Path.Combine(root.FullName, "高速目录"));
        var subDir = Directory.CreateDirectory(Path.Combine(srcDir.FullName, "子目录"));
        var emptyDir = Directory.CreateDirectory(Path.Combine(srcDir.FullName, "空子目录"));
        var payload = new byte[512_000];
        new Random(99).NextBytes(payload);
        var singleFile = Path.Combine(root.FullName, "大文件 测试.bin");
        var nestedFile = Path.Combine(subDir.FullName, "嵌套.bin");
        File.WriteAllBytes(singleFile, payload);
        File.WriteAllBytes(nestedFile, payload[..12345]);

        var expectedFileMtime = new DateTime(2023, 5, 18, 10, 20, 30, DateTimeKind.Utc);
        var expectedSubDirMtime = new DateTime(2023, 4, 12, 8, 15, 0, DateTimeKind.Utc);
        var expectedRootDirMtime = new DateTime(2023, 3, 1, 6, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(singleFile, expectedFileMtime);
        File.SetLastWriteTimeUtc(nestedFile, expectedFileMtime);
        Directory.SetLastWriteTimeUtc(subDir.FullName, expectedSubDirMtime);
        Directory.SetLastWriteTimeUtc(emptyDir.FullName, expectedSubDirMtime);
        Directory.SetLastWriteTimeUtc(srcDir.FullName, expectedRootDirMtime);

        int udpA = FreePort(), tcpA = FreePort(), udpB = FreePort(), tcpB = FreePort();
        var cfgPathA = Path.Combine(root.FullName, "fast-a.json");
        var cfgPathB = Path.Combine(root.FullName, "fast-b.json");
        File.WriteAllText(cfgPathA, $$$"""{"identity":{"name":"发送端","uuid":"fast-a"},"network":{"v1_enabled":false,"v2_enabled":false,"bind_address":"127.0.0.1","announce":false,"default_protocol":"fast"},"iptux":{"enabled":false},"feiq":{"enabled":false},"fast":{"enabled":true,"udp_port":{{{udpA}}},"tcp_port":{{{tcpA}}}}}""");
        File.WriteAllText(cfgPathB, $$$"""{"identity":{"name":"接收端","uuid":"fast-b"},"network":{"v1_enabled":false,"v2_enabled":false,"bind_address":"127.0.0.1","announce":false,"default_protocol":"fast"},"iptux":{"enabled":false},"feiq":{"enabled":false},"fast":{"enabled":true,"udp_port":{{{udpB}}},"tcp_port":{{{tcpB}}}}}""");

        var inboxA = Directory.CreateDirectory(Path.Combine(root.FullName, "fast-in-a")).FullName;
        var inboxB = Directory.CreateDirectory(Path.Combine(root.FullName, "fast-in-b")).FullName;
        using var nodeA = new Node(new Settings(cfgPathA) { Inbox = inboxA }, persist: false) { ExtraPeers = [$"127.0.0.1:{udpB}"] };
        using var nodeB = new Node(new Settings(cfgPathB) { Inbox = inboxB }, persist: false) { ExtraPeers = [$"127.0.0.1:{udpA}"] };
        nodeA.Start();
        nodeB.Start();
        nodeB.Announce();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !nodeA.Groups().Any(g => g[0].Name == "接收端" && g.Any(p => p.Proto == "fast")))
            await Task.Delay(50);

        var targetGroup = nodeA.Groups().FirstOrDefault(g => g[0].Name == "接收端");
        Assert.NotNull(targetGroup);
        Assert.Equal("fast", targetGroup![0].Proto);

        await nodeA.SendToGroupAsync(targetGroup, "auto", "高速文本你好", [singleFile, srcDir.FullName]);

        string rxFile = Path.Combine(inboxB, "大文件 测试.bin");
        string rxDir = Path.Combine(inboxB, "高速目录");
        string rxSubDir = Path.Combine(rxDir, "子目录");
        string rxNested = Path.Combine(rxSubDir, "嵌套.bin");

        Assert.True(File.Exists(rxFile));
        Assert.Equal(payload, File.ReadAllBytes(rxFile));
        Assert.True(File.Exists(rxNested));
        Assert.Equal(payload[..12345], File.ReadAllBytes(rxNested));
        Assert.True(Directory.Exists(Path.Combine(rxDir, "空子目录")));
        Assert.Contains(nodeB.History.Read(20), e => e.Direction == "in" && e.Body == "高速文本你好");

        // Verify modification timestamps are synced for both files and directories (bottom-up)
        Assert.InRange(Math.Abs((File.GetLastWriteTimeUtc(rxFile) - expectedFileMtime).TotalSeconds), 0, 2);
        Assert.InRange(Math.Abs((File.GetLastWriteTimeUtc(rxNested) - expectedFileMtime).TotalSeconds), 0, 2);
        Assert.InRange(Math.Abs((Directory.GetLastWriteTimeUtc(rxSubDir) - expectedSubDirMtime).TotalSeconds), 0, 2);
        Assert.InRange(Math.Abs((Directory.GetLastWriteTimeUtc(rxDir) - expectedRootDirMtime).TotalSeconds), 0, 2);
    }

    [Fact]
    public async Task FastTransferProtocol_FallsBackToV2WhenPeerDoesNotSupportFast()
    {
        var sampleFile = Path.Combine(root.FullName, "compat.txt");
        File.WriteAllText(sampleFile, "backward-compatible");
        var expectedMtime = new DateTime(2022, 11, 22, 14, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(sampleFile, expectedMtime);

        int fastUdpA = FreePort(), fastTcpA = FreePort();
        int v2UdpA = FreePort(), v2TcpA = FreePort();
        int v2UdpB = FreePort(), v2TcpB = FreePort();

        var cfgPathA = Path.Combine(root.FullName, "compat-a.json");
        var cfgPathB = Path.Combine(root.FullName, "compat-b.json");
        File.WriteAllText(cfgPathA, $$$"""{"identity":{"name":"新版","uuid":"compat-a"},"network":{"v1_enabled":false,"v2_enabled":true,"v2_udp_port":{{{v2UdpA}}},"v2_tcp_port":{{{v2TcpA}}},"bind_address":"127.0.0.1","announce":false,"default_protocol":"fast"},"iptux":{"enabled":false},"feiq":{"enabled":false},"fast":{"enabled":true,"udp_port":{{{fastUdpA}}},"tcp_port":{{{fastTcpA}}}},"transfer":{"packet_delay_ms":0}}""");
        File.WriteAllText(cfgPathB, $$$"""{"identity":{"name":"旧版","uuid":"compat-b"},"network":{"v1_enabled":false,"v2_enabled":true,"v2_udp_port":{{{v2UdpB}}},"v2_tcp_port":{{{v2TcpB}}},"bind_address":"127.0.0.1","announce":false,"default_protocol":"v2"},"iptux":{"enabled":false},"feiq":{"enabled":false},"fast":{"enabled":false},"transfer":{"packet_delay_ms":0}}""");

        var inboxA = Directory.CreateDirectory(Path.Combine(root.FullName, "compat-in-a")).FullName;
        var inboxB = Directory.CreateDirectory(Path.Combine(root.FullName, "compat-in-b")).FullName;
        using var nodeA = new Node(new Settings(cfgPathA) { Inbox = inboxA }, persist: false);
        using var nodeB = new Node(new Settings(cfgPathB) { Inbox = inboxB }, persist: false);
        nodeA.Start();
        nodeB.Start();

        // Simulate Node A discovering legacy Node B only over v2
        nodeA.Remember(new("v2", "compat-b", "旧版", "127.0.0.1", v2TcpB, "Linux", "", Family: "chuanshu", AppId: "compat-b"));
        var targetGroup = nodeA.Groups().Single(g => g[0].Name == "旧版");

        await nodeA.SendToGroupAsync(targetGroup, "auto", "兼容旧协议", [sampleFile]);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        string rxFile = Path.Combine(inboxB, "compat.txt");
        while (DateTime.UtcNow < deadline && (!File.Exists(rxFile) || !nodeB.History.Read(10).Any(e => e.Body == "兼容旧协议")))
            await Task.Delay(50);

        Assert.True(File.Exists(rxFile));
        Assert.Equal("backward-compatible", File.ReadAllText(rxFile));
        Assert.InRange(Math.Abs((File.GetLastWriteTimeUtc(rxFile) - expectedMtime).TotalSeconds), 0, 2);
    }

    [Theory]
    [InlineData("feiq")]
    [InlineData("iptux")]
    public async Task IpmsgDirectory_MalformedStream_ReportsDiagnosticContextAndRecovers(string proto)
    {
        var cfgPath = Path.Combine(root.FullName, $"{proto}-bad.json");
        File.WriteAllText(cfgPath, $$$"""{"identity":{"name":"接收端","uuid":"bad-{{{proto}}}"},"network":{"v1_enabled":false,"v2_enabled":false,"bind_address":"127.0.0.1","announce":false,"default_protocol":"{{{proto}}}"},"iptux":{"enabled":false},"feiq":{"enabled":false}}""");
        var inbox = Directory.CreateDirectory(Path.Combine(root.FullName, $"bad-in-{proto}")).FullName;
        using var node = new Node(new Settings(cfgPath) { Inbox = inbox }, persist: false);
        var protoObj = (IpmsgProtocolBase)node.GetProtocol(proto)!;
        var peer = new Peer(proto, $"{proto}:127.0.0.1", "飞秋2", "127.0.0.1", 2425, "FeiQ", "WIN-PC", Family: proto);
        var enc = Encoding.UTF8;

        // 1) 坏流：根条目之后出现非法头 "ZZZZ"
        string rootBody = "样本:0:2:14=65c7a000:16=65c7a000:";
        int rootTotal = 5 + Encoding.UTF8.GetByteCount(rootBody);
        byte[] bad = [.. Encoding.ASCII.GetBytes($"{rootTotal:x4}:"), .. Encoding.UTF8.GetBytes(rootBody), .. Encoding.ASCII.GetBytes("ZZZZ:junk")];
        using var badStream = new MemoryStream(bad);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            protoObj.ReceiveDirectoryStreamAsync(badStream, peer, "样本", enc, CancellationToken.None));
        Assert.Contains("目录头格式错误", ex.Message);
        Assert.Contains("已读", ex.Message);
        Assert.Contains("5A5A5A5A", ex.Message); // 收到的非法头前 5 字节 "ZZZZ:" 的十六进制

        // 2) 同一协议对象之后收到正常目录流应能正常接收
        byte[] ok = BuildFeiqDirStream("样本", ("中文文件.txt", Encoding.UTF8.GetBytes("hello-feiq-2")));
        using var okStream = new MemoryStream(ok);
        await protoObj.ReceiveDirectoryStreamAsync(okStream, peer, "样本", enc, CancellationToken.None);

        string received = Path.Combine(inbox, "样本", "中文文件.txt");
        Assert.True(File.Exists(received));
        Assert.Equal("hello-feiq-2", File.ReadAllText(received));
    }

    static byte[] BuildFeiqDirStream(string rootName, (string Name, byte[] Data) file)
    {
        using var ms = new MemoryStream();
        void WriteEntry(string name, long size, uint attr)
        {
            string body = $"{name}:{size:x9}:{attr}:14=65c7a000:16=65c7a000:";
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            int total = 5 + bodyBytes.Length;
            ms.Write(Encoding.ASCII.GetBytes($"{total:x4}"));
            ms.WriteByte((byte)':');
            ms.Write(bodyBytes);
        }
        WriteEntry(rootName, 0, 2);
        WriteEntry(file.Name, file.Data.Length, 1);
        ms.Write(file.Data);
        WriteEntry(".", 0, 3);
        return ms.ToArray();
    }
}
