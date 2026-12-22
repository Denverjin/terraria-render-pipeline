using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using RenderPipeline.Diagnostics;
using RenderPipeline.Tiles;
using Terraria;
using TerrariaModder.Core.Logging;

namespace RenderPipeline.Pipeline.Passes
{
    /// <summary>
    /// Milestone 3 resident GPU solid-terrain chunk pass.
    ///
    /// Maintains world-space 32x32 chunk vertex/index buffers (TileChunkCache) for standard
    /// opaque solid terrain tiles, and draws all ready visible chunks directly inside
    /// Main.DoDraw_Tiles_Solid via ChunkTile.fx while sampling GpuLightingPass's live
    /// ActiveLightTexture per pixel.
    ///
    /// Vanilla TileDrawing skips only tiles owned by ready GPU chunks, so special/sloped/
    /// painted tiles and chunks currently building seamlessly render through tileTarget on top.
    /// </summary>
    public sealed class ChunkTilePass : IRenderPass
    {
        public const string EmbeddedShaderResource = "RenderPipeline.Shaders.ChunkTile.fxb";

        private readonly ILogger _log;
        private readonly GpuLightingPass _gpuLighting;
        private readonly TileChunkCache _cache = new TileChunkCache();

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
        private int _maxRebuildsPerFrame = TileChunkCache.DefaultMaxRebuildsPerFrame;

        public RenderStage Stage => RenderStage.StaticWorldLayers;
        public string Id => "gpu-chunk-tiles";
        public string DisplayName => _effectReady && IsActiveForRendering
            ? $"GPU Chunk Tiles ({VisibleChunkCount}c/{LastDrawCalls}dc)"
            : "World Targets & Tiles (Legacy Bridge)";
        public PassBackendKind BackendKind => IsActiveForRendering ? PassBackendKind.GpuInstanced : PassBackendKind.LegacyBridge;
        public bool IsEnabled { get; set; } = true;
        public bool OverridesVanilla => IsActiveForRendering;

        public bool IsEffectReady => _effectReady;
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
        public string LastError { get; private set; }

        public ChunkTilePass(GpuLightingPass gpuLighting, ILogger log = null)
        {
            _gpuLighting = gpuLighting;
            _log = log;
        }

        public static byte[] LoadEmbeddedShaderBytecode()
        {
            var asm = typeof(ChunkTilePass).Assembly;
            using (var stream = asm.GetManifestResourceStream(EmbeddedShaderResource))
            {
                if (stream == null)
                    return null;
                using (var ms = new MemoryStream())
                {
                    stream.CopyTo(ms);
                    return ms.ToArray();
                }
            }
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

        public bool IsTileOwnedByReadyChunk(int tileX, int tileY)
        {
            if (!IsActiveForRendering)
                return false;
            return _cache.IsTileOwnedByReadyChunk(tileX, tileY);
        }

        /// <summary>
        /// Fast-path ownership check called from TileDrawing.DrawSingleTile after
        /// TileDrawing.Draw has already confirmed ChunkTilePass is active for the pass.
        /// </summary>
        public bool IsTileOwnedByReadyChunkFast(int tileX, int tileY)
        {
            return _cache.IsTileOwnedByReadyChunk(tileX, tileY);
        }

        public void ResetWorldState()
        {
            _cache.Clear();
            TileTextureAccessor.ClearCache();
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
            {
                LastError = "GPU chunk tile rendering requires GraphicsProfile.HiDef (SM 3.0).";
                _log?.Warn("[ChunkTilePass] " + LastError);
                return;
            }

            try
            {
                byte[] bytecode = LoadEmbeddedShaderBytecode();
                if (bytecode == null || bytecode.Length < 4)
                {
                    LastError = $"Missing embedded shader resource '{EmbeddedShaderResource}'.";
                    _log?.Error("[ChunkTilePass] " + LastError);
                    return;
                }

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
                    LastError = "ChunkTile.fxb is missing required parameters.";
                    _log?.Error("[ChunkTilePass] " + LastError);
                    DisposeShaderAndChunks();
                    return;
                }

                _effectReady = true;
                LastError = null;
                _log?.Info($"[ChunkTilePass] Attached XNA HiDef ChunkTile.fxb ({bytecode.Length} bytes, budget={_maxRebuildsPerFrame}/frame).");
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _log?.Error($"[ChunkTilePass] Initialization failed: {ex}");
                DisposeShaderAndChunks();
            }
        }

        public void OnDetach()
        {
            _attached = false;
            DisposeShaderAndChunks();
        }

        /// <summary>
        /// Runs during DoDraw_Prefix (after GpuLightingPass) to keep visible chunks built
        /// within the per-frame budget and request a one-shot vanilla tileTarget refresh
        /// whenever chunk ownership changes.
        /// </summary>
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

            // Compute visible world-tile bounds with a generous margin for zoom-out and camera damping.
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

            bool hasSpelunker = false;
            bool hasDangerSense = false;
            try
            {
                Player p = Main.LocalPlayer;
                if (p != null)
                {
                    hasSpelunker = p.findTreasure;
                    hasDangerSense = p.dangerSense;
                }
            }
            catch
            {
                // Ignore transient player array states during world transitions.
            }

            bool anyRebuilt = _cache.PrepareVisibleChunks(
                _device,
                minTileX,
                minTileY,
                maxTileX,
                maxTileY,
                hasSpelunker,
                hasDangerSense,
                _maxRebuildsPerFrame);

            // When newly built chunks take ownership of tiles (or drop mined tiles), trigger a
            // tileTarget redraw so vanilla stops drawing duplicates and picks up newly broken/sloped tiles.
            if (anyRebuilt && !Main.renderNow)
                Main.renderCount = 3;
        }

        /// <summary>
        /// Renders all ready visible GPU solid chunks directly onto the active target.
        /// Invoked from Main.DoDraw_Tiles_Solid Prefix while SpriteBatch is NOT active.
        /// </summary>
        public void RenderSolidChunks(ref RenderFrameContext context)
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
                    TileChunk chunk = visible[c];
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

                        Texture2D tileTex = TileTextureAccessor.GetOrLoad(batch.TileType);
                        if (tileTex == null || tileTex.IsDisposed)
                            continue;

                        _paramTileTex.SetValue(tileTex);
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
                _log?.Error($"[ChunkTilePass] RenderSolidChunks failed, falling back to vanilla tiles: {ex.Message}");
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
