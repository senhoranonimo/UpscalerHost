using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace UpscalerHost;

/// <summary>Injeta UpscalerHook.dll no app (CreateRemoteThread + LoadLibraryW).</summary>
internal static class Injector
{
    private const uint PROCESS_ACCESS = 0x0002 | 0x0008 | 0x0010 | 0x0020 | 0x0400 | 0x1000; // CREATE_THREAD|VM_OP|VM_READ|VM_WRITE|QUERY|QUERY_LIMITED
    private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_RELEASE = 0x8000, PAGE_READWRITE = 0x04;

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr VirtualAllocEx(IntPtr p, IntPtr addr, UIntPtr size, uint type, uint prot);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool VirtualFreeEx(IntPtr p, IntPtr addr, UIntPtr size, uint type);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteProcessMemory(IntPtr p, IntPtr addr, byte[] buf, UIntPtr size, out UIntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateRemoteThread(IntPtr p, IntPtr attr, UIntPtr stack, IntPtr start, IntPtr param, uint flags, out uint id);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeThread(IntPtr h, out uint code);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr mod, string name);
    [DllImport("kernel32.dll")] private static extern bool IsWow64Process(IntPtr h, out bool wow64);

    public const string DllName = "UpscalerHook.dll";

    public static string DllPath => Path.Combine(AppContext.BaseDirectory, DllName);

