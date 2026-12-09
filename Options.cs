namespace UpscalerHost;

internal sealed class Options
{
    public string ExePath = "";
    public List<string> AppArgs = new();

    public int SrcW = 1280, SrcH = 720;     // resolução em que o app renderiza
    public int DstW = 1366, DstH = 768;     // resolução de saída
    public bool Bicubic = true;             // filtro preferido na GPU
    public bool CpuAssist = true;           // CPU ajuda quando a GPU não dá conta
    public double GpuBudgetMs = 4.0;        // orçamento de GPU para o passe de upscale
    public int Core = -1;                   // índice do núcleo físico reservado (-1 = o último)
    public bool VSync = true;
    public bool KeepAppOnExit = false;

    // Forçados no app (via DLL injetada no Present do DXGI)
    public double FpsLimit = 0;     // 0 = sem limite
    public int FrameSkip = 0;       // quadros pulados entre dois desenhados (0 = nenhum)
    public double FrameLock = 0;    // mínimo de quadros reais/s que o frameskip não pode pular (0 = desligado)
    public bool NoInject = false;   // não injeta a DLL (limitador/skip/lock ficam desativados no app)

    // Captura: "auto" = tenta receber o quadro direto do app (hook) e cai para Desktop Duplication;
    // "hook" = idem (mesmo comportamento, só sinaliza a intenção); "dd" = sempre Desktop Duplication.
    public string Capture = "auto";
    public bool Eco = false;        // modo econômico: bilinear, sem ajuda da CPU
    // Janela de saída: "screen" = sem borda cobrindo o monitor inteiro, "work" = sem borda na área de trabalho
    // (sem a barra de tarefas), "none" = janela fixa do tamanho de --dst no canto da tela.
    public string Fit = "work";
    public bool FitExplicit = false, DstExplicit = false;
    public double FrameTest = 0;        // segundos entre calibrações do frame teste (0 = desligado)
    public bool LimitWait = false;      // o limite segura o app no Present (padrão: o app roda solto e os quadros extras viram "falsos")
    public bool Resize = false;         // força a janela do app em --src (desligado por padrão)
    public bool NoChromiumFlags = false;   // não adiciona flags contra a oclusão a apps NW.js/Electron
    public bool NoLog = false;
    public string? LogDir = null;
    public bool AutoFpsLimit = false;   // o limite foi imposto pelo modo direto (o app deixa de bloquear no vsync)

