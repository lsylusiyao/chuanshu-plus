using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace Chuanshu;

sealed class Desktop : Application
{
    internal static readonly FontFamily AppFont = new("Microsoft YaHei, 微软雅黑, Noto Sans CJK SC, WenQuanYi Micro Hei, Source Han Sans SC, PingFang SC, DejaVu Sans, sans-serif");

    internal static WindowIcon? LoadAppIcon()
    {
        using var stream = typeof(Desktop).Assembly.GetManifestResourceStream("Chuanshu.TrayIcon");
        return stream == null ? null : new WindowIcon(stream);
    }

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Default;
        Styles.Add(new FluentTheme());
        Styles.Add(new Style(x => x.OfType<Window>())
        {
            Setters = { new Setter(TemplatedControl.FontFamilyProperty, AppFont) }
        });
    }
    internal static ThemeVariant ThemeFor(string theme) => theme switch
    {
        "light" => ThemeVariant.Light, "dark" => ThemeVariant.Dark, _ => ThemeVariant.Default
    };
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime app)
        {
            Node? node = null;
            try
            {
                var settings = new Settings();
                Settings.ResolvePath(settings.Inbox, "ReceivedFiles", "文件接收目录", directory: true, validate: true);
                var log = new ActivityLog(settings, echoToConsole: false, verbose: false, debug: false);
                node = new Node(settings);
                node.Notice += message => log.Write(2, message);
                node.Message += entry => log.Write(1, $"{entry.Peer.Proto} {entry.Direction} {entry.Peer.Ip} {entry.Kind}");
                RequestedThemeVariant = ThemeFor(settings.Value("ui", "theme", "system"));
                var window = new ChatWindow(node, "auto", log);
                app.MainWindow = window;
                Program.InstanceLock?.Listen(() => Dispatcher.UIThread.Post(window.Restore));
                Dispatcher.UIThread.Post(() =>
                {
                    try { window.ConfigureTray(app); }
                    catch (Exception ex) { log.Write(2, $"托盘初始化失败：{ex.Message}"); }
                }, DispatcherPriority.Background);
                app.Exit += (_, _) => node.Dispose();
            }
            catch (Exception e)
            {
                node?.Dispose();
                app.MainWindow = Dialogs.Message("传书plus 启动失败", e.Message);
                app.MainWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}

sealed partial class ChatWindow : Window
{
    readonly Node node;
    readonly ActivityLog? log;
    readonly ContactNames names = new();
    readonly string protocol;
    readonly ListBox contacts = new() { Background = Brushes.Transparent, BorderThickness = new(0) };
    readonly TextBox search = new() { PlaceholderText = "搜索联系人或输入 IP" };
    readonly TextBox draft = new() { PlaceholderText = "输入消息…", AcceptsReturn = true, MinHeight = 60, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock title = new() { FontSize = 22, FontWeight = FontWeight.SemiBold };
    readonly TextBlock details = new() { Foreground = Brushes.SlateGray };
    readonly TextBlock status = new() { Foreground = Brushes.SlateGray, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly StackPanel messages = new() { Spacing = 12, Margin = new(20) };
    readonly ScrollViewer scroll = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    Peer[] selected = [];
    string? direct;
    string listSignature = "";
    string chatSignature = "";
    Peer[][]? lastGroupsRef;
    long lastNamesVersion = -1;
    long lastUnreadVersion = -1;
    string lastSearchText = "";
    string? lastDirect;
    Peer[]? lastRenderedSelected;
    string? lastRenderedDirect;
    long lastRenderedHistoryVersion = -1;
    long lastRenderedNamesVersion = -1;
    readonly List<CancellationTokenSource> activeSends = [];
    (string Target, string? Text, string[] Paths)? failedSend;
    readonly Button retry = new() { Content = "重试", IsVisible = false };
    readonly Button cancelSend = new() { Content = "取消发送", IsVisible = false };
    readonly Button sendButton;
    readonly Button fileButton;
    readonly Button folderButton;
    static SolidColorBrush Color(string hex) => new(Avalonia.Media.Color.Parse(hex));
    static Button Button(string label, Action action)
    {
        var b = new Button { Content = label, CornerRadius = new(6) };
        b.Click += (_, _) => action();
        return b;
    }
    static void Place(Grid grid, Control control, int row, int col = 0) { Grid.SetRow(control, row); Grid.SetColumn(control, col); grid.Children.Add(control); }
    public ChatWindow(Node model, string protocol, ActivityLog? log = null)
    {
        node = model; this.protocol = protocol; this.log = log;
        closeToTray = node.Config.CloseAction == "tray";
        node.AddOfflineContacts(names.SavedContacts());
        Title = "传书plus"; Icon = Desktop.LoadAppIcon(); Width = 920; Height = 620; MinWidth = 690; MinHeight = 470;
        var root = new Grid { ColumnDefinitions = new("270,*"), Background = Brushes.Transparent };
        var side = new Grid { RowDefinitions = new("Auto,Auto,Auto,Auto,*,Auto"), Margin = new(16), RowSpacing = 10 };
        Place(side, new TextBlock { Text = "传书plus", FontSize = 27, FontWeight = FontWeight.Bold, Foreground = Color("#174D50") }, 0);
        Place(side, search, 1);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        actions.Children.Add(Button("刷新", () => node.Announce()));
        actions.Children.Add(Button("直连", Connect));
        var options = Button("菜单", () => { });
        options.Flyout = new MenuFlyout
        {
            Items =
            {
                Menu("新建分组…", () => CreateGroupDialog()),
                Menu("设置…", OpenSettings),
                Menu("打开接收目录", () => OpenPath(this, node.Config.Inbox)),
                Menu("搜索全部聊天记录…", () => ShowHistory(null, search.Text ?? "")),
                Menu("主题", () => Task.CompletedTask, children:
                    [Menu("跟随系统", () => ChangeTheme("system")), Menu("浅色", () => ChangeTheme("light")), Menu("深色", () => ChangeTheme("dark"))]),
                Menu("帮助", () => Dialogs.Message("传书plus 帮助", "单击联系人打开会话，右键查看更多操作。可自由新建/删除分组、点击分组折叠或展开、右键联系人加入或移出分组（默认位于「未分组」）。同一主机上发现不同协议客户端会分会话显示并标注协议，完整启用所有协议的传书plus 显示为「全协议」。拖入、Ctrl+V 粘贴或选择文件和文件夹加入待发送列表，Enter 发送草稿，Shift+Enter 换行。").ShowDialog(this)),
                Menu("关于", () => Dialogs.Message("关于传书plus", $"传书plus · 局域网多协议消息与高速文件传输（支持高速传输、传书 v1/v2、iptux、飞秋）\n\n{BuildInfo.Display}").ShowDialog(this)),
                Menu("退出", () => { RequestExit(); return Task.CompletedTask; })
            }
        };
        actions.Children.Add(Button("设置", async () =>
        {
            try { await OpenSettings(); }
            catch (Exception e) { await Dialogs.Message("无法打开设置", e.Message).ShowDialog(this); }
        }));
        actions.Children.Add(options);
        Place(side, actions, 2);
        var groupBar = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6 };
        Place(groupBar, new TextBlock { Text = "联系人分组", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = Brushes.SlateGray }, 0, 0);
        var addGroupButton = Button("+ 新建分组", async () => await CreateGroupDialog());
        addGroupButton.FontSize = 12;
        addGroupButton.Padding = new(8, 3);
        Place(groupBar, addGroupButton, 0, 1);
        Place(side, groupBar, 3);
        Place(side, contacts, 4);
        Place(side, Button(node.Config.Name + "  ·  本机信息", async () =>
        {
            var addresses = string.Join(", ", Settings.Interfaces().Select(i => i.Address));
            var protos = string.Join("\n", node.Protocols.Where(p => p.IsEnabled).Select(p => $"{p.DisplayName}  {p.EndpointSummary()}"));
            await Dialogs.Message("本机信息", $"{BuildInfo.Display}\n昵称  {node.Config.Name}\n默认协议  {ProtocolDisplay.Label(node.Config.DefaultProtocol)}\n地址  {addresses}\n{protos}\n接收目录  {node.Config.Inbox}").ShowDialog(this);
        }), 5);
        Place(root, new Border { Child = side }, 0);
        var main = new Grid { RowDefinitions = new("Auto,*,Auto,Auto"), RowSpacing = 8, Margin = new(18), Background = Brushes.Transparent };
        var heading = new StackPanel { Spacing = 4 }; heading.Children.Add(title); heading.Children.Add(details); Place(main, heading, 0);
        scroll.Content = messages;
        Place(main, new Border { CornerRadius = new(10), Child = scroll }, 1);
        ConfigureComposer(main);
        var bottom = new Grid { ColumnDefinitions = new("Auto,Auto,Auto,Auto,*,Auto"), ColumnSpacing = 6 };
        fileButton = Button("文件", () => Pick(false));
        folderButton = Button("文件夹", () => Pick(true));
        Place(bottom, fileButton, 0);
        Place(bottom, folderButton, 0, 1);
        Place(bottom, Button("记录", async () => await ShowHistory(selected.Length == 0 ? null : selected)), 0, 2);
        var images = new Button { Content = "截图" };
        images.Flyout = new MenuFlyout
        {
            Items =
            {
                Menu("开始截图", CaptureScreenshot),
                Menu("发送剪贴板图片", SendClipboardImage)
            }
        };
        Place(bottom, images, 0, 3);
        var progress = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 5 };
        Place(progress, status, 0);
        Place(progress, retry, 0, 1);
        Place(progress, cancelSend, 0, 2);
        Place(bottom, progress, 0, 4);
        retry.Click += async (_, _) => { if (failedSend is { } failed) await Send(failed.Target, failed.Text, failed.Paths); };
        cancelSend.Click += (_, _) => { foreach (var cts in activeSends.ToArray()) cts.Cancel(); };
        sendButton = Button("发送", () => SendDraft());
        sendButton.Background = Color("#176965");
        sendButton.Foreground = Brushes.White;
        Place(bottom, sendButton, 0, 5);
        Place(main, bottom, 3); Place(root, main, 0, 1); Content = root;
        search.TextChanged += (_, _) => Refresh();
        search.KeyDown += (_, e) => { if (e.Key == Key.Enter) Connect(); };
        // TextBox handles Enter itself when AcceptsReturn is enabled. Intercept the send shortcut on the way in.
        draft.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
            if (e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                SendDraft();
            }
            else if (e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Alt)
            {
                e.Handled = true;
                draft.SelectedText = Environment.NewLine;
            }
        }, RoutingStrategies.Tunnel);
        KeyDown += async (_, e) =>
        {
            if (e.Key != Key.T || e.KeyModifiers != KeyModifiers.Alt) return;
            e.Handled = true;
            try { await CaptureScreenshot(); }
            catch (Exception ex) { await Dialogs.Message("无法截图", ex.Message).ShowDialog(this); }
        };
        contacts.SelectionChanged += (_, _) => { if (contacts.SelectedItem is ListBoxItem { Tag: Peer[] group }) { selected = group; direct = null; ReadSelected(); Render(); } };
        timer.Tick += (_, _) => Refresh();
        node.Notice += OnNotice;
        node.Message += OnMessage;
        Activated += (_, _) => ReadSelected();
        bool openedOnce = false;
        Opened += async (_, _) =>
        {
            if (openedOnce)
            {
                Refresh();
                ReadSelected();
                return;
            }
            openedOnce = true;
            try { node.Start(); Refresh(); timer.Start(); }
            catch (Exception ex) { await Dialogs.Message("传书plus 启动失败", ex.Message).ShowDialog(this); RequestExit(); }
        };
        Closing += (_, e) =>
        {
            if (allowClose || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
                return;
            if (closeToTray)
            {
                e.Cancel = true;
                HideToTray();
            }
        };
        Closed += (_, _) => { foreach (var cts in activeSends.ToArray()) cts.Cancel(); timer.Stop(); node.Notice -= OnNotice; node.Message -= OnMessage; };
        Render();
    }
    void OnNotice(string text) => Dispatcher.UIThread.Post(() => status.Text = text);
    void Connect()
    {
        var value = search.Text?.Trim();
        if (string.IsNullOrEmpty(value) || !System.Net.IPEndPoint.TryParse(value, out _)) { status.Text = "请输入 IPv4 或 IP:端口"; return; }
        selected = []; contacts.SelectedIndex = -1; direct = value; Render(); draft.Focus();
    }
    async Task CreateGroupDialog(Peer[]? moveContact = null)
    {
        var name = await Dialogs.Prompt(this, "新建分组", "请输入分组名称：", "例如：研发部、项目组");
        if (string.IsNullOrWhiteSpace(name)) return;
        if (string.Equals(name, ContactNames.Ungrouped, StringComparison.OrdinalIgnoreCase))
        {
            status.Text = $"分组名不能为「{ContactNames.Ungrouped}」";
            return;
        }
        bool created = names.CreateGroup(name);
        if (moveContact != null)
        {
            names.SetGroup(moveContact, name);
            status.Text = $"已将 {DisplayName(moveContact)} 移入分组「{name}」";
        }
        else if (created)
        {
            status.Text = $"已创建分组「{name}」";
        }
        else
        {
            status.Text = $"分组「{name}」已存在";
        }
        Refresh();
    }

    async Task DeleteGroupDialog(string groupName)
    {
        if (string.Equals(groupName, ContactNames.Ungrouped, StringComparison.OrdinalIgnoreCase)) return;
        if (!await Dialogs.Message("删除分组", $"删除分组「{groupName}」？该分组下的联系人将自动移回「{ContactNames.Ungrouped}」。", true).ShowDialog<bool>(this))
            return;
        if (names.DeleteGroup(groupName))
        {
            status.Text = $"已删除分组「{groupName}」";
            Refresh();
        }
    }

    void Refresh()
    {
        var currentGroups = node.Groups();
        var query = search.Text ?? "";
        if (ReferenceEquals(currentGroups, lastGroupsRef) &&
            lastNamesVersion == names.Version &&
            lastUnreadVersion == unreadVersion &&
            lastSearchText == query &&
            lastDirect == direct)
        {
            Render();
            return;
        }
        lastGroupsRef = currentGroups;
        lastNamesVersion = names.Version;
        lastUnreadVersion = unreadVersion;
        lastSearchText = query;
        lastDirect = direct;

        var enabledProtos = node.EnabledProtocolIds;
        var visibleAll = currentGroups.Where(g => !names.Hidden(g) || g.Any(node.Online)).ToArray();

        bool searching = !string.IsNullOrWhiteSpace(query);
        var matched = visibleAll
            .Where(g =>
                !searching ||
                g.Any(p => (p.Name + " " + p.Ip + " " + p.ProtoLabel + " " + ProtocolDisplay.ShortSummary(g, enabledProtos)).Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                names.Nickname(g).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                names.GroupOf(g).Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(names.Pinned)
            .ToArray();

        var customGroups = names.Groups();
        var orderedGroupNames = new List<string>(customGroups.Count + 1);
        orderedGroupNames.AddRange(customGroups);
        orderedGroupNames.Add(ContactNames.Ungrouped);

        var buckets = orderedGroupNames.Select(groupName =>
        {
            var members = matched.Where(g => string.Equals(names.GroupOf(g), groupName, StringComparison.OrdinalIgnoreCase)).ToArray();
            bool collapsed = !searching && names.IsCollapsed(groupName);
            int onlineCount = members.Count(g => g.Any(node.Online));
            int unreadCount = members.Sum(Unread);
            return (Name: groupName, Members: members, Collapsed: collapsed, OnlineCount: onlineCount, UnreadCount: unreadCount);
        })
        .Where(b => !searching ? (b.Name != ContactNames.Ungrouped || b.Members.Length > 0 || customGroups.Count == 0) : b.Members.Length > 0)
        .ToArray();

        var sigBuilder = new System.Text.StringBuilder();
        foreach (var b in buckets)
        {
            sigBuilder.Append("G:").Append(b.Name).Append('|').Append(b.Collapsed).Append('|').Append(b.OnlineCount).Append('/').Append(b.Members.Length).Append('|').Append(b.UnreadCount).Append('\n');
            if (!b.Collapsed)
            {
                foreach (var g in b.Members)
                    sigBuilder.Append("C:").Append(Unread(g)).Append(' ').Append(names.Pinned(g)).Append(' ').Append(DisplayName(g)).Append(' ').Append(g[0].Name).Append(' ').Append(g[0].Ip).Append(' ').Append(node.Online(g[0])).Append(' ').Append(ProtocolDisplay.Summary(g, enabledProtos)).Append(' ').Append(string.Join('/', g.Select(p => p.Proto + ":" + p.Key))).Append('\n');
            }
        }
        var signature = sigBuilder.ToString();
        if (signature != listSignature)
        {
            listSignature = signature;
            var old = selected;
            var items = new List<ListBoxItem>();
            foreach (var b in buckets)
            {
                items.Add(GroupHeaderItem(b.Name, b.Collapsed, b.OnlineCount, b.Members.Length, b.UnreadCount));
                if (!b.Collapsed)
                {
                    foreach (var g in b.Members)
                        items.Add(ContactItem(g));
                }
            }
            contacts.ItemsSource = items;
            if (matched.Length == 0 && direct == null) selected = [];
            int i = items.FindIndex(it => it.Tag is Peer[] g && g.Any(p => old.Any(o => o.Key == p.Key && o.Proto == p.Proto)));
            if (direct == null)
            {
                if (i >= 0)
                {
                    selected = (Peer[])items[i].Tag!;
                    contacts.SelectedIndex = i;
                }
                else if (old.Length == 0)
                {
                    int firstContact = items.FindIndex(it => it.Tag is Peer[]);
                    if (firstContact >= 0)
                    {
                        selected = (Peer[])items[firstContact].Tag!;
                        contacts.SelectedIndex = firstContact;
                    }
                }
                else
                {
                    // Keep active chat open even if its group was collapsed
                    var refreshed = matched.FirstOrDefault(g => g.Any(p => old.Any(o => o.Key == p.Key && o.Proto == p.Proto)));
                    if (refreshed != null) selected = refreshed;
                    contacts.SelectedIndex = -1;
                }
            }
        }
        if (direct != null)
        {
            var directIp = direct.Split(':')[0];
            var matching = matched.Where(g => g.Any(p => p.Ip == directIp)).ToArray();
            var known = matching.FirstOrDefault(g => g.Any(p => p.Proto.Equals(node.Config.DefaultProtocol, StringComparison.OrdinalIgnoreCase)))
                ?? matching.FirstOrDefault();
            if (known != null) selected = known;
        }
        Render();
    }

    ListBoxItem GroupHeaderItem(string groupName, bool collapsed, int onlineCount, int totalCount, int unreadCount)
    {
        bool isUngrouped = string.Equals(groupName, ContactNames.Ungrouped, StringComparison.OrdinalIgnoreCase);
        var menuItems = new List<MenuItem>
        {
            Menu(collapsed ? "展开分组" : "折叠分组", () => { names.ToggleCollapsed(groupName); Refresh(); return Task.CompletedTask; }),
            Menu("新建分组…", () => CreateGroupDialog())
        };
        if (!isUngrouped)
            menuItems.Add(Menu("删除分组…", () => DeleteGroupDialog(groupName)));

        var headerGrid = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto"), ColumnSpacing = 6 };
        Place(headerGrid, new TextBlock
        {
            Text = collapsed ? "▸" : "▾",
            FontSize = 12,
            Foreground = Brushes.SlateGray,
            VerticalAlignment = VerticalAlignment.Center
        }, 0, 0);
        Place(headerGrid, new TextBlock
        {
            Text = groupName,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        }, 0, 1);
        Place(headerGrid, new TextBlock
        {
            Text = $"{onlineCount}/{totalCount}",
            FontSize = 11,
            Foreground = Brushes.SlateGray,
            VerticalAlignment = VerticalAlignment.Center
        }, 0, 2);
        if (collapsed && unreadCount > 0)
        {
            Place(headerGrid, new Border
            {
                Background = Color("#E53935"),
                CornerRadius = new(9),
                MinWidth = 18,
                Height = 18,
                Padding = new(5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = unreadCount > 99 ? "99+" : unreadCount.ToString(),
                    FontSize = 10,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }, 0, 3);
        }

        var toggleButton = new Button
        {
            Content = headerGrid,
            Background = Brushes.Transparent,
            BorderThickness = new(0),
            Padding = new(4, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Cursor = new Cursor(StandardCursorType.Hand),
            ContextMenu = new ContextMenu { ItemsSource = menuItems }
        };
        toggleButton.Click += (_, _) =>
        {
            names.ToggleCollapsed(groupName);
            Refresh();
        };

        return new ListBoxItem
        {
            Tag = groupName,
            Padding = new(2, 2),
            Focusable = false,
            Content = toggleButton
        };
    }

    string DisplayName(Peer[] group)
    {
        var nickname = names.Nickname(group);
        return nickname.Length == 0 ? group[0].Name : nickname;
    }

    ListBoxItem ContactItem(Peer[] group)
    {
        var peer = group[0];
        var enabledProtos = node.EnabledProtocolIds;
        var protoSummary = ProtocolDisplay.Summary(group, enabledProtos);
        var shortProto = ProtocolDisplay.ShortSummary(group, enabledProtos);
        int unreadCount = Unread(group);
        string currentGroup = names.GroupOf(group);
        async Task Rename()
        {
            var members = node.Groups().FirstOrDefault(g => g.Any(p => p.Proto == peer.Proto && p.Key == peer.Key)) ?? group;
            var nickname = await Dialogs.Prompt(this, "设置联系人昵称",
                $"{peer.Name}  ·  {peer.Ip}  ·  {protoSummary}",
                watermark: "留空恢复对方名称",
                initial: names.Nickname(members),
                allowEmpty: true,
                maxLength: 128);
            if (nickname != null)
            {
                names.Save(members, nickname);
                Refresh();
            }
        }

        var groupMenuItems = new List<MenuItem>();
        foreach (var gName in names.Groups())
        {
            var targetGroupName = gName;
            bool isCurrent = string.Equals(currentGroup, targetGroupName, StringComparison.OrdinalIgnoreCase);
            groupMenuItems.Add(Menu((isCurrent ? "✓ " : "") + targetGroupName, () =>
            {
                names.SetGroup(group, targetGroupName);
                status.Text = $"已将 {DisplayName(group)} 移入分组「{targetGroupName}」";
                Refresh();
                return Task.CompletedTask;
            }));
        }
        if (!string.Equals(currentGroup, ContactNames.Ungrouped, StringComparison.OrdinalIgnoreCase))
        {
            groupMenuItems.Add(Menu($"移出分组（移至{ContactNames.Ungrouped}）", () =>
            {
                names.SetGroup(group, null);
                status.Text = $"已将 {DisplayName(group)} 移回「{ContactNames.Ungrouped}」";
                Refresh();
                return Task.CompletedTask;
            }));
        }
        groupMenuItems.Add(Menu("新建分组并移入…", () => CreateGroupDialog(group)));

        var menu = new ContextMenu
        {
            Items =
            {
                Menu("开始聊天", () => { Select(group); return Task.CompletedTask; }),
                Menu(names.Pinned(group) ? "取消置顶" : "置顶", () =>
                {
                    names.Pin(group, !names.Pinned(group));
                    Refresh();
                    return Task.CompletedTask;
                }),
                Menu("移动到分组", () => Task.CompletedTask, children: groupMenuItems.ToArray()),
                Menu("设置昵称…", Rename),
                Menu("查看资料", () => Dialogs.Message("联系人资料",
                    $"名称  {peer.Name}\n昵称  {names.Nickname(group)}\n分组  {currentGroup}\n地址  {peer.Ip}\n主机  {peer.Host}\n平台  {peer.Platform}\n协议  {protoSummary}").ShowDialog(this)),
                Menu("查看聊天记录", () => ShowHistory(group)),
                Menu("删除联系人…", () => DeleteContact(group))
            }
        };
        var headerRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6 };
        Place(headerRow, new TextBlock
        {
            Text = (names.Pinned(group) ? "↑  " : "") + DisplayName(group),
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        }, 0, 0);
        Place(headerRow, new Border
        {
            Background = Color("#1F176965"),
            CornerRadius = new(4),
            Padding = new(5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = shortProto,
                FontSize = 11,
                Foreground = Color("#176965")
            }
        }, 0, 1);

        var infoStack = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                headerRow,
                new TextBlock { Text = (node.Online(peer) ? "在线" : "离线") + "   " + peer.Ip, FontSize = 12, Foreground = Brushes.SlateGray }
            }
        };

        Control content = infoStack;
        if (unreadCount > 0)
        {
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
            Place(row, infoStack, 0, 0);
            Place(row, new Border
            {
                Background = Color("#E53935"),
                CornerRadius = new(10),
                MinWidth = 20,
                Height = 20,
                Padding = new(6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = unreadCount > 99 ? "99+" : unreadCount.ToString(),
                    FontSize = 11,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }, 0, 1);
            content = row;
        }

        var item = new ListBoxItem
        {
            Tag = group,
            ContextMenu = menu,
            Content = content
        };
        item.DoubleTapped += (_, e) => { e.Handled = true; Select(group); };
        return item;
    }
    void Render()
    {
        long historyVersion = node.History.Version;
        long namesVersion = names.Version;
        if (ReferenceEquals(selected, lastRenderedSelected) &&
            direct == lastRenderedDirect &&
            historyVersion == lastRenderedHistoryVersion &&
            namesVersion == lastRenderedNamesVersion)
            return;
        lastRenderedSelected = selected;
        lastRenderedDirect = direct;
        lastRenderedHistoryVersion = historyVersion;
        lastRenderedNamesVersion = namesVersion;

        var p = selected.FirstOrDefault();
        title.Text = p == null ? direct ?? "选择联系人" : DisplayName(selected);
        details.Text = p != null
            ? string.Join("   ·   ", new[] { p.Ip, p.Platform, ProtocolDisplay.Summary(selected, node.EnabledProtocolIds) }.Where(s => !string.IsNullOrWhiteSpace(s)))
            : direct == null ? "从左侧联系人开始会话" : $"直连会话   ·   默认协议 {ProtocolDisplay.Label(node.Config.DefaultProtocol)}";
        var rows = selected.Length == 0 ? [] : node.History.Read(200, members: selected);
        var signature = string.Join("\n", rows.Select(e => e.Id + e.Display + names.Nickname(selected)));
        if (chatSignature == signature) return;
        chatSignature = signature;
        messages.Children.Clear();
        foreach (var e in rows.AsEnumerable().Reverse())
        {
            bool own = e.Direction == "out";
            var bubble = new StackPanel { Spacing = 3, HorizontalAlignment = own ? HorizontalAlignment.Right : HorizontalAlignment.Left };
            bubble.Children.Add(new TextBlock { Text = $"{(own ? "我" : names.Nickname(selected) is { Length: > 0 } nickname ? nickname : e.Peer.Name)}  {DateTimeOffset.FromUnixTimeSeconds((long)e.Time).LocalDateTime:MM-dd HH:mm}", FontSize = 11, Foreground = Brushes.SlateGray });
            var content = new SelectableTextBlock
            {
                Text = e.Kind == "file" ? "文件  " + Path.GetFileName(e.Path) : e.Body,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = Math.Max(200, Bounds.Width - 380)
            };
            var card = new Border
            {
                Background = own ? Brushes.Teal : Brushes.DimGray,
                Padding = new(12, 8), CornerRadius = new(8),
                Child = content, ContextMenu = MessageMenu(this, e)
            };
            content.Foreground = Brushes.White;
            if (e.Kind == "file" || HistoryWindow.Links(e.Body).Any())
            {
                content.Cursor = new Cursor(StandardCursorType.Hand);
                content.Tapped += async (_, args) => { args.Handled = true; await OpenEntry(this, e); };
            }
            bubble.Children.Add(card);
            messages.Children.Add(bubble);
        }
        Dispatcher.UIThread.Post(scroll.ScrollToEnd, DispatcherPriority.Background);
    }
    async void Pick(bool folder)
    {
        try
        {
            IReadOnlyList<IStorageItem> files = folder ? await StorageProvider.OpenFolderPickerAsync(new() { AllowMultiple = true }) : await StorageProvider.OpenFilePickerAsync(new() { AllowMultiple = true });
            if (files.Count > 0) QueueAttachments(files);
        }
        catch (Exception ex) { status.Text = ex.Message; }
    }
    async void SendDraft()
    {
        string? text = string.IsNullOrWhiteSpace(draft.Text) ? null : draft.Text;
        if (text == null && pendingAttachments.Count == 0) return;
        if (Target is not { } target) { status.Text = "请先选择联系人"; return; }

        // Clear draft and attachment list synchronously before awaiting so rapid double-clicks
        // cannot send the same files or text twice, while keeping the composer usable during transfers.
        var paths = pendingAttachments.ToArray();
        var targetGroup = direct == null && selected.Length > 0 && selected.Any(p => p.Key == target) ? selected : null;
        draft.Text = "";
        pendingAttachments.Clear();
        RenderAttachments();

        await Send(target, text, paths, offerRetry: true, targetGroup: targetGroup);
    }

    async Task<bool> Send(string target, string? text, string[] paths, bool offerRetry = true, Peer[]? targetGroup = null)
    {
        using var cancellation = new CancellationTokenSource();
        activeSends.Add(cancellation);
        cancelSend.IsVisible = true;
        retry.IsVisible = false;
        status.Text = activeSends.Count > 1 ? $"正在发送（{activeSends.Count}）…" : "正在发送…";
        try
        {
            var group = targetGroup ?? (direct == null && selected.Length > 0 && selected.Any(p => p.Key == target) ? selected : null);
            if (group != null)
                await node.SendToGroupAsync(group, protocol, text, paths, cancellation.Token);
            else
                await node.Send(target, protocol, text, paths, cancellation.Token);
            failedSend = null;
            if (activeSends.Count <= 1) status.Text = "已发送";
            Refresh();
            return true;
        }
        catch (Exception e)
        {
            failedSend = offerRetry ? (target, text, paths) : null;
            retry.IsVisible = offerRetry;
            status.Text = cancellation.IsCancellationRequested ? "已取消发送" : e.Message;
            return false;
        }
        finally
        {
            activeSends.Remove(cancellation);
            cancelSend.IsVisible = activeSends.Count > 0;
            if (activeSends.Count > 0)
                status.Text = activeSends.Count > 1 ? $"正在发送（{activeSends.Count}）…" : "正在发送…";
        }
    }
}
