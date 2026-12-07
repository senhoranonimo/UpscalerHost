using Vortice.Direct3D11;

namespace UpscalerHost;

/// <summary>
/// Mede quanto tempo a GPU leva para executar o passe de upscale, com consultas de timestamp.
/// Lê os resultados com alguns quadros de atraso para nunca travar a CPU esperando a GPU.
/// </summary>
internal sealed class GpuTimer : IDisposable
{
    private const int N = 4;
    private readonly ID3D11DeviceContext _ctx;
    private readonly ID3D11Query[] _disjoint = new ID3D11Query[N];
    private readonly ID3D11Query[] _t0 = new ID3D11Query[N];
    private readonly ID3D11Query[] _t1 = new ID3D11Query[N];
    private int _write, _read, _count;
    private bool _active;

    public GpuTimer(ID3D11Device device, ID3D11DeviceContext ctx)
    {
        _ctx = ctx;
        for (int i = 0; i < N; i++)
        {
            _disjoint[i] = device.CreateQuery(new QueryDescription(QueryType.TimestampDisjoint));
            _t0[i] = device.CreateQuery(new QueryDescription(QueryType.Timestamp));
            _t1[i] = device.CreateQuery(new QueryDescription(QueryType.Timestamp));
        }
    }

    public void Begin()
    {
        _active = _count < N;
        if (!_active) return; // anel cheio: pula a medição deste quadro
        _ctx.Begin(_disjoint[_write]);
        _ctx.End(_t0[_write]);
    }

    public void End()
    {
        if (!_active) return;
        _ctx.End(_t1[_write]);
        _ctx.End(_disjoint[_write]);
        _write = (_write + 1) % N;
        _count++;
    }

    /// <summary>Devolve os tempos (ms) já disponíveis; -1 quando a medição foi descartada pelo driver.</summary>
    public IEnumerable<double> Poll()
    {
        while (_count > 0)
        {
            int i = _read;
            if (!_ctx.GetData(_disjoint[i], out QueryDataTimestampDisjoint dj)) yield break;
            double ms = -1;
            if (!dj.Disjoint
                && _ctx.GetData(_t0[i], out ulong a)
                && _ctx.GetData(_t1[i], out ulong b))
            {
                ms = (b - a) * 1000.0 / dj.Frequency;
            }
            _read = (_read + 1) % N;
            _count--;
            yield return ms;
        }
    }

    public void Dispose()
    {
        for (int i = 0; i < N; i++) { _disjoint[i].Dispose(); _t0[i].Dispose(); _t1[i].Dispose(); }
    }
}
