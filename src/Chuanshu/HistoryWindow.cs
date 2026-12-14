using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace Chuanshu;

sealed class HistoryWindow : Window
{
    static readonly string[] MediaExtensions =
    [
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".heic", ".mp4", ".mkv", ".avi", ".mov", ".webm", ".wmv"
    ];
    static readonly char[] LinkSeparators = [' ', '\t', '\r', '\n', '<', '>', '"', '，', '。', '；', '（', '）'];

    public static IEnumerable<Uri> Links(string text)
    {
        foreach (string token in text.Split(LinkSeparators, StringSplitOptions.RemoveEmptyEntries))
            if (Uri.TryCreate(token.TrimEnd('.', ',', ')', '，', '。'), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                yield return uri;
    }

    public HistoryWindow(History history, Peer[]? members, string initialQuery, Func<Window, Entry, ContextMenu> menu, Func<Window, Entry, Task> open, Action<Entry> showChat)
    {
        Title = members == null ? "聊天记录" : $"聊天记录 · {members[0].Name}";
        Width = 740;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var query = new TextBox { Text = initialQuery, PlaceholderText = "搜索聊天记录", MinWidth = 240 };
        var filter = new ComboBox { ItemsSource = new[] { "全部", "文件", "图片/视频", "链接" }, SelectedIndex = 0 };
        var list = new ListBox { SelectionMode = SelectionMode.Multiple };

        void Load()
        {
            var rows = history.Read(-1, query.Text?.Trim() ?? "", members);
            list.ItemsSource = rows.Where(e => filter.SelectedIndex switch
            {
                1 => e.Kind == "file",
                2 => e.Kind == "file" && MediaExtensions.Contains(Path.GetExtension(e.Path), StringComparer.OrdinalIgnoreCase),
                3 => Links(e.Body).Any(),
                _ => true
            }).Select(e =>
            {
                var item = new ListBoxItem
                {
                    Tag = e,
                    Content = new SelectableTextBlock { Text = e.Display, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    ContextMenu = menu(this, e)
                };
                item.DoubleTapped += async (_, args) =>
                {
                    if (e.Kind == "file" || Links(e.Body).Any())
                    {
                        args.Handled = true;
                        await open(this, e);
                    }
                    else
                    {
                        args.Handled = true;
                        showChat(e);
                        Close();
                    }
                };
                return item;
            }).ToArray();
        }

        var delete = new Button { Content = "删除所选" };
        delete.Click += async (_, _) =>
        {
            var ids = list.SelectedItems!.OfType<ListBoxItem>().Select(i => ((Entry)i.Tag!).Id).ToArray();
            if (ids.Length == 0) return;
            if (!await Dialogs.Message("删除记录", $"删除选中的 {ids.Length} 条记录？", true).ShowDialog<bool>(this)) return;
            try { history.Delete(ids); Load(); }
            catch (Exception e) { await Dialogs.Message("删除失败", e.Message).ShowDialog(this); }
        };
        var clear = new Button { Content = "清空记录" };
        clear.Click += async (_, _) =>
        {
            if (!await Dialogs.Message("清空记录", members == null ? "清空所有聊天记录？" : "清空此会话的聊天记录？", true).ShowDialog<bool>(this)) return;
            try { history.Clear(members); Load(); }
            catch (Exception e) { await Dialogs.Message("清空失败", e.Message).ShowDialog(this); }
        };
        query.TextChanged += (_, _) => Load();
        filter.SelectionChanged += (_, _) => Load();
        Activated += (_, _) => Load();
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { query, filter, delete, clear } };
        DockPanel.SetDock(toolbar, Dock.Top);
        Content = new DockPanel { Margin = new Thickness(14), Children = { toolbar, list } };
        Load();
    }
}
