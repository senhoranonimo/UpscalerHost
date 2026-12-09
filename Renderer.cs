using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace UpscalerHost;

/// <summary>
/// Recebe o quadro do app, escala para a saída e apresenta. O quadro vem de uma de duas fontes:
///  - Direct: o hook (UpscalerHook.dll) copia o back buffer do app para uma textura compartilhada e o app
///    NÃO apresenta a janela dele (uma tela só);
///  - Desktop: Desktop Duplication do monitor (o app apresenta a janela dele, o Windows compõe, o host captura).
/// Começa em Desktop e passa para Direct sozinho quando o hook publica a textura e o host consegue abri-la.
/// </summary>
internal sealed unsafe class Renderer : IDisposable
{
    private enum Source { Desktop, Direct }

    private readonly Options _opt;
    private readonly HookStats _hook;
    private int _srcW, _srcH;
    private readonly int _winW, _winH;       // tamanho real (físico) da janela de saída = da swapchain
    private int _dstW, _dstH;       // retângulo da imagem dentro da janela (mantém a proporção)
    private int _ox, _oy;           // posição desse retângulo na janela (barras pretas)
    private Format _srcFormat = Format.B8G8R8A8_UNorm;

    private ID3D11Device _dev = null!;
    private ID3D11DeviceContext _ctx = null!;
    private IDXGISwapChain1 _swap = null!;
    private ID3D11RenderTargetView _rtv = null!;
    private IDXGIOutputDuplication? _dup;
    private int _outLeft, _outTop;

    // Fonte direta
    private Source _source = Source.Desktop;
    private ID3D11Texture2D? _shared;
    private IDXGIKeyedMutex? _keyed;
    private uint _sharedGen;
    private int _directErrors;
    private long _nextDirectPoll;
    private uint _lastLoggedStatus = uint.MaxValue;

    private ID3D11Texture2D? _srcTex;
    private ID3D11ShaderResourceView? _srcSrv;
    private readonly ID3D11Texture2D?[] _staging = new ID3D11Texture2D?[2];
    private ID3D11Texture2D? _cpuTex;
    private ID3D11ShaderResourceView? _cpuSrv;

    private ID3D11VertexShader _vs = null!;
    private ID3D11PixelShader _psBilinear = null!, _psBicubic = null!, _psCpu = null!;
    private ID3D11SamplerState _sampler = null!;
    private ID3D11Buffer _cb = null!;
    private ID3D11RasterizerState _raster = null!;

    private GpuTimer _timer = null!;
    private readonly AdaptiveSplit _split;
    private CpuBilinear _cpuScaler;
    private uint* _cpuBuf;           // buffer da faixa feita pela CPU
    private int _stagingIdx;
    private bool _stagingPrimed;
    private double _lastCpuMs;

    private bool _hasPresented;
    private long _lastPresentTs;

    // Medições (zeradas a cada DrainPerf)
    private int _pLoops, _pNew, _pDrawn, _pIdle, _pGpuN, _pCpuN;
    private double _pAcq, _pAcqMax, _pDraw, _pDrawMax, _pPresent, _pPresentMax, _pGpu, _pGpuMax, _pCpuStrip, _pCpuStripMax;

    // Posição da área do app na tela (coordenadas de tela) — só usada na fonte Desktop
    public int CaptureX, CaptureY;

    public int SrcW => _srcW;
    public int SrcH => _srcH;
    public int OutX => _ox;
    public int OutY => _oy;
    public int OutW => _dstW;
    public int OutH => _dstH;

    public string Stats { get; private set; } = "";
    public bool IsDirect => _source == Source.Direct;

    public Renderer(Options opt, HookStats hook, int winW, int winH)
    {
        _opt = opt; _hook = hook;
        _srcW = opt.SrcW; _srcH = opt.SrcH;
        _winW = winW; _winH = winH;

        // Maior retângulo com a proporção da origem que cabe na janela, centralizado.
        (_dstW, _dstH, _ox, _oy) = OutputRect.Fit(winW, winH, opt.SrcW, opt.SrcH);
        _split = new AdaptiveSplit(opt.Bicubic, opt.CpuAssist, opt.GpuBudgetMs, _dstH);
        _cpuScaler = new CpuBilinear(_srcW, _srcH, _dstW, _dstH);
        _cpuBuf = (uint*)NativeMemory.AlignedAlloc((nuint)((long)_winW * Math.Max(_winH, _split.MaxRows) * 4), 64);
    }

