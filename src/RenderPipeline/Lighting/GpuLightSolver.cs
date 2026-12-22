using System;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Graphics.PackedVector;
using Terraria.Graphics.Light;
using TerrariaModder.Core.Logging;

namespace RenderPipeline.Lighting
{
    /// <summary>
    /// XNA 4.0 HiDef GPU lighting propagation solver.
    ///
    /// Uploads per-tile emissive light (row-major) and per-tile RGB attenuation factors,
    /// executes N horizontal+vertical separable SM 3.0 ping-pong passes (radius 12 per pass),
    /// exposes the resulting RenderTarget2D directly for future GPU tile shaders, and
    /// provides zero-stall double-buffered CPU readback for the vanilla Color lighting bridge.
    /// </summary>
    public sealed class GpuLightSolver : IDisposable
    {
        public const string EmbeddedShaderResource = "RenderPipeline.Shaders.LightPropagation.fxb";
        public const float VanillaCutoffThreshold = 0.0185f;
        public const int ShaderStepRadius = 12;

        // When falling back from FP16 HalfVector4 to RGBA8 Color, encode [0, ColorModeLightScale] into [0, 1].
        private const float ColorModeLightScale = 2.0f;

        private readonly ILogger _log;
        private GraphicsDevice _device;
        private Effect _effect;
        private EffectTechnique _techH;
        private EffectTechnique _techV;
        private EffectParameter _paramLightTex;
        private EffectParameter _paramDecayTex;
        private EffectParameter _paramTexelSize;
        private EffectParameter _paramCutoff;

        private static readonly VertexPositionTexture[] FullscreenQuad = new[]
        {
            new VertexPositionTexture(new Vector3(-1f,  1f, 0f), new Vector2(0f, 0f)),
            new VertexPositionTexture(new Vector3( 1f,  1f, 0f), new Vector2(1f, 0f)),
            new VertexPositionTexture(new Vector3(-1f, -1f, 0f), new Vector2(0f, 1f)),
            new VertexPositionTexture(new Vector3( 1f, -1f, 0f), new Vector2(1f, 1f))
        };

        private int _width;
        private int _height;
        private bool _useHalfVector4;

        private Texture2D _emissiveTex;
        private Texture2D _decayTex;
        private RenderTarget2D _pingPongA;
        private RenderTarget2D _pingPongB;
        private readonly RenderTarget2D[] _readbackRing = new RenderTarget2D[2];
        private readonly Rectangle[] _ringAreas = new Rectangle[2];
        private readonly bool[] _ringReady = new bool[2];
        private int _writeSlot;

        private HalfVector4[] _uploadHalf;
        private Color[] _uploadColor;
        private Color[] _decayUpload;
        private HalfVector4[] _readbackHalf;
        private Color[] _readbackColor;

        public bool IsReady => _device != null && !_device.IsDisposed && _effect != null;
        public bool UsingFp16 => _useHalfVector4;
        public RenderTarget2D ActiveLightTexture { get; private set; }
        public Rectangle ActiveLightArea { get; private set; }
        public string LastError { get; private set; }

        public GpuLightSolver(ILogger log = null)
        {
            _log = log;
        }

