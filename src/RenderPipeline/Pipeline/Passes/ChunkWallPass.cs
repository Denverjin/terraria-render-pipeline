using System;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using RenderPipeline.Diagnostics;
using RenderPipeline.Tiles;
using Terraria;
using TerrariaModder.Core.Logging;

namespace RenderPipeline.Pipeline.Passes
{
    /// <summary>
    /// Resident 32x32 GPU chunk pass for background walls.
    /// Reuses ChunkTile.fxb to sample GpuLightingPass's live ActiveLightTexture per pixel,
    /// rendering directly inside Main.DoDraw_WallsAndBlacks while vanilla WallDrawing skips
    /// only GPU-owned walls via WallDrawing.FullTile.
    /// </summary>
    public sealed class ChunkWallPass : IRenderPass
    {
        private readonly ILogger _log;
        private readonly GpuLightingPass _gpuLighting;
        private readonly WallChunkCache _cache = new WallChunkCache();

        private GraphicsDevice _device;
        private Effect _effect;
        private EffectParameter _paramWorldViewProj;
        private EffectParameter _paramTileTex;
        private EffectParameter _paramLightTex;
        private EffectParameter _paramLightAreaOrigin;
        private EffectParameter _paramLightActiveSize;
        private EffectParameter _paramLightPoolTexelSize;
        private EffectParameter _paramGlobalBrightness;
        private EffectParameter _paramLightDecodeScale;

        private bool _attached;
        private bool _effectReady;
        private bool _wasActive;
        private int _maxRebuildsPerFrame = WallChunkCache.DefaultMaxRebuildsPerFrame;

        public RenderStage Stage => RenderStage.BackgroundWalls;
        public string Id => "gpu-chunk-walls";
        public string DisplayName => _effectReady && IsActiveForRendering
            ? $"GPU Chunk Walls ({VisibleChunkCount}c/{LastDrawCalls}dc)"
            : "Background Walls (Legacy Bridge)";
        public PassBackendKind BackendKind => IsActiveForRendering ? PassBackendKind.GpuInstanced : PassBackendKind.LegacyBridge;
        public bool IsEnabled { get; set; } = true;
        public bool OverridesVanilla => IsActiveForRendering;

        public bool IsActiveForRendering =>
            IsEnabled &&
            _attached &&
            _effectReady &&
            _device != null &&
            !_device.IsDisposed &&
            _gpuLighting != null &&
            _gpuLighting.OverridesVanilla &&
            _gpuLighting.ActiveLightTexture != null &&
            !_gpuLighting.ActiveLightTexture.IsDisposed &&
            _gpuLighting.LightCapacityWidth > 0 &&
            _gpuLighting.LightCapacityHeight > 0;

        public int CachedChunkCount => _cache.CachedChunkCount;
        public int VisibleChunkCount => _cache.LastVisibleChunkCount;
        public int LastRebuiltCount => _cache.LastRebuiltCount;
        public long TotalRebuilds => _cache.TotalRebuilds;
        public int LastDrawCalls { get; private set; }
        public double LastDrawUs { get; private set; }

        public ChunkWallPass(GpuLightingPass gpuLighting, ILogger log = null)
        {
            _gpuLighting = gpuLighting;
            _log = log;
        }

        public void Configure(bool enabled, int maxRebuildsPerFrame)
        {
            bool changed = IsEnabled != enabled;
            IsEnabled = enabled;
            _maxRebuildsPerFrame = Math.Max(1, Math.Min(16, maxRebuildsPerFrame));
            if (changed && !Main.gameMenu && !Main.dedServ)
                Main.renderCount = 3;
        }

        public void MarkTileDirty(int tileX, int tileY, int radius = 1)
        {
            _cache.MarkTileDirty(tileX, tileY, radius);
        }

        public void MarkAreaDirty(int minTileX, int minTileY, int maxTileX, int maxTileY)
        {
            _cache.MarkAreaDirty(minTileX, minTileY, maxTileX, maxTileY);
        }

        public bool IsWallOwnedByReadyChunkFast(int tileX, int tileY)
        {
            return _cache.IsWallOwnedByReadyChunk(tileX, tileY);
        }

        public void ResetWorldState()
        {
            _cache.Clear();
            WallTextureAccessor.ClearCache();
            LastDrawCalls = 0;
            LastDrawUs = 0;
            _wasActive = false;
        }

