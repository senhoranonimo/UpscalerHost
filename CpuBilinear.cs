namespace UpscalerHost;

/// <summary>
/// Escalador bilinear em CPU para pixels BGRA de 8 bits. Usado como "reforço"
/// quando a GPU não dá conta de escalar a imagem inteira.
/// Usa o truque de processar dois canais por vez dentro de um uint (sem SIMD explícito).
/// </summary>
internal sealed unsafe class CpuBilinear
{
    private readonly int _srcW, _srcH, _dstW, _dstH;
    private readonly int[] _x0, _x1;
    private readonly uint[] _fx; // peso 0..256

    public CpuBilinear(int srcW, int srcH, int dstW, int dstH)
    {
        _srcW = srcW; _srcH = srcH; _dstW = dstW; _dstH = dstH;
        _x0 = new int[dstW]; _x1 = new int[dstW]; _fx = new uint[dstW];

        for (int x = 0; x < dstW; x++)
        {
            float sx = (x + 0.5f) * srcW / dstW - 0.5f;
            int f = (int)MathF.Floor(sx);
            _x0[x] = Math.Max(0, f);
            _x1[x] = Math.Min(f + 1, srcW - 1);
            if (f < 0) _x1[x] = 0;
            _fx[x] = (uint)Math.Clamp((int)((sx - f) * 256f + 0.5f), 0, 256);
        }
    }

    /// <summary>Primeira linha da origem que a linha de destino <paramref name="dstRow"/> lê.</summary>
    public int FirstSourceRow(int dstRow)
    {
        float sy = (dstRow + 0.5f) * _srcH / _dstH - 0.5f;
        return Math.Max(0, (int)MathF.Floor(sy));
    }

    /// <summary>
    /// Escala as linhas [dstRowStart, dstRowEnd) do destino.
    /// <paramref name="src"/> aponta para a linha 0 da origem (BGRA);
    /// <paramref name="dst"/> recebe a linha dstRowStart na posição 0.
    /// </summary>
    public void ScaleRows(byte* src, int srcPitch, uint* dst, int dstRowStart, int dstRowEnd)
    {
        for (int y = dstRowStart; y < dstRowEnd; y++)
        {
            float sy = (y + 0.5f) * _srcH / _dstH - 0.5f;
            int f = (int)MathF.Floor(sy);
            int y0 = Math.Max(0, f);
            int y1 = f < 0 ? 0 : Math.Min(f + 1, _srcH - 1);
            uint fy = (uint)Math.Clamp((int)((sy - f) * 256f + 0.5f), 0, 256);

            uint* r0 = (uint*)(src + (long)y0 * srcPitch);
            uint* r1 = (uint*)(src + (long)y1 * srcPitch);
            uint* d = dst + (long)(y - dstRowStart) * _dstW;

            for (int x = 0; x < _dstW; x++)
            {
                int a = _x0[x], b = _x1[x];
                uint wx = _fx[x];
                uint top = Lerp(r0[a], r0[b], wx);
                uint bot = Lerp(r1[a], r1[b], wx);
                d[x] = Lerp(top, bot, fy);
            }
        }
    }

    /// <summary>Interpolação linear de dois pixels BGRA com peso w em 0..256.</summary>
    private static uint Lerp(uint p, uint q, uint w)
    {
        uint iw = 256 - w;
        uint rb = (((p & 0x00FF00FF) * iw + (q & 0x00FF00FF) * w) >> 8) & 0x00FF00FF;
        uint ag = ((((p >> 8) & 0x00FF00FF) * iw + ((q >> 8) & 0x00FF00FF) * w)) & 0xFF00FF00;
        return rb | ag;
    }

    internal static uint LerpForTest(uint p, uint q, uint w) => Lerp(p, q, w);
}
