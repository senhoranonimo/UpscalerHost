namespace UpscalerHost;

internal sealed class Options
{
    public string ExePath = "";
    public List<string> AppArgs = new();

    public int SrcW = 1280, SrcH = 720;     // resolução em que o app renderiza
    public int DstW = 1920, DstH = 1080;    // resolução de saída
    public bool Bicubic = true;             // filtro preferido na GPU
    public bool CpuAssist = true;           // CPU ajuda quando a GPU não dá conta
    public double GpuBudgetMs = 4.0;        // orçamento de GPU para o passe de upscale
    public int Core = -1;                   // índice do núcleo físico reservado (-1 = o último)
    public bool VSync = true;
    public bool KeepAppOnExit = false;

    public const string Usage = @"
Uso:
  UpscalerHost [opções] -- <app.exe> [argumentos do app]

Opções:
  --src 1280x720        resolução em que o app é forçado a rodar (padrão 1280x720)
  --dst 1920x1080       resolução de saída (padrão 1920x1080)
  --filter bicubic|bilinear   filtro preferido (padrão bicubic)
  --no-cpu-assist       não deixa a CPU ajudar quando a GPU estiver sobrecarregada
  --budget <ms>         orçamento de GPU do passe de upscale (padrão 4.0)
  --core <n>            núcleo físico a reservar (padrão: o último)
  --no-vsync            desliga o V-Sync da saída
  --keep-app            não encerra o app quando o host fechar

Atalho para sair: Ctrl+Alt+Q
";

    public static Options Parse(string[] args)
    {
        var o = new Options();
        int i = 0;
        for (; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--") { i++; break; }
            switch (a)
            {
                case "--src": (o.SrcW, o.SrcH) = ParseSize(Next(args, ref i)); break;
                case "--dst": (o.DstW, o.DstH) = ParseSize(Next(args, ref i)); break;
                case "--filter": o.Bicubic = Next(args, ref i).Equals("bicubic", StringComparison.OrdinalIgnoreCase); break;
                case "--no-cpu-assist": o.CpuAssist = false; break;
                case "--budget": o.GpuBudgetMs = double.Parse(Next(args, ref i), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--core": o.Core = int.Parse(Next(args, ref i)); break;
                case "--no-vsync": o.VSync = false; break;
                case "--keep-app": o.KeepAppOnExit = true; break;
                default:
                    // Sem "--": o primeiro argumento que não é opção já é o executável.
                    if (!a.StartsWith("--")) goto done;
                    throw new ArgumentException($"Opção desconhecida: {a}");
            }
        }
    done:
        if (i >= args.Length) throw new ArgumentException("Faltou o executável do app.");
        o.ExePath = args[i++];
        for (; i < args.Length; i++) o.AppArgs.Add(args[i]);
        return o;
    }

    private static string Next(string[] args, ref int i)
    {
        if (++i >= args.Length) throw new ArgumentException($"A opção {args[i - 1]} precisa de um valor.");
        return args[i];
    }

    private static (int, int) ParseSize(string s)
    {
        var p = s.ToLowerInvariant().Split('x');
        if (p.Length != 2 || !int.TryParse(p[0], out int w) || !int.TryParse(p[1], out int h) || w < 16 || h < 16)
            throw new ArgumentException($"Resolução inválida: {s} (use por exemplo 1280x720)");
        return (w, h);
    }
}
