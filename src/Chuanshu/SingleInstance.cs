using System.IO.Pipes;
using System.Text;

namespace Chuanshu;

sealed class SingleInstance : IDisposable
{
    readonly string pipeName;
    readonly Mutex? mutex;
    readonly FileStream? lockFile;
    readonly CancellationTokenSource stop = new();
    Action? onActivate;
    Task? listener;

    SingleInstance(string pipeName, Mutex? mutex, FileStream? lockFile)
    {
        this.pipeName = pipeName;
        this.mutex = mutex;
        this.lockFile = lockFile;
    }

    static string Sanitize(string value)
    {
        var chars = value.Where(char.IsLetterOrDigit).ToArray();
        return chars.Length > 0 ? new string(chars) : "default";
    }

    public static string DefaultPipeName() => $"chuanshu-plus-activate-{Sanitize(Environment.UserName)}";

    internal static string LinuxSocketPath(string name) => Path.Combine(Path.GetTempPath(), $"CoreFxPipe_{name}");

    static void CleanupStaleLinuxSocket(string name)
    {
        if (OperatingSystem.IsWindows()) return;
        // Do NOT gate on File.Exists(): on Linux a Unix domain socket is S_IFSOCK, not a regular file.
        try { File.Delete(LinuxSocketPath(name)); } catch { }
    }

    public static SingleInstance? TryAcquire(string? customName = null)
    {
        string name = string.IsNullOrWhiteSpace(customName) ? DefaultPipeName() : customName;
        if (OperatingSystem.IsWindows())
        {
            Mutex? mutex = null;
            try
            {
                mutex = new Mutex(false, $"Local\\{name}");
                bool acquired;
                try
                {
                    acquired = mutex.WaitOne(0, false);
                }
                catch (AbandonedMutexException)
                {
                    // Previous instance crashed or was force-killed; Windows granted us ownership.
                    acquired = true;
                }
                if (!acquired)
                {
                    mutex.Dispose();
                    return null;
                }
                return new SingleInstance(name, mutex, null);
            }
            catch (UnauthorizedAccessException)
            {
                mutex?.Dispose();
                return null;
            }
        }
        else
        {
            string lockPath = Path.Combine(Path.GetTempPath(), $"{name}.lock");
            try
            {
                // Kernel flock (FileShare.None) is automatically released by the OS on crash / SIGKILL.
                var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                CleanupStaleLinuxSocket(name);
                return new SingleInstance(name, null, stream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    public static bool SignalExisting(string? customName = null, int timeoutMs = 1500)
    {
        string name = string.IsNullOrWhiteSpace(customName) ? DefaultPipeName() : customName;
        var deadline = Environment.TickCount64 + Math.Max(100, timeoutMs);
        while (true)
        {
            int remaining = (int)Math.Max(50, deadline - Environment.TickCount64);
            try
            {
                using var client = new NamedPipeClientStream(".", name, PipeDirection.Out);
                client.Connect(remaining);
                var payload = Encoding.UTF8.GetBytes("SHOW\n");
                client.Write(payload, 0, payload.Length);
                client.Flush();
                return true;
            }
            catch
            {
                if (Environment.TickCount64 >= deadline) return false;
                Thread.Sleep(50);
            }
        }
    }

    public void Listen(Action activateCallback)
    {
        onActivate = activateCallback;
        listener ??= Task.Run(ListenLoopAsync);
    }

    async Task ListenLoopAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(stop.Token);
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                string? command = await reader.ReadLineAsync(stop.Token);
                if (string.Equals(command?.Trim(), "SHOW", StringComparison.OrdinalIgnoreCase))
                    onActivate?.Invoke();
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                CleanupStaleLinuxSocket(pipeName);
                try { await Task.Delay(200, stop.Token); } catch (OperationCanceledException) { break; }
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        try { listener?.Wait(TimeSpan.FromSeconds(1)); } catch { }
        stop.Dispose();
        CleanupStaleLinuxSocket(pipeName);
        if (mutex != null)
        {
            try { mutex.ReleaseMutex(); } catch { }
            mutex.Dispose();
        }
        lockFile?.Dispose();
    }
}
