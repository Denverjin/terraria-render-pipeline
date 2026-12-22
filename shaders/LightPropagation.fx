// Terraria Render Pipeline - Milestone 2 GPU Light Propagation Shader (XNA 4.0 HiDef / SM 3.0)
//
// Performs exact 1D separable multi-step directional propagation with per-tile RGB decay.
// Matches Terraria.Graphics.Light.LightMap.BlurLine physics:
//   light_out(p) = max(light_in(p), max_{k=1..R} (light_in(p +/- k) * prod_{j=1..k} decay(p +/- j)))
// Running 3-4 (Horizontal + Vertical) ping-pong iterations propagates 36-48 tiles with exact
// solid-wall occlusion, per-channel water/honey attenuation, and isotropic corner wrap.

sampler2D LightTex : register(s0);
sampler2D DecayTex : register(s1);

float2 TexelSize;
float CutoffThreshold;

static const int STEP_RADIUS = 12;

float4 PropagateAxis(float2 uv, float2 stepDelta)
{
    float3 best = tex2D(LightTex, uv).rgb;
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

        float3 dNeg = tex2D(DecayTex, uvNeg).rgb * inNeg;
        float3 dPos = tex2D(DecayTex, uvPos).rgb * inPos;

        transNeg *= dNeg;
        transPos *= dPos;

        float3 cNeg = tex2D(LightTex, uvNeg).rgb * transNeg;
        float3 cPos = tex2D(LightTex, uvPos).rgb * transPos;

        best = max(best, max(cNeg, cPos));
    }

    // Match vanilla 0.0185 low-end cutoff so deep caves stay cleanly dark without quantization haze.
    best *= step(CutoffThreshold, best);
    return float4(best, 1.0);
}

float4 PS_PropagateHorizontal(float2 uv : TEXCOORD0) : COLOR0
{
    return PropagateAxis(uv, float2(TexelSize.x, 0.0));
}

float4 PS_PropagateVertical(float2 uv : TEXCOORD0) : COLOR0
{
    return PropagateAxis(uv, float2(0.0, TexelSize.y));
}

technique PropagateHorizontal
{
    pass P0
    {
        PixelShader = compile ps_3_0 PS_PropagateHorizontal();
    }
}

technique PropagateVertical
{
    pass P0
    {
        PixelShader = compile ps_3_0 PS_PropagateVertical();
    }
}
