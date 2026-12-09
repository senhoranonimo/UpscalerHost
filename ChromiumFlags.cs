namespace UpscalerHost;

/// <summary>
/// Apps NW.js/Electron (Chromium) reduzem ou pausam a renderização de janelas totalmente cobertas por outra
/// (oclusão nativa de janelas). A janela do host cobre a do app inteira, então estas flags desligam isso.
/// </summary>
internal static class ChromiumFlags
{
    private const string Feature = "CalculateNativeWinOcclusion";
    private static readonly string[] Extra =
    {
        "--disable-backgrounding-occluded-windows",
        "--disable-renderer-backgrounding",
        "--disable-background-timer-throttling",
    };

    /// <summary>NW.js ou Electron: pasta com icudtl.dat e arquivos típicos desses runtimes.</summary>
    public static bool LooksLikeChromiumApp(string dir)
    {
        try
        {
            bool Has(params string[] rel) => rel.Any(r => File.Exists(Path.Combine(dir, r)));
            if (!Has("icudtl.dat")) return false;
            return Has("nw.dll", "nw_elf.dll", "nw_100_percent.pak", "node.dll",
                       Path.Combine("resources", "app.asar"), Path.Combine("resources", "electron.asar"), "chrome_100_percent.pak");
        }
        catch { return false; }
    }

    /// <summary>Acrescenta as flags aos argumentos do usuário, juntando com um --disable-features= que ele já tenha passado.</summary>
    public static List<string> Apply(IEnumerable<string> userArgs)
    {
        var args = new List<string>(userArgs);
        int fi = args.FindIndex(a => a.StartsWith("--disable-features=", StringComparison.OrdinalIgnoreCase));
        if (fi >= 0) { if (!args[fi].Contains(Feature)) args[fi] += "," + Feature; }
        else args.Add("--disable-features=" + Feature);
        foreach (var f in Extra) if (!args.Contains(f)) args.Add(f);
        return args;
    }
}
