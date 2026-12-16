using System.Runtime.InteropServices;
using Avalonia;

namespace Chuanshu;

static class Program
{
    internal static SingleInstance? InstanceLock { get; private set; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    static void ReportFatalError(Exception ex)
    {
        string text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}{Environment.NewLine}";
        string? logPath = null;
        foreach (var dir in new[] { Settings.DataDirectory, Path.GetTempPath() })
        {
            try
            {
                var candidate = Path.Combine(dir, "chuanshu-crash.log");
                File.AppendAllText(candidate, text);
                logPath = candidate;
                break;
            }
            catch { }
        }
        if (OperatingSystem.IsWindows())
        {
            try
            {
                string detail = logPath != null ? $"{ex.Message}\n\n详细日志：{logPath}" : ex.Message;
                MessageBoxW(IntPtr.Zero, detail, "传书plus 启动失败", 0x10);
            }
            catch { }
        }
        else
        {
            try { Console.Error.WriteLine(text); } catch { }
        }
    }

    [STAThread]
    public static int Main()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) ReportFatalError(ex);
        };
        try
        {
            var single = SingleInstance.TryAcquire();
            if (single == null)
            {
                if (SingleInstance.SignalExisting())
                    return 0;
                // Previous instance may have just exited or been force-killed; retry once.
                Thread.Sleep(250);
                single = SingleInstance.TryAcquire();
                if (single == null)
                    return 0;
            }
            using (single)
            {
                InstanceLock = single;
                return AppBuilder.Configure<Desktop>().UsePlatformDetect()
                    .With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] })
                    .With(new X11PlatformOptions { RenderingMode = [X11RenderingMode.Software, X11RenderingMode.Glx] })
                    .StartWithClassicDesktopLifetime([]);
            }
        }
        catch (Exception ex)
        {
            ReportFatalError(ex);
            return 1;
        }
    }
}
