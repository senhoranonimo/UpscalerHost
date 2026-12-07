namespace UpscalerHost;

/// <summary>
/// Decide, quadro a quadro, como dividir o trabalho de upscale entre GPU e CPU.
///
/// Escada de degraus quando a GPU passa do orçamento:
///   1) bicúbico na GPU  →  2) bilinear na GPU  →  3) bilinear na GPU + faixa inferior feita pela CPU
/// e o caminho inverso (com histerese) quando a GPU volta a ter folga.
/// </summary>
internal sealed class AdaptiveSplit
{
    private readonly bool _wantBicubic, _cpuAssist;
    private readonly double _gpuBudgetMs;
    private readonly int _step, _maxRows;
    private const double CpuBudgetMs = 8.0;

    private double _ema;
    private int _over, _under;

    public bool UseBicubic { get; private set; }
    public int CpuRows { get; private set; }   // linhas de DESTINO feitas pela CPU (faixa de baixo)

    public AdaptiveSplit(bool bicubic, bool cpuAssist, double gpuBudgetMs, int dstH)
    {
        _wantBicubic = bicubic; UseBicubic = bicubic;
        _cpuAssist = cpuAssist; _gpuBudgetMs = gpuBudgetMs;
        _step = Math.Max(2, dstH / 20);   // 5% da altura por degrau
        _maxRows = dstH / 2;              // a CPU nunca faz mais que metade da imagem
    }

    public int MaxRows => _maxRows;

    /// <param name="gpuMs">tempo de GPU do passe de upscale (ms); negativo = amostra inválida</param>
    /// <param name="cpuMs">tempo que a CPU gastou na faixa dela no último quadro (0 se não usou)</param>
    public void Feed(double gpuMs, double cpuMs)
    {
        // A CPU também tem limite: se a faixa dela estourou o orçamento, devolve linhas à GPU.
        if (CpuRows > 0 && cpuMs > CpuBudgetMs)
        {
            CpuRows = Math.Max(0, CpuRows - _step);
            Reset();
            return;
        }
        if (gpuMs < 0) return;

        _ema = _ema == 0 ? gpuMs : _ema * 0.9 + gpuMs * 0.1;

        if (_ema > _gpuBudgetMs) { _over++; _under = 0; }
        else if (_ema < _gpuBudgetMs * 0.4) { _under++; _over = 0; }
        else { _over = _under = 0; }

        if (_over >= 20)
        {
            if (UseBicubic) UseBicubic = false;
            else if (_cpuAssist && CpuRows < _maxRows && cpuMs < CpuBudgetMs) CpuRows = Math.Min(_maxRows, CpuRows + _step);
            Reset();
        }
        else if (_under >= 240)
        {
            if (CpuRows > 0) CpuRows = Math.Max(0, CpuRows - _step);
            else if (_wantBicubic && !UseBicubic) UseBicubic = true;
            Reset();
        }
    }

    private void Reset() { _ema = 0; _over = _under = 0; }
}
