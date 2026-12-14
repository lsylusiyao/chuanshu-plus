using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Text;

namespace Chuanshu;

sealed partial class ChatWindow
{
    readonly List<string> pendingAttachments = [];
    readonly StackPanel attachmentRows = new() { Spacing = 3 };
    readonly ScrollViewer attachments = new() { IsVisible = false, MaxHeight = 110 };

    void ConfigureComposer(Grid main)
    {
        attachments.Content = attachmentRows;
        var composer = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 4, Background = Brushes.Transparent };
        Place(composer, attachments, 0);
        Place(composer, draft, 1);
        Place(main, composer, 2);

        DragDrop.SetAllowDrop(this, true);
        DragDrop.SetAllowDrop(main, true);
        DragDrop.SetAllowDrop(composer, true);
        DragDrop.SetAllowDrop(draft, true);
        DragDrop.SetAllowDrop(scroll, true);

        void HandleDragOver(object? _, DragEventArgs e)
        {
            bool hasFiles = HasDroppableFiles(e.DataTransfer);
            e.DragEffects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
            if (hasFiles) e.Handled = true;
        }

        void HandleDrop(object? _, DragEventArgs e)
        {
            var paths = ExtractDroppedPaths(e.DataTransfer);
            if (paths.Length == 0) return;
            e.Handled = true;
            QueueAttachmentPaths(paths);
        }

