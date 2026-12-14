using System.Text;
using OpenTail.TUI.Core;
using OpenTail.TUI.Runtime;

namespace Chuanshu;

static class Terminal
{
    static string[] Paths(string input)
    {
        input = input.Trim();
        if (Path.Exists(input.Trim('"', '\''))) return [input.Trim('"', '\'')];
        var result = new List<string>();
        var token = new StringBuilder();
        char quote = '\0';
        foreach (char c in input)
        {
            if (c == quote) { quote = '\0'; continue; }
            if (quote == '\0' && c is '"' or '\'') { quote = c; continue; }
            if (quote == '\0' && char.IsWhiteSpace(c))
            {
                if (token.Length > 0) { result.Add(token.ToString().TrimStart('@')); token.Clear(); }
            }
            else token.Append(c);
        }
        if (token.Length > 0) result.Add(token.ToString().TrimStart('@'));
        return result.ToArray();
    }
    public static void Chat(Node node, string protocol, CancellationToken ct)
    {
        string target = "";
        Console.WriteLine("/peers  /to 好友  /msg 文本  /file 路径  /dir 路径  /proto auto|fast|v1|v2|iptux|feiq  /recv  /quit");
        while (!ct.IsCancellationRequested && Console.ReadLine() is { } line)
        {
            var parts = line.Split(' ', 2); var arg = parts.ElementAtOrDefault(1) ?? "";
            try
            {
                switch (parts[0])
                {
                    case "/quit": return;
                    case "/help": Console.WriteLine("/peers /to /msg /file /dir /proto /recv /quit"); break;
                    case "/peers": int i = 0; foreach (var g in node.Groups()) Console.WriteLine($"{++i}  {g[0].Name}  {g[0].Ip}  [{ProtocolDisplay.Summary(g)}]"); break;
                    case "/to": target = arg; break;
                    case "/recv": Console.WriteLine(node.Config.Inbox); break;
                    case "/proto": if (arg is not ("auto" or "fast" or "v1" or "v2" or "iptux" or "feiq")) throw new ArgumentException("协议无效"); protocol = arg; break;
                    default:
                        if (target == "") throw new ArgumentException("请先用 /to 选择好友");
                        bool file = parts[0] is "/file" or "/dir";
                        node.Send(target, protocol, file ? null : parts[0] == "/msg" ? arg : line, file ? Paths(arg) : [], ct).GetAwaiter().GetResult();
                        break;
                }
            }
            catch (Exception e) { Console.Error.WriteLine(e.Message); }
        }
    }
    public static void Run(Node node, string protocol, CancellationToken ct)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            throw new IOException("tui 需要交互终端，可使用 chat");
        using var output = WindowsTerminalOutput.Attach();
        using var model = new ChatModel(node, protocol, ct);
        new TuiApp(model).RunAsync(ct).GetAwaiter().GetResult();
    }

    sealed class ChatModel(Node node, string protocol, CancellationToken ct) : IModel, IDisposable
    {
        readonly StringBuilder input = new();
        // Some terminal hosts supply drag or paste as a burst of key records.
        readonly StringBuilder typed = new();
        long lastTyped;
        int index, offset, height = 18;
        string status = "", folder = Environment.CurrentDirectory;
        Task? sending;
        string[]? files;
        int cursor;
        readonly HashSet<string> marked = new();
        readonly System.Collections.Concurrent.ConcurrentDictionary<(string Proto, string Key), int> unread = new();
        readonly CancellationTokenSource quit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Peer[][] groups = [];
        int groupFilterIndex;
        string SelectedGroupFilter => ProtocolDisplay.TerminalGroupOptions[groupFilterIndex];
        Peer[]? Current => groups.ElementAtOrDefault(index);

        public Cmd? Init()
        {
            node.Message += OnIncomingMessage;
            Refresh();
            return Tick();
        }

        void OnIncomingMessage(Entry entry)
        {
            if (entry.Direction != "in") return;
            var current = Current;
            if (current != null && current.Any(p => p.Proto == entry.Peer.Proto && p.Key == entry.Peer.Key))
                return;
            unread.AddOrUpdate((entry.Peer.Proto, entry.Peer.Key), 1, (_, c) => c + 1);
        }

        int UnreadCount(Peer[] group) =>
            group.Select(p => (p.Proto, p.Key)).Distinct().Sum(k => unread.GetValueOrDefault(k));

        void ClearCurrentUnread()
        {
            if (Current is not { } group) return;
            foreach (var p in group) unread.TryRemove((p.Proto, p.Key), out _);
        }

        static Cmd Tick() => Cmds.Tick(TimeSpan.FromMilliseconds(100), time => new TickMsg(time));

        void AppendInput(string text, bool keyBurst = false)
        {
            if (AttachmentInput.TryFormat(text, out var paths))
                AppendAttachments(paths);
            else if (keyBurst && TrySplitDrop(text, out var prefix, out paths))
            {
                input.Append(prefix);
                AppendAttachments(paths);
            }
            else input.Append(text.Replace('\r', ' ').Replace('\n', ' '));
        }

        void AppendAttachments(string paths)
        {
            if (input.Length > 0 && !char.IsWhiteSpace(input[^1])) input.Append(' ');
            input.Append(paths);
            status = "已加入附件，按 Enter 发送";
        }

        static bool TrySplitDrop(string text, out string prefix, out string paths)
        {
            for (int i = 1; i < text.Length; i++)
            {
                if (!char.IsWhiteSpace(text[i - 1]) || char.IsWhiteSpace(text[i])) continue;
                if (AttachmentInput.TryFormat(text[i..], out paths))
                {
                    prefix = text[..i];
                    return true;
                }
            }
            prefix = paths = "";
            return false;
        }

        void FlushInput()
        {
            if (typed.Length == 0) return;
            var text = typed.ToString();
            typed.Clear();
            AppendInput(text, keyBurst: true);
        }

        void Refresh()
        {
            var current = Current?.FirstOrDefault();
            var enabled = node.EnabledProtocolIds;
            groups = node.Groups()
                .Where(g => ProtocolDisplay.MatchesTerminalGroup(g, SelectedGroupFilter, enabled))
                .ToArray();
            if (current != null)
            {
                int match = Array.FindIndex(groups, group => group.Any(p => p.Proto == current.Proto && p.Key == current.Key));
                if (match >= 0) index = match;
            }
            index = Math.Clamp(index, 0, Math.Max(0, groups.Length - 1));
            ClearCurrentUnread();
            if (sending is { IsCompleted: true })
            {
                status = sending.IsCanceled ? "发送已取消" : sending.Exception?.GetBaseException().Message ?? "已发送";
                sending = null;
            }
        }
        void Load(string path)
        {
            var contents = path == "" ? DriveInfo.GetDrives().Select(d => d.Name).ToArray() : Directory.GetFileSystemEntries(path).OrderByDescending(Directory.Exists).ThenBy(Path.GetFileName).Prepend("..").ToArray();
            files = contents; folder = path; cursor = 0;
        }
        bool Send(Peer[]? g, string? text, string[] paths)
        {
            if (g == null) { status = "请先选择联系人"; return false; }
            if (sending is { IsCompleted: false }) { status = "正在发送"; return false; }
            var missing = paths.FirstOrDefault(path => !Path.Exists(Settings.Expand(path)));
            if (missing != null) { status = $"路径不存在：{missing}"; return false; }
            status = "正在发送…";
            sending = node.SendToGroupAsync(g, protocol, text, paths, quit.Token);
            return true;
        }
        public void View(Rect area, CellBuffer buffer)
        {
            // Keep the last column free so console hosts cannot wrap while a frame is being drawn.
            int width = area.Width - 1;
            if (width < 36 || area.Height < 7)
            {
                buffer.SetText(area.X, area.Y, "请放大终端窗口", default, width);
                return;
            }

            int leftWidth = Math.Min(38, Math.Max(16, width / 3));
            int chatX = area.X + leftWidth + 2;
            int chatWidth = width - leftWidth - 2;
            int bodyHeight = area.Height - 3;
            int visible = bodyHeight - 1;
            var muted = new Style(Foreground: Color.Gray);
            var bold = new Style(Bold: true);
            var active = new Style(Foreground: Color.Cyan, Bold: true);

            var enabled = node.EnabledProtocolIds;
            var activeProto = protocol == "auto" ? node.Config.DefaultProtocol : protocol;
            var summary = $"我: {node.Config.Name}  默认: {ProtocolDisplay.ShortLabel(activeProto)}  在线 {groups.Count(group => node.Online(group[0]))}";
            int summaryWidth = Math.Min(TextWidth.MeasureText(summary), width - 12);
            buffer.SetText(area.X, area.Y, " 传书plus", bold, 11);
            buffer.SetText(area.X + width - summaryWidth, area.Y, summary, muted, summaryWidth);
            buffer.SetText(area.X, area.Y + 1, $" 好友 [{SelectedGroupFilter}] ({groups.Length})", bold, leftWidth);
            for (int row = 1; row <= bodyHeight; row++)
                buffer.SetText(area.X + leftWidth, area.Y + row, "│", muted, 1);

            var unreadStyle = new Style(Foreground: Color.Red, Bold: true);
            int first = Math.Max(0, index - visible + 1);
            for (int i = first; i < Math.Min(groups.Length, first + visible); i++)
            {
                var peer = groups[i][0];
                bool selected = i == index;
                var protoTag = ProtocolDisplay.ShortSummary(groups[i], enabled);
                int unreadNum = UnreadCount(groups[i]);
                string badge = unreadNum > 0 ? $" {unreadNum}" : "";
                int badgeWidth = badge.Length > 0 ? TextWidth.MeasureText(badge) : 0;
                int labelWidth = Math.Max(1, leftWidth - badgeWidth);
                buffer.SetText(area.X, area.Y + 2 + i - first,
                    $" {(selected ? "›" : " ")} {peer.Name} [{protoTag}] {peer.Ip}",
                    selected ? active : node.Online(peer) ? default : muted, labelWidth);
                if (badgeWidth > 0)
                    buffer.SetText(area.X + leftWidth - badgeWidth, area.Y + 2 + i - first, badge, unreadStyle, badgeWidth);
            }

            var title = Current is { } group
                ? $"{group[0].Name}  {group[0].Ip}  [{ProtocolDisplay.Summary(group, enabled)}]  {(node.Online(group[0]) ? "在线" : "离线")}"
                : "请选择好友";
            if (files != null)
            {
                buffer.SetText(chatX, area.Y + 1, "选择附件  " + folder, bold, chatWidth);
                int start = Math.Max(0, cursor - visible + 1);
                for (int i = start; i < Math.Min(files.Length, start + visible); i++)
                {
                    string path = files[i];
                    string label = Path.GetFileName(path);
                    buffer.SetText(chatX, area.Y + 2 + i - start,
                        $"{(i == cursor ? "›" : " ")} {(marked.Contains(path) ? "[✓]" : "[ ]")} {(label.Length > 0 ? label : path)}",
                        i == cursor ? active : default, chatWidth);
                }
            }
            else
            {
                var lines = ChatLines(chatWidth);
                int visibleOffset = Math.Min(offset, Math.Max(0, lines.Count - visible));
                if (visibleOffset > 0) title += $"  ↑{visibleOffset} 行";
                buffer.SetText(chatX, area.Y + 1, title, bold, chatWidth);
                int end = lines.Count - visibleOffset;
                int start = Math.Max(0, end - visible);
                for (int i = start; i < end; i++)
                    buffer.SetText(chatX, area.Y + 2 + i - start, lines[i], default, chatWidth);
            }

            var draft = input.ToString() + typed.ToString();
            string prompt = AttachmentInput.Marker(draft) >= 0 ? " 发送文件: " : " 输入: ";
            int promptWidth = TextWidth.MeasureText(prompt);
            int inputWidth = width - promptWidth;
            while (TextWidth.MeasureText(draft) > inputWidth && draft.Length > 0)
                draft = draft[System.Globalization.StringInfo.GetNextTextElementLength(draft)..];
            buffer.SetText(area.X, area.Y + area.Height - 2, prompt, new Style(Foreground: Color.Yellow), promptWidth);
            buffer.SetText(area.X + promptWidth, area.Y + area.Height - 2, draft, default, inputWidth);
            string hints = files != null
                ? " ↑↓选择  Enter打开  Space标记  Ctrl+S发送  Esc返回"
                : " ↑↓选人  Enter发送  @路径  Ctrl+F附件  Ctrl+G分组  Ctrl+P/N翻页  Ctrl+X退出";
            buffer.SetText(area.X, area.Y + area.Height - 1, status.Length == 0 ? hints : " " + status, muted, width);
        }

        List<string> ChatLines(int width)
        {
            var rows = Current is { } group ? node.History.Read(200, members: group) : [];
            var lines = new List<string>();
            var budget = new TextBudget(width, 1);
            DateTime lastDay = default;
            foreach (var row in rows.AsEnumerable().Reverse())
            {
                var day = DateTimeOffset.FromUnixTimeSeconds((long)row.Time).LocalDateTime.Date;
                if (day != lastDay)
                {
                    lines.Add(day.ToString("──── yyyy年MM月dd日 ────"));
                    lastDay = day;
                }
                lines.AddRange(budget.WrapWordsToWidth(row.Display));
            }
            return lines;
        }

        public (IModel Model, Cmd? Cmd) Update(IMsg msg)
        {
            if (msg is TickMsg)
            {
                if (typed.Length > 0 && Environment.TickCount64 - lastTyped >= 180) FlushInput();
                Refresh();
                return (this, Tick());
            }
            if (msg is ResizeMsg size) height = Math.Max(1, size.Height - 4);
            if (msg is PasteMsg paste && files == null)
            {
                FlushInput();
                AppendInput(paste.Text);
            }
            if (msg is MouseMsg mouse && node.Config.Flag("ui", "mouse_wheel"))
            {
                int wheel = mouse.Button == MouseButton.ScrollUp ? 3 : mouse.Button == MouseButton.ScrollDown ? -3 : 0;
                if (files != null) cursor = Math.Clamp(cursor - wheel, 0, Math.Max(0, files.Length - 1));
                else offset = Math.Clamp(offset + wheel, 0, 200);
            }
            if (msg is not KeyMsg key) return (this, null);
            if (key.Key == ConsoleKey.F10 || key.Control && key.Key is ConsoleKey.X or ConsoleKey.Q or ConsoleKey.C)
                return (this, Cmds.Quit());
            if (files == null && !char.IsControl(key.Char))
            {
                typed.Append(key.Char);
                lastTyped = Environment.TickCount64;
                return (this, null);
            }
            FlushInput();
            var current = Current;
            int h = height;
            try
            {
                if (files != null)
                {
                    string? choice = files.ElementAtOrDefault(cursor);
                    switch (key.Key)
                    {
                        case ConsoleKey.Escape: files = null; break;
                        case ConsoleKey.UpArrow: cursor = Math.Max(0, cursor - 1); break;
                        case ConsoleKey.DownArrow: cursor = Math.Min(files.Length - 1, cursor + 1); break;
                        case ConsoleKey.PageUp: case ConsoleKey.P when key.Control: cursor = Math.Max(0, cursor - h); break;
                        case ConsoleKey.PageDown: case ConsoleKey.N when key.Control: cursor = Math.Min(files.Length - 1, cursor + h); break;
                        case ConsoleKey.Spacebar: case 0 when key.Char == ' ': if (choice is not (null or "..") && folder != "" && !marked.Add(choice)) marked.Remove(choice); break;
                        case ConsoleKey.F9: case ConsoleKey.S when key.Control: if (marked.Count > 0) { Send(current, null, marked.ToArray()); files = null; } break;
                        case ConsoleKey.Backspace:
                        case ConsoleKey.Enter when choice == "..":
                            Load(Directory.GetParent(folder)?.FullName ?? (OperatingSystem.IsWindows() ? "" : "/")); break;
                        case ConsoleKey.Enter when choice != null:
                            if (Directory.Exists(choice)) Load(choice); else { Send(current, null, [choice]); files = null; }
                            break;
                    }
                    return (this, null);
                }
                switch (key.Key)
                {
                    case ConsoleKey.UpArrow: case ConsoleKey.Tab when key.Shift: index = Math.Max(0, index - 1); offset = 0; ClearCurrentUnread(); break;
                    case ConsoleKey.DownArrow: case ConsoleKey.Tab: index = Math.Min(index + 1, Math.Max(0, groups.Length - 1)); offset = 0; ClearCurrentUnread(); break;
                    case ConsoleKey.F3: case ConsoleKey.G when key.Control:
                        groupFilterIndex = (groupFilterIndex + 1) % ProtocolDisplay.TerminalGroupOptions.Length;
                        index = 0; offset = 0; Refresh(); break;
                    case ConsoleKey.Escape: input.Clear(); status = ""; break;
                    case ConsoleKey.PageUp: case ConsoleKey.P when key.Control: offset = Math.Min(offset + h, 200); break;
                    case ConsoleKey.PageDown: case ConsoleKey.N when key.Control: offset = Math.Max(0, offset - h); break;
                    case ConsoleKey.F2: case ConsoleKey.F when key.Control: marked.Clear(); Load(folder); break;
                    case ConsoleKey.F5: case ConsoleKey.R when key.Control: node.Announce(); break;
                    case ConsoleKey.Backspace: if (input.Length > 0) input.Length--; break;
                    case ConsoleKey.Enter:
                        var line = input.ToString().Trim();
                        if (line.Length == 0) break;
                        var at = AttachmentInput.Marker(line);
                        if (at < 0) { if (!Send(current, line, [])) break; }
                        else
                        {
                            var paths = AttachmentInput.Parse(line[at..], marked: true);
                            if (paths.Length == 0) { status = "请输入有效的 @附件路径"; break; }
                            if (!Send(current, at == 0 ? null : line[..at].TrimEnd(), paths)) break;
                        }
                        input.Clear(); offset = 0; break;
                    default: if (!char.IsControl(key.Char)) input.Append(key.Char); break;
                }
            }
            catch (Exception e) { status = e.Message; files = null; }
            return (this, null);
        }

        public void Dispose()
        {
            node.Message -= OnIncomingMessage;
            quit.Cancel();
            try { sending?.GetAwaiter().GetResult(); } catch (Exception) { }
            quit.Dispose();
        }
    }
}
