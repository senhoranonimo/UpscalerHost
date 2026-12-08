namespace UpscalerHost;

/// <summary>Cálculo do retângulo da imagem dentro da janela de saída (mantém a proporção, centraliza).</summary>
internal static class OutputRect
{
    public static (int W, int H, int X, int Y) Fit(int winW, int winH, int srcW, int srcH)
    {
        double aspect = (double)srcW / srcH;
        int rw = winW, rh = (int)Math.Round(winW / aspect);
        if (rh > winH) { rh = winH; rw = (int)Math.Round(winH * aspect); }
        int w = Math.Min(winW, Math.Max(16, rw & ~1));
        int h = Math.Min(winH, Math.Max(16, rh & ~1));
        return (w, h, (winW - w) / 2, (winH - h) / 2);
    }
}
