using Avalonia;

namespace Chuanshu;

static class Program
{
    internal static SingleInstance? InstanceLock { get; private set; }

    [STAThread]
    public static int Main()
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
}
