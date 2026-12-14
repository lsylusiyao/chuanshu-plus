using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Chuanshu;

static class TaskbarFlasher
{
    const uint FLASHW_STOP = 0;
    const uint FLASHW_ALL = 3;
    const uint FLASHW_TIMERNOFG = 12;

    [StructLayout(LayoutKind.Sequential)]
    struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    // X11 _NET_WM_STATE_DEMANDS_ATTENTION support for Linux desktops
    [StructLayout(LayoutKind.Sequential)]
    struct XClientMessageEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public IntPtr window;
        public IntPtr message_type;
        public int format;
        public nint l0;
        public nint l1;
        public nint l2;
        public nint l3;
        public nint l4;
        // Pad to full XEvent union size (192 bytes on 64-bit)
        public nint pad0, pad1, pad2, pad3, pad4, pad5, pad6, pad7, pad8, pad9, pad10, pad11, pad12, pad13;
    }

    [DllImport("libX11.so.6")]
    static extern IntPtr XOpenDisplay(IntPtr display);

    [DllImport("libX11.so.6")]
    static extern int XCloseDisplay(IntPtr display);

    [DllImport("libX11.so.6")]
    static extern IntPtr XDefaultRootWindow(IntPtr display);

    [DllImport("libX11.so.6")]
    static extern IntPtr XInternAtom(IntPtr display, string atomName, int onlyIfExists);

    [DllImport("libX11.so.6")]
    static extern int XSendEvent(IntPtr display, IntPtr w, int propagate, nint eventMask, ref XClientMessageEvent eventSend);

    [DllImport("libX11.so.6")]
    static extern int XFlush(IntPtr display);

    public static void Flash(Window window) => SetAttention(window, true);

    public static void Stop(Window window) => SetAttention(window, false);

    static void SetAttention(Window window, bool active)
    {
        try
        {
            var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle == IntPtr.Zero) return;

            if (OperatingSystem.IsWindows())
            {
                var info = new FLASHWINFO
                {
                    cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                    hwnd = handle,
                    dwFlags = active ? (FLASHW_ALL | FLASHW_TIMERNOFG) : FLASHW_STOP,
                    uCount = 0,
                    dwTimeout = 0
                };
                FlashWindowEx(ref info);
            }
            else if (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            {
                IntPtr display = XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero) return;
                try
                {
                    IntPtr wmState = XInternAtom(display, "_NET_WM_STATE", 0);
                    IntPtr attention = XInternAtom(display, "_NET_WM_STATE_DEMANDS_ATTENTION", 0);
                    if (wmState == IntPtr.Zero || attention == IntPtr.Zero) return;

                    var ev = new XClientMessageEvent
                    {
                        type = 33, // ClientMessage
                        send_event = 1,
                        display = display,
                        window = handle,
                        message_type = wmState,
                        format = 32,
                        l0 = active ? 1 : 0, // _NET_WM_STATE_ADD / _NET_WM_STATE_REMOVE
                        l1 = attention,
                        l2 = 0,
                        l3 = 1, // Normal application source
                        l4 = 0
                    };
                    const nint SubstructureNotifyMask = 1 << 19;
                    const nint SubstructureRedirectMask = 1 << 20;
                    XSendEvent(display, XDefaultRootWindow(display), 0, SubstructureNotifyMask | SubstructureRedirectMask, ref ev);
                    XFlush(display);
                }
                finally
                {
                    XCloseDisplay(display);
                }
            }
        }
        catch
        {
            // Ignore platform-specific errors (e.g. Wayland or headless).
        }
    }
}
