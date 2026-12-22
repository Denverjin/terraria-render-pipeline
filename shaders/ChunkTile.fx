// Terraria Render Pipeline - Milestone 3 Chunked GPU Tile Shader (XNA 4.0 HiDef / SM 3.0)
//
// Draws static 32x32 world-space tile chunks directly from resident GPU vertex buffers while
// sampling Milestone 2's FP16 HalfVector4 ActiveLightTexture live per pixel.
//
// Because XNA 4.0 HiDef forbids hardware Linear filtering on SurfaceFormat.HalfVector4,
// LightSampler uses PointClamp and PS_ChunkTile performs an exact 4-tap software bilinear
// interpolation in tile space for smooth, band-free 60 Hz real-time tile lighting.

texture TileTexture;
sampler2D TileSampler = sampler_state
{
    Texture = <TileTexture>;
    MinFilter = Point;
    MagFilter = Point;
    MipFilter = None;
    AddressU = Clamp;
    AddressV = Clamp;
};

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

float4x4 WorldViewProj;
float2 LightAreaOrigin;     // ActiveLightArea.Location in world tile coordinates
float2 LightActiveSize;     // ActiveLightArea.Size (width, height) in tiles
float2 LightPoolTexelSize;  // (1 / capWidth, 1 / capHeight)
float GlobalBrightness;     // Terraria.Lighting.GlobalBrightness (typically 1.2)
float LightDecodeScale;     // 1.0 for FP16 HalfVector4, 2.0 for RGBA8 fallback

struct VSInput
{
    float2 WorldPos   : POSITION0;
    float2 TileUV     : TEXCOORD0;
    float2 LightCoord : TEXCOORD1;
};

struct VSOutput
{
    float4 Position   : POSITION0;
    float2 TileUV     : TEXCOORD0;
    float2 LightLocal : TEXCOORD1;
};

VSOutput VS_ChunkTile(VSInput input)
{
    VSOutput output;
    output.Position = mul(float4(input.WorldPos.x, input.WorldPos.y, 0.0, 1.0), WorldViewProj);
    output.TileUV = input.TileUV;
    // Shift by -0.5 so tile center (x + 0.5, y + 0.5) maps directly onto grid index (x, y).
    output.LightLocal = input.LightCoord - LightAreaOrigin - float2(0.5, 0.5);
    return output;
}

float3 SampleLightGrid(float2 gridIdx)
{
    float inBounds = step(0.0, gridIdx.x) * step(gridIdx.x, LightActiveSize.x - 0.5)
                   * step(0.0, gridIdx.y) * step(gridIdx.y, LightActiveSize.y - 0.5);
    float2 clamped = clamp(gridIdx, float2(0.0, 0.0), LightActiveSize - float2(1.0, 1.0));
    float2 uv = (clamped + float2(0.5, 0.5)) * LightPoolTexelSize;
    return tex2D(LightSampler, uv).rgb * (LightDecodeScale * inBounds);
}

float4 PS_ChunkTile(VSOutput input) : COLOR0
{
    float4 albedo = tex2D(TileSampler, input.TileUV);
    clip(albedo.a - 0.01);

    float2 baseIdx = floor(input.LightLocal);
    float2 fracIdx = saturate(input.LightLocal - baseIdx);

    float3 c00 = SampleLightGrid(baseIdx);
    float3 c10 = SampleLightGrid(baseIdx + float2(1.0, 0.0));
    float3 c01 = SampleLightGrid(baseIdx + float2(0.0, 1.0));
    float3 c11 = SampleLightGrid(baseIdx + float2(1.0, 1.0));

    float3 top = lerp(c00, c10, fracIdx.x);
    float3 bot = lerp(c01, c11, fracIdx.x);
    float3 light = saturate(lerp(top, bot, fracIdx.y) * GlobalBrightness);

    return float4(albedo.rgb * light, albedo.a);
}

technique ChunkTileLit
{
    pass P0
    {
        VertexShader = compile vs_3_0 VS_ChunkTile();
        PixelShader = compile ps_3_0 PS_ChunkTile();
    }
}
