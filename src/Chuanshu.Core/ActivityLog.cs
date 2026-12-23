namespace Chuanshu;

sealed class ActivityLog
{
    string path = "";
    int threshold;
    readonly bool echoToConsole;
    readonly bool verbose;
    readonly bool debug;
    long maxBytes;
    int backups;
    readonly object gate = new();

    public ActivityLog(Settings settings, bool echoToConsole, bool verbose, bool debug)
    {
        this.echoToConsole = echoToConsole;
        this.verbose = verbose;
        this.debug = debug;
        Reload(settings);
    }

    public void Reload(Settings settings)
    {
        lock (gate)
        {
            path = settings.LogPath;
            threshold = debug ? 0 : verbose ? 1 : settings.Value("log", "level", "warning").ToLowerInvariant() switch
            {
                "debug" => 0, "info" => 1, "error" => 3, _ => 2
            };
            maxBytes = settings.Number("log", "max_mb", 2) * 1048576L;
            backups = Math.Max(0, settings.Number("log", "backup_count", 3));
        }
    }

    public void Write(int level, string message)
    {
        if (level < threshold) return;
        lock (gate)
        {
            if (echoToConsole && level >= 2) Console.Error.WriteLine(message);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var file = new FileInfo(path);
                if (maxBytes > 0 && file.Exists && file.Length >= maxBytes)
                {
                    if (backups == 0) File.WriteAllText(path, "");
                    else
                    {
                        for (int i = backups; i > 0; i--)
                        {
                            string previous = i == 1 ? path : path + "." + (i - 1);
                            if (File.Exists(previous)) File.Move(previous, path + "." + i, true);
                        }
                    }
                }
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(ex.Message); }
        }
    }
}