        public void OnAttach(GraphicsDevice device)
        {
            _attached = true;
            if (device == null || device.IsDisposed)
                return;

            if (ReferenceEquals(_device, device) && _effectReady && _effect != null && !_effect.IsDisposed)
                return;

            DisposeShaderAndChunks();

            if (device.GraphicsProfile != GraphicsProfile.HiDef)
                return;

            try
            {
                byte[] bytecode = ChunkTilePass.LoadEmbeddedShaderBytecode();
                if (bytecode == null || bytecode.Length < 4)
                    return;

                _device = device;
                _effect = new Effect(device, bytecode);
                _paramWorldViewProj = _effect.Parameters["WorldViewProj"];
                _paramTileTex = _effect.Parameters["TileTexture"];
                _paramLightTex = _effect.Parameters["LightTexture"];
                _paramLightAreaOrigin = _effect.Parameters["LightAreaOrigin"];
                _paramLightActiveSize = _effect.Parameters["LightActiveSize"];
                _paramLightPoolTexelSize = _effect.Parameters["LightPoolTexelSize"];
                _paramGlobalBrightness = _effect.Parameters["GlobalBrightness"];
                _paramLightDecodeScale = _effect.Parameters["LightDecodeScale"];

                if (_paramWorldViewProj == null || _paramTileTex == null || _paramLightTex == null ||
                    _paramLightAreaOrigin == null || _paramLightActiveSize == null ||
                    _paramLightPoolTexelSize == null || _paramGlobalBrightness == null ||
                    _paramLightDecodeScale == null)
                {
                    DisposeShaderAndChunks();
                    return;
                }

                _effectReady = true;
                _log?.Info($"[ChunkWallPass] Attached XNA HiDef wall chunk pass (budget={_maxRebuildsPerFrame}/frame).");
            }
            catch (Exception ex)
            {
                _log?.Error($"[ChunkWallPass] Initialization failed: {ex.Message}");
                DisposeShaderAndChunks();
            }
        }

        public void OnDetach()
        {
            _attached = false;
            DisposeShaderAndChunks();
        }

        public void Execute(ref RenderFrameContext context)
        {
            if (Main.gameMenu || Main.dedServ || Main.tile == null || Main.maxTilesX <= 0 || Main.maxTilesY <= 0)
            {
                LastDrawCalls = 0;
                return;
            }

            bool active = IsActiveForRendering;
            if (active != _wasActive)
            {
                _wasActive = active;
                if (!Main.renderNow)
                    Main.renderCount = 3;
            }

            if (!active)
            {
                LastDrawCalls = 0;
                return;
            }

            if (context.GraphicsDevice != null && !ReferenceEquals(_device, context.GraphicsDevice))
                OnAttach(context.GraphicsDevice);

            if (!IsActiveForRendering)
                return;

            Vector2 zoom = Main.GameViewMatrix != null ? Main.GameViewMatrix.Zoom : Vector2.One;
            float invZoomX = zoom.X > 0.1f ? 1f / zoom.X : 1f;
            float invZoomY = zoom.Y > 0.1f ? 1f / zoom.Y : 1f;
            float viewW = context.ScreenWidth * invZoomX;
            float viewH = context.ScreenHeight * invZoomY;
            float padX = (viewW - context.ScreenWidth) * 0.5f + 128f;
            float padY = (viewH - context.ScreenHeight) * 0.5f + 128f;

            int minTileX = Math.Max(0, (int)Math.Floor((Main.screenPosition.X - padX) / 16f));
            int minTileY = Math.Max(0, (int)Math.Floor((Main.screenPosition.Y - padY) / 16f));
            int maxTileX = Math.Min(Main.maxTilesX - 1, (int)Math.Ceiling((Main.screenPosition.X + context.ScreenWidth + padX) / 16f));
            int maxTileY = Math.Min(Main.maxTilesY - 1, (int)Math.Ceiling((Main.screenPosition.Y + context.ScreenHeight + padY) / 16f));

            bool anyRebuilt = _cache.PrepareVisibleChunks(
                _device,
                minTileX,
                minTileY,
                maxTileX,
                maxTileY,
                _maxRebuildsPerFrame);

            if (anyRebuilt && !Main.renderNow)
                Main.renderCount = 3;
        }

