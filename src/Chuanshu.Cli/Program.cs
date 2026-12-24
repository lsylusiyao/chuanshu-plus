using System.CommandLine;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Chuanshu;

static class Program
{
    public static int Main(string[] args)
    {
        try { return Run(args); }
        catch (OperationCanceledException) { return 130; }
        catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
    }
    static int Run(string[] args)
    {
        var root = new RootCommand("传书plus · CLI / TUI");
        var config = new Option<string?>("--config", "-c") { Recursive = true, Description = "配置文件" };
        var protocol = new Option<string>("--proto") { Recursive = true, DefaultValueFactory = _ => "auto" };
        protocol.AcceptOnlyFromAmong("auto", "fast", "v1", "v2", "iptux", "feiq");
        var peers = new Option<string[]>("--peer") { Recursive = true, Description = "指定好友地址，可重复" };
        var verbose = new Option<bool>("--verbose", "-v") { Recursive = true };
        var debug = new Option<bool>("--debug") { Recursive = true };
        root.Add(config);
        root.Add(protocol);
        root.Add(peers);
        root.Add(verbose);
        root.Add(debug);
        root.Add(new Option<bool>("--no-color") { Recursive = true });
        var dir = new Option<string?>("--dir", "-d") { Description = "接收目录" };
        var json = new Option<bool>("--json") { Description = "输出 JSON" };
        var wait = new Option<double>("--wait", "-w") { DefaultValueFactory = _ => 3 };
        var duration = new Option<double>("--duration");
        var timeout = new Option<double?>("--timeout");
        foreach (var option in new[] { wait, duration })
            option.Validators.Add(r => { if (!double.IsFinite(r.GetValue(option)) || r.GetValue(option) < 0) r.AddError("时长必须是非负有限数值"); });
        timeout.Validators.Add(r =>
        {
            if (r.GetValue(timeout) is double value && (!double.IsFinite(value) || value < 0))
                r.AddError("超时必须是非负有限数值");
        });
        var target = new Option<string>("--to", "-t") { Required = true, Description = "好友名称或 IP" };
        var file = new Option<string?>("--file", "-f") { Description = "从文件读取消息" };
        var count = new Option<int>("--number", "-n") { DefaultValueFactory = _ => 30 };
        var message = new Argument<string[]>("文本") { Arity = ArgumentArity.ZeroOrMore };
        var paths = new Argument<string[]>("路径") { Arity = ArgumentArity.OneOrMore };

        void Add(string name, string description, params Symbol[] symbols)
        {
            var command = new Command(name, description);
            foreach (var symbol in symbols)
            {
                if (symbol is Option option) command.Add(option);
                else command.Add((Argument)symbol);
            }
            command.SetAction(result => Execute(name, result));
            root.Add(command);
        }

        int Execute(string name, ParseResult result) => RunCommand(name, result.GetValue(config),
            result.GetValue(protocol)!, result.GetValue(peers) ?? [], result.GetValue(verbose),
            result.GetValue(debug), result.GetValue(dir), result.GetValue(json), result.GetValue(wait),
            result.GetValue(duration), result.GetValue(timeout), result.GetValue(target), result.GetValue(file),
            result.GetValue(count), (name == "sendfile" ? result.GetValue(paths) : result.GetValue(message)) ?? []);

        Add("tui", "打开终端界面", dir);
        Add("discover", "扫描在线好友", wait, json);
        Add("send", "发送文本，省略正文时读取标准输入", target, file, timeout, message);
        Add("sendfile", "发送文件和文件夹", target, timeout, paths);
        Add("serve", "接收消息和文件", dir, duration);
        Add("chat", "行式聊天", dir);
        Add("info", "显示本机身份和配置", json);
        Add("version", "显示软件版本（提交号与编译日期）");
        Add("history", "查看记录，可用 --peer 过滤", count, json);
        Add("selftest", "运行多协议（传书 v1/v2、iptux、飞秋）收发与会话分组自检");
        Console.OutputEncoding = new UTF8Encoding(false);
        return root.Parse(args).Invoke(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
    }

    static int RunCommand(string cmd, string? config, string protocol, string[] extra, bool verbose, bool debug,
        string? dir, bool json, double wait, double duration, double? timeout, string? target, string? file,
        int count, string[] words)
    {
        if (cmd == "selftest") { SelfTest(); return 0; }
        if (cmd == "version") { Console.WriteLine($"传书plus  {BuildInfo.Version}"); return 0; }
        var cfg = new Settings(config);
        if (dir != null) cfg.Inbox = Settings.Expand(dir);
        if (cmd == "info")
        {
            var info = new JsonObject
            {
                ["版本"] = BuildInfo.Version,
                ["昵称"] = cfg.Name,
                ["主机名"] = cfg.Host,
                ["平台"] = cfg.Platform,
                ["默认协议"] = ProtocolDisplay.Label(cfg.DefaultProtocol),
                ["v1 签名"] = cfg.Signature,
                ["v2 标识(UUID)"] = cfg.Uuid,
                ["本机 IPv4"] = string.Join(", ", Settings.Interfaces().Select(i => i.Address)),
                ["高速传输端口"] = $"UDP {cfg.FastUdpPort} / TCP {cfg.FastTcpPort}（{(cfg.Flag("fast", "enabled", true) ? "已启用" : "已禁用")}）",
                ["传书 v1 端口"] = $"UDP {cfg.Port(1, "udp")} / TCP {cfg.Port(1, "tcp")}（{(cfg.Flag("network", "v1_enabled") ? "已启用" : "已禁用")}）",
                ["传书 v2 端口"] = $"UDP {cfg.Port(2, "udp")} / TCP {cfg.Port(2, "tcp")}（{(cfg.Flag("network", "v2_enabled") ? "已启用" : "已禁用")}）",
                ["iptux 端口"] = $"UDP {cfg.IptuxPort} / TCP {cfg.IptuxPort}（{(cfg.Flag("iptux", "enabled", true) ? "已启用" : "已禁用")}）",
                ["iptux 分组"] = cfg.Value("iptux", "group", ""),
                ["iptux 编码"] = cfg.Value("iptux", "encoding", "utf-8"),
                ["飞秋端口"] = $"UDP {cfg.FeiqPort} / TCP {cfg.FeiqPort}（{(cfg.Flag("feiq", "enabled", true) ? "已启用" : "已禁用")}）",
                ["飞秋分组"] = cfg.Value("feiq", "group", ""),
                ["飞秋编码"] = cfg.Value("feiq", "encoding", "gbk"),
                ["关闭窗口"] = cfg.CloseAction == "tray" ? "最小化到托盘" : "直接退出",
                ["配置文件"] = cfg.ConfigPath,
                ["接收目录"] = cfg.Inbox,
                ["历史数据库"] = cfg.Database
            };
            Console.WriteLine(json ? info.ToJsonString() : string.Join("\n", info.Select(k => k.Key + "  " + k.Value))); return 0;
        }
        if (cmd == "history")
        {
            using var db = new History(cfg, File.Exists(cfg.Database));
            var rows = db.Read(count, extra.LastOrDefault() ?? "");
            if (json) Console.WriteLine(new JsonArray(rows.Select(e => (JsonNode)new JsonObject { ["proto"] = e.Peer.Proto, ["peer_key"] = e.Peer.Key, ["peer_name"] = e.Peer.Name, ["direction"] = e.Direction, ["kind"] = e.Kind, ["content"] = e.Body, ["file_name"] = Path.GetFileName(e.Path), ["file_path"] = e.Path, ["file_size"] = e.Size, ["ts"] = e.Time }).ToArray()).ToJsonString());
            else foreach (var e in rows.AsEnumerable().Reverse()) Console.WriteLine(e.Display);
            return 0;
        }
        using var node = new Node(cfg, cmd != "discover") { ExtraPeers = extra };
        var log = new ActivityLog(cfg, cmd != "tui", verbose, debug);
        node.Notice += message => log.Write(2, message);
        node.Message += e => log.Write(1, $"{e.Peer.Proto} {e.Direction} {e.Peer.Ip} {e.Kind}");
        log.Write(0, $"{cmd} · {cfg.ConfigPath}");
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            if (cmd is "serve" or "chat") node.Message += e => Console.WriteLine(e.Display);
            node.Start();
            switch (cmd)
            {
                case "discover":
                    Task.Delay(TimeSpan.FromSeconds(wait), stop.Token).GetAwaiter().GetResult();
                    var groups = node.Groups().Where(g => node.Online(g[0])).ToArray();
                    if (json) Console.WriteLine(new JsonArray(groups.Select(g => (JsonNode)new JsonObject { ["name"] = g[0].Name, ["ip"] = g[0].Ip, ["port"] = g[0].Port, ["proto"] = g[0].Proto, ["family"] = g[0].EffectiveFamily, ["protos"] = new JsonArray(g.Select(p => p.Proto).Distinct().Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()), ["platform"] = g[0].Platform, ["host"] = g[0].Host, ["key"] = g[0].Key, ["online"] = true }).ToArray()).ToJsonString());
                    else for (int i = 0; i < groups.Length; i++) Console.WriteLine($"{i + 1}  {groups[i][0].Name}  {groups[i][0].Ip}  [{ProtocolDisplay.Summary(groups[i], node.EnabledProtocolIds)}]");
                    break;
                case "send":
                case "sendfile":
                    string? text = null;
                    if (cmd == "send") { text = words.Length > 0 ? string.Join(' ', words) : file != null ? File.ReadAllText(file) : Console.In.ReadToEnd(); if (text.Length == 0) throw new ArgumentException("消息为空"); }
                    if ((timeout ?? (cmd == "send" ? 60 : 0)) is > 0 and var seconds) stop.CancelAfter(TimeSpan.FromSeconds(seconds));
                    node.Send(target!, protocol, text, cmd == "sendfile" ? words : [], stop.Token).GetAwaiter().GetResult();
                    Console.WriteLine("已发送给 " + target); break;
                case "serve":
                    Console.WriteLine("接收目录 " + cfg.Inbox);
                    stop.Token.WaitHandle.WaitOne(duration > 0 ? TimeSpan.FromSeconds(duration) : Timeout.InfiniteTimeSpan); break;
                case "chat": Terminal.Chat(node, protocol, stop.Token); break;
                case "tui": Terminal.Run(node, protocol, stop.Token); break;
                default: throw new ArgumentException("未知命令 " + cmd);
            }
        }
        finally { Console.CancelKeyPress -= cancel; }
        return 0;
    }

