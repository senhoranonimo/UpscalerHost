using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using static UpscalerHost.NativeMethods;

namespace UpscalerHost;

/// <summary>
/// O aplicativo rodando como subprocesso do host. Se o executável for só um launcher
/// (abre o jogo real em outro processo e encerra), o host adota o processo que abrir a janela.
/// </summary>
internal sealed class TargetApp : IDisposable
{
    private readonly Options _opt;
    private readonly CorePlan _plan;
    private readonly string _gameDir;
    private readonly DateTime _launchedAt = DateTime.Now;
    private readonly HashSet<int> _family = new();   // processo lançado + descendentes + processos da mesma pasta
    private readonly List<Process> _originals = new();

    public Process Process { get; private set; }
    public IntPtr Hwnd { get; private set; }
    public int ExitCodeOfLauncher { get; private set; } = int.MinValue;

    private TargetApp(Options opt, CorePlan plan, Process p, string gameDir)
    {
        _opt = opt; _plan = plan; Process = p; _gameDir = gameDir;
        _family.Add(p.Id);
        _originals.Add(p);
    }

    public static TargetApp Launch(Options opt, CorePlan plan)
    {
        string full = Path.GetFullPath(opt.ExePath);
        string dir = Path.GetDirectoryName(full) ?? Environment.CurrentDirectory;
        var psi = new ProcessStartInfo(full)
        {
            UseShellExecute = false,
            WorkingDirectory = dir
        };
        var userArgs = new List<string>(opt.AppArgs);
        if (!opt.NoChromiumFlags && ChromiumFlags.LooksLikeChromiumApp(dir))
        {
            userArgs = ChromiumFlags.Apply(userArgs);
            Log.Info("App baseado em Chromium (NW.js/Electron) detectado: adicionadas flags contra a pausa de janelas cobertas " +
                     $"({string.Join(' ', userArgs.Except(opt.AppArgs))}). Use --no-chromium-flags para desligar.");
        }
        foreach (var a in userArgs) psi.ArgumentList.Add(a);

        // Configuração lida pela UpscalerHook.dll (processos filhos herdam o ambiente)
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        psi.Environment["UH_FPS_LIMIT"] = opt.FpsLimit.ToString("F3", inv);
        psi.Environment["UH_LIMIT_BLOCK"] = opt.LimitWait ? "1" : "0";
        psi.Environment["UH_FRAMETEST"] = opt.FrameTest.ToString("F1", inv);
        psi.Environment["UH_FRAMESKIP"] = opt.FrameSkip.ToString(inv);
        psi.Environment["UH_FRAMELOCK"] = opt.FrameLock.ToString("F3", inv);
        psi.Environment["UH_DIRECT"] = opt.WantsDirect ? "1" : "0";
        if (Log.HookPath != null) psi.Environment["UH_LOG"] = Log.HookPath;

        var p = Process.Start(psi) ?? throw new InvalidOperationException("Não foi possível iniciar o app.");
        CoreAffinity.ApplyToApp(p, plan); // o quanto antes, para os filhos herdarem a afinidade
        return new TargetApp(opt, plan, p, dir);
    }

    public bool HasExited
    {
        get { try { return Process.HasExited; } catch { return true; } }
    }

