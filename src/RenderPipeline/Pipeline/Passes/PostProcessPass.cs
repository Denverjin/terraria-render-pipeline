using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using RenderPipeline.Diagnostics;
using Terraria;
using TerrariaModder.Core.Logging;

namespace RenderPipeline.Pipeline.Passes
{
    /// <summary>
    /// Milestone 5 XNA 4.0 HiDef pixel-art post-processing pass.
    ///
    /// Hooks into FilterManager.EndCapture to intercept the final composited world image
    /// (including sky, lighting, and all vanilla biome/event filters) BEFORE Terraria draws
    /// UI, chat, cursor, and HUD overlays onto the backbuffer.
    ///
    /// Supports two independently toggleable screen-space effects:
    ///   - Pixel-Art Sharp Bilinear filter (crisp pixel edges under zoom / high-DPI scaling)
    ///   - Subtle half-resolution 9-tap separable Gaussian bloom on bright light sources
    ///
    /// When both effects are disabled, IsActiveForRendering returns false and FilterManager
    /// incurs zero extra render-target redirection or GPU work.
    /// </summary>
    public sealed class PostProcessPass : IRenderPass
    {
        public const string EmbeddedShaderResource = "RenderPipeline.Shaders.PostProcess.fxb";

        private static readonly VertexPositionTexture[] FullscreenQuad = new[]
        {
            new VertexPositionTexture(new Vector3(-1f,  1f, 0f), new Vector2(0f, 0f)),
            new VertexPositionTexture(new Vector3( 1f,  1f, 0f), new Vector2(1f, 0f)),
            new VertexPositionTexture(new Vector3(-1f, -1f, 0f), new Vector2(0f, 1f)),
            new VertexPositionTexture(new Vector3( 1f, -1f, 0f), new Vector2(1f, 1f))
        };

        private readonly ILogger _log;

        private GraphicsDevice _device;
        private Effect _effect;
        private EffectTechnique _techBloomExtract;
        private EffectTechnique _techBloomBlurH;
        private EffectTechnique _techBloomBlurV;
        private EffectTechnique _techComposite;

        private EffectParameter _paramSceneTex;
        private EffectParameter _paramBloomTex;
        private EffectParameter _paramTargetTexelSize;
        private EffectParameter _paramSceneSize;
        private EffectParameter _paramSceneTexelSize;
        private EffectParameter _paramBloomTexelSize;
        private EffectParameter _paramBloomThreshold;
        private EffectParameter _paramBloomStrength;
        private EffectParameter _paramPixelArtStrength;
        private EffectParameter _paramPixelArtScale;

        private RenderTarget2D _captureTarget;
        private RenderTarget2D _bloomA;
        private RenderTarget2D _bloomB;
        private int _targetW;
        private int _targetH;

        private bool _attached;
        private bool _effectReady;

        public RenderStage Stage => RenderStage.PostProcess;
        public string Id => "pixel-post-process";
        public string DisplayName => BuildDisplayName();
        public PassBackendKind BackendKind => IsActiveForRendering ? PassBackendKind.GpuShader : PassBackendKind.LegacyBridge;
        public bool IsEnabled { get; set; } = true;
        public bool OverridesVanilla => IsActiveForRendering;

        public bool PixelArtFilterEnabled { get; private set; } = true;
        public bool SubtleBloomEnabled { get; private set; } = true;
        public int BloomIntensityPercent { get; private set; } = 25;

        public bool IsEffectReady => _effectReady;
        public double LastPostProcessUs { get; private set; }
        public string LastError { get; private set; }

        public bool IsActiveForRendering =>
            IsEnabled &&
            _attached &&
            _effectReady &&
            _device != null &&
            !_device.IsDisposed &&
            (PixelArtFilterEnabled || (SubtleBloomEnabled && BloomIntensityPercent > 0));

        public PostProcessPass(ILogger log = null)
        {
            _log = log;
        }