        public static byte[] LoadEmbeddedShaderBytecode()
        {
            var asm = typeof(GpuLightSolver).Assembly;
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

        public bool Initialize(GraphicsDevice device)
        {
            if (device == null || device.IsDisposed)
                return false;

            if (ReferenceEquals(_device, device) && IsReady)
                return true;

            Dispose();

            if (device.GraphicsProfile != GraphicsProfile.HiDef)
            {
                LastError = "GPU lighting requires GraphicsProfile.HiDef (SM 3.0).";
                _log?.Warn("[GpuLightSolver] " + LastError);
                return false;
            }

            try
            {
                byte[] bytecode = LoadEmbeddedShaderBytecode();
                if (bytecode == null || bytecode.Length < 4)
                {
                    LastError = $"Missing embedded shader resource '{EmbeddedShaderResource}'.";
                    _log?.Error("[GpuLightSolver] " + LastError);
                    return false;
                }

                _device = device;
                _effect = new Effect(device, bytecode);
                _techH = _effect.Techniques["PropagateHorizontal"];
                _techV = _effect.Techniques["PropagateVertical"];
                _paramLightTex = _effect.Parameters["LightTexture"];
                _paramDecayTex = _effect.Parameters["DecayTexture"];
                _paramTexelSize = _effect.Parameters["TexelSize"];
                _paramCutoff = _effect.Parameters["CutoffThreshold"];

                if (_techH == null || _techV == null || _paramLightTex == null || _paramDecayTex == null ||
                    _paramTexelSize == null || _paramCutoff == null)
                {
                    LastError = "LightPropagation.fxb is missing required techniques or parameters.";
                    _log?.Error("[GpuLightSolver] " + LastError);
                    Dispose();
                    return false;
                }

                LastError = null;
                _log?.Info($"[GpuLightSolver] Initialized XNA HiDef vs_3_0+ps_3_0 light propagation shader ({bytecode.Length} bytes).");
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _log?.Error($"[GpuLightSolver] Initialization failed: {ex}");
                Dispose();
                return false;
            }
        }

        public void ResetReadbackRing()
        {
            _ringReady[0] = false;
            _ringReady[1] = false;
            _writeSlot = 0;
            ActiveLightTexture = null;
            ActiveLightArea = Rectangle.Empty;
        }

        /// <summary>
        /// Uploads the current scanned LightMap input, runs GPU propagation passes into the
        /// current ring slot, and produces a CPU readback callback from the completed slot
        /// (1-frame delayed to avoid D3D9 pipeline stalls; immediate on the very first frame).
        /// </summary>
        public bool SolveAndReadback(
            LightMap workingMap,
            Vector3[] columnMajorColors,
            LightMaskMode[] columnMajorMask,
            Rectangle processedArea,
            int iterations,
            out Rectangle completedArea,
            out Action<Vector3[], int, int> writeCompletedColors)
        {
            completedArea = Rectangle.Empty;
            writeCompletedColors = null;

            if (!IsReady || workingMap == null || columnMajorColors == null || columnMajorMask == null)
                return false;

            int width = workingMap.Width;
            int height = workingMap.Height;
            if (width <= 0 || height <= 0)
                return false;

            if (!EnsureSurfaceSize(width, height))
                return false;

            int clampedIter = Math.Max(1, Math.Min(6, iterations));
            PackAndUploadInputs(workingMap, columnMajorColors, columnMajorMask, width, height);

            int targetSlot = _writeSlot;
            RenderTarget2D outputTarget = _readbackRing[targetSlot];
            RunPropagationPasses(outputTarget, width, height, clampedIter);

            _ringAreas[targetSlot] = processedArea;
            _ringReady[targetSlot] = true;
            ActiveLightTexture = outputTarget;
            ActiveLightArea = processedArea;

            int prevSlot = 1 - targetSlot;
            int readSlot = _ringReady[prevSlot] ? prevSlot : targetSlot;
            _writeSlot = prevSlot;

            RenderTarget2D readTarget = _readbackRing[readSlot];
            completedArea = _ringAreas[readSlot];

            if (_useHalfVector4)
            {
                readTarget.GetData(_readbackHalf);
                HalfVector4[] captured = _readbackHalf;
                writeCompletedColors = (dstColors, dstW, dstH) =>
                {
                    int w = Math.Min(width, dstW);
                    int h = Math.Min(height, dstH);
                    for (int y = 0; y < h; y++)
                    {
                        int rowBase = y * width;
                        for (int x = 0; x < w; x++)
                        {
                            Vector4 v = captured[rowBase + x].ToVector4();
                            int colIdx = x * dstH + y;
                            dstColors[colIdx].X = v.X;
                            dstColors[colIdx].Y = v.Y;
                            dstColors[colIdx].Z = v.Z;
                        }
                    }
                };
            }
            else
            {
                readTarget.GetData(_readbackColor);
                Color[] captured = _readbackColor;
                const float inv255Scale = ColorModeLightScale / 255f;
                writeCompletedColors = (dstColors, dstW, dstH) =>
                {
                    int w = Math.Min(width, dstW);
                    int h = Math.Min(height, dstH);
                    for (int y = 0; y < h; y++)
                    {
                        int rowBase = y * width;
                        for (int x = 0; x < w; x++)
                        {
                            Color c = captured[rowBase + x];
                            int colIdx = x * dstH + y;
                            dstColors[colIdx].X = c.R * inv255Scale;
                            dstColors[colIdx].Y = c.G * inv255Scale;
                            dstColors[colIdx].Z = c.B * inv255Scale;
                        }
                    }
                };
            }

            return true;
        }

        private bool EnsureSurfaceSize(int width, int height)
        {
            if (_width == width && _height == height &&
                _emissiveTex != null && !_emissiveTex.IsDisposed &&
                _pingPongA != null && !_pingPongA.IsContentLost &&
                _pingPongB != null && !_pingPongB.IsContentLost &&
                _readbackRing[0] != null && !_readbackRing[0].IsContentLost &&
                _readbackRing[1] != null && !_readbackRing[1].IsContentLost)
            {
                return true;
            }

            DisposeSurfaces();
            _width = width;
            _height = height;

            int pixelCount = width * height;
            try
            {
                // Prefer FP16 HalfVector4 so HDR light values > 1.0 propagate without banding.
                _useHalfVector4 = TryAllocateLightSurfaces(width, height, SurfaceFormat.HalfVector4);
                if (!_useHalfVector4)
                {
                    _log?.Warn("[GpuLightSolver] HalfVector4 RT unavailable; falling back to RGBA8 Color (2.0x scaled).");
                    if (!TryAllocateLightSurfaces(width, height, SurfaceFormat.Color))
                        return false;
                }

                _decayTex = new Texture2D(_device, width, height, false, SurfaceFormat.Color);
                _decayUpload = new Color[pixelCount];
                if (_useHalfVector4)
                {
                    _uploadHalf = new HalfVector4[pixelCount];
                    _readbackHalf = new HalfVector4[pixelCount];
                    _uploadColor = null;
                    _readbackColor = null;
                }
                else
                {
                    _uploadColor = new Color[pixelCount];
                    _readbackColor = new Color[pixelCount];
                    _uploadHalf = null;
                    _readbackHalf = null;
                }

                ResetReadbackRing();
                _log?.Info($"[GpuLightSolver] Allocated {width}x{height} surfaces (format={(_useHalfVector4 ? "HalfVector4" : "Color")}).");
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _log?.Error($"[GpuLightSolver] Failed to allocate {width}x{height} GPU lighting surfaces: {ex.Message}");
                DisposeSurfaces();
                return false;
            }
        }

        private bool TryAllocateLightSurfaces(int width, int height, SurfaceFormat format)
        {
            try
            {
                _emissiveTex = new Texture2D(_device, width, height, false, format);
                _pingPongA = new RenderTarget2D(_device, width, height, false, format, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
                _pingPongB = new RenderTarget2D(_device, width, height, false, format, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
                _readbackRing[0] = new RenderTarget2D(_device, width, height, false, format, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
                _readbackRing[1] = new RenderTarget2D(_device, width, height, false, format, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
                return true;
            }
            catch
            {
                DisposeSurfaces();
                return false;
            }
        }

        private void PackAndUploadInputs(
            LightMap map,
            Vector3[] colColors,
            LightMaskMode[] colMask,
            int width,
            int height)
        {
            Color decayAir = PackDecayColor(map.LightDecayThroughAir, map.LightDecayThroughAir, map.LightDecayThroughAir);
            Color decaySolid = PackDecayColor(map.LightDecayThroughSolid, map.LightDecayThroughSolid, map.LightDecayThroughSolid);
            Color decayCracked = PackDecayColor(map.LightDecayThroughCrackedBrick, map.LightDecayThroughCrackedBrick, map.LightDecayThroughCrackedBrick);
            Color decayWater = PackDecayColor(map.LightDecayThroughWater.X, map.LightDecayThroughWater.Y, map.LightDecayThroughWater.Z);
            Color decayHoney = PackDecayColor(map.LightDecayThroughHoney.X, map.LightDecayThroughHoney.Y, map.LightDecayThroughHoney.Z);

            // LightMap stores tiles in column-major order (x * height + y); GPU textures are row-major (y * width + x).
            if (_useHalfVector4)
            {
                for (int x = 0; x < width; x++)
                {
                    int colBase = x * height;
                    for (int y = 0; y < height; y++)
                    {
                        int srcIdx = colBase + y;
                        int dstIdx = y * width + x;
                        Vector3 c = colColors[srcIdx];
                        _uploadHalf[dstIdx] = new HalfVector4(c.X, c.Y, c.Z, 1f);
                        _decayUpload[dstIdx] = SelectDecay(colMask[srcIdx], decayAir, decaySolid, decayCracked, decayWater, decayHoney);
                    }
                }
                _emissiveTex.SetData(_uploadHalf);
            }
            else
            {
                const float invScale = 255f / ColorModeLightScale;
                for (int x = 0; x < width; x++)
                {
                    int colBase = x * height;
                    for (int y = 0; y < height; y++)
                    {
                        int srcIdx = colBase + y;
                        int dstIdx = y * width + x;
                        Vector3 c = colColors[srcIdx];
                        _uploadColor[dstIdx] = new Color(
                            ClampByte(c.X * invScale),
                            ClampByte(c.Y * invScale),
                            ClampByte(c.Z * invScale),
                            (byte)255);
                        _decayUpload[dstIdx] = SelectDecay(colMask[srcIdx], decayAir, decaySolid, decayCracked, decayWater, decayHoney);
                    }
                }
                _emissiveTex.SetData(_uploadColor);
            }

            _decayTex.SetData(_decayUpload);
        }

        private void RunPropagationPasses(RenderTarget2D finalTarget, int width, int height, int iterations)
        {
            RenderTargetBinding[] prevTargets = _device.GetRenderTargets();
            Viewport prevViewport = _device.Viewport;
            BlendState prevBlend = _device.BlendState;
            DepthStencilState prevDepth = _device.DepthStencilState;
            RasterizerState prevRaster = _device.RasterizerState;

            try
            {
                _device.BlendState = BlendState.Opaque;
                _device.DepthStencilState = DepthStencilState.None;
                _device.RasterizerState = RasterizerState.CullNone;

                _paramTexelSize.SetValue(new Vector2(1f / width, 1f / height));
                _paramCutoff.SetValue(_useHalfVector4 ? VanillaCutoffThreshold : VanillaCutoffThreshold / ColorModeLightScale);
                _paramDecayTex.SetValue(_decayTex);

                Texture2D currentSource = _emissiveTex;

                for (int iter = 0; iter < iterations; iter++)
                {
                    // Horizontal pass: currentSource -> _pingPongA
                    _device.SetRenderTarget(_pingPongA);
                    _paramLightTex.SetValue(currentSource);
                    _effect.CurrentTechnique = _techH;
                    _effect.CurrentTechnique.Passes[0].Apply();
                    _device.DrawUserPrimitives(PrimitiveType.TriangleStrip, FullscreenQuad, 0, 2);

                    // Vertical pass: _pingPongA -> finalTarget on last iteration, otherwise _pingPongB
                    RenderTarget2D vTarget = (iter == iterations - 1) ? finalTarget : _pingPongB;
                    _device.SetRenderTarget(vTarget);
                    _paramLightTex.SetValue(_pingPongA);
                    _effect.CurrentTechnique = _techV;
                    _effect.CurrentTechnique.Passes[0].Apply();
                    _device.DrawUserPrimitives(PrimitiveType.TriangleStrip, FullscreenQuad, 0, 2);

                    currentSource = vTarget;
                }
            }
            finally
            {
                _paramLightTex?.SetValue((Texture2D)null);
                _paramDecayTex?.SetValue((Texture2D)null);
                _device.Textures[0] = null;
                _device.Textures[1] = null;
                _device.SetRenderTargets(prevTargets);
                _device.Viewport = prevViewport;
                _device.BlendState = prevBlend;
                _device.DepthStencilState = prevDepth;
                _device.RasterizerState = prevRaster;
            }
        }

        /// <summary>
        /// Exact CPU mirror of LightPropagation.fx used by automated verification tests to validate
        /// numerical parity, solid-wall occlusion, and corner propagation without a live GPU context.
        /// </summary>
        public static Vector3[] ReferenceCpuPropagate(
            Vector3[] rowMajorLight,
            Vector3[] rowMajorDecay,
            int width,
            int height,
            int iterations)
        {
            int count = width * height;
            Vector3[] curr = new Vector3[count];
            Vector3[] temp = new Vector3[count];
            Array.Copy(rowMajorLight, curr, count);

            for (int iter = 0; iter < iterations; iter++)
            {
                // Horizontal
                for (int y = 0; y < height; y++)
                {
                    int row = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        Vector3 best = curr[row + x];
                        Vector3 tL = Vector3.One;
                        Vector3 tR = Vector3.One;
                        for (int k = 1; k <= ShaderStepRadius; k++)
                        {
                            if (x - k >= 0)
                            {
                                tL *= rowMajorDecay[row + x - k];
                                best = Vector3.Max(best, curr[row + x - k] * tL);
                            }
                            if (x + k < width)
                            {
                                tR *= rowMajorDecay[row + x + k];
                                best = Vector3.Max(best, curr[row + x + k] * tR);
                            }
                        }
                        temp[row + x] = ApplyCutoff(best);
                    }
                }

                // Vertical
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        Vector3 best = temp[y * width + x];
                        Vector3 tU = Vector3.One;
                        Vector3 tD = Vector3.One;
                        for (int k = 1; k <= ShaderStepRadius; k++)
                        {
                            if (y - k >= 0)
                            {
                                int idx = (y - k) * width + x;
                                tU *= rowMajorDecay[idx];
                                best = Vector3.Max(best, temp[idx] * tU);
                            }
                            if (y + k < height)
                            {
                                int idx = (y + k) * width + x;
                                tD *= rowMajorDecay[idx];
                                best = Vector3.Max(best, temp[idx] * tD);
                            }
                        }
                        curr[y * width + x] = ApplyCutoff(best);
                    }
                }
            }

            return curr;
        }

        private static Vector3 ApplyCutoff(Vector3 v)
        {
            return new Vector3(
                v.X >= VanillaCutoffThreshold ? v.X : 0f,
                v.Y >= VanillaCutoffThreshold ? v.Y : 0f,
                v.Z >= VanillaCutoffThreshold ? v.Z : 0f);
        }

        private static Color PackDecayColor(float r, float g, float b)
        {
            return new Color(ClampByte(r * 255f), ClampByte(g * 255f), ClampByte(b * 255f), (byte)255);
        }

        private static byte ClampByte(float v)
        {
            if (v <= 0f) return 0;
            if (v >= 255f) return 255;
            return (byte)(v + 0.5f);
        }

        private static Color SelectDecay(LightMaskMode mode, Color air, Color solid, Color cracked, Color water, Color honey)
        {
            switch (mode)
            {
                case LightMaskMode.Solid: return solid;
                case LightMaskMode.CrackedBricks: return cracked;
                case LightMaskMode.Water: return water;
                case LightMaskMode.Honey: return honey;
                default: return air;
            }
        }

        private void DisposeSurfaces()
        {
            _emissiveTex?.Dispose(); _emissiveTex = null;
            _decayTex?.Dispose(); _decayTex = null;
            _pingPongA?.Dispose(); _pingPongA = null;
            _pingPongB?.Dispose(); _pingPongB = null;
            _readbackRing[0]?.Dispose(); _readbackRing[0] = null;
            _readbackRing[1]?.Dispose(); _readbackRing[1] = null;
            _width = 0;
            _height = 0;
            ResetReadbackRing();
        }

        public void Dispose()
        {
            DisposeSurfaces();
            _effect?.Dispose(); _effect = null;
            _techH = null;
            _techV = null;
            _paramLightTex = null;
            _paramDecayTex = null;
            _paramTexelSize = null;
            _paramCutoff = null;
            _device = null;
        }
    }
}
