using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using System.Text.Json.Nodes;

namespace Chuanshu;

sealed partial class ChatWindow
{
    string? Target => direct ?? selected.FirstOrDefault()?.Key;

    MenuItem Menu(string label, Func<Task> action, Window? owner = null, MenuItem[]? children = null)
    {
        var item = new MenuItem { Header = label };
        if (children != null) item.ItemsSource = children;
        else item.Click += async (_, _) =>
        {
            try { await action(); }
            catch (Exception e) { await Dialogs.Message("操作失败", e.Message).ShowDialog(owner ?? this); }
        };
        return item;
    }

    void Select(Peer[] group)
    {
        var groupName = names.GroupOf(group);
        if (names.IsCollapsed(groupName))
        {
            names.ToggleCollapsed(groupName);
            Refresh();
        }
        var item = contacts.Items.OfType<ListBoxItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, group));
        if (item != null) contacts.SelectedItem = item;
        selected = group;
        direct = null;
        ReadSelected();
        Render();
        draft.Focus();
    }

    static string RestartRequiredSnapshot(Settings s) => string.Join("|",
        s.Value("network", "bind_address", "0.0.0.0"),
        s.Flag("fast", "enabled", true), s.FastUdpPort, s.FastTcpPort,
        s.Flag("network", "v1_enabled"), s.Port(1, "udp"), s.Port(1, "tcp"),
        s.Flag("network", "v2_enabled"), s.Port(2, "udp"), s.Port(2, "tcp"),
        s.Flag("iptux", "enabled", true), s.IptuxPort,
        s.Flag("feiq", "enabled", true), s.FeiqPort,
        s.Flag("history", "enabled"), s.Database);

    static string IdentitySnapshot(Settings s) => string.Join("|",
        s.Name, s.Value("iptux", "group", ""), s.Value("feiq", "group", ""));

    async Task OpenSettings()
    {
        var beforeRestart = RestartRequiredSnapshot(node.Config);
        var beforeIdentity = IdentitySnapshot(node.Config);
        if (await new SettingsWindow(node.Config, clearHistory: owner => ClearHistory(owner, null),
                clearCache: ClearCache).ShowDialog<bool>(this))
        {
            node.Config.Reload();
            Directory.CreateDirectory(node.Config.Inbox);
            log?.Reload(node.Config);
            closeToTray = node.Config.CloseAction == "tray";
            if (IdentitySnapshot(node.Config) != beforeIdentity)
                node.Announce();
            bool needRestart = RestartRequiredSnapshot(node.Config) != beforeRestart;
            status.Text = needRestart
                ? "配置已保存并生效；端口、协议开关或历史数据库变更需重启后生效"
                : "配置已保存并立即生效";
        }
    }

    Task ChangeTheme(string theme)
    {
        node.Config.SaveChanges([("ui", "theme", JsonValue.Create(theme))]);
        Application.Current!.RequestedThemeVariant = Desktop.ThemeFor(theme);
        return Task.CompletedTask;
    }

    Task ShowHistory(Peer[]? group, string query = "") =>
        new HistoryWindow(node.History, group, query, (owner, entry) => MessageMenu(owner, entry, group),
            OpenEntry, entry =>
            {
                var match = node.Groups().FirstOrDefault(members => members.Any(p => p.Proto == entry.Peer.Proto && p.Key == entry.Peer.Key));
                if (match != null)
                {
                    search.Text = "";
                    Select(match);
                }
            }).ShowDialog(this);

    async Task DeleteContact(Peer[] group)
    {
        if (!await Dialogs.Message("删除联系人", $"从列表移除 {DisplayName(group)}？在线联系人会在下次发现时重新显示。", true).ShowDialog<bool>(this)) return;
        names.Hide(group);
        node.RemoveContacts(group);
        Refresh();
    }

    async Task ClearHistory(Window owner, Peer[]? group)
    {
        if (!await Dialogs.Message("清空聊天记录", group == null ? "清空所有聊天记录？" : "清空此会话的聊天记录？", true).ShowDialog<bool>(owner)) return;
        node.History.Clear(group);
        Render();
    }

    async Task ClearCache(Window owner)
    {
        if (!await Dialogs.Message("清理传输缓存", "清理已中断传输留下的临时文件？", true).ShowDialog<bool>(owner)) return;
        var cutoff = DateTime.UtcNow.AddDays(-1);
        foreach (var path in Directory.EnumerateFiles(node.Config.Inbox, ".cs_*.part"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParse(name[4..], out _) || File.GetLastWriteTimeUtc(path) > cutoff) continue;
            File.Delete(path);
        }
        await Dialogs.Message("传输缓存", "临时文件清理完成。").ShowDialog(owner);
    }

    ContextMenu MessageMenu(Window owner, Entry entry, Peer[]? members = null)
    {
        var menu = new ContextMenu();
        var selectedAtOpen = members ?? (owner == this ? selected : null);
        string? target = owner == this ? Target : entry.Peer.Key;
        if (entry.Kind == "file")
        {
            menu.Items.Add(Menu("打开", () => OpenEntry(owner, entry), owner));
            menu.Items.Add(Menu("打开所在目录", () => OpenPath(owner, Path.GetDirectoryName(entry.Path) ?? node.Config.Inbox), owner));
            menu.Items.Add(Menu("另存为…", () => SaveAttachment(owner, entry.Path), owner));
            menu.Items.Add(Menu("复制附件", async () =>
            {
                IStorageItem? item = Directory.Exists(entry.Path)
                    ? await owner.StorageProvider.TryGetFolderFromPathAsync(entry.Path)
                    : await owner.StorageProvider.TryGetFileFromPathAsync(entry.Path);
                if (item == null) throw new FileNotFoundException($"附件已不存在：{entry.Path}");
                await owner.Clipboard!.SetFileAsync(item);
            }, owner));
            menu.Items.Add(Menu("复制路径", () => owner.Clipboard!.SetTextAsync(entry.Path), owner));
        }
        else
        {
            menu.Items.Add(Menu("复制", () => owner.Clipboard!.SetTextAsync(entry.Body), owner));
            foreach (var link in HistoryWindow.Links(entry.Body).Distinct())
                menu.Items.Add(Menu($"打开链接 {link.Host}", () => OpenLink(owner, link), owner));
        }
        if (entry.Direction == "out" && target != null)
            menu.Items.Add(Menu("重新发送", () => Send(target, entry.Kind == "file" ? null : entry.Body,
                entry.Kind == "file" ? [entry.Path] : []), owner));
        menu.Items.Add(Menu("删除消息…", async () =>
        {
            if (!await Dialogs.Message("删除消息", "删除这条聊天记录？", true).ShowDialog<bool>(owner)) return;
            node.History.Delete([entry.Id]);
            Render();
        }, owner));
        menu.Items.Add(Menu("清空记录…", () => ClearHistory(owner, selectedAtOpen), owner));
        return menu;
    }

    static async Task OpenEntry(Window owner, Entry entry)
    {
        if (entry.Kind == "file") await OpenPath(owner, entry.Path);
        else if (HistoryWindow.Links(entry.Body).FirstOrDefault() is { } link) await OpenLink(owner, link);
    }

    static async Task OpenLink(Window owner, Uri link)
    {
        try
        {
            if (!await owner.Launcher.LaunchUriAsync(link)) throw new IOException("无法打开链接");
        }
        catch (Exception e) { await Dialogs.Message("无法打开链接", e.Message).ShowDialog(owner); }
    }

    static async Task OpenPath(Window owner, string path)
    {
        try
        {
            IStorageItem? target = Directory.Exists(path)
                ? await owner.StorageProvider.TryGetFolderFromPathAsync(path)
                : File.Exists(path) ? await owner.StorageProvider.TryGetFileFromPathAsync(path) : null;
            if (target == null) throw new FileNotFoundException($"文件或目录已不存在：{path}");
            using (target)
            {
                if (!await owner.Launcher.LaunchFileAsync(target)) throw new IOException($"系统无法打开：{path}");
            }
        }
        catch (Exception e) { await Dialogs.Message("无法打开文件或目录", e.Message).ShowDialog(owner); }
    }

    static async Task SaveAttachment(Window owner, string path)
    {
        if (Directory.Exists(path))
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new() { Title = "选择保存位置" });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } root) return;
            var destination = Path.Combine(root, Path.GetFileName(path));
            var source = Path.GetFullPath(path);
            var relative = Path.GetRelativePath(source, destination);
            if (relative == "." || !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && relative != ".." && !Path.IsPathRooted(relative))
                throw new IOException("请选择源文件夹之外的位置");
            if (Path.Exists(destination)) throw new IOException($"目标已存在：{destination}");
            await Task.Run(() => CopyDirectory(source, destination));
            return;
        }
        if (!File.Exists(path)) throw new FileNotFoundException($"文件已不存在：{path}");
        using var target = await owner.StorageProvider.SaveFilePickerAsync(new() { SuggestedFileName = Path.GetFileName(path), ShowOverwritePrompt = true });
        if (target?.TryGetLocalPath() is not { } savePath) return;
        await Task.Run(() => File.Copy(path, savePath, true));
    }

    static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var item in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            var output = Path.Combine(destination, item.Name);
            if (item is DirectoryInfo) CopyDirectory(item.FullName, output);
            else File.Copy(item.FullName, output);
        }
    }
}