        /// <summary>
        /// Renders all ready visible GPU background wall chunks directly onto the active target.
        /// Caller must end Main.spriteBatch before calling and resume it afterwards.
        /// </summary>
        public void RenderWallChunks(ref RenderFrameContext context)
        {
            if (!IsActiveForRendering || Main.gameMenu || Main.dedServ)
            {
                LastDrawCalls = 0;
                return;
            }

            var visible = _cache.VisibleChunks;
            if (visible.Count == 0)
            {
                LastDrawCalls = 0;
                return;
            }

            RenderTarget2D lightTex = context.ActiveLightTexture ?? _gpuLighting.ActiveLightTexture;
            Rectangle lightArea = context.ActiveLightArea.Width > 0 ? context.ActiveLightArea : _gpuLighting.ActiveLightArea;
            int capW = context.LightCapacityWidth > 0 ? context.LightCapacityWidth : _gpuLighting.LightCapacityWidth;
            int capH = context.LightCapacityHeight > 0 ? context.LightCapacityHeight : _gpuLighting.LightCapacityHeight;
            bool usingFp16 = context.LightCapacityWidth > 0 ? context.LightUsingFp16 : _gpuLighting.LightUsingFp16;

            if (lightTex == null || lightTex.IsDisposed || lightArea.Width <= 0 || lightArea.Height <= 0 || capW <= 0 || capH <= 0)
            {
                LastDrawCalls = 0;
                return;
            }

            long t0 = Stopwatch.GetTimestamp();
            int drawCalls = 0;

            BlendState prevBlend = _device.BlendState;
            DepthStencilState prevDepth = _device.DepthStencilState;
            RasterizerState prevRaster = _device.RasterizerState;
            SamplerState prevSampler0 = _device.SamplerStates[0];
            SamplerState prevSampler1 = _device.SamplerStates[1];

            try
            {
                Viewport vp = _device.Viewport;
                Matrix worldToScreen = Matrix.CreateTranslation(-Main.screenPosition.X, -Main.screenPosition.Y, 0f);
                Matrix viewTransform = Main.GameViewMatrix != null ? Main.GameViewMatrix.TransformationMatrix : Matrix.Identity;
                Matrix halfPixel = Matrix.CreateTranslation(-0.5f, -0.5f, 0f);
                Matrix projection = Matrix.CreateOrthographicOffCenter(0f, vp.Width, vp.Height, 0f, 0f, 1f);
                Matrix worldViewProj = worldToScreen * viewTransform * halfPixel * projection;

                _device.BlendState = BlendState.AlphaBlend;
                _device.DepthStencilState = DepthStencilState.None;
                _device.RasterizerState = RasterizerState.CullNone;
                _device.SamplerStates[0] = SamplerState.PointClamp;
                _device.SamplerStates[1] = SamplerState.PointClamp;

                _paramWorldViewProj.SetValue(worldViewProj);
                _paramLightTex.SetValue(lightTex);
                _paramLightAreaOrigin.SetValue(new Vector2(lightArea.X, lightArea.Y));
                _paramLightActiveSize.SetValue(new Vector2(lightArea.Width, lightArea.Height));
                _paramLightPoolTexelSize.SetValue(new Vector2(1f / capW, 1f / capH));
                _paramGlobalBrightness.SetValue(Terraria.Lighting.GlobalBrightness);
                _paramLightDecodeScale.SetValue(usingFp16 ? 1.0f : 2.0f);

                EffectPass pass = _effect.CurrentTechnique.Passes[0];

                for (int c = 0; c < visible.Count; c++)
                {
                    WallChunk chunk = visible[c];
                    VertexBuffer vb = chunk.VertexBuffer;
                    IndexBuffer ib = chunk.IndexBuffer;
                    ChunkDrawBatch[] batches = chunk.Batches;
                    if (vb == null || vb.IsDisposed || ib == null || ib.IsDisposed || batches == null || batches.Length == 0)
                        continue;

                    _device.SetVertexBuffer(vb);
                    _device.Indices = ib;
                    int vertexCount = vb.VertexCount;

                    for (int b = 0; b < batches.Length; b++)
                    {
                        ref readonly ChunkDrawBatch batch = ref batches[b];
                        if (batch.PrimitiveCount <= 0)
                            continue;

                        Texture2D wallTex = WallTextureAccessor.GetOrLoad(batch.TileType);
                        if (wallTex == null || wallTex.IsDisposed)
                            continue;

                        _paramTileTex.SetValue(wallTex);
                        pass.Apply();
                        _device.DrawIndexedPrimitives(
                            PrimitiveType.TriangleList,
                            0,
                            0,
                            vertexCount,
                            batch.StartIndex,
                            batch.PrimitiveCount);
                        drawCalls++;
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.Error($"[ChunkWallPass] RenderWallChunks failed, falling back to vanilla walls: {ex.Message}");
                _effectReady = false;
                Main.renderCount = 3;
            }
            finally
            {
                _paramTileTex?.SetValue((Texture2D)null);
                _paramLightTex?.SetValue((Texture2D)null);
                _device.SetVertexBuffer(null);
                _device.Indices = null;
                _device.Textures[0] = null;
                _device.Textures[1] = null;
                _device.SamplerStates[0] = prevSampler0;
                _device.SamplerStates[1] = prevSampler1;
                _device.BlendState = prevBlend;
                _device.DepthStencilState = prevDepth;
                _device.RasterizerState = prevRaster;

                LastDrawCalls = drawCalls;
                double us = (Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency;
                LastDrawUs = us;
                context.Profiler?.RecordSectionMicroseconds(ProfileSection.ChunkTileDraw, us);
            }
        }

        private void DisposeShaderAndChunks()
        {
            _cache.Clear();
            _effect?.Dispose(); _effect = null;
            _paramWorldViewProj = null;
            _paramTileTex = null;
            _paramLightTex = null;
            _paramLightAreaOrigin = null;
            _paramLightActiveSize = null;
            _paramLightPoolTexelSize = null;
            _paramGlobalBrightness = null;
            _paramLightDecodeScale = null;
            _effectReady = false;
            _wasActive = false;
            _device = null;
        }
    }
}