    /// <summary>O processo tem este módulo carregado (ex.: dxgi.dll)? Falso se não der para ler.</summary>
    public static bool HasModule(int pid, string moduleName)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            foreach (System.Diagnostics.ProcessModule m in p.Modules)
                if (string.Equals(m.ModuleName, moduleName, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { }
        return false;
    }

    /// <summary>Devolve null se deu certo, ou o motivo da falha.</summary>
    public static string? Inject(int pid)
    {
        string dll = DllPath;
        if (!File.Exists(dll)) return $"{DllName} não encontrada em {AppContext.BaseDirectory}.";

        IntPtr proc = OpenProcess(PROCESS_ACCESS, false, pid);
        if (proc == IntPtr.Zero)
            return $"Sem permissão para abrir o app (erro {Marshal.GetLastWin32Error()}). Programas de administrador exigem rodar o host como administrador.";

        IntPtr mem = IntPtr.Zero, thread = IntPtr.Zero;
        try
        {
            if (IsWow64Process(proc, out bool is32) && is32)
                return "O app é de 32 bits; a UpscalerHook.dll é x64. Limitador/skip/lock indisponíveis neste app.";

            byte[] path = System.Text.Encoding.Unicode.GetBytes(dll + "\0");
            mem = VirtualAllocEx(proc, IntPtr.Zero, (UIntPtr)path.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (mem == IntPtr.Zero) return $"VirtualAllocEx falhou (erro {Marshal.GetLastWin32Error()}).";
            if (!WriteProcessMemory(proc, mem, path, (UIntPtr)path.Length, out _))
                return $"WriteProcessMemory falhou (erro {Marshal.GetLastWin32Error()}).";

            // kernel32 é carregada no mesmo endereço em todos os processos x64 da sessão.
            IntPtr loadLib = GetProcAddress(GetModuleHandleW("kernel32.dll"), "LoadLibraryW");
            thread = CreateRemoteThread(proc, IntPtr.Zero, UIntPtr.Zero, loadLib, mem, 0, out _);
            if (thread == IntPtr.Zero) return $"CreateRemoteThread falhou (erro {Marshal.GetLastWin32Error()}); o app pode ter proteção anti-injeção.";

            if (WaitForSingleObject(thread, 10000) != 0) return "Tempo esgotado carregando a DLL no app.";
            if (!GetExitCodeThread(thread, out uint code) || code == 0) return "O app recusou carregar a DLL (LoadLibrary devolveu 0).";
            return null;
        }
        finally
        {
            if (thread != IntPtr.Zero) CloseHandle(thread);
            if (mem != IntPtr.Zero) VirtualFreeEx(proc, mem, UIntPtr.Zero, MEM_RELEASE);
            CloseHandle(proc);
        }
    }
}

/// <summary>Estado do modo direto publicado pela DLL (ver struct Shared em native/hook.cpp).</summary>
internal readonly record struct DirectInfo(uint Status, uint Gen, ulong Handle, uint W, uint H, uint ResFmt, uint ViewFmt,
                                           uint Ack, uint AckGen, ulong Frames, ulong Dropped);

/// <summary>
/// Blocos de memória compartilhada com a DLL, um por processo injetado (apps Chromium/Electron/Unity renderizam
/// em um processo filho). Escolhe como "ativo" o processo que mais chama Present e usa o bloco dele.
/// </summary>
internal sealed class HookStats : IDisposable
{
    private sealed class Link
    {
        public int Pid;
        public MemoryMappedFile? Mmf;
        public MemoryMappedViewAccessor? View;
        public long NextTry;
        public ulong LastPresented, LastSkipped, Total;
        public bool Failed;
    }

    private readonly List<Link> _links = new();
    private Link? _active;
    private long _lastTick;

    public bool Connected => _links.Any(l => l.View != null);
    public bool HookFailed => _links.Count > 0 && _links.All(l => l.Failed);
    public int ActivePid => _active?.Pid ?? 0;
    public string LinkSummary => _links.Count == 0 ? "nenhum" :
        string.Join(", ", _links.Select(l => $"{l.Pid}{(l.Failed ? "(falhou)" : l.View == null ? "(sem bloco)" : $"({l.Total} Present)")}"));
    public double RealFps { get; private set; }
    public double SkippedFps { get; private set; }
    public ulong Forced { get; private set; }

    public HookStats() { }

    public void AddPid(int pid)
    {
        lock (_links) { if (!_links.Any(l => l.Pid == pid)) _links.Add(new Link { Pid = pid }); }
    }

    private static bool TryConnect(Link l)
    {
        if (l.View != null) return true;
        long now = Environment.TickCount64;
        if (now < l.NextTry) return false;
        l.NextTry = now + 500;
        try
        {
            l.Mmf = MemoryMappedFile.OpenExisting($"Local\\UpscalerHostStats_{l.Pid}", MemoryMappedFileRights.ReadWrite);
            l.View = l.Mmf.CreateViewAccessor(0, 128, MemoryMappedFileAccess.ReadWrite);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Atualiza os blocos e escolhe o processo ativo (o que mais chamou Present).</summary>
    private Link? PickActive()
    {
        Link? best = null;
        lock (_links)
        {
            foreach (var l in _links)
            {
                if (!TryConnect(l)) continue;
                ulong total = l.View!.ReadUInt64(24);
                l.Failed = total == ulong.MaxValue;
                l.Total = l.Failed ? 0 : total;
                if (!l.Failed && l.Total > 0 && (best == null || l.Total > best.Total)) best = l;
            }
        }
        if (best != _active)
        {
            _active = best;
            if (best != null) Log.Info($"Processo ativo do hook: PID {best.Pid} (é o que chama Present).");
        }
        return _active;
    }

    public void Poll()
    {
        var a = PickActive();
        long now = Environment.TickCount64;
        if (a == null) { RealFps = SkippedFps = 0; Forced = 0; _lastTick = now; return; }

        ulong presented = a.View!.ReadUInt64(0), skipped = a.View.ReadUInt64(8);
        Forced = a.View.ReadUInt64(16);
        if (_lastTick != 0 && now > _lastTick)
        {
            double sec = (now - _lastTick) / 1000.0;
            RealFps = presented >= a.LastPresented ? (presented - a.LastPresented) / sec : 0;
            SkippedFps = skipped >= a.LastSkipped ? (skipped - a.LastSkipped) / sec : 0;
        }
        a.LastPresented = presented; a.LastSkipped = skipped; _lastTick = now;
    }

    /// <summary>Lê o estado do modo direto do processo ativo (geração lida antes e depois para evitar leitura no meio de uma troca).</summary>
    public DirectInfo? ReadDirect()
    {
        var a = _active ?? PickActive();
        if (a?.View == null) return null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint gen1 = a.View.ReadUInt32(36);
            var d = new DirectInfo(
                a.View.ReadUInt32(32), gen1, a.View.ReadUInt64(40), a.View.ReadUInt32(48), a.View.ReadUInt32(52),
                a.View.ReadUInt32(56), a.View.ReadUInt32(60), a.View.ReadUInt32(64), a.View.ReadUInt32(68),
                a.View.ReadUInt64(72), a.View.ReadUInt64(80));
            if (a.View.ReadUInt32(36) == gen1) return d;
        }
        return null;
    }

    /// <summary>Confirma (1) ou recusa (2) a textura compartilhada da geração <paramref name="gen"/> (no processo ativo).</summary>
    public void SetAck(uint gen, uint ack)
    {
        var a = _active;
        if (a?.View == null) return;
        a.View.Write(68, gen);
        System.Threading.Thread.MemoryBarrier();
        a.View.Write(64, ack);
    }

    /// <summary>Liga/desliga o roll-up em todos os processos com hook.</summary>
    public void SetRollUp(bool on)
    {
        lock (_links) { foreach (var l in _links) { try { l.View?.Write(92, on ? 1u : 0u); } catch { } } }
    }

    public void Dispose()
    {
        lock (_links) { foreach (var l in _links) { l.View?.Dispose(); l.Mmf?.Dispose(); } }
    }
}

/// <summary>
/// Injeta a UpscalerHook.dll no processo principal do app e nos processos dele que usam o DXGI
/// (em apps Chromium/NW.js/Electron quem chama Present é o processo de GPU, não o principal).
/// </summary>
internal sealed class HookManager
{
    private readonly TargetApp _app;
    private readonly HookStats _stats;
    private readonly Options _opt;
    private readonly HashSet<int> _done = new();
    private readonly Dictionary<int, long> _noDxgiUntil = new();

    public HookManager(Options opt, TargetApp app, HookStats stats) { _opt = opt; _app = app; _stats = stats; }

    public void Scan()
    {
        if (!_opt.WantsHook) return;
        long now = Environment.TickCount64;
        foreach (int pid in _app.FamilyPids())
        {
            if (_done.Contains(pid)) continue;
            bool main = pid == _app.Process.Id;
            if (!main)
            {
                if (_noDxgiUntil.TryGetValue(pid, out long until) && now < until) continue;
                if (!Injector.HasModule(pid, "dxgi.dll")) { _noDxgiUntil[pid] = now + 3000; continue; }
            }
            _done.Add(pid);
            string? why = Injector.Inject(pid);
            string name = "?"; try { using var p = System.Diagnostics.Process.GetProcessById(pid); name = p.ProcessName; } catch { }
            if (why == null)
            {
                _stats.AddPid(pid);
                string msg = $"Hook injetado em {name} (PID {pid}{(main ? ", processo principal" : "")}): limite {(_opt.FpsLimit > 0 ? _opt.FpsLimit + " fps" : "off")}, " +
                             $"frameskip {_opt.FrameSkip}, framelock {(_opt.FrameLock > 0 ? _opt.FrameLock + " fps" : "off")}, modo direto {(_opt.WantsDirect ? "pedido" : "off")}.";
                Console.WriteLine(msg); Log.Info(msg);
            }
            else Log.Warn($"Hook NÃO instalado em {name} (PID {pid}) — {why}");
        }
    }
}
