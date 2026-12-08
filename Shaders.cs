namespace UpscalerHost;

internal static class Shaders
{
    public const string Hlsl = @"
cbuffer CB : register(b0)
{
    float2 srcSize;   // tamanho da textura de origem (ex.: 1280x720)
    float  cpuTopY;   // y (em pixels da janela) onde começa a faixa feita pela CPU
    float  cpuOffX;   // x (em pixels da janela) onde começa a imagem (barras laterais)
};

Texture2D    srcTex : register(t0);
Texture2D    cpuTex : register(t1);
SamplerState lin    : register(s0);

struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VSOut VS(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.uv  = uv;
    o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float4 PS_Bilinear(VSOut i) : SV_Target
{
    return srcTex.SampleLevel(lin, i.uv, 0);
}

// Catmull-Rom em 9 amostras bilineares
float4 PS_Bicubic(VSOut i) : SV_Target
{
    float2 pos = i.uv * srcSize;
    float2 c   = floor(pos - 0.5) + 0.5;
    float2 f   = pos - c;

    float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    float2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    float2 w3 = f * f * (-0.5 + 0.5 * f);

    float2 w12   = w1 + w2;
    float2 off12 = w2 / w12;

    float2 t0  = (c - 1.0) / srcSize;
    float2 t3  = (c + 2.0) / srcSize;
    float2 t12 = (c + off12) / srcSize;

    float4 r = 0;
    r += srcTex.SampleLevel(lin, float2(t0.x,  t0.y ), 0) * (w0.x  * w0.y );
    r += srcTex.SampleLevel(lin, float2(t12.x, t0.y ), 0) * (w12.x * w0.y );
    r += srcTex.SampleLevel(lin, float2(t3.x,  t0.y ), 0) * (w3.x  * w0.y );
    r += srcTex.SampleLevel(lin, float2(t0.x,  t12.y), 0) * (w0.x  * w12.y);
    r += srcTex.SampleLevel(lin, float2(t12.x, t12.y), 0) * (w12.x * w12.y);
    r += srcTex.SampleLevel(lin, float2(t3.x,  t12.y), 0) * (w3.x  * w12.y);
    r += srcTex.SampleLevel(lin, float2(t0.x,  t3.y ), 0) * (w0.x  * w3.y );
    r += srcTex.SampleLevel(lin, float2(t12.x, t3.y ), 0) * (w12.x * w3.y );
    r += srcTex.SampleLevel(lin, float2(t3.x,  t3.y ), 0) * (w3.x  * w3.y );
    return saturate(r);
}

// Faixa pronta vinda da CPU: copia 1:1
float4 PS_Cpu(VSOut i) : SV_Target
{
    return cpuTex.Load(int3((int)(i.pos.x - cpuOffX), (int)(i.pos.y - cpuTopY), 0));
}
";
}