        // Intercept in Tunnel phase on the whole window so Linux file managers (text/uri-list)
        // and child controls (TextBox / ScrollViewer / message bubbles) never open or swallow drops.
        AddHandler(DragDrop.DragEnterEvent, HandleDragOver, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DragOverEvent, HandleDragOver, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, HandleDrop, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

        // Intercept Ctrl+V on the window (except when typing in the search box) to paste files/folders
        // from system clipboard (Windows Explorer & Linux Peony/Nautilus/Dolphin) into the pending list.
        AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.V) return;
            bool isPasteModifier = e.KeyModifiers == KeyModifiers.Control ||
                                   (OperatingSystem.IsMacOS() && e.KeyModifiers == KeyModifiers.Meta);
            if (!isPasteModifier || search.IsFocused) return;
            e.Handled = true;
            _ = PasteFromClipboardAsync();
        }, RoutingStrategies.Tunnel);
    }

    async Task PasteFromClipboardAsync()
    {
        try
        {
            var filePaths = await TryGetClipboardFilePathsAsync();
            if (filePaths.Length > 0)
            {
                QueueAttachmentPaths(filePaths);
                return;
            }

            if (Clipboard != null)
            {
                var text = await Clipboard.TryGetTextAsync();
                if (!string.IsNullOrEmpty(text))
                {
                    if (!draft.IsFocused) draft.Focus();
                    draft.SelectedText = text;
                    return;
                }

                using var bitmap = await Clipboard.TryGetBitmapAsync();
                if (bitmap != null)
                {
                    var cache = Path.Combine(Settings.DataDirectory, "Screenshots");
                    Directory.CreateDirectory(cache);
                    string path = Path.Combine(cache, $"截图-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.png");
                    bitmap.Save(path, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                    QueueAttachmentPaths([path]);
                }
            }
        }
        catch (Exception ex)
        {
            status.Text = $"粘贴失败：{ex.Message}";
        }
    }

    async Task<string[]> TryGetClipboardFilePathsAsync()
    {
        var results = new List<string>();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        void AddUnique(IEnumerable<string> paths)
        {
            foreach (var p in paths)
                if (!string.IsNullOrWhiteSpace(p) && Path.Exists(p) && !results.Contains(p, comparer))
                    results.Add(p);
        }

        if (Clipboard != null)
        {
            try
            {
                var files = await Clipboard.TryGetFilesAsync();
                if (files != null)
                {
                    foreach (var item in files)
                    {
                        var local = item.TryGetLocalPath();
                        if (!string.IsNullOrWhiteSpace(local) && Path.Exists(local) && !results.Contains(local, comparer))
                            results.Add(local);
                        item.Dispose();
                    }
                }
            }
            catch { }

            if (results.Count == 0)
            {
                foreach (var mime in new[] { "text/uri-list", "x-special/gnome-copied-files", "peony-qt/encoded-uris" })
                {
                    try
                    {
                        var bytesFormat = DataFormat.CreateBytesApplicationFormat(mime);
                        var bytes = await Clipboard.TryGetValueAsync(bytesFormat);
                        if (bytes is { Length: > 0 })
                        {
                            var text = Encoding.UTF8.GetString(bytes).TrimEnd('\0');
                            AddUnique(ParseDroppedTextPaths(text));
                            if (results.Count > 0) break;
                        }
                    }
                    catch { }
                }
            }
        }

        if (results.Count == 0 && OperatingSystem.IsLinux())
        {
            var x11Files = await Task.Run(X11XdndBridge.TryReadClipboardFiles);
            AddUnique(x11Files);
        }

        if (results.Count == 0 && Clipboard != null)
        {
            try
            {
                var text = await Clipboard.TryGetTextAsync();
                if (!string.IsNullOrWhiteSpace(text) && LooksLikeFileUriList(text))
                    AddUnique(ParseDroppedTextPaths(text));
            }
            catch { }
        }

        return results.ToArray();
    }

    static bool LooksLikeFileUriList(string text)
    {
        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.Equals("copy", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("cut", StringComparison.OrdinalIgnoreCase))
                continue;
            return line.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                   line.StartsWith("desktop://", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    static bool HasDroppableFiles(IDataTransfer data)
    {
        // Only inspect formats during DragEnter/DragOver; never fetch payload bytes here (XDND spec).
        if (data.Contains(DataFormat.File)) return true;
        foreach (var fmt in data.Formats)
        {
            var id = fmt.Identifier;
            if (string.Equals(id, "text/uri-list", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "x-special/gnome-copied-files", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "peony-qt/encoded-uris", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "Files", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        if (data.Contains(DataFormat.Text)) return true;
        return false;
    }

    static string[] ExtractDroppedPaths(IDataTransfer data)
    {
        var results = new List<string>();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        void AddUnique(IEnumerable<string> paths)
        {
            foreach (var p in paths)
                if (!string.IsNullOrWhiteSpace(p) && Path.Exists(p) && !results.Contains(p, comparer))
                    results.Add(p);
        }

        if (data.Contains(DataFormat.File))
        {
            foreach (var item in data.TryGetFiles() ?? [])
            {
                var local = item.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(local) && Path.Exists(local) && !results.Contains(local, comparer))
                    results.Add(local);
            }
        }
        if (results.Count == 0)
        {
            foreach (var mime in new[] { "text/uri-list", "x-special/gnome-copied-files", "peony-qt/encoded-uris" })
            {
                try
                {
                    var bytesFormat = DataFormat.CreateBytesApplicationFormat(mime);
                    if (data.Contains(bytesFormat) && data.TryGetValue(bytesFormat) is { Length: > 0 } raw)
                    {
                        var text = Encoding.UTF8.GetString(raw).TrimEnd('\0');
                        AddUnique(ParseDroppedTextPaths(text));
                        if (results.Count > 0) break;
                    }
                }
                catch { }
            }
        }
        if (results.Count == 0 && data.Contains(DataFormat.Text))
        {
            var text = data.TryGetText();
            if (!string.IsNullOrWhiteSpace(text))
                AddUnique(ParseDroppedTextPaths(text));
        }
        return results.ToArray();
    }

    static string ResolveLinuxDesktopDir()
    {
        try
        {
            var userDirs = Path.Combine(Settings.Home, ".config", "user-dirs.dirs");
            if (File.Exists(userDirs))
            {
                foreach (var raw in File.ReadLines(userDirs))
                {
                    var line = raw.Trim();
                    if (!line.StartsWith("XDG_DESKTOP_DIR=", StringComparison.Ordinal)) continue;
                    var value = line["XDG_DESKTOP_DIR=".Length..].Trim().Trim('"');
                    if (value.StartsWith("$HOME/", StringComparison.Ordinal))
                        value = Path.Combine(Settings.Home, value["$HOME/".Length..]);
                    else if (value == "$HOME")
                        value = Settings.Home;
                    if (Directory.Exists(value)) return value;
                }
            }
        }
        catch { }
        return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    }

    internal static string[] ParseDroppedTextPaths(string text)
    {
        var results = new List<string>();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        bool isFirstLine = true;
        foreach (var rawLine in text.TrimEnd('\0').Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim().TrimEnd('\0');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (isFirstLine && (line.Equals("copy", StringComparison.OrdinalIgnoreCase) ||
                                line.Equals("cut", StringComparison.OrdinalIgnoreCase)))
            {
                isFirstLine = false;
                continue;
            }
            isFirstLine = false;

            string candidate = line;
            if (line.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(line, UriKind.Absolute, out var uri) && uri.IsFile)
                    candidate = uri.LocalPath;
                else
                {
                    var stripped = line["file://".Length..];
                    if (stripped.StartsWith("localhost/", StringComparison.OrdinalIgnoreCase))
                        stripped = stripped["localhost".Length..];
                    candidate = Uri.UnescapeDataString(stripped);
                }
            }
            else if (line.StartsWith("desktop://", StringComparison.OrdinalIgnoreCase))
            {
                var rel = Uri.UnescapeDataString(line["desktop://".Length..]).TrimStart('/');
                var desktopDir = ResolveLinuxDesktopDir();
                candidate = string.IsNullOrEmpty(rel) ? desktopDir : Path.Combine(desktopDir, rel);
            }
            else
            {
                candidate = line.Trim('"', '\'');
            }
            if (candidate.Length > 0 && Path.Exists(candidate) && !results.Contains(candidate, comparer))
                results.Add(candidate);
        }
        return results.ToArray();
    }

    void QueueAttachments(IEnumerable<IStorageItem> items) =>
        QueueAttachmentPaths(items.Select(item => item.TryGetLocalPath()).OfType<string>());

    void QueueAttachmentPaths(IEnumerable<string> paths)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (string path in paths)
            if (!string.IsNullOrWhiteSpace(path) && !pendingAttachments.Contains(path, comparer))
                pendingAttachments.Add(path);
        RenderAttachments();
        status.Text = pendingAttachments.Count > 0
            ? $"待发送 {pendingAttachments.Count} 项"
            : "未找到可发送的本地路径";
        draft.Focus();
    }

    void RenderAttachments()
    {
        attachmentRows.Children.Clear();
        attachments.IsVisible = pendingAttachments.Count > 0;
        foreach (string path in pendingAttachments)
        {
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 5 };
            var label = new SelectableTextBlock
            {
                Text = "@" + path,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            ToolTip.SetTip(label, path);
            var remove = Button("移除", () =>
            {
                pendingAttachments.Remove(path);
                RenderAttachments();
                status.Text = pendingAttachments.Count == 0 ? "" : $"待发送 {pendingAttachments.Count} 项";
                draft.Focus();
            });
            ToolTip.SetTip(remove, "移除待发送附件");
            Place(row, label, 0, 0);
            Place(row, remove, 0, 1);
            attachmentRows.Children.Add(row);
        }
    }
}