    /// <summary>Espera a janela do app aparecer, seguindo launchers e processos filhos.</summary>
    public void WaitForWindow(TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        long deadSince = -1;
        bool announced = false;

        while (sw.Elapsed < timeout)
        {
            var (proc, hwnd) = FindWindowedProcess();
            if (proc != null)
            {
                if (proc.Id != Process.Id)
                {
                    Console.WriteLine($"O executável iniciado era um launcher; adotando o processo {proc.ProcessName} (PID {proc.Id}).");
                    Process = proc;
                    CoreAffinity.ApplyToApp(proc, _plan);
                }
                Hwnd = hwnd;
                return;
            }

            if (HasExited)
            {
                if (deadSince < 0)
                {
                    deadSince = sw.ElapsedMilliseconds;
                    try { ExitCodeOfLauncher = Process.ExitCode; } catch { }
                }
                if (!announced)
                {
                    announced = true;
                    Console.WriteLine("O executável encerrou (provável launcher); esperando o jogo abrir a janela em outro processo...");
                }
                // Nada vivo na família depois de 10 s: o app realmente fechou.
                if (sw.ElapsedMilliseconds - deadSince > 10000 && !AnyFamilyAlive())
                    throw new InvalidOperationException(
                        $"O app fechou (código de saída {ExitCodeOfLauncher}) e nenhum processo dele abriu uma janela. " +
                        "Rode o jogo sozinho para ver se abre; ele pode exigir outro modo de execução.");
            }
            Thread.Sleep(150);
        }
        throw new TimeoutException("Nenhuma janela apareceu em 30 s.");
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

        // Primeiro palpite com a moldura padrão do Windows; janelas que desenham a própria moldura
        // (Chromium/NW.js, Electron, launchers) acertam só depois: mede a área cliente real e corrige a diferença.
        var r = new RECT { Left = 0, Top = 0, Right = w, Bottom = h };
        AdjustWindowRectEx(ref r, GetStyle(Hwnd), GetMenu(Hwnd) != IntPtr.Zero, GetExStyle(Hwnd));
        int ow = r.Right - r.Left, oh = r.Bottom - r.Top;
        int cw = 0, ch = 0;
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            SetWindowPos(Hwnd, IntPtr.Zero, x, y, ow, oh, SWP_NOZORDER | SWP_NOACTIVATE);
            Thread.Sleep(350); // dá tempo do app reagir ao resize
            GetClientRect(Hwnd, out var cr);
            cw = cr.Right - cr.Left; ch = cr.Bottom - cr.Top;
            Log.Info($"Ajuste da janela do app, tentativa {attempt}: janela {ow}x{oh} -> área cliente {cw}x{ch} (alvo {w}x{h}).");
            if (cw == w && ch == h) break;
            int nw = ow + (w - cw), nh = oh + (h - ch);
            if (nw < 200 || nh < 150 || (nw == ow && nh == oh)) break;
            ow = nw; oh = nh;
        }
        SetForegroundWindow(Hwnd);
        return (cw, ch);
    }

    /// <summary>Área cliente atual da janela do app (sem forçar tamanho).</summary>
    public (int W, int H) ClientSize()
    {
        GetClientRect(Hwnd, out var cr);
        return (cr.Right - cr.Left, cr.Bottom - cr.Top);
    }

    // ---- Descoberta de processos ----------------------------------------------------------

    /// <summary>PIDs vivos do app: o processo lançado, seus descendentes e processos novos da pasta do jogo.</summary>
    public List<int> FamilyPids()
    {
        GrowFamily();
        var alive = new List<int>();
        foreach (int pid in _family.ToArray())
        {
            try { using var p = Process.GetProcessById(pid); if (!p.HasExited) alive.Add(pid); } catch { }
        }
        return alive;
    }

    private bool AnyFamilyAlive()
    {
        foreach (int pid in _family.ToArray())
        {
            try { using var p = Process.GetProcessById(pid); if (!p.HasExited) return true; } catch { }
        }
        return false;
    }

    /// <summary>Procura, entre o processo lançado, seus descendentes e processos da pasta do jogo, um com janela visível.</summary>
    private (Process? proc, IntPtr hwnd) FindWindowedProcess()
    {
        GrowFamily();

        // O processo lançado vem primeiro; depois os demais.
        var order = new List<int>(_family.Count) { Process.Id };
        foreach (int pid in _family) if (pid != Process.Id) order.Add(pid);

        foreach (int pid in order)
        {
            Process? p = null;
            try
            {
                p = Process.GetProcessById(pid);
                if (p.HasExited) { p.Dispose(); continue; }
                p.Refresh();
                var h = p.MainWindowHandle;
                if (h != IntPtr.Zero && IsWindowVisible(h)) return (p, h);
            }
            catch { }
            if (p != null && p.Id != Process.Id) p.Dispose();
        }
        return (null, IntPtr.Zero);
    }

    private void GrowFamily()
    {
        int self = Environment.ProcessId;
        var all = SnapshotProcesses();
        bool changed;
        do
        {
            changed = false;
            foreach (var e in all)
            {
                if (e.Pid == self || _family.Contains(e.Pid)) continue;

                bool child = _family.Contains(e.ParentPid);
                bool sameDir = !child && IsUnderDir(ImagePath(e.Pid), _gameDir);
                if (!child && !sameDir) continue;
                if (!StartedAfterLaunch(e.Pid)) continue;   // evita PIDs reaproveitados / processos antigos

                _family.Add(e.Pid);
                changed = true;
            }
        } while (changed);
    }

    private bool StartedAfterLaunch(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.StartTime >= _launchedAt.AddSeconds(-2);
        }
        catch { return false; }
    }

    private static bool IsUnderDir(string? path, string dir)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string d = dir.EndsWith(Path.DirectorySeparatorChar) ? dir : dir + Path.DirectorySeparatorChar;
        return path.StartsWith(d, StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct Entry(int Pid, int ParentPid);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public UIntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder name, ref uint size);

    private static List<Entry> SnapshotProcesses()
    {
        var list = new List<Entry>();
        IntPtr snap = CreateToolhelp32Snapshot(0x2 /*TH32CS_SNAPPROCESS*/, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return list;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref e))
            {
                do { list.Add(new Entry((int)e.th32ProcessID, (int)e.th32ParentProcessID)); }
                while (Process32NextW(snap, ref e));
            }
        }
        finally { CloseHandle(snap); }
        return list;
    }

    private static string? ImagePath(int pid)
    {
        IntPtr h = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString(0, (int)size) : null;
        }
        finally { CloseHandle(h); }
    }

    public void Dispose()
    {
        if (!_opt.KeepAppOnExit)
        {
            foreach (int pid in _family)
            {
                try { using var p = Process.GetProcessById(pid); if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            }
        }
        foreach (var p in _originals) { try { p.Dispose(); } catch { } }
        if (!_originals.Contains(Process)) { try { Process.Dispose(); } catch { } }
    }
}
