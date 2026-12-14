using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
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

    public static async Task<string?> Prompt(Window owner, string title, string label, string watermark = "", string initial = "")
    {
        var dialog = new Window
        {
            Title = title, Icon = Desktop.LoadAppIcon(), Width = 380, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false
        };
        var input = new TextBox { Text = initial, PlaceholderText = watermark };
        var ok = new Button { Content = "确定", IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true };
        ok.Click += (_, _) => dialog.Close(input.Text?.Trim());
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
        return string.IsNullOrWhiteSpace(result) ? null : result.Trim();
    }
}
