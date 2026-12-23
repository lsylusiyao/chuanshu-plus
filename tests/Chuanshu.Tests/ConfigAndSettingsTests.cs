using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Chuanshu.Tests;

public sealed class ConfigAndSettingsTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("cs-cfg-test-");

    public void Dispose()
    {
        if (root.Exists) root.Delete(true);
    }

    [Fact]
    public void ConfigDocument_Update_PreservesCommentsAndTrailingCommas()
    {
        const string jsonc = """
            // 顶部注释
            {
                "network": {
                    // 默认协议注释
                    "default_protocol": "v2",
                    "v1_enabled": true,
                },
                /* 块注释 */
                "ui": {
                    "close_action": "exit",
                },
            }
            """;
        var bytes = Encoding.UTF8.GetBytes(jsonc);
        bytes = ConfigDocument.Update(bytes, "network", "default_protocol", JsonValue.Create("feiq"));
        bytes = ConfigDocument.Update(bytes, "ui", "close_action", JsonValue.Create("tray"));
        bytes = ConfigDocument.Update(bytes, "feiq", "port", JsonValue.Create(2426));

        var updated = Encoding.UTF8.GetString(bytes);
        Assert.Contains("// 顶部注释", updated);
        Assert.Contains("// 默认协议注释", updated);
        Assert.Contains("/* 块注释 */", updated);

        var path = Path.Combine(root.FullName, "config.json");
        File.WriteAllBytes(path, bytes);
        var settings = new Settings(path);
        Assert.Equal("feiq", settings.DefaultProtocol);
        Assert.Equal("tray", settings.CloseAction);
        Assert.Equal(2426, settings.FeiqPort);
    }

    [Fact]
    public void Settings_SaveChanges_PreservesUtf8BomAndComments()
    {
        var path = Path.Combine(root.FullName, "bom-config.json");
        byte[] content = [0xef, 0xbb, 0xbf, .. Encoding.UTF8.GetBytes("// BOM 注释\n{\"identity\":{\"name\":\"旧名\"}}\n")];
        File.WriteAllBytes(path, content);

        var settings = new Settings(path);
        settings.SaveChanges([("identity", "name", JsonValue.Create("新昵称"))]);

        var saved = File.ReadAllBytes(path);
        Assert.True(saved.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }));
        var text = Encoding.UTF8.GetString(saved, 3, saved.Length - 3);
        Assert.Contains("// BOM 注释", text);
        Assert.Equal("新昵称", new Settings(path).Name);
    }

    [Fact]
    public void Settings_SanitizesIdentitySpacesAndColons()
    {
        var path = Path.Combine(root.FullName, "id.json");
        File.WriteAllText(path, """{"identity":{"name":"张 三:测试","host":"my:host name","platform":"Linux"}}""");
        var settings = new Settings(path);
        Assert.DoesNotContain(' ', settings.Name);
        Assert.DoesNotContain(':', settings.Name);
        Assert.DoesNotContain(' ', settings.Host);
        Assert.DoesNotContain(':', settings.Host);
    }

    [Fact]
    public void Settings_ResolvePath_RejectsDirectoryForFileAndFileForDirectory()
    {
        var existingFile = Path.Combine(root.FullName, "file.txt");
        File.WriteAllText(existingFile, "x");
        var existingDir = Directory.CreateDirectory(Path.Combine(root.FullName, "sub")).FullName;

        Assert.Throws<IOException>(() => Settings.ResolvePath(existingFile, "ReceivedFiles", "接收目录", directory: true, validate: true));
        Assert.Throws<IOException>(() => Settings.ResolvePath(existingDir, "history.db", "历史数据库", directory: false, validate: true));

        var validDir = Settings.ResolvePath(existingDir, "ReceivedFiles", "接收目录", directory: true, validate: true);
        Assert.Equal(Path.GetFullPath(existingDir), validDir);
    }

    [Fact]
    public void ActivityLog_RotatesWhenExceedingMaxMb()
    {
        var logFile = Path.Combine(root.FullName, "app.log");
        var cfgPath = Path.Combine(root.FullName, "log.json");
        File.WriteAllText(cfgPath, $$$"""{"log":{"level":"info","file":{{{JsonValue.Create(logFile)!.ToJsonString()}}},"max_mb":1,"backup_count":2}}""");

        // Pre-fill > 1 MiB to trigger rotation on next write
        File.WriteAllBytes(logFile, new byte[1048576 + 100]);
        var log = new ActivityLog(new Settings(cfgPath), echoToConsole: false, verbose: false, debug: false);
        log.Write(2, "after-rotate");

        Assert.True(File.Exists(logFile + ".1"));
        Assert.Contains("after-rotate", File.ReadAllText(logFile));
    }

    [Fact]
    public void Settings_ResolveDataDirectory_UsesParentWhenRunningFromLibSubfolder()
    {
        var appRoot = Directory.CreateDirectory(Path.Combine(root.FullName, "app")).FullName;
        var libDir = Directory.CreateDirectory(Path.Combine(appRoot, "lib")).FullName;
        File.WriteAllText(Path.Combine(appRoot, "config.json"), "{}");

        Assert.Equal(appRoot, Settings.ResolveDataDirectory(libDir));
        Assert.Equal(appRoot, Settings.ResolveDataDirectory(libDir + Path.DirectorySeparatorChar));

        // Normal directory without lib layout stays unchanged
        var standalone = Directory.CreateDirectory(Path.Combine(root.FullName, "standalone")).FullName;
        Assert.Equal(standalone, Settings.ResolveDataDirectory(standalone));
    }

    [Fact]
    public void Settings_SaveChanges_ReloadsLiveInstanceImmediately()
    {
        var cfgPath = Path.Combine(root.FullName, "live.json");
        var dir1 = Directory.CreateDirectory(Path.Combine(root.FullName, "inbox1")).FullName;
        var dir2 = Directory.CreateDirectory(Path.Combine(root.FullName, "inbox2")).FullName;
        var log1 = Path.Combine(root.FullName, "one.log");
        var log2 = Path.Combine(root.FullName, "two.log");
        File.WriteAllText(cfgPath, $$$"""{"identity":{"name":"旧昵称"},"receive":{"dir":{{{JsonValue.Create(dir1)!.ToJsonString()}}},"overwrite":false},"network":{"default_protocol":"v2"},"ui":{"close_action":"exit"},"log":{"level":"info","file":{{{JsonValue.Create(log1)!.ToJsonString()}}}}}""");

        var settings = new Settings(cfgPath);
        var log = new ActivityLog(settings, echoToConsole: false, verbose: false, debug: false);
        Assert.Equal(dir1, settings.Inbox);
        Assert.Equal("旧昵称", settings.Name);
        Assert.False(settings.Flag("receive", "overwrite", false));

        settings.SaveChanges([
            ("identity", "name", JsonValue.Create("新昵称")),
            ("receive", "dir", JsonValue.Create(dir2)),
            ("receive", "overwrite", JsonValue.Create(true)),
            ("network", "default_protocol", JsonValue.Create("feiq")),
            ("ui", "close_action", JsonValue.Create("tray")),
            ("log", "file", JsonValue.Create(log2))
        ]);
        log.Reload(settings);
        log.Write(2, "live-reloaded-entry");

        Assert.Equal(dir2, settings.Inbox);
        Assert.Equal("新昵称", settings.Name);
        Assert.True(settings.Flag("receive", "overwrite", false));
        Assert.Equal("feiq", settings.DefaultProtocol);
        Assert.Equal("tray", settings.CloseAction);
        Assert.True(File.Exists(log2));
        Assert.Contains("live-reloaded-entry", File.ReadAllText(log2));
    }
}
