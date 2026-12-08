using System.Text;

namespace UpscalerHost;

/// <summary>Log em arquivo (logs\upscalerhost-AAAAMMDD-HHMMSS.log ao lado do .exe). Avisos e erros também vão ao console.</summary>
internal static class Log
{
    private static StreamWriter? _w;
    private static readonly object _lock = new();
    private static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    public static string? Path { get; private set; }
    /// <summary>Arquivo de log da UpscalerHook.dll (passado ao app por UH_LOG).</summary>
    public static string? HookPath { get; private set; }

    public static void Init(Options o)
    {
        if (o.NoLog) return;
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        foreach (string dir in new[] { o.LogDir ?? System.IO.Path.Combine(AppContext.BaseDirectory, "logs"),
                                       System.IO.Path.Combine(System.IO.Path.GetTempPath(), "UpscalerHost-logs") })
        {
            try
            {
                Directory.CreateDirectory(dir);
                string file = System.IO.Path.Combine(dir, $"upscalerhost-{stamp}.log");
                _w = new StreamWriter(new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                Path = file;
                HookPath = System.IO.Path.Combine(dir, $"upscalerhost-{stamp}.hook.log");
                Prune(dir);
                return;
            }
            catch { /* tenta a próxima pasta */ }
        }
    }

    // Mantém só os 20 logs mais recentes de cada tipo.
    private static void Prune(string dir)
    {
        try
        {
            foreach (string pattern in new[] { "upscalerhost-*.log" })
            {
                var old = new DirectoryInfo(dir).GetFiles(pattern).OrderByDescending(f => f.LastWriteTimeUtc).Skip(40);
                foreach (var f in old) { try { f.Delete(); } catch { } }
            }
        }
        catch { }
    }

    public static void Info(string msg) => Write("INFO ", msg, false);
    public static void Warn(string msg) => Write("AVISO", msg, true);
    public static void Error(string msg) => Write("ERRO ", msg, true);
    public static void Error(string msg, Exception ex) => Write("ERRO ", msg + Environment.NewLine + ex, true);

    private static void Write(string level, string msg, bool console)
    {
        if (console) Console.Error.WriteLine(msg);
        lock (_lock)
        {
            try { _w?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} +{_clock.Elapsed.TotalSeconds,7:0.000}s [{level}] {msg}"); }
            catch { }
        }
    }

    public static void Close() { lock (_lock) { try { _w?.Dispose(); } catch { } _w = null; } }
}
