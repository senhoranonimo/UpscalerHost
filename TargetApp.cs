using System.Diagnostics;
using static UpscalerHost.NativeMethods;

namespace UpscalerHost;

/// <summary>O aplicativo rodando como subprocesso do host.</summary>
internal sealed class TargetApp : IDisposable
{
    private readonly Options _opt;
    public Process Process { get; }
    public IntPtr Hwnd { get; private set; }

    private TargetApp(Options opt, Process p) { _opt = opt; Process = p; }

    public static TargetApp Launch(Options opt, CorePlan plan)
    {
        var psi = new ProcessStartInfo(opt.ExePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(opt.ExePath)) ?? Environment.CurrentDirectory
        };
        foreach (var a in opt.AppArgs) psi.ArgumentList.Add(a);

        // Configuração lida pela UpscalerHook.dll (processos filhos herdam, mas só o principal é injetado)
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        psi.Environment["UH_FPS_LIMIT"] = opt.FpsLimit.ToString("F3", inv);
        psi.Environment["UH_FRAMESKIP"] = opt.FrameSkip.ToString(inv);
        psi.Environment["UH_FRAMELOCK"] = opt.FrameLock.ToString("F3", inv);

        var p = Process.Start(psi) ?? throw new InvalidOperationException("Não foi possível iniciar o app.");
        CoreAffinity.ApplyToApp(p, plan); // o quanto antes, para os filhos herdarem a afinidade
        return new TargetApp(opt, p);
    }

    public bool HasExited
    {
        get { try { return Process.HasExited; } catch { return true; } }
    }

    /// <summary>Espera a janela principal do app aparecer.</summary>
    public void WaitForWindow(TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (HasExited) throw new InvalidOperationException("O app fechou antes de abrir uma janela.");
            Process.Refresh();
            var h = Process.MainWindowHandle;
            if (h != IntPtr.Zero && IsWindowVisible(h)) { Hwnd = h; return; }
            Thread.Sleep(100);
        }
        throw new TimeoutException(
            "Nenhuma janela apareceu. Se o app é um launcher que abre outro processo, " +
            "aponte para o executável final do programa.");
    }

    /// <summary>Se o app trocar de janela principal (splash → janela real), acompanha.</summary>
    public void RefreshWindow()
    {
        if (HasExited) return;
        if (Hwnd != IntPtr.Zero && IsWindow(Hwnd)) return;
        Process.Refresh();
        var h = Process.MainWindowHandle;
        if (h != IntPtr.Zero) Hwnd = h;
    }

    /// <summary>Força a área cliente do app para w x h no canto (x, y) do monitor.</summary>
    public (int w, int h) Layout(int x, int y, int w, int h)
    {
        if (IsIconic(Hwnd)) ShowWindow(Hwnd, SW_RESTORE);

        var r = new RECT { Left = 0, Top = 0, Right = w, Bottom = h };
        AdjustWindowRectEx(ref r, GetStyle(Hwnd), GetMenu(Hwnd) != IntPtr.Zero, GetExStyle(Hwnd));
        SetWindowPos(Hwnd, IntPtr.Zero, x, y, r.Right - r.Left, r.Bottom - r.Top, SWP_NOZORDER | SWP_NOACTIVATE);
        Thread.Sleep(300); // dá tempo do app reagir ao resize

        GetClientRect(Hwnd, out var cr);
        SetForegroundWindow(Hwnd);
        return (cr.Right - cr.Left, cr.Bottom - cr.Top);
    }

    public void Dispose()
    {
        if (!_opt.KeepAppOnExit && !HasExited)
        {
            try { Process.Kill(entireProcessTree: true); } catch { }
        }
        Process.Dispose();
    }
}