        public static byte[] LoadEmbeddedShaderBytecode()
        {
            var asm = typeof(PostProcessPass).Assembly;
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

        public void Configure(bool pixelArtFilter, bool subtleBloom, int bloomIntensityPercent)
        {
            PixelArtFilterEnabled = pixelArtFilter;
            SubtleBloomEnabled = subtleBloom;
            BloomIntensityPercent = Math.Max(0, Math.Min(100, bloomIntensityPercent));
            IsEnabled = pixelArtFilter || (subtleBloom && BloomIntensityPercent > 0);
        }

        public void ResetWorldState()
        {
            LastPostProcessUs = 0;
        }

        public void OnAttach(GraphicsDevice device)
        {
            _attached = true;
            if (device == null || device.IsDisposed)
                return;

            if (ReferenceEquals(_device, device) && _effectReady && _effect != null && !_effect.IsDisposed)
                return;

            DisposeResources();

            if (device.GraphicsProfile != GraphicsProfile.HiDef)
            {
                LastError = "Post-processing requires GraphicsProfile.HiDef (SM 3.0).";
                _log?.Warn("[PostProcessPass] " + LastError);
                return;
            }

            try
            {
                byte[] bytecode = LoadEmbeddedShaderBytecode();
                if (bytecode == null || bytecode.Length < 4)
                {
                    LastError = $"Missing embedded shader resource '{EmbeddedShaderResource}'.";
                    _log?.Error("[PostProcessPass] " + LastError);
                    return;
                }

                _device = device;
                _effect = new Effect(device, bytecode);
                _techBloomExtract = _effect.Techniques["BloomExtract"];
                _techBloomBlurH = _effect.Techniques["BloomBlurH"];
                _techBloomBlurV = _effect.Techniques["BloomBlurV"];
                _techComposite = _effect.Techniques["Composite"];

                _paramSceneTex = _effect.Parameters["SceneTexture"];
                _paramBloomTex = _effect.Parameters["BloomTexture"];
                _paramTargetTexelSize = _effect.Parameters["TargetTexelSize"];
                _paramSceneSize = _effect.Parameters["SceneSize"];
                _paramSceneTexelSize = _effect.Parameters["SceneTexelSize"];
                _paramBloomTexelSize = _effect.Parameters["BloomTexelSize"];
                _paramBloomThreshold = _effect.Parameters["BloomThreshold"];
                _paramBloomStrength = _effect.Parameters["BloomStrength"];
                _paramPixelArtStrength = _effect.Parameters["PixelArtStrength"];
                _paramPixelArtScale = _effect.Parameters["PixelArtScale"];

                if (_techBloomExtract == null || _techBloomBlurH == null || _techBloomBlurV == null ||
                    _techComposite == null || _paramSceneTex == null || _paramBloomTex == null ||
                    _paramTargetTexelSize == null || _paramSceneSize == null || _paramSceneTexelSize == null ||
                    _paramBloomTexelSize == null || _paramBloomThreshold == null || _paramBloomStrength == null ||
                    _paramPixelArtStrength == null || _paramPixelArtScale == null)
                {
                    LastError = "PostProcess.fxb is missing required techniques or parameters.";
                    _log?.Error("[PostProcessPass] " + LastError);
                    DisposeResources();
                    return;
                }

                _effectReady = true;
                LastError = null;
                _log?.Info($"[PostProcessPass] Attached XNA HiDef PostProcess.fxb ({bytecode.Length} bytes).");
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _log?.Error($"[PostProcessPass] Initialization failed: {ex}");
                DisposeResources();
            }
        }

        public void OnDetach()
        {
            _attached = false;
            DisposeResources();
        }

        public void Execute(ref RenderFrameContext context)
        {
            if (context.GraphicsDevice != null && !ReferenceEquals(_device, context.GraphicsDevice))
                OnAttach(context.GraphicsDevice);
        }

        /// <summary>
        /// Called from FilterManager.EndCapture Prefix to redirect backbuffer presentation into
        /// our private _captureTarget so ApplyAndPresentToBackbuffer can run post-processing.
        /// </summary>
        public bool TryBeginRedirect(Vector2 screenSize, out RenderTarget2D captureTarget)
        {
            captureTarget = null;
            if (!IsActiveForRendering || Main.gameMenu || Main.mapFullscreen || Main.dedServ)
                return false;

            int w = (int)screenSize.X;
            int h = (int)screenSize.Y;
            if (w <= 0 || h <= 0)
            {
                var pp = _device.PresentationParameters;
                w = pp.BackBufferWidth;
                h = pp.BackBufferHeight;
            }
            if (w <= 0 || h <= 0)
                return false;

            if (!EnsureTargets(w, h))
                return false;

            captureTarget = _captureTarget;
            return true;
        }

        /// <summary>
        /// Called from FilterManager.EndCapture Postfix after vanilla filters have finished
        /// compositing the world into _captureTarget. Applies optional Bloom + Sharp Bilinear
        /// and presents the final world image onto the backbuffer before UI renders.
        /// </summary>
        public void ApplyAndPresentToBackbuffer(FrameProfiler profiler)
        {
            if (_device == null || _device.IsDisposed || _captureTarget == null || _captureTarget.IsDisposed)
                return;

            long t0 = Stopwatch.GetTimestamp();

            BlendState prevBlend = _device.BlendState;
            DepthStencilState prevDepth = _device.DepthStencilState;
            RasterizerState prevRaster = _device.RasterizerState;
            SamplerState prevSampler0 = _device.SamplerStates[0];
            SamplerState prevSampler1 = _device.SamplerStates[1];
            Viewport prevViewport = _device.Viewport;

            try
            {
                _device.BlendState = BlendState.Opaque;
                _device.DepthStencilState = DepthStencilState.None;
                _device.RasterizerState = RasterizerState.CullNone;
                _device.SamplerStates[0] = SamplerState.LinearClamp;
                _device.SamplerStates[1] = SamplerState.LinearClamp;

                _paramSceneTex.SetValue(_captureTarget);
                _paramSceneSize.SetValue(new Vector2(_targetW, _targetH));
                _paramSceneTexelSize.SetValue(new Vector2(1f / _targetW, 1f / _targetH));
                _paramBloomThreshold.SetValue(0.78f);

                bool runBloom = SubtleBloomEnabled && BloomIntensityPercent > 0 &&
                                _bloomA != null && !_bloomA.IsDisposed &&
                                _bloomB != null && !_bloomB.IsDisposed;

                if (runBloom)
                {
                    int bw = _bloomA.Width;
                    int bh = _bloomA.Height;
                    Vector2 bloomTexel = new Vector2(1f / bw, 1f / bh);

                    // 1. Extract bright highlights at half resolution
                    _device.SetRenderTarget(_bloomA);
                    _paramTargetTexelSize.SetValue(bloomTexel);
                    _effect.CurrentTechnique = _techBloomExtract;
                    _effect.CurrentTechnique.Passes[0].Apply();
                    _device.DrawUserPrimitives(PrimitiveType.TriangleStrip, FullscreenQuad, 0, 2);

                    // 2. Horizontal 9-tap Gaussian blur
                    _device.SetRenderTarget(_bloomB);
                    _paramBloomTex.SetValue(_bloomA);
                    _paramBloomTexelSize.SetValue(bloomTexel);
                    _effect.CurrentTechnique = _techBloomBlurH;
                    _effect.CurrentTechnique.Passes[0].Apply();
                    _device.DrawUserPrimitives(PrimitiveType.TriangleStrip, FullscreenQuad, 0, 2);

                    // 3. Vertical 9-tap Gaussian blur
                    _device.SetRenderTarget(_bloomA);
                    _paramBloomTex.SetValue(_bloomB);
                    _effect.CurrentTechnique = _techBloomBlurV;
                    _effect.CurrentTechnique.Passes[0].Apply();
                    _device.DrawUserPrimitives(PrimitiveType.TriangleStrip, FullscreenQuad, 0, 2);

                    _paramBloomTex.SetValue(_bloomA);
                    _paramBloomStrength.SetValue(BloomIntensityPercent * 0.006f);
                }
                else
                {
                    _paramBloomTex.SetValue(_captureTarget);
                    _paramBloomStrength.SetValue(0f);
                }

                // 4. Present composited scene directly onto backbuffer
                _device.SetRenderTarget(null);
                Viewport backVp = _device.Viewport;
                _paramTargetTexelSize.SetValue(new Vector2(1f / Math.Max(1, backVp.Width), 1f / Math.Max(1, backVp.Height)));

                float zoom = 1f;
                if (Main.GameViewMatrix != null)
                    zoom = Math.Max(Main.GameViewMatrix.Zoom.X, Main.GameViewMatrix.Zoom.Y);

                _paramPixelArtStrength.SetValue(PixelArtFilterEnabled ? 1.0f : 0.0f);
                _paramPixelArtScale.SetValue(Math.Max(1.0f, zoom));

                _effect.CurrentTechnique = _techComposite;
                _effect.CurrentTechnique.Passes[0].Apply();
                _device.DrawUserPrimitives(PrimitiveType.TriangleStrip, FullscreenQuad, 0, 2);
            }
            catch (Exception ex)
            {
                _log?.Error($"[PostProcessPass] Present failed, disabling post-process: {ex.Message}");
                _effectReady = false;
                try
                {
                    _device.SetRenderTarget(null);
                    Main.spriteBatch.Begin(SpriteSortMode.Immediate, BlendState.Opaque);
                    Main.spriteBatch.Draw(_captureTarget, Vector2.Zero, Color.White);
                    Main.spriteBatch.End();
                }
                catch { }
            }
            finally
            {
                _paramSceneTex?.SetValue((Texture2D)null);
                _paramBloomTex?.SetValue((Texture2D)null);
                _device.Textures[0] = null;
                _device.Textures[1] = null;
                _device.SamplerStates[0] = prevSampler0;
                _device.SamplerStates[1] = prevSampler1;
                _device.BlendState = prevBlend;
                _device.DepthStencilState = prevDepth;
                _device.RasterizerState = prevRaster;
                _device.Viewport = prevViewport;

                double us = (Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency;
                LastPostProcessUs = us;
                profiler?.RecordSectionMicroseconds(ProfileSection.PostProcess, us);
            }
        }

        private bool EnsureTargets(int width, int height)
        {
            bool needBloom = SubtleBloomEnabled && BloomIntensityPercent > 0;
            bool captureOk = _captureTarget != null && !_captureTarget.IsDisposed && !_captureTarget.IsContentLost &&
                             _targetW == width && _targetH == height;
            bool bloomOk = !needBloom || (_bloomA != null && !_bloomA.IsDisposed && !_bloomA.IsContentLost &&
                                          _bloomB != null && !_bloomB.IsDisposed && !_bloomB.IsContentLost);

            if (captureOk && bloomOk)
                return true;

            DisposeTargets();

            try
            {
                _captureTarget = new RenderTarget2D(_device, width, height, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
                if (needBloom)
                {
                    int bw = Math.Max(1, width / 2);
                    int bh = Math.Max(1, height / 2);
                    _bloomA = new RenderTarget2D(_device, bw, bh, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
                    _bloomB = new RenderTarget2D(_device, bw, bh, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
                }
                _targetW = width;
                _targetH = height;
                return true;
            }
            catch (Exception ex)
            {
                _log?.Error($"[PostProcessPass] Failed to allocate {width}x{height} targets: {ex.Message}");
                DisposeTargets();
                return false;
            }
        }

        private string BuildDisplayName()
        {
            if (!IsActiveForRendering)
                return "Filters & Water Shaders (Legacy Bridge)";

            bool hasSharp = PixelArtFilterEnabled;
            bool hasBloom = SubtleBloomEnabled && BloomIntensityPercent > 0;
            if (hasSharp && hasBloom)
                return $"PostProcess (Sharp+Bloom {BloomIntensityPercent}%)";
            if (hasSharp)
                return "PostProcess (Sharp Bilinear)";
            return $"PostProcess (Bloom {BloomIntensityPercent}%)";
        }

        private void DisposeTargets()
        {
            _captureTarget?.Dispose(); _captureTarget = null;
            _bloomA?.Dispose(); _bloomA = null;
            _bloomB?.Dispose(); _bloomB = null;
            _targetW = 0;
            _targetH = 0;
        }

        private void DisposeResources()
        {
            DisposeTargets();
            _effect?.Dispose(); _effect = null;
            _techBloomExtract = null;
            _techBloomBlurH = null;
            _techBloomBlurV = null;
            _techComposite = null;
            _paramSceneTex = null;
            _paramBloomTex = null;
            _paramTargetTexelSize = null;
            _paramSceneSize = null;
            _paramSceneTexelSize = null;
            _paramBloomTexelSize = null;
            _paramBloomThreshold = null;
            _paramBloomStrength = null;
            _paramPixelArtStrength = null;
            _paramPixelArtScale = null;
            _effectReady = false;
            _device = null;
        }
    }
}
