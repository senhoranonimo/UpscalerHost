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

/// <summary>Bloco de memória compartilhada com a DLL: contadores do hook e handshake do modo direto.</summary>
internal sealed class HookStats : IDisposable
{
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _view;
    private readonly string _name;
    private ulong _lastPresented, _lastSkipped; private long _lastTick;

    public bool Connected => _view != null;
    public bool HookFailed { get; private set; }
    public double RealFps { get; private set; }
    public double SkippedFps { get; private set; }
    public ulong Forced { get; private set; }

    public HookStats(int pid) { _name = $"Local\\UpscalerHostStats_{pid}"; }

    public bool TryConnect()
    {
        if (_view != null) return true;
        try
        {
            _mmf = MemoryMappedFile.OpenExisting(_name, MemoryMappedFileRights.ReadWrite);
            _view = _mmf.CreateViewAccessor(0, 128, MemoryMappedFileAccess.ReadWrite);
            return true;
        }
        catch { return false; }
    }

    public void Poll()
    {
        if (!TryConnect()) return;
        ulong presented = _view!.ReadUInt64(0), skipped = _view.ReadUInt64(8), forced = _view.ReadUInt64(16), total = _view.ReadUInt64(24);
        HookFailed = total == ulong.MaxValue;
        Forced = forced;

        long now = Environment.TickCount64;
        if (_lastTick != 0 && now > _lastTick)
        {
            double s = (now - _lastTick) / 1000.0;
            RealFps = (presented - _lastPresented) / s;
            SkippedFps = (skipped - _lastSkipped) / s;
        }
        _lastPresented = presented; _lastSkipped = skipped; _lastTick = now;
    }

    /// <summary>Lê o estado do modo direto (geração lida antes e depois para evitar leitura no meio de uma troca).</summary>
    public DirectInfo? ReadDirect()
    {
        if (!TryConnect()) return null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint gen1 = _view!.ReadUInt32(36);
            var d = new DirectInfo(
                _view.ReadUInt32(32), gen1, _view.ReadUInt64(40), _view.ReadUInt32(48), _view.ReadUInt32(52),
                _view.ReadUInt32(56), _view.ReadUInt32(60), _view.ReadUInt32(64), _view.ReadUInt32(68),
                _view.ReadUInt64(72), _view.ReadUInt64(80));
            if (_view.ReadUInt32(36) == gen1) return d;
        }
        return null;
    }

    /// <summary>Confirma (1) ou recusa (2) a textura compartilhada da geração <paramref name="gen"/>.</summary>
    public void SetAck(uint gen, uint ack)
    {
        if (!TryConnect()) return;
        _view!.Write(68, gen);
        System.Threading.Thread.MemoryBarrier();
        _view.Write(64, ack);
    }

    public void Dispose() { _view?.Dispose(); _mmf?.Dispose(); }
}