    static void SelfTest()
    {
        var root = Directory.CreateTempSubdirectory("chuanshu-test-");
        try
        {
            var src = Directory.CreateDirectory(Path.Combine(root.FullName, "样本 目录"));
            Directory.CreateDirectory(Path.Combine(src.FullName, "空目录"));
            var data = new byte[210000]; new Random(21).NextBytes(data);
            var file = Path.Combine(src.FullName, "测试.bin"); File.WriteAllBytes(file, data);
            foreach (int v in new[] { 1, 2 })
            {
                var cfgPath = Path.Combine(root.FullName, "config.json");
                File.WriteAllText(cfgPath, """{"identity":{"uuid":"selftest","mac":"02:00:00:00:00:01"},"transfer":{"packet_delay_ms":0}}""");
                var cfg = new Settings(cfgPath) { Inbox = Directory.CreateDirectory(Path.Combine(root.FullName, "v" + v)).FullName };
                using var node = new Node(cfg, false);
                using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
                var receiver = Task.Run(() =>
                {
                    using var c = listener.AcceptTcpClient();
                    c.ReceiveTimeout = 10000;
                    using var wire = new Wire(node, c, v);
                    try { wire.Receive(); } catch (EndOfStreamException) { }
                });
                using (var client = new TcpClient())
                {
                    client.Connect((IPEndPoint)listener.LocalEndpoint);
                    using var wire = new Wire(node, client, v);
                    wire.Send(new($"v{v}", "test", "test", "127.0.0.1", 0, Family: "chuanshu"), "你好", [file, src.FullName]);
                }
                receiver.GetAwaiter().GetResult();
                if (!Directory.Exists(Path.Combine(cfg.Inbox, src.Name, "空目录")) || !File.ReadAllBytes(Path.Combine(cfg.Inbox, src.Name, "测试.bin")).SequenceEqual(data) || !File.ReadAllBytes(Path.Combine(cfg.Inbox, "测试.bin")).SequenceEqual(data) || !node.History.Read(100).Any(e => e.Direction == "in" && e.Body == "你好")) throw new IOException("自检失败");
                Console.WriteLine($"v{v} 文本、文件、目录和历史记录通过");
            }

            // iptux + feiq self-test (including shared port): discovery, text with ACK, file, directory, and history
            int FreePort()
            {
                using var l = new TcpListener(IPAddress.Loopback, 0);
                l.Start();
                return ((IPEndPoint)l.LocalEndpoint).Port;
            }
            foreach (var ipmsgProto in new[] { "iptux", "feiq" })
            {
                int portA = FreePort(), portB = FreePort();
                var cfgPathA = Path.Combine(root.FullName, $"{ipmsgProto}-a.json");
                var cfgPathB = Path.Combine(root.FullName, $"{ipmsgProto}-b.json");
                File.WriteAllText(cfgPathA, $$$"""{"identity":{"name":"alice","uuid":"selftest-{{{ipmsgProto}}}-a"},"network":{"v1_enabled":false,"v2_enabled":false,"bind_address":"127.0.0.1","announce":false,"default_protocol":"{{{ipmsgProto}}}"},"iptux":{"enabled":true,"port":{{{portA}}},"retry_interval_ms":200,"retry_count":4},"feiq":{"enabled":true,"port":{{{portA}}},"retry_interval_ms":200,"retry_count":4}}""");
                File.WriteAllText(cfgPathB, $$$"""{"identity":{"name":"bob","uuid":"selftest-{{{ipmsgProto}}}-b"},"network":{"v1_enabled":false,"v2_enabled":false,"bind_address":"127.0.0.1","announce":false,"default_protocol":"{{{ipmsgProto}}}"},"iptux":{"enabled":true,"port":{{{portB}}},"retry_interval_ms":200,"retry_count":4},"feiq":{"enabled":true,"port":{{{portB}}},"retry_interval_ms":200,"retry_count":4}}""");
                var cfgA = new Settings(cfgPathA) { Inbox = Directory.CreateDirectory(Path.Combine(root.FullName, $"{ipmsgProto}-a")).FullName };
                var cfgB = new Settings(cfgPathB) { Inbox = Directory.CreateDirectory(Path.Combine(root.FullName, $"{ipmsgProto}-b")).FullName };
                using var nodeA = new Node(cfgA, false) { ExtraPeers = [$"127.0.0.1:{portB}"] };
                using var nodeB = new Node(cfgB, false) { ExtraPeers = [$"127.0.0.1:{portA}"] };
                nodeA.Start();
                nodeB.Start();
                nodeA.Announce();
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline && (!nodeA.Groups().Any(g => g[0].Name == "bob" && g.Any(p => p.Proto == ipmsgProto)) || !nodeB.Groups().Any(g => g[0].Name == "alice")))
                    Thread.Sleep(50);
                if (!nodeA.Groups().Any(g => g[0].Name == "bob" && g.Any(p => p.Proto == ipmsgProto)))
                    throw new IOException($"{ipmsgProto} 发现自检失败");

                nodeA.SendToGroupAsync(nodeA.Groups().First(g => g[0].Name == "bob"), ipmsgProto, $"你好 {ipmsgProto}", [file, src.FullName]).GetAwaiter().GetResult();

                deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline && (
                    !nodeB.History.Read(100).Any(e => e.Direction == "in" && e.Body == $"你好 {ipmsgProto}") ||
                    !File.Exists(Path.Combine(cfgB.Inbox, "测试.bin")) ||
                    !Directory.Exists(Path.Combine(cfgB.Inbox, src.Name, "空目录")) ||
                    !File.Exists(Path.Combine(cfgB.Inbox, src.Name, "测试.bin"))))
                    Thread.Sleep(50);

                if (!File.ReadAllBytes(Path.Combine(cfgB.Inbox, "测试.bin")).SequenceEqual(data) ||
                    !File.ReadAllBytes(Path.Combine(cfgB.Inbox, src.Name, "测试.bin")).SequenceEqual(data) ||
                    !Directory.Exists(Path.Combine(cfgB.Inbox, src.Name, "空目录")) ||
                    !nodeB.History.Read(100).Any(e => e.Direction == "in" && e.Body == $"你好 {ipmsgProto}"))
                    throw new IOException($"{ipmsgProto} 文本/文件/目录自检失败");
                Console.WriteLine($"{ipmsgProto} 发现、文本、文件、目录、共享端口和历史记录通过");
            }

