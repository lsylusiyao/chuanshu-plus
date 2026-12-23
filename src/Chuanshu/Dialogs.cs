using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Chuanshu;

static class Dialogs
{
    public static Window Message(string title, string body, bool confirm = false)
    {
        var dialog = new Window
        {
            Title = title, Icon = Desktop.LoadAppIcon(), Width = 460, MaxHeight = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false
        };
        var ok = new Button { Content = "确定", IsDefault = true };
        ok.Click += (_, _) => dialog.Close(true);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        if (confirm)
        {
            var cancel = new Button { Content = "取消", IsCancel = true };
            cancel.Click += (_, _) => dialog.Close(false);
            buttons.Children.Add(cancel);
        }
        buttons.Children.Add(ok);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 16,
            Children =
            {
                new ScrollViewer
                {
                    MaxHeight = 320,
                    Content = new SelectableTextBlock { Text = body, TextWrapping = TextWrapping.Wrap }
                },
                buttons
            }
        };
        return dialog;
    }

    public static async Task<string?> Prompt(Window owner, string title, string label, string watermark = "", string initial = "", bool allowEmpty = false, int maxLength = 0)
    {
        if (owner.Content is Grid root)
            return await PromptOverlay(owner, root, title, label, watermark, initial, allowEmpty, maxLength);
        var dialog = new Window
        {
            Title = title, Icon = Desktop.LoadAppIcon(), Width = 380, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false
        };
        var input = new TextBox { Text = initial, PlaceholderText = watermark };
        if (maxLength > 0) input.MaxLength = maxLength;
        var ok = new Button { Content = "确定", IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true };
        ok.Click += (_, _) => dialog.Close(input.Text?.Trim() ?? "");
        cancel.Click += (_, _) => dialog.Close(null);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, ok }
        };
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                input,
                buttons
            }
        };
        dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        var result = await dialog.ShowDialog<string?>(owner);
        if (result == null) return null;
        return allowEmpty ? result.Trim() : (string.IsNullOrWhiteSpace(result) ? null : result.Trim());
    }

    // Avalonia 的 Linux DBus IME 在新窗口完成连接前就已聚焦控件时不会发送 FocusIn，
    // 导致新建窗口（如新建分组、设置联系人昵称弹窗）无法输入中文；因此复用主窗口内的遮罩层输入。
    static async Task<string?> PromptOverlay(Window owner, Grid root, string title, string label, string watermark, string initial, bool allowEmpty, int maxLength)
    {
        var completion = new TaskCompletionSource<string?>();
        var input = new TextBox { Text = initial, PlaceholderText = watermark };
        if (maxLength > 0) input.MaxLength = maxLength;
        var previousFocus = owner.FocusManager?.GetFocusedElement() as InputElement;
        bool finished = false;

        var ok = new Button { Content = "确定", IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, ok }
        };

        Grid overlay = null!;
        void Finish(string? result, bool cancelled = false)
        {
            if (finished) return;
            finished = true;
            if (root.Children.Contains(overlay)) root.Children.Remove(overlay);
            previousFocus?.Focus();
            if (cancelled || result == null)
                completion.TrySetResult(null);
            else
                completion.TrySetResult(allowEmpty ? result.Trim() : (string.IsNullOrWhiteSpace(result) ? null : result.Trim()));
        }

        ok.Click += (_, _) => Finish(input.Text?.Trim() ?? "");
        cancel.Click += (_, _) => Finish(null, cancelled: true);
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; Finish(input.Text?.Trim() ?? ""); }
            else if (e.Key == Key.Escape) { e.Handled = true; Finish(null, cancelled: true); }
        };

        var stack = new StackPanel { Spacing = 10 };
        if (!string.IsNullOrWhiteSpace(title))
            stack.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold });
        stack.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(input);
        stack.Children.Add(buttons);

        var card = new Border
        {
            Width = 400, CornerRadius = new(8), Padding = new(20), BoxShadow = BoxShadows.Parse("0 4 16 0 #40000000"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = stack
        };
        card.Bind(Border.BackgroundProperty, new DynamicResourceExtension("SystemRegionBrush"));

        overlay = new Grid
        {
            Background = new SolidColorBrush(Color.Parse("#66000000")),
            Children = { card }
        };
        overlay.ZIndex = 100;
        Grid.SetColumnSpan(overlay, Math.Max(1, root.ColumnDefinitions.Count));
        Grid.SetRowSpan(overlay, Math.Max(1, root.RowDefinitions.Count));
        root.Children.Add(overlay);
        input.AttachedToVisualTree += (_, _) => { input.Focus(); input.SelectAll(); };
        return await completion.Task;
    }
}
