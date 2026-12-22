// Terraria Render Pipeline - Milestone 2 GPU Light Propagation Shader (XNA 4.0 HiDef / SM 3.0)
//
// Provides matched vs_3_0 + ps_3_0 shaders (XNA 4.0 D3D9 forbids mixing SpriteBatch's
// built-in vs_2_0 with ps_3_0) and compensates for D3D9 half-pixel rasterizer offset in
// the vertex shader so texel centers align with zero drift across ping-pong passes.

texture LightTexture;
sampler2D LightSampler = sampler_state
{
    Texture = <LightTexture>;
    MinFilter = Point;
    MagFilter = Point;
    MipFilter = None;
    AddressU = Clamp;
    AddressV = Clamp;
};

texture DecayTexture;
sampler2D DecaySampler = sampler_state
{
    Texture = <DecayTexture>;
    MinFilter = Point;
    MagFilter = Point;
    MipFilter = None;
    AddressU = Clamp;
    AddressV = Clamp;
};

float2 TexelSize;
float CutoffThreshold;

static const int STEP_RADIUS = 12;

struct VSInput
{
    float4 Position : POSITION0;
    float2 TexCoord : TEXCOORD0;
};

struct VSOutput
{
    float4 Position : POSITION0;
    float2 TexCoord : TEXCOORD0;
};

VSOutput VS_FullscreenQuad(VSInput input)
{
    VSOutput output;
    // Compensate D3D9 (-0.5, -0.5) pixel-center convention so pixel (x, y) samples
    // exact texel center ((x + 0.5) / W, (y + 0.5) / H) with zero ping-pong drift.
    output.Position = float4(input.Position.x - TexelSize.x, input.Position.y + TexelSize.y, 0.0, 1.0);
    output.TexCoord = input.TexCoord;
    return output;
}

float4 PropagateAxis(float2 uv, float2 stepDelta)
{
    float3 best = tex2D(LightSampler, uv).rgb;
    float3 transNeg = float3(1.0, 1.0, 1.0);
    float3 transPos = float3(1.0, 1.0, 1.0);

    [unroll]
    for (int i = 1; i <= STEP_RADIUS; i++)
    {
        float2 uvNeg = uv - stepDelta * i;
        float2 uvPos = uv + stepDelta * i;

        // Zero transmission outside [0, 1] bounds so clamp-to-edge cannot bleed border light inward.
        float inNeg = step(0.0, uvNeg.x) * step(uvNeg.x, 1.0) * step(0.0, uvNeg.y) * step(uvNeg.y, 1.0);
        float inPos = step(0.0, uvPos.x) * step(uvPos.x, 1.0) * step(0.0, uvPos.y) * step(uvPos.y, 1.0);

        float3 dNeg = tex2D(DecaySampler, uvNeg).rgb * inNeg;
        float3 dPos = tex2D(DecaySampler, uvPos).rgb * inPos;

        transNeg *= dNeg;
        transPos *= dPos;

        float3 cNeg = tex2D(LightSampler, uvNeg).rgb * transNeg;
        float3 cPos = tex2D(LightSampler, uvPos).rgb * transPos;

        best = max(best, max(cNeg, cPos));
    }

    best *= step(CutoffThreshold, best);
    return float4(best, 1.0);
}

float4 PS_PropagateHorizontal(VSOutput input) : COLOR0
{
    return PropagateAxis(input.TexCoord, float2(TexelSize.x, 0.0));
}

float4 PS_PropagateVertical(VSOutput input) : COLOR0
{
    return PropagateAxis(input.TexCoord, float2(0.0, TexelSize.y));
}

technique PropagateHorizontal
{
    pass P0
    {
        VertexShader = compile vs_3_0 VS_FullscreenQuad();
        PixelShader = compile ps_3_0 PS_PropagateHorizontal();
    }
}

technique PropagateVertical
{
    pass P0
    {
        VertexShader = compile vs_3_0 VS_FullscreenQuad();
        PixelShader = compile ps_3_0 PS_PropagateVertical();
    }
}
