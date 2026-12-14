using System.Net;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Media;

namespace Chuanshu;

sealed class SettingsWindow : Window
{
    static readonly (string Id, string Label)[] ProtocolOptions =
    [
        ("fast", "高速传输（推荐）"),
        ("v2", "传书 v2"),
        ("v1", "传书 v1"),
        ("iptux", "iptux"),
        ("feiq", "飞秋")
    ];

    static readonly (string Id, string Label)[] CloseOptions =
    [
        ("exit", "直接关闭窗口并退出"),
        ("tray", "最小化到托盘（任务栏不再显示）")
    ];

    public SettingsWindow(Settings settings, string currentNickname = "", Action<string>? saveNickname = null, string contact = "", Func<Window, Task>? clearHistory = null, Func<Window, Task>? clearCache = null)
    {
        bool editingContact = saveNickname != null;
        Title = editingContact ? "设置联系人昵称" : "传书plus 设置";
        Width = editingContact ? 440 : 580;
        Height = editingContact ? 245 : 620;
        MinWidth = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var fields = new StackPanel { Spacing = 10 };
        var edits = new List<(string Group, string Key, Func<JsonNode?> Value)>();

        TextBox TextField(Panel target, string label, string value, string? hint = null)
        {
            target.Children.Add(new TextBlock { Text = label });
            var input = new TextBox { Text = value, PlaceholderText = hint };
            target.Children.Add(input);
            return input;
        }

        TextBox Text(Panel target, string label, string group, string key, string hint = "", string fallback = "")
        {
            var input = TextField(target, label, settings.Value(group, key, fallback), hint);
            edits.Add((group, key, () => JsonValue.Create(input.Text?.Trim() ?? "")));
            return input;
        }

        void Toggle(Panel target, string label, string group, string key, bool fallback = true)
        {
            var control = new CheckBox { Content = label, IsChecked = settings.Flag(group, key, fallback) };
            target.Children.Add(control);
            edits.Add((group, key, () => JsonValue.Create(control.IsChecked == true)));
        }

        void Number(Panel target, string label, string group, string key, int fallback, int min, int max)
        {
            var input = TextField(target, label, settings.Number(group, key, fallback).ToString());
            edits.Add((group, key, () => int.TryParse(input.Text, out int n) && n >= min && n <= max
                ? JsonValue.Create(n) : throw new ArgumentException($"{label}应在 {min} 到 {max} 之间")));
        }

        TextBox? nickname = null;
        if (editingContact)
        {
            nickname = TextField(fields, contact, currentNickname, "留空恢复对方名称");
            nickname.MaxLength = 128;
            Opened += (_, _) => { nickname.Focus(); nickname.SelectAll(); };
        }
        else
        {
            Text(fields, "本机昵称", "identity", "name", settings.Name);

            fields.Children.Add(new TextBlock { Text = "默认协议（多个传书plus 客户端之间连通优先使用）" });
            var defaultProtoBox = new ComboBox
            {
                ItemsSource = ProtocolOptions.Select(o => o.Label).ToArray(),
                SelectedIndex = Math.Max(0, Array.FindIndex(ProtocolOptions, o => o.Id.Equals(settings.DefaultProtocol, StringComparison.OrdinalIgnoreCase))),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            fields.Children.Add(defaultProtoBox);
            edits.Add(("network", "default_protocol", () =>
            {
                int idx = Math.Clamp(defaultProtoBox.SelectedIndex, 0, ProtocolOptions.Length - 1);
                return JsonValue.Create(ProtocolOptions[idx].Id);
            }));

            fields.Children.Add(new TextBlock { Text = "关闭主窗口时" });
            var closeActionBox = new ComboBox
            {
                ItemsSource = CloseOptions.Select(o => o.Label).ToArray(),
                SelectedIndex = Math.Max(0, Array.FindIndex(CloseOptions, o => o.Id.Equals(settings.CloseAction, StringComparison.OrdinalIgnoreCase))),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            fields.Children.Add(closeActionBox);
            edits.Add(("ui", "close_action", () =>
            {
                int idx = Math.Clamp(closeActionBox.SelectedIndex, 0, CloseOptions.Length - 1);
                return JsonValue.Create(CloseOptions[idx].Id);
            }));

            TextBox PathField(string label, string group, string key, string fullPath, string fallback, bool directory = false)
            {
                var input = TextField(fields, label, fullPath);
                var saved = settings.Value(group, key, "");
                edits.Add((group, key, () =>
                {
                    var value = (input.Text ?? "").Trim();
                    Settings.ResolvePath(value, fallback, label, directory, validate: true);
                    return JsonValue.Create(value == fullPath ? saved : value);
                }));
                return input;
            }

            var directory = PathField("文件接收目录", "receive", "dir", settings.Inbox, "ReceivedFiles", directory: true);
            var browse = new Button { Content = "选择目录…" };
            browse.Click += async (_, _) =>
            {
                try
                {
                    var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = "选择文件接收目录" });
                    if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) directory.Text = path;
                }
                catch (Exception ex) { await Dialogs.Message("无法选择目录", ex.Message).ShowDialog(this); }
            };
            fields.Children.Add(browse);
            Toggle(fields, "覆盖同名文件", "receive", "overwrite", false);
            Number(fields, "接收大小上限（MiB，0 为不限）", "receive", "max_file_mb", 0, 0, int.MaxValue);
            Toggle(fields, "保存聊天记录", "history", "enabled");
            PathField("历史数据库", "history", "db", settings.Database, "history.db");
            PathField("日志文件", "log", "file", settings.LogPath, "chuanshu.log");
            Toggle(fields, "广播上线", "network", "announce");
            var address = TextField(fields, "监听 IPv4 地址", settings.Value("network", "bind_address", "0.0.0.0"));
            edits.Add(("network", "bind_address", () =>
                IPAddress.TryParse(address.Text, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                    ? JsonValue.Create(ip.ToString()) : throw new ArgumentException("请输入有效的监听 IPv4 地址")));

            // Collapsible section: 高速传输协议设置
            var fastPanel = new StackPanel { Spacing = 8, Margin = new Thickness(4, 8, 4, 4) };
            Toggle(fastPanel, "启用高速传输协议（推荐，兼容旧协议自动回退）", "fast", "enabled", true);
            Number(fastPanel, "高速协议 UDP 端口", "fast", "udp_port", settings.FastUdpPort, 1, 65535);
            Number(fastPanel, "高速协议 TCP 端口", "fast", "tcp_port", settings.FastTcpPort, 1, 65535);
            Number(fastPanel, "流式缓冲区大小（KiB）", "fast", "buffer_kb", 256, 64, 4096);
            fields.Children.Add(new Expander
            {
                Header = "高速传输协议设置",
                Content = fastPanel,
                IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch
            });

            // Collapsible section: 传书协议设置
            var chuanshuPanel = new StackPanel { Spacing = 8, Margin = new Thickness(4, 8, 4, 4) };
            Toggle(chuanshuPanel, "启用传书 v1 协议", "network", "v1_enabled");
            Toggle(chuanshuPanel, "启用传书 v2 协议", "network", "v2_enabled");
            foreach (var version in new[] { 1, 2 })
                foreach (var transport in new[] { "udp", "tcp" })
                    Number(chuanshuPanel, $"v{version} {transport.ToUpperInvariant()} 端口", "network", $"v{version}_{transport}_port",
                        settings.Port(version, transport), 1, 65535);
            fields.Children.Add(new Expander
            {
                Header = "传书协议设置",
                Content = chuanshuPanel,
                IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch
            });

            // Collapsible section: iptux 协议设置
            var iptuxPanel = new StackPanel { Spacing = 8, Margin = new Thickness(4, 8, 4, 4) };
            Toggle(iptuxPanel, "启用 iptux 协议", "iptux", "enabled", true);
            Number(iptuxPanel, "iptux 端口（UDP / TCP）", "iptux", "port", settings.IptuxPort, 1, 65535);
            Text(iptuxPanel, "所属分组", "iptux", "group", "可选，显示在对方 iptux 好友列表中");
            Text(iptuxPanel, "字符编码", "iptux", "encoding", "utf-8", "utf-8");
            Number(iptuxPanel, "消息重试间隔（毫秒）", "iptux", "retry_interval_ms", 1000, 100, 10000);
            Number(iptuxPanel, "最大重试次数", "iptux", "retry_count", 4, 1, 10);
            fields.Children.Add(new Expander
            {
                Header = "iptux 协议设置",
                Content = iptuxPanel,
                IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch
            });

            // Collapsible section: 飞秋协议设置
            var feiqPanel = new StackPanel { Spacing = 8, Margin = new Thickness(4, 8, 4, 4) };
            Toggle(feiqPanel, "启用飞秋协议（FeiQ / IPMSG）", "feiq", "enabled", true);
            Number(feiqPanel, "飞秋端口（UDP / TCP）", "feiq", "port", settings.FeiqPort, 1, 65535);
            Text(feiqPanel, "所属分组", "feiq", "group", "可选，显示在对方飞秋好友列表中");
            Text(feiqPanel, "字符编码", "feiq", "encoding", "utf-8", "utf-8");
            Number(feiqPanel, "消息重试间隔（毫秒）", "feiq", "retry_interval_ms", 1000, 100, 10000);
            Number(feiqPanel, "最大重试次数", "feiq", "retry_count", 4, 1, 10);
            fields.Children.Add(new Expander
            {
                Header = "飞秋协议设置",
                Content = feiqPanel,
                IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch
            });

            void AddMaintenance(string label, Func<Window, Task>? action)
            {
                if (action == null) return;
                var button = new Button { Content = label };
                button.Click += async (_, _) =>
                {
                    try { await action(this); }
                    catch (Exception e) { await Dialogs.Message("操作失败", e.Message).ShowDialog(this); }
                };
                fields.Children.Add(button);
            }
            AddMaintenance("清空所有聊天记录…", clearHistory);
            AddMaintenance("清理传输缓存…", clearCache);
            fields.Children.Add(new SelectableTextBlock { Text = settings.ConfigPath, TextWrapping = TextWrapping.Wrap });
        }
        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.Click += (_, _) => Close(false);
        var save = new Button { Content = "保存", IsDefault = true };
        save.Click += async (_, _) =>
        {
            try
            {
                if (saveNickname != null) saveNickname(nickname!.Text?.Trim() ?? "");
                else settings.SaveChanges(edits.Select(edit => (edit.Group, edit.Key, edit.Value())));
                Close(true);
            }
            catch (Exception e) { await Dialogs.Message("无法保存", e.Message).ShowDialog(this); }
        };
        var footer = new StackPanel { Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        if (!editingContact) footer.Children.Add(new TextBlock { Text = "保存后重新打开传书plus以应用配置" });
        footer.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, save } });
        var layout = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { Content = fields });
        Content = layout;
    }
}