            // Multi-protocol session separation & default protocol routing self-test
            var cfgGroupPath = Path.Combine(root.FullName, "group.json");
            File.WriteAllText(cfgGroupPath, """{"network":{"default_protocol":"feiq"}}""");
            using (var groupNode = new Node(new Settings(cfgGroupPath), false))
            {
                // Same IP running official Chuanshu v2 + official iptux + official FeiQ -> must be 3 separate sessions
                groupNode.Remember(new("v2", "official-uuid", "张三", "10.0.0.10", 39901, "Linux", "pc1", Family: "chuanshu", AppId: "official-uuid"));
                groupNode.Remember(new("iptux", "iptux:10.0.0.10", "张三", "10.0.0.10", 2425, "iptux", "pc1", Family: "iptux", AppId: ""));
                groupNode.Remember(new("feiq", "feiq:10.0.0.10", "张三", "10.0.0.10", 2425, "FeiQ", "pc1", Family: "feiq", AppId: ""));
                var separate = groupNode.Groups();
                if (separate.Length != 3) throw new IOException($"同主机不同客户端应分为 3 个会话，实际 {separate.Length}");

                // Same IP running 传书plus (matching AppId across v2/iptux/feiq) -> must merge into 1 session and prioritize default_protocol (feiq)
                groupNode.Remember(new("v2", "plus-uuid", "李四", "10.0.0.20", 39901, "Linux", "pc2", Family: "chuanshu", AppId: "plus-uuid"));
                groupNode.Remember(new("iptux", "iptux:10.0.0.20", "李四", "10.0.0.20", 2425, "iptux", "pc2", Family: "iptux", AppId: "plus-uuid"));
                groupNode.Remember(new("feiq", "feiq:10.0.0.20", "李四", "10.0.0.20", 2425, "FeiQ", "pc2", Family: "feiq", AppId: "plus-uuid"));
                var merged = groupNode.Groups().Where(g => g[0].Ip == "10.0.0.20").ToArray();
                if (merged.Length != 1 || merged[0][0].Proto != "feiq")
                    throw new IOException("传书plus 同实例归并与默认协议优先自检失败");
                Console.WriteLine("多协议会话隔离与默认协议优先通过");
            }
        }
        finally { root.Delete(true); }
    }
}
