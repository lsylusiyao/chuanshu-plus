using System.Text.Json.Nodes;
using Xunit;

namespace Chuanshu.Tests;

public sealed class HistoryAndContactsTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("cs-hist-test-");

    public void Dispose()
    {
        if (root.Exists) root.Delete(true);
    }

    Settings CreateSettings(int maxRows = 50000)
    {
        var dbPath = Path.Combine(root.FullName, "history.db");
        var cfgPath = Path.Combine(root.FullName, $"cfg-{Guid.NewGuid():N}.json");
        File.WriteAllText(cfgPath, $$$"""{"history":{"enabled":true,"db":{{{JsonValue.Create(dbPath)!.ToJsonString()}}},"max_rows":{{{maxRows}}}}}""");
        return new Settings(cfgPath);
    }

    [Fact]
    public void History_PersistsMultiProtocolMessagesAndContacts()
    {
        var cfg = CreateSettings();
        using (var h = new History(cfg, persist: true))
        {
            h.Add(new Entry(new("v1", "aa:bb:cc:dd:ee:ff", "旧传书", "10.0.0.1", 9696, "Linux", "h1"), "in", "text", "来自v1", "", 0, 1000));
            h.Add(new Entry(new("v2", "uuid-1", "新传书", "10.0.0.2", 39901, "Windows", "h2"), "out", "text", "发给v2", "", 0, 1001));
            h.Add(new Entry(new("iptux", "iptux:10.0.0.3", "信使", "10.0.0.3", 2425, "iptux", "h3"), "in", "file", "", "/tmp/a.txt", 123, 1002));
            h.Add(new Entry(new("feiq", "feiq:10.0.0.4", "飞秋中文名", "10.0.0.4", 2425, "FeiQ", "h4"), "in", "text", "你好飞秋", "", 0, 1003));
        }

        using (var h = new History(cfg, persist: true))
        {
            var contacts = h.Contacts();
            Assert.Equal(4, contacts.Count);
            Assert.Contains(contacts, c => c.Proto == "feiq" && c.Name == "飞秋中文名");
            Assert.Contains(contacts, c => c.Proto == "iptux" && c.Name == "信使");

            var feiqRows = h.Read(50, members: [new("feiq", "feiq:10.0.0.4", "飞秋中文名", "10.0.0.4", 2425)]);
            Assert.Single(feiqRows);
            Assert.Equal("你好飞秋", feiqRows[0].Body);

            // Delete single message
            h.Delete([feiqRows[0].Id]);
            Assert.Empty(h.Read(50, members: [new("feiq", "feiq:10.0.0.4", "飞秋中文名", "10.0.0.4", 2425)]));

            // Clear specific session leaves other sessions intact
            h.Clear([new("v1", "aa:bb:cc:dd:ee:ff", "旧传书", "10.0.0.1", 9696)]);
            Assert.Equal(2, h.Read(50).Count);
        }
    }

    [Fact]
    public void History_EnforcesMaxRowsLimit()
    {
        var cfg = CreateSettings(maxRows: 3);
        using var h = new History(cfg, persist: true);
        var peer = new Peer("v2", "k1", "Alice", "10.0.0.5", 39901);
        for (int i = 1; i <= 6; i++)
            h.Add(new Entry(peer, "in", "text", $"msg-{i}", "", 0, 1000 + i));

        var rows = h.Read(20);
        Assert.Equal(3, rows.Count);
        Assert.Equal("msg-6", rows[0].Body);
        Assert.Equal("msg-4", rows[2].Body);
    }

    [Fact]
    public void HistoryWindow_LinksExtractsHttpAndHttpsUrls()
    {
        var links = HistoryWindow.Links("请看 https://example.com/a，以及 http://test.local/b。").ToArray();
        Assert.Equal(2, links.Length);
        Assert.Equal("https://example.com/a", links[0].AbsoluteUri);
        Assert.Equal("http://test.local/b", links[1].AbsoluteUri);
    }

    [Fact]
    public void ContactNames_CustomGroups_CreateAssignRemoveCollapseDeleteAndPersist()
    {
        var contactsPath = Path.Combine(root.FullName, "contacts.json");
        var names = new ContactNames(contactsPath);
        var alice = new Peer("v2", "u-alice", "Alice", "10.0.0.10", 39901, "Windows", "pc1");
        var bob = new Peer("feiq", "feiq:10.0.0.11", "Bob", "10.0.0.11", 2425, "FeiQ", "pc2");

        // Default group is 未分组
        Assert.Equal(ContactNames.Ungrouped, names.GroupOf([alice]));
        Assert.False(names.CreateGroup(""));
        Assert.False(names.CreateGroup(ContactNames.Ungrouped));

        // Create custom groups (duplicates ignored)
        Assert.True(names.CreateGroup("研发部"));
        Assert.False(names.CreateGroup("研发部"));
        Assert.True(names.CreateGroup("运维组"));
        Assert.Equal(["研发部", "运维组"], names.Groups());

        // Assign contacts to groups
        names.SetGroup([alice], "研发部");
        names.SetGroup([bob], "运维组");
        Assert.Equal("研发部", names.GroupOf([alice]));
        Assert.Equal("运维组", names.GroupOf([bob]));

        // Collapse / expand persists
        Assert.False(names.IsCollapsed("研发部"));
        Assert.True(names.ToggleCollapsed("研发部"));
        Assert.True(names.IsCollapsed("研发部"));

        // Reload from disk and verify SavedContacts ignores __groups / __collapsed meta keys
        var reloaded = new ContactNames(contactsPath);
        Assert.Equal(["研发部", "运维组"], reloaded.Groups());
        Assert.Equal("研发部", reloaded.GroupOf([alice]));
        Assert.True(reloaded.IsCollapsed("研发部"));
        Assert.Equal(2, reloaded.SavedContacts().Count());

        // Move contact back to 未分组
        reloaded.SetGroup([bob], null);
        Assert.Equal(ContactNames.Ungrouped, reloaded.GroupOf([bob]));

        // Deleting a group moves its members back to 未分组 and clears collapsed state
        Assert.False(reloaded.DeleteGroup(ContactNames.Ungrouped));
        Assert.True(reloaded.DeleteGroup("研发部"));
        Assert.Equal(["运维组"], reloaded.Groups());
        Assert.Equal(ContactNames.Ungrouped, reloaded.GroupOf([alice]));
        Assert.False(reloaded.IsCollapsed("研发部"));
    }
}
