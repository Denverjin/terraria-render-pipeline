// Terraria Render Pipeline - Milestone 2 GPU Light Propagation Shader (XNA 4.0 HiDef / SM 3.0)
//
// Supports high-water-mark pooled textures: Viewport is set to (0, 0, activeW, activeH)
// while textures remain fixed at capacity (capW, capH). ActiveUvMax = (activeW/capW, activeH/capH)
// maps the active viewport cleanly onto exact texel centers with zero ping-pong drift and
// zero VRAM reallocations when Terraria's tile area fluctuates by +/-1 tile during camera motion.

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

float2 PoolTexelSize;    // (1 / capWidth, 1 / capHeight)
float2 ActiveTexelSize;  // (1 / activeWidth, 1 / activeHeight)
float2 ActiveUvMax;      // (activeWidth / capWidth, activeHeight / capHeight)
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
    // Compensate D3D9 (-0.5, -0.5) pixel-center convention across the active viewport (activeW x activeH)
    // and scale UV into the active sub-rectangle [0, ActiveUvMax] of the pooled surface.
    output.Position = float4(input.Position.x - ActiveTexelSize.x, input.Position.y + ActiveTexelSize.y, 0.0, 1.0);
    output.TexCoord = input.TexCoord * ActiveUvMax;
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

        // Strictly clip to the active sub-rectangle [0, ActiveUvMax] so unused pool padding never bleeds in.
        float inNeg = step(0.0, uvNeg.x) * step(uvNeg.x, ActiveUvMax.x) * step(0.0, uvNeg.y) * step(uvNeg.y, ActiveUvMax.y);
        float inPos = step(0.0, uvPos.x) * step(uvPos.x, ActiveUvMax.x) * step(0.0, uvPos.y) * step(uvPos.y, ActiveUvMax.y);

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
    return PropagateAxis(input.TexCoord, float2(PoolTexelSize.x, 0.0));
}

float4 PS_PropagateVertical(VSOutput input) : COLOR0
{
    return PropagateAxis(input.TexCoord, float2(0.0, PoolTexelSize.y));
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