    public void Initialize(IntPtr hwnd)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
        factory.EnumAdapters1(0, out IDXGIAdapter1 adapter).CheckError();
        try { Log.Info($"GPU do host: {adapter.Description1.Description}"); } catch { }

        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0 }, out _dev!, out _ctx!).CheckError();
        adapter.Dispose();

        var swapDesc = new SwapChainDescription1
        {
            Width = (uint)_winW, Height = (uint)_winH,
            Format = Format.B8G8R8A8_UNorm,
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            SampleDescription = new SampleDescription(1, 0),
            SwapEffect = SwapEffect.FlipDiscard,
            Scaling = Scaling.None,
        };
        _swap = factory.CreateSwapChainForHwnd(_dev, hwnd, swapDesc);
        factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);

        using (var back = _swap.GetBuffer<ID3D11Texture2D>(0))
            _rtv = _dev.CreateRenderTargetView(back);

        CreateDuplication();
        EnsureSource(_srcW, _srcH, Format.B8G8R8A8_UNorm);

        // Shaders
        _vs = CompileVs();
        _psBilinear = CompilePs("PS_Bilinear");
        _psBicubic = CompilePs("PS_Bicubic");
        _psCpu = CompilePs("PS_Cpu");
        _sampler = _dev.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp, AddressV = TextureAddressMode.Clamp, AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunction.Never, MaxLOD = float.MaxValue
        });
        _cb = _dev.CreateBuffer(new BufferDescription(16, BindFlags.ConstantBuffer, ResourceUsage.Default));
        _raster = _dev.CreateRasterizerState(new RasterizerDescription
        {
            FillMode = FillMode.Solid, CullMode = CullMode.None, ScissorEnable = true, DepthClipEnable = true
        });
        _ctx.RSSetState(_raster);

        _timer = new GpuTimer(_dev, _ctx);
        Log.Info($"Renderer pronto: janela/swapchain {_winW}x{_winH}, imagem {_dstW}x{_dstH} em ({_ox},{_oy}), fonte inicial Desktop Duplication, filtro {(_split.UseBicubic ? "bicubico" : "bilinear")}, " +
                 $"ajuda da CPU {(_opt.CpuAssist ? "ligada" : "desligada")}, V-Sync {(_opt.VSync ? "ligado" : "desligado")}, modo direto {(_opt.WantsDirect ? "pedido" : "desligado")}");
    }

    private void CreateDuplication()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
        factory.EnumAdapters1(0, out IDXGIAdapter1 ad).CheckError();
        ad.EnumOutputs(0, out IDXGIOutput o).CheckError();
        var desk = o.Description.DesktopCoordinates;
        _outLeft = desk.Left; _outTop = desk.Top;
        using var o1 = o.QueryInterface<IDXGIOutput1>();
        _dup = o1.DuplicateOutput(_dev);
        o.Dispose(); ad.Dispose();
    }

    /// <summary>(Re)cria a textura de origem, o staging e a textura da CPU para o tamanho/formato atuais.</summary>
    private void EnsureSource(int w, int h, Format fmt)
    {
        if (_srcTex != null && w == _srcW && h == _srcH && fmt == _srcFormat) return;

        _srcSrv?.Dispose(); _srcTex?.Dispose();
        _cpuSrv?.Dispose(); _cpuTex?.Dispose();
        for (int i = 0; i < 2; i++) { _staging[i]?.Dispose(); _staging[i] = null; }

        bool sizeChanged = w != _srcW || h != _srcH;
        _srcW = w; _srcH = h; _srcFormat = fmt;
        if (sizeChanged)
        {
            // O app mudou de tamanho (sem --resize ele faz isso sozinho): refaz o retângulo da imagem mantendo a proporção.
            (_dstW, _dstH, _ox, _oy) = OutputRect.Fit(_winW, _winH, _srcW, _srcH);
            Log.Info($"Imagem ajustada à janela: origem {_srcW}x{_srcH} -> {_dstW}x{_dstH} em ({_ox},{_oy}).");
        }
        _cpuScaler = new CpuBilinear(_srcW, _srcH, _dstW, _dstH);
        _stagingPrimed = false;

        _srcTex = _dev.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_srcW, Height = (uint)_srcH, MipLevels = 1, ArraySize = 1,
            Format = fmt, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource
        });
        _srcSrv = _dev.CreateShaderResourceView(_srcTex);

        for (int i = 0; i < 2; i++)
            _staging[i] = _dev.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)_srcW, Height = (uint)_srcH, MipLevels = 1, ArraySize = 1,
                Format = fmt, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read
            });

        _cpuTex = _dev.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_dstW, Height = (uint)_split.MaxRows, MipLevels = 1, ArraySize = 1,
            Format = fmt, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource
        });
        _cpuSrv = _dev.CreateShaderResourceView(_cpuTex);
        Log.Info($"Textura de origem: {_srcW}x{_srcH} {fmt}");
    }

    private byte[] _vsBytes = Array.Empty<byte>();

    private ID3D11VertexShader CompileVs()
    {
        Compiler.Compile(Shaders.Hlsl, "VS", "upscale.hlsl", "vs_5_0", out Blob blob, out Blob err);
        if (blob == null) throw new InvalidOperationException("Falha ao compilar VS: " + err?.AsString());
        _vsBytes = blob.AsBytes();
        return _dev.CreateVertexShader(_vsBytes);
    }

    private ID3D11PixelShader CompilePs(string entry)
    {
        Compiler.Compile(Shaders.Hlsl, entry, "upscale.hlsl", "ps_5_0", out Blob blob, out Blob err);
        if (blob == null) throw new InvalidOperationException($"Falha ao compilar {entry}: " + err?.AsString());
        return _dev.CreatePixelShader(blob.AsBytes());
    }

    private static double Ms(long a, long b) => (b - a) * 1000.0 / Stopwatch.Frequency;

    /// <summary>Recebe um quadro (se houver) e apresenta. Devolve true se havia quadro novo.</summary>
    public bool RenderFrame()
    {
        long t0 = Stopwatch.GetTimestamp();
        _pLoops++;

        if (_opt.WantsDirect) PollDirect();
        bool gotNew = _source == Source.Direct ? AcquireDirect() : AcquireDesktop();
        if (_pKeyed != null && ProbePending()) gotNew = true;

        long t1 = Stopwatch.GetTimestamp();
        double acq = Ms(t0, t1); _pAcq += acq; if (acq > _pAcqMax) _pAcqMax = acq;

        // Só redesenha quando há quadro novo (ou a cada 250 ms por segurança): apresentar de novo a mesma imagem é custo à toa.
        bool refreshDue = !_hasPresented || t1 - _lastPresentTs > Stopwatch.Frequency / 4;
        if (!gotNew && !refreshDue) { _pIdle++; return false; }
        if (gotNew) _pNew++;

        int cpuRows = Math.Min(_split.CpuRows, Math.Max(0, _dstH - 1));
        _lastCpuMs = 0;
        if (cpuRows > 0 && gotNew) DoCpuStrip(cpuRows);
        DrawScene(cpuRows);

        long t2 = Stopwatch.GetTimestamp();
        _swap.Present(_opt.VSync ? 1u : 0u, PresentFlags.None).CheckError();
        long t3 = Stopwatch.GetTimestamp();
        _hasPresented = true; _lastPresentTs = t3;

        foreach (double ms in _timer.Poll())
        {
            _split.Feed(ms, _lastCpuMs);
            if (ms >= 0) { _pGpu += ms; _pGpuN++; if (ms > _pGpuMax) _pGpuMax = ms; }
        }
        if (cpuRows == 0) _split.Feed(-1, 0);

        double draw = Ms(t1, t2), pres = Ms(t2, t3);
        _pDrawn++;
        _pDraw += draw; if (draw > _pDrawMax) _pDrawMax = draw;
        _pPresent += pres; if (pres > _pPresentMax) _pPresentMax = pres;

        Stats = $"{(_split.UseBicubic ? "bicubico" : "bilinear")} GPU | CPU faixa: {_split.CpuRows} linhas | fonte: {(IsDirect ? "direta" : "desktop")}";
        return gotNew;
    }

    /// <summary>Resumo de desempenho desde a última chamada (uma linha). Zera os acumuladores.</summary>
    public string DrainPerf(double seconds)
    {
        string s =
            $"saida: {_pDrawn / seconds:0.0} fps (quadros novos {_pNew / seconds:0.0}/s, ociosos {_pIdle}) | " +
            $"espera/captura: med {Avg(_pAcq, _pLoops):0.00} max {_pAcqMax:0.0} ms | " +
            $"desenho(CPU submete): med {Avg(_pDraw, _pDrawn):0.00} max {_pDrawMax:0.0} ms | " +
            $"Present: med {Avg(_pPresent, _pDrawn):0.00} max {_pPresentMax:0.0} ms | " +
            $"GPU upscale: med {Avg(_pGpu, _pGpuN):0.00} max {_pGpuMax:0.0} ms | " +
            $"faixa CPU: {_split.CpuRows} linhas, med {Avg(_pCpuStrip, _pCpuN):0.00} max {_pCpuStripMax:0.0} ms | " +
            $"filtro {(_split.UseBicubic ? "bicubico" : "bilinear")} | fonte {(IsDirect ? "direta" : "desktop")}";
        _pLoops = _pNew = _pDrawn = _pIdle = _pGpuN = _pCpuN = 0;
        _pAcq = _pAcqMax = _pDraw = _pDrawMax = _pPresent = _pPresentMax = _pGpu = _pGpuMax = _pCpuStrip = _pCpuStripMax = 0;
        return s;
    }

    private static double Avg(double sum, int n) => n > 0 ? sum / n : 0;

    // ---- Fonte: Desktop Duplication ----

    private bool AcquireDesktop()
    {
        if (_dup == null) return false;
        var hr = _dup.AcquireNextFrame(8, out OutduplFrameInfo info, out IDXGIResource res);
        if (hr.Success)
        {
            using (res)
            using (var frame = res.QueryInterface<ID3D11Texture2D>())
            {
                int sx = Math.Max(0, CaptureX - _outLeft);
                int sy = Math.Max(0, CaptureY - _outTop);
                var box = new Box(sx, sy, 0, sx + _srcW, sy + _srcH, 1);
                _ctx.CopySubresourceRegion(_srcTex!, 0, 0, 0, 0, frame, 0, box);
            }
            _dup.ReleaseFrame();
            return true;
        }
        if (hr == Vortice.DXGI.ResultCode.AccessLost)
        {
            // Mudança de modo de vídeo / UAC: recria a duplicação
            Log.Warn("Desktop Duplication perdeu o acesso (mudança de modo de vídeo/UAC); recriando.");
            _dup.Dispose();
            CreateDuplication();
            return false;
        }
        if (hr != Vortice.DXGI.ResultCode.WaitTimeout) hr.CheckError();
        return false;
    }

    // ---- Fonte: textura compartilhada entregue pelo hook ----

    /// <summary>Consulta o hook a cada 200 ms: abre a textura quando ela é publicada, ou volta ao Desktop se o hook desistir.</summary>
    private void PollDirect()
    {
        long now = Stopwatch.GetTimestamp();
        if (now < _nextDirectPoll) return;
        _nextDirectPoll = now + Stopwatch.Frequency / 5;

        var info = _hook.ReadDirect();
        if (info == null) return;
        var d = info.Value;

        if (d.Status != _lastLoggedStatus)
        {
            _lastLoggedStatus = d.Status;
            string what = d.Status switch
            {
                0 => "aguardando o primeiro quadro do app",
                1 => $"textura compartilhada publicada ({d.W}x{d.H}, geração {d.Gen})",
                2 => "o app não usa D3D11 (provavelmente D3D12): ficando na captura do desktop",
                3 => "formato do back buffer não suportado (só 8 bits RGBA/BGRA, sem MSAA): ficando na captura do desktop",
                4 => "o hook desistiu do modo direto por erro: ficando na captura do desktop",
                _ => $"status desconhecido {d.Status}"
            };
            Log.Info("Modo direto: " + what);
        }

        bool refused = d.Ack == 2 && d.AckGen == d.Gen;
        if (d.Status == 1 && d.Gen != _sharedGen && !refused) TryOpenShared(d);
        else if (_source == Source.Direct && d.Status != 1) FallBackToDesktop($"o hook saiu do modo direto (status {d.Status})");
    }

    // Textura aberta mas ainda não confirmada: a Desktop Duplication continua ativa até chegar o primeiro quadro de verdade.
    private ID3D11Texture2D? _pShared;
    private IDXGIKeyedMutex? _pKeyed;
    private Format _pFmt;
    private uint _pGen, _pW, _pH;
    private long _pSince;

    private void TryOpenShared(DirectInfo d)
    {
        ID3D11Texture2D? tex = null; IDXGIKeyedMutex? km = null;
        try
        {
            Format fmt = d.ViewFmt switch
            {
                28 => Format.R8G8B8A8_UNorm,
                87 => Format.B8G8R8A8_UNorm,
                _ => throw new NotSupportedException($"formato DXGI {d.ViewFmt} não suportado")
            };
            tex = _dev.OpenSharedResource<ID3D11Texture2D>((IntPtr)(long)d.Handle);
            km = tex.QueryInterface<IDXGIKeyedMutex>();
            ClearPending();
            _sharedGen = d.Gen; _directErrors = 0;
            _pShared = tex; _pKeyed = km; _pFmt = fmt; _pGen = d.Gen; _pW = d.W; _pH = d.H; _pSince = Stopwatch.GetTimestamp();
            _hook.SetAck(d.Gen, 1);   // o hook começa a entregar; só trocamos de fonte quando o primeiro quadro chegar
            Log.Info($"Modo direto: textura {d.W}x{d.H} {fmt} (geração {d.Gen}) aberta; aguardando o primeiro quadro (a captura do desktop continua ativa).");
        }
        catch (Exception ex)
        {
            km?.Dispose(); tex?.Dispose();
            Log.Error("Não consegui abrir a textura compartilhada do hook; continuo na captura do desktop.", ex);
            _hook.SetAck(d.Gen, 2);
            _sharedGen = d.Gen;
        }
    }

    private void ClearPending()
    {
        _pKeyed?.Dispose(); _pKeyed = null;
        _pShared?.Dispose(); _pShared = null;
    }

    /// <summary>Tenta pegar o primeiro quadro da textura pendente. Devolve true se promoveu para o modo direto.</summary>
    private bool ProbePending()
    {
        if (_pKeyed == null) return false;
        int hr = KeyedAcquire(_pKeyed.NativePointer, 1, 0);
        if (hr == 0)
        {
            EnsureSource((int)_pW, (int)_pH, _pFmt);
            _keyed?.Dispose(); _shared?.Dispose();
            _shared = _pShared; _keyed = _pKeyed; _pShared = null; _pKeyed = null;
            _ctx.CopyResource(_srcTex!, _shared!);
            KeyedRelease(_keyed!.NativePointer, 0);
            _dup?.Dispose(); _dup = null;
            _source = Source.Direct;
            Log.Info($"Modo direto ATIVO: {_pW}x{_pH} {_pFmt}, geração {_pGen}. Primeiro quadro recebido; Desktop Duplication desligada.");
            return true;
        }
        if (Stopwatch.GetTimestamp() - _pSince > 3 * Stopwatch.Frequency)
        {
            Log.Warn($"Modo direto: nenhum quadro chegou em 3 s (geração {_pGen}); recusando e ficando na captura do desktop.");
            _hook.SetAck(_pGen, 2);
            ClearPending();
        }
        return false;
    }

    private bool AcquireDirect()
    {
        // Chave 1 = o hook entregou um quadro. Espera até 8 ms por um quadro novo.
        // Chamada direta ao método COM: o wrapper do Vortice devolve void, e aqui preciso distinguir
        // S_OK (peguei a chave = há quadro) de WAIT_TIMEOUT (0x102, também "sucesso", mas sem quadro).
        IntPtr km = _keyed!.NativePointer;
        int hr = KeyedAcquire(km, 1, 8);
        if (hr == 0)
        {
            _ctx.CopyResource(_srcTex!, _shared!);
            int rel = KeyedRelease(km, 0);
            if (rel < 0) { if (++_directErrors == 1) Log.Warn($"ReleaseSync devolveu 0x{rel:X8}"); }
            else _directErrors = 0;
            return true;
        }
        if (hr == 0x102) return false;   // WAIT_TIMEOUT: sem quadro novo

        if (++_directErrors == 1) Log.Warn($"AcquireSync devolveu 0x{hr:X8}");
        if (_directErrors >= 30)
        {
            _hook.SetAck(_sharedGen, 2);
            FallBackToDesktop("AcquireSync falhou 30 vezes seguidas");
        }
        return false;
    }

    // IDXGIKeyedMutex: IUnknown (0-2), IDXGIObject (3-6), IDXGIDeviceSubObject::GetDevice (7), AcquireSync (8), ReleaseSync (9)
    private static int KeyedAcquire(IntPtr keyedMutex, ulong key, uint timeoutMs)
    {
        var vtbl = *(IntPtr**)keyedMutex;
        return ((delegate* unmanaged<IntPtr, ulong, uint, int>)(void*)vtbl[8])(keyedMutex, key, timeoutMs);
    }

    private static int KeyedRelease(IntPtr keyedMutex, ulong key)
    {
        var vtbl = *(IntPtr**)keyedMutex;
        return ((delegate* unmanaged<IntPtr, ulong, int>)(void*)vtbl[9])(keyedMutex, key);
    }

    private void FallBackToDesktop(string why)
    {
        Log.Warn("Voltando para a captura do desktop: " + why);
        _keyed?.Dispose(); _keyed = null;
        _shared?.Dispose(); _shared = null;
        _source = Source.Desktop;
        try { CreateDuplication(); } catch (Exception ex) { Log.Error("Não consegui recriar a Desktop Duplication.", ex); }
        EnsureSource(_opt.SrcW, _opt.SrcH, Format.B8G8R8A8_UNorm);
    }

    // ---- Desenho ----

    private void DoCpuStrip(int rows)
    {
        long ts = Stopwatch.GetTimestamp();

        // Copia o quadro atual para o staging e lê o do quadro anterior (sem travar a CPU)
        int cur = _stagingIdx, prev = 1 - _stagingIdx;
        _ctx.CopyResource(_staging[cur]!, _srcTex!);
        _stagingIdx = prev;

        if (!_stagingPrimed) { _stagingPrimed = true; return; }

        var map = _ctx.Map(_staging[prev]!, 0, MapMode.Read);
        try
        {
            rows = Math.Min(rows, _dstH);
            int rowStart = _dstH - rows;
            _cpuScaler.ScaleRows((byte*)map.DataPointer, (int)map.RowPitch, _cpuBuf, rowStart, _dstH);
        }
        finally { _ctx.Unmap(_staging[prev]!, 0); }

        _ctx.UpdateSubresource(_cpuTex!, 0, new Box(0, 0, 0, _dstW, rows, 1), (IntPtr)_cpuBuf, (uint)(_dstW * 4), 0);
        _lastCpuMs = Ms(ts, Stopwatch.GetTimestamp());
        _pCpuStrip += _lastCpuMs; _pCpuN++; if (_lastCpuMs > _pCpuStripMax) _pCpuStripMax = _lastCpuMs;
    }

    private void DrawScene(int cpuRows)
    {
        int gpuRows = _dstH - cpuRows;

        float* cb = stackalloc float[4];
        cb[0] = _srcW; cb[1] = _srcH; cb[2] = _oy + gpuRows; cb[3] = _ox;
        _ctx.UpdateSubresource(_cb, 0, null, (IntPtr)cb, 0, 0);

        _ctx.OMSetRenderTargets(_rtv);
        // Com FlipDiscard o conteúdo do back buffer é indefinido: limpa para as barras pretas ficarem pretas.
        if (_dstW != _winW || _dstH != _winH) _ctx.ClearRenderTargetView(_rtv, new Color4(0f, 0f, 0f, 1f));
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _ctx.IASetInputLayout(null);
        _ctx.VSSetShader(_vs);
        _ctx.PSSetConstantBuffer(0, _cb);
        _ctx.PSSetSampler(0, _sampler);
        _ctx.PSSetShaderResource(0, _srcSrv!);
        _ctx.PSSetShaderResource(1, _cpuSrv!);

        _timer.Begin();

        if (gpuRows > 0)
        {
            _ctx.RSSetViewport(_ox, _oy, _dstW, _dstH);
            _ctx.RSSetScissorRect(_ox, _oy, _ox + _dstW, _oy + gpuRows);
            _ctx.PSSetShader(_split.UseBicubic ? _psBicubic : _psBilinear);
            _ctx.Draw(3, 0);
        }

        _timer.End();

        if (cpuRows > 0)
        {
            _ctx.RSSetViewport(_ox, _oy, _dstW, _dstH);
            _ctx.RSSetScissorRect(_ox, _oy + gpuRows, _ox + _dstW, _oy + _dstH);
            _ctx.PSSetShader(_psCpu);
            _ctx.Draw(3, 0);
        }
    }

    public void Dispose()
    {
        try { _keyed?.Dispose(); _shared?.Dispose(); ClearPending(); } catch { }
        try { _dup?.Dispose(); } catch { }
        _timer?.Dispose();
        _swap?.Dispose();
        _dev?.Dispose();
        if (_cpuBuf != null) { NativeMemory.AlignedFree(_cpuBuf); _cpuBuf = null; }
    }
}
