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

        // 1) Reserva um núcleo físico inteiro para o host; o app fica com os outros.
        CorePlan plan = CoreAffinity.Plan(opt.Core);
        Console.WriteLine(plan.Description);
        CoreAffinity.PinSelf(plan);

        // 2) Sobe o app como subprocesso e espera a janela dele.
        using var app = TargetApp.Launch(opt, plan);
        try
        {
            app.WaitForWindow(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 3;
        }

        // 3) Limitador de FPS / frameskip / framelock: injeta a DLL que intercepta o Present do app.
        using var stats = new HookStats(app.Process.Id);
        if (opt.WantsHook)
        {
            string? why = Injector.Inject(app.Process.Id);
            if (why == null)
                Console.WriteLine($"Hook ativo no app: limite {(opt.FpsLimit > 0 ? opt.FpsLimit + " fps" : "off")}, " +
                                  $"frameskip {opt.FrameSkip}, framelock {(opt.FrameLock > 0 ? opt.FrameLock + " fps" : "off")}.");
            else
                Console.Error.WriteLine("Aviso: hook NÃO instalado — " + why);
        }

        // 4) Janela de saída; o app é forçado à resolução de origem por trás dela.
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Console.WriteLine($"Rodando {opt.SrcW}x{opt.SrcH} → {opt.DstW}x{opt.DstH}. Ctrl+Alt+Q para sair.");
        Application.Run(new OutputWindow(opt, app, plan, stats));
        return 0;
    }
}
