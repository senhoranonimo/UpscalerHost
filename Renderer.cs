using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace UpscalerHost;

/// <summary>
/// Captura a área do app (Desktop Duplication), escala para a saída e apresenta.
/// A janela do host é excluída da captura (WDA_EXCLUDEFROMCAPTURE), então a duplicação
/// enxerga o app que está "debaixo" dela.
/// </summary>
internal sealed unsafe class Renderer : IDisposable
{
    private readonly Options _opt;
    private readonly int _srcW, _srcH, _dstW, _dstH;

    private ID3D11Device _dev = null!;
    private ID3D11DeviceContext _ctx = null!;
    private IDXGISwapChain1 _swap = null!;
    private ID3D11RenderTargetView _rtv = null!;
    private IDXGIOutputDuplication _dup = null!;
    private int _outLeft, _outTop;

    private ID3D11Texture2D _srcTex = null!;
    private ID3D11ShaderResourceView _srcSrv = null!;
    private readonly ID3D11Texture2D[] _staging = new ID3D11Texture2D[2];
    private ID3D11Texture2D _cpuTex = null!;
    private ID3D11ShaderResourceView _cpuSrv = null!;

    private ID3D11VertexShader _vs = null!;
    private ID3D11PixelShader _psBilinear = null!, _psBicubic = null!, _psCpu = null!;
    private ID3D11SamplerState _sampler = null!;
    private ID3D11Buffer _cb = null!;
    private ID3D11RasterizerState _raster = null!;

    private GpuTimer _timer = null!;
    private readonly AdaptiveSplit _split;
    private readonly CpuBilinear _cpuScaler;
    private uint* _cpuBuf;           // buffer da faixa feita pela CPU
    private int _stagingIdx;
    private bool _stagingPrimed;
    private double _lastCpuMs;

    // Posição da área do app na tela (coordenadas de tela)
    public int CaptureX, CaptureY;

    public string Stats { get; private set; } = "";

    public Renderer(Options opt)
    {
        _opt = opt;
        _srcW = opt.SrcW; _srcH = opt.SrcH; _dstW = opt.DstW; _dstH = opt.DstH;
        _split = new AdaptiveSplit(opt.Bicubic, opt.CpuAssist, opt.GpuBudgetMs, _dstH);
        _cpuScaler = new CpuBilinear(_srcW, _srcH, _dstW, _dstH);
        _cpuBuf = (uint*)NativeMemory.AlignedAlloc((nuint)((long)_dstW * _split.MaxRows * 4), 64);
    }