    public const string Usage = @"
Uso:
  UpscalerHost [opções] -- <app.exe> [argumentos do app]

Opções:
  --src 1280x720        resolução em que o app é forçado a rodar (padrão 1280x720)
  --dst 1366x768        tamanho fixo da janela de saída; implica --fit none (padrão 1366x768)
  --fit work|screen|none  janela de saída sem borda: work = área de trabalho, como maximizar (padrão),
                        screen = cobre o monitor inteiro (inclusive a barra de tarefas), none = tamanho fixo de --dst.
                        A imagem se ajusta ao tamanho real da janela mantendo a proporção.
  --filter bicubic|bilinear   filtro preferido (padrão bicubic)
  --no-cpu-assist       não deixa a CPU ajudar quando a GPU estiver sobrecarregada
  --budget <ms>         orçamento de GPU do passe de upscale (padrão 4.0)
  --core <n>            núcleo físico a reservar (padrão: o último)
  --no-vsync            desliga o V-Sync da saída
  --keep-app            não encerra o app quando o host fechar
  --capture auto|hook|dd  de onde vem o quadro do app (padrão auto):
                        hook/auto = o hook entrega o quadro direto, o app não apresenta a janela dele
                        (uma tela só); cai para dd sozinho se não der (D3D12, formato incomum)
                        dd = captura do desktop (Desktop Duplication), como antes
  --eco                 modo econômico: bilinear, sem ajuda da CPU, só redesenha quando há quadro novo
  --log-dir <pasta>     pasta dos logs (padrão: logs\ ao lado do .exe)
  --no-log              não gera arquivo de log
  --no-chromium-flags   não adiciona flags anti-pausa a apps NW.js/Electron (que o host detecta sozinho)

Forçados no app (injeta UpscalerHook.dll no Present do DXGI):
  --fps-limit <n>       limita o app a n quadros por segundo (padrão: sem limite)
  --frameskip <n>       pula n quadros entre cada quadro desenhado; o app é avisado
                        de que o quadro foi apresentado mesmo quando foi pulado (padrão 0)
  --framelock <n>       mínimo de n quadros reais por segundo que o frameskip NÃO pode pular
  --no-inject           não injeta a DLL (sem limitador/skip/lock no app)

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
                case "--dst": (o.DstW, o.DstH) = ParseSize(Next(args, ref i)); o.DstExplicit = true; break;
                case "--fit":
                    o.Fit = Next(args, ref i).ToLowerInvariant(); o.FitExplicit = true;
                    if (o.Fit is not ("screen" or "work" or "none"))
                        throw new ArgumentException("--fit aceita screen, work ou none.");
                    break;
                case "--filter": o.Bicubic = Next(args, ref i).Equals("bicubic", StringComparison.OrdinalIgnoreCase); break;
                case "--no-cpu-assist": o.CpuAssist = false; break;
                case "--budget": o.GpuBudgetMs = double.Parse(Next(args, ref i), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--core": o.Core = int.Parse(Next(args, ref i)); break;
                case "--no-vsync": o.VSync = false; break;
                case "--keep-app": o.KeepAppOnExit = true; break;
                case "--fps-limit": o.FpsLimit = ParseNum(Next(args, ref i), a); break;
                case "--frameskip": o.FrameSkip = (int)ParseNum(Next(args, ref i), a); break;
                case "--framelock": o.FrameLock = ParseNum(Next(args, ref i), a); break;
                case "--frame-test": o.FrameTest = ParseNum(Next(args, ref i), a); break;
                case "--limit-wait": o.LimitWait = true; break;
                case "--resize": o.Resize = true; break;
                case "--no-inject": o.NoInject = true; break;
                case "--eco": o.Eco = true; break;
                case "--no-chromium-flags": o.NoChromiumFlags = true; break;
                case "--no-log": o.NoLog = true; break;
                case "--log-dir": o.LogDir = Next(args, ref i); break;
                case "--capture":
                    o.Capture = Next(args, ref i).ToLowerInvariant();
                    if (o.Capture is not ("auto" or "hook" or "dd"))
                        throw new ArgumentException("--capture aceita auto, hook ou dd.");
                    break;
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
        o.Validate();
        return o;
    }

    /// <summary>O host quer receber o quadro direto do app (precisa do hook).</summary>
    public bool WantsDirect => !NoInject && Capture != "dd";

    public bool WantsHook => !NoInject && (FpsLimit > 0 || FrameSkip > 0 || FrameLock > 0 || FrameTest > 0 || WantsDirect);

    private void Validate()
    {
        if (Eco) { Bicubic = false; CpuAssist = false; }
        if (DstExplicit && !FitExplicit) Fit = "none";   // quem pede um --dst quer esse tamanho
        if (NoInject && Capture == "hook")
        {
            Console.Error.WriteLine("Aviso: --capture hook precisa do hook; com --no-inject usando --capture dd.");
            Capture = "dd";
        }
        // No modo direto o app não apresenta mais a janela dele, então deixa de ser freado pelo vsync.
        // Sem um limite o app rodaria solto, gastando CPU à toa: usa 60 fps como padrão.
        if (WantsDirect && FpsLimit <= 0) { FpsLimit = 60; AutoFpsLimit = true; }
        if (FrameSkip < 0) throw new ArgumentException("--frameskip não pode ser negativo.");
        if (FrameSkip > 0 && FpsLimit <= 0 && FrameLock > 0 && FrameLock > 1000)
            throw new ArgumentException("--framelock muito alto.");
        if (FpsLimit > 0 && FrameLock > FpsLimit)
        {
            Console.Error.WriteLine($"Aviso: --framelock {FrameLock} é maior que --fps-limit {FpsLimit}; usando {FpsLimit}.");
            FrameLock = FpsLimit;
        }
        if (FrameLock > 0 && FrameSkip == 0)
            Console.Error.WriteLine("Aviso: --framelock só faz efeito junto com --frameskip (sem skip nenhum quadro é pulado).");
    }

    private static double ParseNum(string s, string opt)
    {
        if (!double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) || v < 0 || double.IsNaN(v) || double.IsInfinity(v))
            throw new ArgumentException($"Valor inválido para {opt}: {s}");
        return v;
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
