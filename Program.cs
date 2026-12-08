using System.Windows.Forms;

namespace UpscalerHost;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            Console.Error.WriteLine("Requer Windows 10 versão 2004 (build 19041) ou mais nova.");
            return 1;
        }

        Options opt;
        try
        {
            if (args.Length == 0) { Console.WriteLine(Options.Usage); return 0; }
            opt = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Options.Usage);
            return 2;
        }

        Log.Init(opt);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Exceção não tratada.", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));
        Application.ThreadException += (_, e) => Log.Error("Exceção na interface.", e.Exception);
        Log.Info($"UpscalerHost iniciado. Argumentos: {string.Join(' ', args)}");
        Log.Info($"SO: {Environment.OSVersion}, .NET {Environment.Version}, {Environment.ProcessorCount} processadores lógicos. " +
                 $"{opt.SrcW}x{opt.SrcH} -> {opt.DstW}x{opt.DstH}, captura {opt.Capture}, limite {opt.FpsLimit} fps{(opt.AutoFpsLimit ? " (padrão do modo direto)" : "")}, " +
                 $"frameskip {opt.FrameSkip}, framelock {opt.FrameLock}, eco {opt.Eco}");
        if (Log.Path != null) Console.WriteLine($"Log: {Log.Path}");
        if (opt.AutoFpsLimit) Console.WriteLine("Modo direto: o app deixa de ser freado pelo vsync; usando limite padrão de 60 fps (mude com --fps-limit).");

        // 1) Reserva um núcleo físico inteiro para o host; o app fica com os outros.
        CorePlan plan = CoreAffinity.Plan(opt.Core);
        Console.WriteLine(plan.Description);
        Log.Info(plan.Description);
        CoreAffinity.PinSelf(plan);

        // 2) Sobe o app como subprocesso e espera a janela dele.
        using var app = TargetApp.Launch(opt, plan);
        try
        {
            app.WaitForWindow(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex)
        {
            Log.Error(ex.Message);
            Log.Close();
            return 3;
        }
        Log.Info($"Janela do app encontrada: processo {app.Process.ProcessName} (PID {app.Process.Id}), janela 0x{app.Hwnd.ToInt64():X}.");

        // 3) Limitador de FPS / frameskip / framelock: injeta a DLL que intercepta o Present do app.
        using var stats = new HookStats(app.Process.Id);
        if (opt.WantsHook)
        {
            string? why = Injector.Inject(app.Process.Id);
            if (why == null)
            {
                string msg = $"Hook injetado no app: limite {(opt.FpsLimit > 0 ? opt.FpsLimit + " fps" : "off")}, " +
                             $"frameskip {opt.FrameSkip}, framelock {(opt.FrameLock > 0 ? opt.FrameLock + " fps" : "off")}, " +
                             $"modo direto {(opt.WantsDirect ? "pedido" : "off")}.";
                Console.WriteLine(msg); Log.Info(msg);
            }
            else
                Log.Warn("Aviso: hook NÃO instalado — " + why);
        }

        // 4) Janela de saída; o app é forçado à resolução de origem por trás dela.
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Console.WriteLine($"Rodando {opt.SrcW}x{opt.SrcH} → {opt.DstW}x{opt.DstH}. Ctrl+Alt+Q para sair.");
        Application.Run(new OutputWindow(opt, app, plan, stats));
        Log.Info("UpscalerHost encerrado.");
        Log.Close();
        return 0;
    }
}
