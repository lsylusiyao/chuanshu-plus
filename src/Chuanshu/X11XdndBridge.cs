using System.Runtime.InteropServices;
using System.Text;

namespace Chuanshu;

/// <summary>
/// Lightweight X11 CLIPBOARD reader fallback for Linux desktops (e.g. Kylin UKUI / Peony)
/// to read text/uri-list or x-special/gnome-copied-files when Ctrl+V is pressed.
/// (External drag-and-drop is handled natively by Avalonia 12's X11 XDND implementation.)
/// </summary>
static class X11XdndBridge
{
    const int SelectionNotify = 31;

    [StructLayout(LayoutKind.Explicit, Size = 192)]
    struct XEvent
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(56)] public IntPtr property;
    }

    [DllImport("libX11.so.6")] static extern IntPtr XOpenDisplay(IntPtr display);
    [DllImport("libX11.so.6")] static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")] static extern IntPtr XCreateSimpleWindow(
        IntPtr display, IntPtr parent, int x, int y, uint width, uint height,
        uint borderWidth, nuint border, nuint background);
    [DllImport("libX11.so.6")] static extern int XDestroyWindow(IntPtr display, IntPtr window);
    [DllImport("libX11.so.6")] static extern IntPtr XInternAtom(IntPtr display, string atomName, int onlyIfExists);
    [DllImport("libX11.so.6")] static extern int XDeleteProperty(IntPtr display, IntPtr window, IntPtr property);
    [DllImport("libX11.so.6")] static extern int XGetWindowProperty(
        IntPtr display, IntPtr window, IntPtr property, nint longOffset, nint longLength,
        int delete, IntPtr reqType, out IntPtr actualTypeReturn, out int actualFormatReturn,
        out nuint nitemsReturn, out nuint bytesAfterReturn, out IntPtr propReturn);
    [DllImport("libX11.so.6")] static extern int XFree(IntPtr data);
    [DllImport("libX11.so.6")] static extern int XNextEvent(IntPtr display, out XEvent ev);
    [DllImport("libX11.so.6")] static extern int XPending(IntPtr display);
    [DllImport("libX11.so.6")] static extern int XConvertSelection(
        IntPtr display, IntPtr selection, IntPtr target, IntPtr property, IntPtr requestor, nuint time);
    [DllImport("libX11.so.6")] static extern int XFlush(IntPtr display);

    static byte[] ReadPropertyBytes(IntPtr dpy, IntPtr window, IntPtr prop)
    {
        using var ms = new MemoryStream();
        nint offset = 0;
        const nint chunkWords = 16384;
        for (int guard = 0; guard < 64; guard++)
        {
            if (XGetWindowProperty(dpy, window, prop, offset, chunkWords, 0, IntPtr.Zero,
                out _, out int format, out nuint nitems, out nuint bytesAfter, out IntPtr data) != 0 || data == IntPtr.Zero)
                break;
            try
            {
                int byteLen = format switch
                {
                    8 => (int)nitems,
                    16 => (int)nitems * 2,
                    32 => (int)nitems * IntPtr.Size,
                    _ => 0
                };
                if (byteLen > 0)
                {
                    var buf = new byte[byteLen];
                    Marshal.Copy(data, buf, 0, byteLen);
                    ms.Write(buf, 0, byteLen);
                    offset += (byteLen + 3) / 4;
                }
                if (bytesAfter == 0 || byteLen == 0) break;
            }
            finally
            {
                XFree(data);
            }
        }
        return ms.ToArray();
    }

    public static string[] TryReadClipboardFiles()
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            return [];

        IntPtr dpy = IntPtr.Zero;
        IntPtr win = IntPtr.Zero;
        try
        {
            dpy = XOpenDisplay(IntPtr.Zero);
            if (dpy == IntPtr.Zero) return [];
            win = XCreateSimpleWindow(dpy, XDefaultRootWindow(dpy), 0, 0, 1, 1, 0, 0, 0);
            if (win == IntPtr.Zero) return [];

            IntPtr clipboard = XInternAtom(dpy, "CLIPBOARD", 0);
            IntPtr recvProp = XInternAtom(dpy, "CHUANSHU_CLIP_DATA", 0);
            IntPtr[] targets =
            [
                XInternAtom(dpy, "text/uri-list", 0),
                XInternAtom(dpy, "x-special/gnome-copied-files", 0),
                XInternAtom(dpy, "peony-qt/encoded-uris", 0)
            ];

            foreach (var target in targets)
            {
                if (target == IntPtr.Zero) continue;
                XDeleteProperty(dpy, win, recvProp);
                XConvertSelection(dpy, clipboard, target, recvProp, win, 0);
                XFlush(dpy);

                long deadline = Environment.TickCount64 + 250;
                while (Environment.TickCount64 < deadline)
                {
                    if (XPending(dpy) > 0)
                    {
                        XNextEvent(dpy, out var ev);
                        if (ev.type == SelectionNotify)
                        {
                            if (ev.property != IntPtr.Zero)
                            {
                                var raw = ReadPropertyBytes(dpy, win, ev.property);
                                XDeleteProperty(dpy, win, ev.property);
                                if (raw.Length > 0)
                                {
                                    var text = Encoding.UTF8.GetString(raw).TrimEnd('\0');
                                    var paths = ChatWindow.ParseDroppedTextPaths(text);
                                    if (paths.Length > 0) return paths;
                                }
                            }
                            break;
                        }
                    }
                    else
                    {
                        Thread.Sleep(5);
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (dpy != IntPtr.Zero)
            {
                if (win != IntPtr.Zero) try { XDestroyWindow(dpy, win); } catch { }
                try { XCloseDisplay(dpy); } catch { }
            }
        }
        return [];
    }
}
