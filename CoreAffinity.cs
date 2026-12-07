using System.Diagnostics;
using System.Runtime.InteropServices;
using static UpscalerHost.NativeMethods;

namespace UpscalerHost;

/// <summary>
/// Reserva um núcleo FÍSICO inteiro (com todos os seus threads SMT) para o host
/// e tira esse núcleo do app alvo, que fica com todos os demais.
/// </summary>
internal sealed class CorePlan
{
    public ulong ReservedMask;   // núcleo exclusivo do host (0 = sem reserva)
    public ulong AppMask;        // núcleos do app (0 = não mexer)
    public string Description = "";
}

internal static class CoreAffinity
{
    public static CorePlan Plan(int coreIndex)
    {
        var cores = GetPhysicalCoreMasks();
        if (cores.Count < 2)
            return new CorePlan { Description = "Só há um núcleo físico: não dá para reservar um sem deixar o app sem CPU." };

        int idx = coreIndex < 0 ? cores.Count - 1 : coreIndex;
        if (idx < 0 || idx >= cores.Count)
            throw new ArgumentException($"--core {coreIndex} inválido: a máquina tem {cores.Count} núcleos físicos (0..{cores.Count - 1}).");

        ulong all = 0;
        foreach (var m in cores) all |= m;
        ulong reserved = cores[idx];

        return new CorePlan
        {
            ReservedMask = reserved,
            AppMask = all & ~reserved,
            Description = $"Núcleo físico {idx} de {cores.Count} reservado ao host (máscara 0x{reserved:X}); app em 0x{all & ~reserved:X}."
        };
    }

    public static void PinSelf(CorePlan plan)
    {
        var self = Process.GetCurrentProcess();
        try { self.PriorityClass = ProcessPriorityClass.High; } catch { /* sem permissão: segue em prioridade normal */ }
        if (plan.ReservedMask != 0)
            self.ProcessorAffinity = (IntPtr)(long)plan.ReservedMask;
    }

    public static void ApplyToApp(Process app, CorePlan plan)
    {
        if (plan.AppMask == 0) return;
        try
        {
            if (app.HasExited) return;
            if ((ulong)(long)app.ProcessorAffinity != plan.AppMask)
                app.ProcessorAffinity = (IntPtr)(long)plan.AppMask;
        }
        catch { /* o processo pode ter acabado de fechar, ou negar o acesso */ }
    }

    private static List<ulong> GetPhysicalCoreMasks()
    {
        var result = new List<ulong>();
        uint len = 0;
        GetLogicalProcessorInformation(IntPtr.Zero, ref len);
        if (len > 0)
        {
            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (GetLogicalProcessorInformation(buf, ref len))
                {
                    int size = Marshal.SizeOf<LogicalProcessorInfo>();
                    for (int off = 0; off + size <= len; off += size)
                    {
                        var info = Marshal.PtrToStructure<LogicalProcessorInfo>(buf + off);
                        if (info.Relationship == 0 && info.ProcessorMask != UIntPtr.Zero)
                            result.Add(info.ProcessorMask.ToUInt64());
                    }
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        if (result.Count == 0)
        {
            // Plano B: cada processador lógico conta como um núcleo.
            int n = Math.Min(Environment.ProcessorCount, 64);
            for (int i = 0; i < n; i++) result.Add(1UL << i);
        }
        result.Sort();
        return result;
    }
}
