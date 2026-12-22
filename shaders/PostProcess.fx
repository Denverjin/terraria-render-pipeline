// Terraria Render Pipeline - Milestone 5 Pixel-Art Post-Processing Shader (XNA 4.0 HiDef / SM 3.0)
//
// Provides two independently controllable screen-space passes applied to the composited world
// target BEFORE UI/cursor/HUD rendering so interface text always stays 100% razor sharp:
//   1) Pixel-Art Sharp Bilinear filter (eliminates uneven pixel sizes & blur under non-integer zoom)
//   2) Subtle half-resolution 9-tap separable Gaussian Bloom on bright light sources & magic effects

texture SceneTexture;
sampler2D SceneSampler = sampler_state
{
    Texture = <SceneTexture>;
    MinFilter = Linear;
    MagFilter = Linear;
    MipFilter = None;
    AddressU = Clamp;
    AddressV = Clamp;
};

texture BloomTexture;
sampler2D BloomSampler = sampler_state
{
    Texture = <BloomTexture>;
    MinFilter = Linear;
    MagFilter = Linear;
    MipFilter = None;
    AddressU = Clamp;
    AddressV = Clamp;
};

float2 TargetTexelSize;     // (1 / currentRT.Width, 1 / currentRT.Height) for D3D9 half-pixel shift
float2 SceneSize;           // (sceneWidth, sceneHeight)
float2 SceneTexelSize;      // (1 / sceneWidth, 1 / sceneHeight)
float2 BloomTexelSize;      // (1 / bloomWidth, 1 / bloomHeight)
float BloomThreshold;       // Soft-knee luminance threshold (default ~0.78)
float BloomStrength;        // Additive bloom strength (0.0 = off, 0.25 = subtle)
float PixelArtStrength;     // 0.0 = off, 1.0 = sharp bilinear pixel-art filter
float PixelArtScale;        // Effective scene zoom (>= 1.0)

struct VSInput
{
    float3 Position : POSITION0;
    float2 UV       : TEXCOORD0;
};

struct VSOutput
{
    float4 Position : POSITION0;
    float2 UV       : TEXCOORD0;
};

VSOutput VS_Fullscreen(VSInput input)
{
    VSOutput output;
    // Exact D3D9 pixel-center alignment in clip space (-1..+1): shift by (-1/W, +1/H).
    output.Position = float4(
        input.Position.x - TargetTexelSize.x,
        input.Position.y + TargetTexelSize.y,
        0.0,
        1.0);
    output.UV = input.UV;
    return output;
}

float4 PS_BloomExtract(VSOutput input) : COLOR0
{
    float3 c = tex2D(SceneSampler, input.UV).rgb;
    float luma = dot(c, float3(0.2126, 0.7152, 0.0722));
    float peak = max(c.r, max(c.g, c.b));
    float energy = max(luma, peak * 0.84);
    float mask = smoothstep(BloomThreshold - 0.12, BloomThreshold + 0.24, energy);
    return float4(c * mask, 1.0);
}

float4 PS_BloomBlurH(VSOutput input) : COLOR0
{
    float2 dx = float2(BloomTexelSize.x, 0.0);
    float3 sum = tex2D(BloomSampler, input.UV).rgb * 0.227027;
    sum += (tex2D(BloomSampler, input.UV + dx * 1.0).rgb + tex2D(BloomSampler, input.UV - dx * 1.0).rgb) * 0.194595;
    sum += (tex2D(BloomSampler, input.UV + dx * 2.0).rgb + tex2D(BloomSampler, input.UV - dx * 2.0).rgb) * 0.121622;
    sum += (tex2D(BloomSampler, input.UV + dx * 3.0).rgb + tex2D(BloomSampler, input.UV - dx * 3.0).rgb) * 0.054054;
    sum += (tex2D(BloomSampler, input.UV + dx * 4.0).rgb + tex2D(BloomSampler, input.UV - dx * 4.0).rgb) * 0.016216;
    return float4(sum, 1.0);
}

float4 PS_BloomBlurV(VSOutput input) : COLOR0
{
    float2 dy = float2(0.0, BloomTexelSize.y);
    float3 sum = tex2D(BloomSampler, input.UV).rgb * 0.227027;
    sum += (tex2D(BloomSampler, input.UV + dy * 1.0).rgb + tex2D(BloomSampler, input.UV - dy * 1.0).rgb) * 0.194595;
    sum += (tex2D(BloomSampler, input.UV + dy * 2.0).rgb + tex2D(BloomSampler, input.UV - dy * 2.0).rgb) * 0.121622;
    sum += (tex2D(BloomSampler, input.UV + dy * 3.0).rgb + tex2D(BloomSampler, input.UV - dy * 3.0).rgb) * 0.054054;
    sum += (tex2D(BloomSampler, input.UV + dy * 4.0).rgb + tex2D(BloomSampler, input.UV - dy * 4.0).rgb) * 0.016216;
    return float4(sum, 1.0);
}

float4 PS_Composite(VSOutput input) : COLOR0
{
    float2 uv = input.UV;
    if (PixelArtStrength > 0.001)
    {
        float2 p = uv * SceneSize - 0.5;
        float2 baseTexel = floor(p);
        float2 fracPos = p - baseTexel;
        float halfWidth = clamp(0.5 / max(PixelArtScale, 1.25), 0.10, 0.45);
        float2 sharpFrac = smoothstep(0.5 - halfWidth, 0.5 + halfWidth, fracPos);
        uv = (baseTexel + lerp(fracPos, sharpFrac, PixelArtStrength) + 0.5) * SceneTexelSize;
    }

    float3 color = tex2D(SceneSampler, uv).rgb;
    if (BloomStrength > 0.001)
    {
        float3 bloom = tex2D(BloomSampler, input.UV).rgb;
        color = saturate(color + bloom * BloomStrength * (1.0 - color * 0.35));
    }

    return float4(color, 1.0);
}

technique BloomExtract
{
    pass P0
    {
        VertexShader = compile vs_3_0 VS_Fullscreen();
        PixelShader = compile ps_3_0 PS_BloomExtract();
    }
}

technique BloomBlurH
{
    pass P0
    {
        VertexShader = compile vs_3_0 VS_Fullscreen();
        PixelShader = compile ps_3_0 PS_BloomBlurH();
    }
}

technique BloomBlurV
{
    pass P0
    {
        VertexShader = compile vs_3_0 VS_Fullscreen();
        PixelShader = compile ps_3_0 PS_BloomBlurV();
    }
}

technique Composite
{
    pass P0
    {
        VertexShader = compile vs_3_0 VS_Fullscreen();
        PixelShader = compile ps_3_0 PS_Composite();
    }
}
