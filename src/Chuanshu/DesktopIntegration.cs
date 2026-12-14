using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;

namespace Chuanshu;

sealed partial class ChatWindow
{
    readonly Dictionary<(string Proto, string Key), int> unread = new();
    long unreadVersion;
    TrayIcon? tray;
    bool closeToTray;
    bool allowClose;

    int Unread(Peer[] members) => members.Select(p => (p.Proto, p.Key)).Distinct().Sum(key => unread.GetValueOrDefault(key));

    void OnMessage(Entry entry)
    {
        if (entry.Direction != "in") return;
        Dispatcher.UIThread.Post(() =>
        {
            bool inactive = !IsVisible || !IsActive || WindowState == WindowState.Minimized;
            if (inactive || !selected.Any(p => p.Proto == entry.Peer.Proto && p.Key == entry.Peer.Key))
            {
                var key = (entry.Peer.Proto, entry.Peer.Key);
                unread[key] = unread.GetValueOrDefault(key) + 1;
                unreadVersion++;
                UpdateTray();
            }
            if (inactive) TaskbarFlasher.Flash(this);
            Refresh();
        });
    }

    void ReadSelected()
    {
        if (!IsVisible || !IsActive || WindowState == WindowState.Minimized) return;
        TaskbarFlasher.Stop(this);
        bool removed = false;
        foreach (var peer in selected)
            if (unread.Remove((peer.Proto, peer.Key))) removed = true;
        if (removed)
        {
            unreadVersion++;
            UpdateTray();
            Refresh();
        }
    }

    public void ConfigureTray(IClassicDesktopStyleApplicationLifetime app)
    {
        using var icon = typeof(ChatWindow).Assembly.GetManifestResourceStream("Chuanshu.TrayIcon")!;
        tray = new TrayIcon { Icon = new WindowIcon(icon), IsVisible = true, ToolTipText = "传书plus" };
        TrayIcon.SetIcons(Application.Current!, new TrayIcons { tray });
        tray.Clicked += (_, _) =>
        {
            if (IsVisible && IsActive && WindowState != WindowState.Minimized)
            {
                if (closeToTray) HideToTray();
                else WindowState = WindowState.Minimized;
            }
            else Restore();
        };
        UpdateTray();
        app.Exit += (_, _) => tray.Dispose();
    }

    void HideToTray()
    {
        ShowInTaskbar = false;
        Hide();
    }

    void RequestExit()
    {
        allowClose = true;
        Close();
    }

    internal void Restore()
    {
        ShowInTaskbar = true;
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        TaskbarFlasher.Stop(this);
    }

    void UpdateTray()
    {
        if (tray == null) return;
        var count = unread.Values.Sum();
        tray.ToolTipText = count == 0 ? "传书plus" : $"传书plus · {count} 条未读消息";
        var menu = new NativeMenu();
        void Add(string label, Action action)
        {
            var item = new NativeMenuItem(label);
            item.Click += (_, _) => action();
            menu.Add(item);
        }

        Add("打开传书plus", Restore);
        foreach (var group in node.Groups().Where(g => Unread(g) > 0))
            Add($"{DisplayName(group)}（{Unread(group)}）", () => { Restore(); Select(group); });
        if (count > 0) Add("忽略未读", () => { unread.Clear(); unreadVersion++; UpdateTray(); Refresh(); });
        Add("设置…", async () => { Restore(); await OpenSettings(); });
        Add("退出", RequestExit);
        tray.Menu = menu;
    }

    async Task CaptureScreenshot()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!await Launcher.LaunchUriAsync(new Uri("ms-screenclip:")))
                throw new IOException("无法打开 Windows 截图工具");
        }
        else
        {
            var start = new ProcessStartInfo { UseShellExecute = false, FileName = "kylin-screenshot" };
            start.ArgumentList.Add("gui");
            try { Process.Start(start)?.Dispose(); }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new IOException("当前系统未提供 kylin-screenshot。可使用系统截图快捷键，将图片复制到剪贴板。");
            }
        }
        status.Text = "截图后选择「发送剪贴板图片」";
    }

    async Task SendClipboardImage()
    {
        var target = Target ?? throw new IOException("请先选择接收截图的联系人");
        using var bitmap = await Clipboard!.TryGetBitmapAsync() ?? throw new IOException("剪贴板里没有图片");
        var cache = Path.Combine(Settings.DataDirectory, "Screenshots");
        Directory.CreateDirectory(cache);
        string path = Path.Combine(cache, $"截图-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.png");
        bitmap.Save(path, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        await Send(target, null, [path]);
    }
}