    public void Initialize(IntPtr hwnd)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
        factory.EnumAdapters1(0, out IDXGIAdapter1 adapter).CheckError();
        adapter.EnumOutputs(0, out IDXGIOutput output).CheckError();

        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0 }, out _dev!, out _ctx!).CheckError();

        var swapDesc = new SwapChainDescription1
        {
            Width = (uint)_dstW, Height = (uint)_dstH,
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

        // Duplicação do monitor
        var desk = output.Description.DesktopCoordinates;
        _outLeft = desk.Left; _outTop = desk.Top;
        using var out1 = output.QueryInterface<IDXGIOutput1>();
        _dup = out1.DuplicateOutput(_dev);
        output.Dispose(); adapter.Dispose();

        // Texturas
        _srcTex = _dev.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_srcW, Height = (uint)_srcH, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource
        });
        _srcSrv = _dev.CreateShaderResourceView(_srcTex);

        for (int i = 0; i < 2; i++)
            _staging[i] = _dev.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)_srcW, Height = (uint)_srcH, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read
            });

        _cpuTex = _dev.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_dstW, Height = (uint)_split.MaxRows, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource
        });
        _cpuSrv = _dev.CreateShaderResourceView(_cpuTex);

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

    /// <summary>Captura um quadro (se houver) e apresenta. Devolve false se não havia quadro novo.</summary>
    public bool RenderFrame()
    {
        bool gotNew = false;
        var hr = _dup.AcquireNextFrame(8, out OutduplFrameInfo info, out IDXGIResource res);
        if (hr.Success)
        {
            gotNew = true;
            using (res)
            using (var frame = res.QueryInterface<ID3D11Texture2D>())
            {
                int sx = Math.Max(0, CaptureX - _outLeft);
                int sy = Math.Max(0, CaptureY - _outTop);
                var box = new Box(sx, sy, 0, sx + _srcW, sy + _srcH, 1);
                _ctx.CopySubresourceRegion(_srcTex, 0, 0, 0, 0, frame, 0, box);
            }
            _dup.ReleaseFrame();
        }
        else if (hr == Vortice.DXGI.ResultCode.AccessLost)
        {
            // Mudança de modo de vídeo / UAC: recria a duplicação
            _dup.Dispose();
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
            factory.EnumAdapters1(0, out IDXGIAdapter1 ad).CheckError();
            ad.EnumOutputs(0, out IDXGIOutput o).CheckError();
            using var o1 = o.QueryInterface<IDXGIOutput1>();
            _dup = o1.DuplicateOutput(_dev);
            o.Dispose(); ad.Dispose();
            return false;
        }
        else if (hr != Vortice.DXGI.ResultCode.WaitTimeout)
        {
            hr.CheckError();
        }

        if (!gotNew && _stagingPrimed) { /* reapresenta o último quadro */ }

        int cpuRows = _split.CpuRows;
        _lastCpuMs = 0;
        if (cpuRows > 0 && gotNew) DoCpuStrip(cpuRows);
        else if (cpuRows > 0) { /* reaproveita a faixa da CPU anterior */ }

        DrawScene(cpuRows);
        _swap.Present(_opt.VSync ? 1u : 0u, PresentFlags.None).CheckError();

        foreach (double ms in _timer.Poll())
            _split.Feed(ms, _lastCpuMs);
        if (cpuRows == 0) _split.Feed(-1, 0);

        Stats = $"{(_split.UseBicubic ? "bicubico" : "bilinear")} GPU | CPU faixa: {_split.CpuRows} linhas";
        return gotNew;
    }

    private void DoCpuStrip(int rows)
    {
        var sw = Stopwatch.StartNew();

        // Copia o quadro atual para o staging e lê o do quadro anterior (sem travar a CPU)
        int cur = _stagingIdx, prev = 1 - _stagingIdx;
        _ctx.CopyResource(_staging[cur], _srcTex);
        _stagingIdx = prev;

        if (!_stagingPrimed) { _stagingPrimed = true; return; }

        var map = _ctx.Map(_staging[prev], 0, MapMode.Read);
        try
        {
            int rowStart = _dstH - rows;
            _cpuScaler.ScaleRows((byte*)map.DataPointer, (int)map.RowPitch, _cpuBuf, rowStart, _dstH);
        }
        finally { _ctx.Unmap(_staging[prev], 0); }

        _ctx.UpdateSubresource(_cpuTex, 0, new Box(0, 0, 0, _dstW, rows, 1), (IntPtr)_cpuBuf, (uint)(_dstW * 4), 0);
        _lastCpuMs = sw.Elapsed.TotalMilliseconds;
    }

    private void DrawScene(int cpuRows)
    {
        int gpuRows = _dstH - cpuRows;

        float* cb = stackalloc float[4];
        cb[0] = _srcW; cb[1] = _srcH; cb[2] = gpuRows; cb[3] = 0;
        _ctx.UpdateSubresource(_cb, 0, null, (IntPtr)cb, 0, 0);

        _ctx.OMSetRenderTargets(_rtv);
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _ctx.IASetInputLayout(null);
        _ctx.VSSetShader(_vs);
        _ctx.PSSetConstantBuffer(0, _cb);
        _ctx.PSSetSampler(0, _sampler);
        _ctx.PSSetShaderResource(0, _srcSrv);
        _ctx.PSSetShaderResource(1, _cpuSrv);

        _timer.Begin();

        if (gpuRows > 0)
        {
            _ctx.RSSetViewport(0, 0, _dstW, _dstH);
            _ctx.RSSetScissorRect(0, 0, _dstW, gpuRows);
            _ctx.PSSetShader(_split.UseBicubic ? _psBicubic : _psBilinear);
            _ctx.Draw(3, 0);
        }

        _timer.End();

        if (cpuRows > 0)
        {
            _ctx.RSSetViewport(0, 0, _dstW, _dstH);
            _ctx.RSSetScissorRect(0, gpuRows, _dstW, _dstH);
            _ctx.PSSetShader(_psCpu);
            _ctx.Draw(3, 0);
        }
    }

    public void Dispose()
    {
        try { _dup?.Dispose(); } catch { }
        _timer?.Dispose();
        _swap?.Dispose();
        _dev?.Dispose();
        if (_cpuBuf != null) { NativeMemory.AlignedFree(_cpuBuf); _cpuBuf = null; }
    }
}
