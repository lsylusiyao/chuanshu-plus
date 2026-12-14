using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Chuanshu;

sealed class WindowsTerminalOutput : TextWriter
{
    const uint EnableProcessedOutput = 0x0001;
    const uint EnableVirtualTerminalProcessing = 0x0004;
    const uint DisableNewlineAutoReturn = 0x0008;

    readonly nint handle;
    readonly uint originalMode;
    readonly TextWriter originalWriter;

    WindowsTerminalOutput(nint handle, uint mode)
    {
        this.handle = handle;
        originalMode = mode;
        originalWriter = Console.Out;
        Console.SetOut(this);
    }

    public static WindowsTerminalOutput? Attach()
    {
        if (!OperatingSystem.IsWindows()) return null;

        var handle = GetStdHandle(-11);
        if (!GetConsoleMode(handle, out uint mode))
            throw new IOException("无法读取 Windows 控制台输出模式", new Win32Exception());

        uint vtMode = mode | EnableProcessedOutput | EnableVirtualTerminalProcessing;
        if (!SetConsoleMode(handle, vtMode | DisableNewlineAutoReturn) && !SetConsoleMode(handle, vtMode))
            throw new IOException("此 Windows 控制台无法启用 VT 输出，可使用 chat", new Win32Exception());

        return new WindowsTerminalOutput(handle, mode);
    }

    public override Encoding Encoding => Encoding.Unicode;

    public override void Write(string? value)
    {
        // OpenTail renders a frame into one string. Keep its escape sequences in the same Unicode console write.
        if (string.IsNullOrEmpty(value)) return;
        if (!WriteConsole(handle, value, (uint)value.Length, out uint written, 0) || written != value.Length)
            throw new IOException("无法刷新 Windows 控制台", new Win32Exception());
    }

    protected override void Dispose(bool disposing)
    {
        Console.SetOut(originalWriter);
        SetConsoleMode(handle, originalMode);
        base.Dispose(disposing);
    }

    [DllImport("kernel32.dll")]
    static extern nint GetStdHandle(int id);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetConsoleMode(nint handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetConsoleMode(nint handle, uint mode);

    [DllImport("kernel32.dll", EntryPoint = "WriteConsoleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern bool WriteConsole(nint handle, string buffer, uint length, out uint written, nint reserved);
}
