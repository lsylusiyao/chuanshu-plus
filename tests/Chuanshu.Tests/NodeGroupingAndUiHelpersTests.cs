using Xunit;

namespace Chuanshu.Tests;

public sealed class NodeGroupingAndUiHelpersTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("cs-group-test-");

    public void Dispose()
    {
        if (root.Exists) root.Delete(true);
    }

    [Fact]
    public void Node_SeparatesDifferentClientsOnSameIp_AndMergesChuanshuPlusWithDefaultProtocol()
    {
        var cfgPath = Path.Combine(root.FullName, "group.json");
        File.WriteAllText(cfgPath, """{"network":{"default_protocol":"feiq"}}""");
        using var node = new Node(new Settings(cfgPath), persist: false);

        // Same IP running official Chuanshu v2 + official iptux + official FeiQ -> 3 separate sessions
        node.Remember(new("v2", "off-uuid", "张三", "10.0.0.10", 39901, "Linux", "pc1", Family: "chuanshu", AppId: "off-uuid"));
        node.Remember(new("iptux", "iptux:10.0.0.10", "张三", "10.0.0.10", 2425, "iptux", "pc1", Family: "iptux", AppId: ""));
        node.Remember(new("feiq", "feiq:10.0.0.10", "张三", "10.0.0.10", 2425, "FeiQ", "pc1", Family: "feiq", AppId: ""));

        var separate = node.Groups().Where(g => g[0].Ip == "10.0.0.10").ToArray();
        Assert.Equal(3, separate.Length);

        // Same IP running 传书plus with all 4 protocols (matching AppId) -> 1 merged session, "全协议", default_protocol first
        node.Remember(new("v1", "00:11:22:33:44:55", "李四", "10.0.0.20", 9696, "Linux", "pc2", Family: "chuanshu", AppId: ""));
        node.Remember(new("v2", "plus-uuid", "李四", "10.0.0.20", 39901, "Linux", "pc2", Family: "chuanshu", AppId: "plus-uuid"));
        node.Remember(new("iptux", "iptux:10.0.0.20", "李四", "10.0.0.20", 2425, "iptux", "pc2", Family: "iptux", AppId: "plus-uuid"));
        node.Remember(new("feiq", "feiq:10.0.0.20", "李四", "10.0.0.20", 2425, "FeiQ", "pc2", Family: "feiq", AppId: "plus-uuid"));

        var merged = node.Groups().Where(g => g[0].Ip == "10.0.0.20").ToArray();
        Assert.Single(merged);
        Assert.Equal("feiq", merged[0][0].Proto);
        Assert.True(ProtocolDisplay.IsFullProtocols(merged[0], node.EnabledProtocolIds));
        Assert.Equal("全协议", ProtocolDisplay.ShortSummary(merged[0], node.EnabledProtocolIds));
        Assert.Equal("全协议", ProtocolDisplay.TerminalGroup(merged[0], node.EnabledProtocolIds));
        Assert.True(ProtocolDisplay.MatchesTerminalGroup(merged[0], "全协议", node.EnabledProtocolIds));
        Assert.False(ProtocolDisplay.MatchesTerminalGroup(merged[0], "飞秋", node.EnabledProtocolIds));
    }

    [Theory]
    [InlineData("saved")]
    [InlineData("online")]
    [InlineData("shared-name")]
    [InlineData("shared-mac")]
    [InlineData("stale-address")]
    public void Node_KeepsDistinctDevicesAndTheirHistorySeparate(string bridge)
    {
        var cfg = PersistentSettings();
        const string lgqIp = "10.0.0.131", ctyIp = "10.0.0.19";
        Peer[] lgq = [new("fast", "lgq-fast", "lgq", lgqIp, 39903, "Linux"),
            new("v2", "lgq-v2", "lgq", lgqIp, 39901, "Linux"),
            new("v2", "dmy-v2", "dmy", lgqIp, 39901, "Linux")];
        var ctyFast = new Peer("fast", "cty-fast", "CTY", ctyIp, 39903, "Linux");
        var ctyV2 = new Peer("v2", "cty-v2", "CTY", ctyIp, 39901, "Linux");
        using (var history = new History(cfg, persist: true))
            foreach (var p in lgq.Append(ctyFast).Append(ctyV2))
                history.Add(new(p, "in", "text", p.Key, "", 0, 1000));

        using var node = new Node(cfg);
        var legacy = new Peer("v1", "shared-mac", "lgq", lgqIp, 9696, "Linux");
        switch (bridge)
        {
            case "online":
                foreach (var p in lgq.Append(ctyFast).Append(ctyV2)) node.Remember(p with { AppId = p.Key });
                break;
            case "shared-name": node.Remember(legacy with { Ip = ctyIp }); break;
            case "shared-mac":
                node.Remember(legacy);
                node.Remember(legacy with { Name = "CTY", Ip = ctyIp });
                break;
            case "stale-address": node.AddOfflineContacts([ctyV2 with { Ip = lgqIp }]); break;
        }

        var groups = node.Groups();
        var lgqGroup = Assert.Single(groups, g => g.Any(p => p.Key == "lgq-fast"));
        Assert.Equal(["dmy-v2", "lgq-fast", "lgq-v2"], node.History.Read(20, members: lgqGroup).Select(e => e.Body).Order().ToArray());
        var ctyGroup = Assert.Single(groups, g => g.Any(p => p.Key == "cty-fast"));
        Assert.Equal(bridge == "stale-address" ? ["cty-fast"] : new[] { "cty-fast", "cty-v2" },
            node.History.Read(20, members: ctyGroup).Select(e => e.Body).Order().ToArray());
        if (bridge == "stale-address")
        {
            var uncertain = Assert.Single(groups, g => g.Any(p => p.Key == "cty-v2"));
            Assert.Equal("cty-v2", Assert.Single(node.History.Read(20, members: uncertain)).Body);
        }
    }

    [Fact]
    public void Node_MergesMatchingInstanceAcrossAddressesAndRestarts()
    {
        var cfg = PersistentSettings();
        Peer[] endpoints = [new("fast", "instance", "传书plus", "10.0.0.1", 39903, AppId: "instance"),
            new("v2", "instance", "传书plus", "10.0.0.2", 39901, AppId: "instance"),
            new("feiq", "feiq:10.0.0.3", "传书plus", "10.0.0.3", 2425, AppId: "instance")];
        using (var node = new Node(cfg))
        {
            foreach (var peer in endpoints)
                node.Record(node.Remember(peer), "in", "text", peer.Proto);
            Assert.Equal(3, Assert.Single(node.Groups()).Length);
        }
        using (var node = new Node(cfg))
            Assert.Equal(3, node.History.Read(20, members: Assert.Single(node.Groups())).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Node_MergesV1HistoryIntoFullProtocolSessionAtAnUnambiguousAddress(bool sharedAddress)
    {
        var cfg = PersistentSettings();
        const string firstIp = "10.0.0.1", secondIp = "10.0.0.2", ctyIp = "10.0.0.19";
        Peer[] full = [new("fast", "instance", "lgq", firstIp, 39903, AppId: "instance"),
            new("v2", "instance", "lgq", secondIp, 39901, AppId: "instance"),
            new("feiq", "feiq:" + firstIp, "lgq", firstIp, 2425, AppId: "instance"),
            new("iptux", "iptux:" + firstIp, "lgq", firstIp, 2425, AppId: "instance")];
        var legacy = new Peer("v1", "lgq-mac", "dmy", secondIp, 9696, "Linux");
        var cty = new Peer("v2", "cty-uuid", "CTY", sharedAddress ? secondIp : ctyIp, 39901, AppId: "cty-uuid");
        using (var history = new History(cfg, persist: true))
            foreach (var peer in full.Append(legacy).Append(cty))
                history.Add(new(peer, "in", "text", peer.Key, "", 0, 1000));

        using var node = new Node(cfg);
        var sessions = node.Groups();
        var fullGroup = Assert.Single(sessions, group => ProtocolDisplay.IsFullProtocols(group, node.EnabledProtocolIds));
        Assert.Equal("全协议", ProtocolDisplay.ShortSummary(fullGroup, node.EnabledProtocolIds));
        Assert.Equal(!sharedAddress, fullGroup.Any(p => p.Proto == "v1"));
        Assert.Equal(!sharedAddress, node.History.Read(10, members: fullGroup).Any(e => e.Body == legacy.Key));
        var ctyGroup = Assert.Single(sessions, group => group.Any(p => p.Key == cty.Key));
        Assert.Equal(cty.Key, Assert.Single(node.History.Read(10, members: ctyGroup)).Body);
        if (sharedAddress)
            Assert.Single(Assert.Single(sessions, group => group.Any(p => p.Proto == "v1")));
    }

    Settings PersistentSettings()
    {
        var cfgPath = Path.Combine(root.FullName, "group.json");
        var dbPath = System.Text.Json.JsonSerializer.Serialize(Path.Combine(root.FullName, "history.db"));
        File.WriteAllText(cfgPath, $$"""{"identity":{"mac":"local-mac","uuid":"local-uuid"},"history":{"db":{{dbPath}}} }""");
        return new Settings(cfgPath);
    }

    [Fact]
    public void Node_PlaceholderIpNameDoesNotOverwriteKnownName()
    {
        var cfgPath = Path.Combine(root.FullName, "name.json");
        File.WriteAllText(cfgPath, "{}");
        using var node = new Node(new Settings(cfgPath), persist: false);

        node.Remember(new("v2", "u-1", "王五", "10.0.0.30", 39901, "Linux", "pc", Family: "chuanshu"));
        var updated = node.Remember(new("v2", "u-1", "10.0.0.30", "10.0.0.30", 39901, Family: "chuanshu"));
        Assert.Equal("王五", updated.Name);
    }

    [Fact]
    public void AttachmentInput_ParsesMarkedAndQuotedPathsWithSpaces()
    {
        var spacedFile = Path.Combine(root.FullName, "带空格 文件.txt");
        File.WriteAllText(spacedFile, "hello");

        Assert.True(AttachmentInput.TryFormat(spacedFile, out var formatted));
        Assert.StartsWith("@\"", formatted);
        Assert.Equal([spacedFile], AttachmentInput.Parse(formatted, marked: true));
        Assert.Equal(3, AttachmentInput.Marker("你好 @" + spacedFile));
    }

    [Fact]
    public void ComposerAttachments_ParsesLinuxFileUriListIncludingChineseNames()
    {
        var chineseFile = Path.Combine(root.FullName, "测试 报告.pdf");
        var folder = Directory.CreateDirectory(Path.Combine(root.FullName, "项目资料")).FullName;
        File.WriteAllText(chineseFile, "pdf");

        var uriList = $"# comment line\r\n{new Uri(chineseFile).AbsoluteUri}\r\n{new Uri(folder).AbsoluteUri}\r\n";
        var parsed = ChatWindow.ParseDroppedTextPaths(uriList);

        Assert.Equal(2, parsed.Length);
        Assert.Contains(chineseFile, parsed);
        Assert.Contains(folder, parsed);

        // x-special/gnome-copied-files format with leading "copy" line, trailing NUL, and duplicate URI
        var gnomeCopied = $"copy\n{new Uri(chineseFile).AbsoluteUri}\n{new Uri(folder).AbsoluteUri}\n{new Uri(chineseFile).AbsoluteUri}\0";
        var parsedGnome = ChatWindow.ParseDroppedTextPaths(gnomeCopied);
        Assert.Equal(2, parsedGnome.Length);
        Assert.Contains(chineseFile, parsedGnome);
        Assert.Contains(folder, parsedGnome);
    }

    [Fact]
    public async Task SingleInstance_BlocksDuplicateAndDeliversShowSignal()
    {
        var pipeName = $"chuanshu-test-{Guid.NewGuid():N}";
        using var primary = SingleInstance.TryAcquire(pipeName);
        Assert.NotNull(primary);

        // Second acquire must fail
        using var duplicate = SingleInstance.TryAcquire(pipeName);
        Assert.Null(duplicate);

        var activated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        primary!.Listen(() => activated.TrySetResult(true));

        Assert.True(SingleInstance.SignalExisting(pipeName, timeoutMs: 2000));
        var completed = await Task.WhenAny(activated.Task, Task.Delay(2000));
        Assert.Same(activated.Task, completed);
        Assert.True(await activated.Task);
    }

    [Fact]
    public async Task SingleInstance_RecoversAfterStaleLockAndSocketFromCrash()
    {
        var pipeName = $"chuanshu-crash-{Guid.NewGuid():N}";
        if (!OperatingSystem.IsWindows())
        {
            // Simulate a stale lock file and stale socket inode left behind after SIGKILL
            var lockPath = Path.Combine(Path.GetTempPath(), $"{pipeName}.lock");
            File.WriteAllText(lockPath, "");
            var socketPath = SingleInstance.LinuxSocketPath(pipeName);
            File.WriteAllText(socketPath, "");
            Assert.True(File.Exists(socketPath));
        }

        using var recovered = SingleInstance.TryAcquire(pipeName);
        Assert.NotNull(recovered);

        var activated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        recovered!.Listen(() => activated.TrySetResult(true));

        Assert.True(SingleInstance.SignalExisting(pipeName, timeoutMs: 2000));
        var completed = await Task.WhenAny(activated.Task, Task.Delay(2000));
        Assert.Same(activated.Task, completed);
        Assert.True(await activated.Task);
    }

    [Fact]
    public void Settings_Interfaces_UsesCacheUntilInvalidated()
    {
        Settings.InvalidateInterfaceCache();
        var first = Settings.Interfaces();
        var second = Settings.Interfaces();
        Assert.Same(first, second);

        Settings.InvalidateInterfaceCache();
        var refreshed = Settings.Interfaces();
        Assert.NotSame(first, refreshed);
    }

    [Fact]
    public void Node_Groups_CachesAcrossHeartbeatRefreshesAndRebuildsOnRealChange()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"chuanshu-test-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var cfgPath = Path.Combine(tmp, "config.json");
            File.WriteAllText(cfgPath, """{"identity":{"name":"me","uuid":"u-me"},"network":{"peer_timeout":60,"default_protocol":"v2"}}""");
            using var node = new Node(new Settings(cfgPath), persist: false);

            var peer = new Peer("v2", "u-alice", "Alice", "10.0.0.10", 39901, "Windows", "pc1", Family: "chuanshu", AppId: "u-alice");
            node.Remember(peer);
            var g1 = node.Groups();

            // Repeated heartbeat with identical metadata must not bump Revision or rebuild groups
            long revBefore = node.Revision;
            node.Remember(peer);
            Assert.Equal(revBefore, node.Revision);
            Assert.Same(g1, node.Groups());

            // Metadata change (e.g. nickname/name updated) must rebuild groups
            node.Remember(peer with { Name = "Alice-New" });
            Assert.True(node.Revision > revBefore);
            var g2 = node.Groups();
            Assert.NotSame(g1, g2);
            Assert.Equal("Alice-New", g2[0][0].Name);

            // MarkOffline must rebuild groups
            node.MarkOffline("v2", "u-alice");
            var g3 = node.Groups();
            Assert.NotSame(g2, g3);
            Assert.False(node.Online(g3[0][0]));
        }
        finally { Directory.Delete(tmp, true); }
    }

    [Fact]
    public void History_Version_IncrementsOnMutations()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"chuanshu-test-hver-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var cfgPath = Path.Combine(tmp, "config.json");
            File.WriteAllText(cfgPath, """{"identity":{"name":"me","uuid":"u-me"}}""");
            using var history = new History(new Settings(cfgPath), persist: false);
            var peer = new Peer("v2", "u-bob", "Bob", "10.0.0.11", 39901);

            long v0 = history.Version;
            history.Add(new Entry(peer, "in", "text", "hello", "", 0, 1000));
            long v1 = history.Version;
            Assert.True(v1 > v0);

            var rows = history.Read(10, members: [peer]);
            Assert.Single(rows);
            history.Delete([rows[0].Id]);
            long v2 = history.Version;
            Assert.True(v2 > v1);

            history.Clear([peer]);
            long v3 = history.Version;
            Assert.True(v3 > v2);
        }
        finally { Directory.Delete(tmp, true); }
    }
}
