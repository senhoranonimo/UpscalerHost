using System.Diagnostics;
using System.Windows.Forms;
using static UpscalerHost.NativeMethods;

namespace UpscalerHost;

/// <summary>
/// Janela de saída sem borda (cobre o monitor ou a área de trabalho, ou tem tamanho fixo), por cima do app.
/// Não rouba o foco (o teclado continua indo para o app), é excluída da captura e repassa o mouse ao app
/// com as coordenadas convertidas. A imagem se ajusta ao tamanho real da janela mantendo a proporção.
/// </summary>
internal sealed class OutputWindow : Form
{
    private readonly Options _opt;
    private readonly TargetApp _app;
    private readonly CorePlan _plan;
    private Renderer? _renderer;
    private Thread? _loop;
    private volatile bool _running;
    private int _appOriginX, _appOriginY;
    private const int HotkeyId = 1, RollUpHotkeyId = 2;
    private bool _rollUp;

    private readonly HookStats _stats;
    private readonly HookManager _hooks;
    private volatile bool _scanning;

    public OutputWindow(Options opt, TargetApp app, CorePlan plan, HookStats stats, HookManager hooks)
    {
        _opt = opt; _app = app; _plan = plan; _stats = stats; _hooks = hooks;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = System.Drawing.Color.Black;
        AutoScaleMode = AutoScaleMode.None;   // o tamanho é definido em pixels físicos por SetWindowPos, sem escala do WinForms
        SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint, true);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        // Fora da captura: a duplicação vê o app e não esta janela
        if (!SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE))
            throw new InvalidOperationException("Esta função exige Windows 10 versão 2004 ou mais nova.");

        RegisterHotKey(Handle, HotkeyId, MOD_CONTROL | MOD_ALT, (uint)Keys.Q);
        if (_opt.WantsHook) RegisterHotKey(Handle, RollUpHotkeyId, MOD_CONTROL | MOD_ALT, (uint)Keys.R);

        // Posiciona a janela de saída em pixels físicos (sem passar pela escala de DPI do WinForms)
        var scr = Screen.PrimaryScreen!.Bounds;
        var work = Screen.PrimaryScreen!.WorkingArea;
        System.Drawing.Rectangle target = _opt.Fit switch
        {
            "work" => work,
            "none" => new System.Drawing.Rectangle(scr.Left, scr.Top, _opt.DstW, _opt.DstH),
            _ => scr
        };
        SetWindowPos(Handle, HWND_TOPMOST, target.Left, target.Top, target.Width, target.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        GetClientRect(Handle, out var wr);
        int winW = wr.Right - wr.Left, winH = wr.Bottom - wr.Top;
        uint dpi = 96; try { dpi = GetDpiForWindow(Handle); } catch { }
        Log.Info($"Janela de saída: modo {_opt.Fit}, monitor {scr.Width}x{scr.Height}, área de trabalho {work.Width}x{work.Height}, " +
                 $"alvo {target.Width}x{target.Height} em ({target.Left},{target.Top}), área cliente real {winW}x{winH}, DPI {dpi} ({dpi * 100 / 96}%).");
        if (winW < 16 || winH < 16) throw new InvalidOperationException($"Janela de saída com tamanho inválido ({winW}x{winH}).");

        // Coloca o app em 720p no canto da área da janela de saída (atrás dela)
        int cw, ch;
        if (_opt.Resize)
        {
            (cw, ch) = _app.Layout(target.Left, target.Top, _opt.SrcW, _opt.SrcH);
            Log.Info($"Janela do app ajustada: pedido {_opt.SrcW}x{_opt.SrcH}, área cliente resultante {cw}x{ch}.");
        }
        else
        {
            (cw, ch) = _app.ClientSize();
            Log.Info($"Redimensionamento desligado (use --resize para forçar): o app fica com a área cliente {cw}x{ch}.");
        }
        if (cw != _opt.SrcW || ch != _opt.SrcH)
        {
            if (cw >= 160 && ch >= 90)
            {
                // O app não aceitou o tamanho pedido: captura a área cliente inteira, do jeito que ficou, em vez de cortar.
                Log.Info($"O app tem {_opt.SrcW}x{_opt.SrcH} pedido, mas a área cliente real é {cw}x{ch}; usando a área cliente real {cw}x{ch} como origem " +
                         "(a imagem será ajustada a essa proporção, sem cortar).");
                _opt.SrcW = cw; _opt.SrcH = ch;
            }
            else
                Log.Warn($"Aviso: o app ficou com área cliente {cw}x{ch}, tamanho inválido; mantendo {_opt.SrcW}x{_opt.SrcH}.");
        }
        var origin = new POINT { X = 0, Y = 0 };
        ClientToScreen(_app.Hwnd, ref origin);
        _appOriginX = origin.X; _appOriginY = origin.Y;

        _renderer = new Renderer(_opt, _stats, winW, winH) { CaptureX = _appOriginX, CaptureY = _appOriginY };
        _renderer.Initialize(Handle);

        _running = true;
        _loop = new Thread(RenderLoop) { IsBackground = true, Name = "render", Priority = ThreadPriority.AboveNormal };
        _loop.Start();
    }

    /// <summary>CPU usada pelos processos do app desde a última chamada, em segundos de CPU (soma da família).</summary>
    private double FamilyCpuDelta(Dictionary<int, TimeSpan> last)
    {
        double total = 0;
        foreach (int pid in _app.FamilyPids())
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                TimeSpan t = p.TotalProcessorTime;
                if (last.TryGetValue(pid, out var prev)) total += (t - prev).TotalSeconds;
                last[pid] = t;
            }
            catch { }
        }
        return total;
    }

    /// <summary>Leitura de disco do app desde a última chamada (bytes e operações, soma da família).</summary>
    private (double Bytes, double Ops) FamilyIoDelta(Dictionary<int, (ulong B, ulong O)> last)
    {
        double bytes = 0, ops = 0;
        foreach (int pid in _app.FamilyPids())
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!GetProcessIoCounters(p.Handle, out var io)) continue;
                if (last.TryGetValue(pid, out var prev)) { bytes += io.ReadTransferCount - prev.B; ops += io.ReadOperationCount - prev.O; }
                last[pid] = (io.ReadTransferCount, io.ReadOperationCount);
            }
            catch { }
        }
        return (Math.Max(0, bytes), Math.Max(0, ops));
    }

    private void RenderLoop()
    {
        var sw = Stopwatch.StartNew();
        long lastStats = 0; int frames = 0;
        double minInterval = _opt.FpsLimit > 0 ? 1000.0 / _opt.FpsLimit : 0;  // limita também a saída
        double nextFrameAt = 0;
        var self = Process.GetCurrentProcess();
        TimeSpan lastHostCpu = self.TotalProcessorTime;
        var famCpu = new Dictionary<int, TimeSpan>();   // CPU acumulada por processo do app (soma da família)
        FamilyCpuDelta(famCpu);                          // só registra os valores iniciais
        var famIo = new Dictionary<int, (ulong B, ulong O)>();
        FamilyIoDelta(famIo);
        long lastWallMs = 0;
        ulong lastDelivered = 0, lastDropped = 0;
        Log.Info("Laço de renderização iniciado.");
        try
        {
            while (_running)
            {
                if (_app.HasExited) { BeginInvoke(Close); return; }

                if (minInterval > 0)
                {
                    double wait = nextFrameAt - sw.Elapsed.TotalMilliseconds;
                    if (wait > 1) Thread.Sleep((int)(wait - 1));
                    while (sw.Elapsed.TotalMilliseconds < nextFrameAt) Thread.SpinWait(50);
                    double now = sw.Elapsed.TotalMilliseconds;
                    nextFrameAt = Math.Max(nextFrameAt + minInterval, now);  // sem rajada após atraso
                }

                if (_renderer!.RenderFrame()) frames++;

                // Mantém a afinidade do app (ele pode ter criado filhos) e acompanha a janela
                long t = sw.ElapsedMilliseconds;
                if (t - lastStats >= 1000)
                {
                    CoreAffinity.ApplyToApp(_app.Process, _plan);
                    _app.RefreshWindow();
                    _stats.Poll();

                    // ---- Linha de log por segundo ----
                    double secs = Math.Max(0.001, (t - lastWallMs) / 1000.0);
                    self.Refresh();
                    TimeSpan hostCpu = self.TotalProcessorTime;
                    double hostPct = (hostCpu - lastHostCpu).TotalSeconds / secs * 100.0;
                    double appPct = FamilyCpuDelta(famCpu) / secs * 100.0;
                    var (ioB, ioO) = FamilyIoDelta(famIo);
                    lastHostCpu = hostCpu; lastWallMs = t;

                    // Procura processos novos do app que precisem do hook (fora da thread de render: injetar pode demorar)
                    if (_opt.WantsHook && !_scanning)
                    {
                        _scanning = true;
                        Task.Run(() => { try { _hooks.Scan(); } catch (Exception ex) { Log.Warn("Varredura de hooks falhou: " + ex.Message); } finally { _scanning = false; } });
                    }

                    string hookLine = "";
                    if (_opt.WantsHook)
                    {
                        var di = _stats.ReadDirect();
                        ulong del = di?.Frames ?? 0, drp = di?.Dropped ?? 0;
                        double dDel = del >= lastDelivered ? (del - lastDelivered) / secs : 0;
                        double dDrp = drp >= lastDropped ? (drp - lastDropped) / secs : 0;
                        hookLine = _stats.HookFailed ? $" | HOOK FALHOU ({_stats.LinkSummary})"
                                 : !_stats.Connected ? " | hook: aguardando o bloco da DLL"
                                 : _stats.ActivePid == 0 ? $" | hook: nenhum processo chamou Present ainda (hook em: {_stats.LinkSummary})"
                                 : $" | app (PID {_stats.ActivePid}): {_stats.RealFps:0.0} reais + {_stats.SkippedFps:0.0} pulados/s, forçados {_stats.Forced}" +
                                   $" | entregues ao host {dDel:0.0}/s, descartados {dDrp:0.0}/s | hook em: {_stats.LinkSummary}";
                        lastDelivered = del; lastDropped = drp;
                    }
                    Log.Info($"{_renderer.DrainPerf(secs)} | CPU host {hostPct:0}% app(todos os processos) {appPct:0}% (100% = 1 núcleo) | disco(leitura do app) {ioB / secs / 1048576.0:0.0} MB/s {ioO / secs:0} ops/s{hookLine}");
                    string hook = !_opt.WantsHook ? ""
                        : _stats.HookFailed ? " | hook: FALHOU"
                        : !_stats.Connected ? " | hook: aguardando"
                        : $" | app: {_stats.RealFps:0} reais + {_stats.SkippedFps:0} pulados /s, forçados {_stats.Forced}";
                    Console.Title = $"UpscalerHost | saída {frames} fps | {_renderer.Stats}{hook}";
                    frames = 0; lastStats = t;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Erro no laço de renderização.", ex);
            try { BeginInvoke(Close); } catch { }
        }
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_DPICHANGED:   // não deixa o WinForms redimensionar a janela (o tamanho é físico e fixo)
                return;
            case WM_HOTKEY when m.WParam.ToInt32() == HotkeyId:
                Close();
                return;
            case WM_HOTKEY when m.WParam.ToInt32() == RollUpHotkeyId:
                _rollUp = !_rollUp;
                _stats.SetRollUp(_rollUp);
                Log.Info(_rollUp ? "ROLL-UP LIGADO (Ctrl+Alt+R): limite 30, frameskip 29, framelock 1 (~1 quadro real por segundo)." : "Roll-up desligado: configuração normal restaurada.");
                return;
            case WM_MOUSEACTIVATE:
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            case 0x0200: // WM_MOUSEMOVE
            case 0x0201: case 0x0202: case 0x0203: // botão esquerdo
            case 0x0204: case 0x0205: case 0x0206: // botão direito
            case 0x0207: case 0x0208: case 0x0209: // botão do meio
                ForwardMouse(m.Msg, m.WParam, m.LParam, wheel: false);
                return;
            case 0x020A: // WM_MOUSEWHEEL (lParam em coordenadas de tela)
                ForwardMouse(m.Msg, m.WParam, m.LParam, wheel: true);
                return;
        }
        base.WndProc(ref m);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private void ForwardMouse(int msg, IntPtr wParam, IntPtr lParam, bool wheel)
    {
        if (_app.Hwnd == IntPtr.Zero) return;

        int x, y;
        if (wheel)
        {
            x = (short)(lParam.ToInt64() & 0xFFFF) - Left;
            y = (short)((lParam.ToInt64() >> 16) & 0xFFFF) - Top;
        }
        else
        {
            x = (short)(lParam.ToInt64() & 0xFFFF);
            y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        }

        // Coordenadas da janela -> coordenadas do app, descontando as barras pretas (letterbox)
        var rd = _renderer;
        if (rd == null) return;
        int ax = Math.Clamp((x - rd.OutX) * rd.SrcW / Math.Max(1, rd.OutW), 0, rd.SrcW - 1);
        int ay = Math.Clamp((y - rd.OutY) * rd.SrcH / Math.Max(1, rd.OutH), 0, rd.SrcH - 1);

        IntPtr lp = wheel
            ? (IntPtr)(((_appOriginY + ay) << 16) | ((_appOriginX + ax) & 0xFFFF))
            : (IntPtr)((ay << 16) | (ax & 0xFFFF));
        PostMessageW(_app.Hwnd, msg, wParam, lp);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _running = false;
        _loop?.Join(500);
        UnregisterHotKey(Handle, HotkeyId);
        UnregisterHotKey(Handle, RollUpHotkeyId);
        _renderer?.Dispose();
        base.OnFormClosing(e);
    }
}
