using System;
using System.IO;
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
    /// Uses high-water-mark capacity-pooled textures (aligned up to 32-tile blocks) and a
    /// triple-buffered upload/readback ring so +/-1 tile camera oscillations never trigger
    /// VRAM reallocations, managed heap churn, or D3D9 SetData/GetData pipeline stalls.
    /// </summary>
    public sealed class GpuLightSolver : IDisposable
    {
        public const string EmbeddedShaderResource = "RenderPipeline.Shaders.LightPropagation.fxb";
        public const float VanillaCutoffThreshold = 0.0185f;
        public const int ShaderStepRadius = 12;

        private const int RingSlots = 3;
        private const int CapacityAlign = 32;
        private const int CapacityPadding = 16;
        private const float ColorModeLightScale = 2.0f;

        private readonly ILogger _log;
        private GraphicsDevice _device;
        private Effect _effect;
        private EffectTechnique _techH;
        private EffectTechnique _techV;
        private EffectParameter _paramLightTex;
        private EffectParameter _paramDecayTex;
        private EffectParameter _paramPoolTexelSize;
        private EffectParameter _paramActiveTexelSize;
        private EffectParameter _paramActiveUvMax;
        private EffectParameter _paramCutoff;

        private static readonly VertexPositionTexture[] FullscreenQuad = new[]
        {
            new VertexPositionTexture(new Vector3(-1f,  1f, 0f), new Vector2(0f, 0f)),
            new VertexPositionTexture(new Vector3( 1f,  1f, 0f), new Vector2(1f, 0f)),
            new VertexPositionTexture(new Vector3(-1f, -1f, 0f), new Vector2(0f, 1f)),
            new VertexPositionTexture(new Vector3( 1f, -1f, 0f), new Vector2(1f, 1f))
        };

        private int _capWidth;
        private int _capHeight;
        private bool _useHalfVector4;

        private readonly Texture2D[] _emissiveRing = new Texture2D[RingSlots];
        private readonly Texture2D[] _decayRing = new Texture2D[RingSlots];
        private RenderTarget2D _pingPongA;
        private RenderTarget2D _pingPongB;
        private readonly RenderTarget2D[] _readbackRing = new RenderTarget2D[RingSlots];
        private readonly Rectangle[] _ringAreas = new Rectangle[RingSlots];
        private readonly int[] _ringWidth = new int[RingSlots];
        private readonly int[] _ringHeight = new int[RingSlots];
        private readonly bool[] _ringReady = new bool[RingSlots];
        private readonly uint[] _slotDecayVersion = new uint[RingSlots];
        private int _writeSlot;

        private HalfVector4[] _uploadHalf;
        private Color[] _uploadColor;
        private Color[] _decayUpload;
        private HalfVector4[] _readbackHalf;
        private Color[] _readbackColor;
        private int _lastReadbackWidth;
        private int _lastReadbackHeight;

        public bool IsReady => _device != null && !_device.IsDisposed && _effect != null;
        public bool UsingFp16 => _useHalfVector4;
        public int CapacityWidth => _capWidth;
        public int CapacityHeight => _capHeight;
        public int SurfaceAllocationCount { get; private set; }
        public RenderTarget2D ActiveLightTexture { get; private set; }
        public Rectangle ActiveLightArea { get; private set; }
        public string LastError { get; private set; }

        public GpuLightSolver(ILogger log = null)
        {
            _log = log;
        }

        public static int AlignCapacity(int required)
        {
            int padded = Math.Max(1, required) + CapacityPadding;
            return ((padded + CapacityAlign - 1) / CapacityAlign) * CapacityAlign;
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
                _paramPoolTexelSize = _effect.Parameters["PoolTexelSize"];
                _paramActiveTexelSize = _effect.Parameters["ActiveTexelSize"];
                _paramActiveUvMax = _effect.Parameters["ActiveUvMax"];
                _paramCutoff = _effect.Parameters["CutoffThreshold"];

                if (_techH == null || _techV == null || _paramLightTex == null || _paramDecayTex == null ||
                    _paramPoolTexelSize == null || _paramActiveTexelSize == null || _paramActiveUvMax == null ||
                    _paramCutoff == null)
                {
                    LastError = "LightPropagation.fxb is missing required techniques or parameters.";
                    _log?.Error("[GpuLightSolver] " + LastError);
                    Dispose();
                    return false;
                }

                LastError = null;
                SurfaceAllocationCount = 0;
                _log?.Info($"[GpuLightSolver] Initialized XNA HiDef vs_3_0+ps_3_0 pooled shader ({bytecode.Length} bytes).");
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
            for (int i = 0; i < RingSlots; i++)
            {
                _ringReady[i] = false;
                _ringWidth[i] = 0;
                _ringHeight[i] = 0;
                _ringAreas[i] = Rectangle.Empty;
                _slotDecayVersion[i] = 0;
            }
            _writeSlot = 0;
            _lastReadbackWidth = 0;
            _lastReadbackHeight = 0;
            ActiveLightTexture = null;
            ActiveLightArea = Rectangle.Empty;
        }

        /// <summary>
        /// Uploads scanned input into the current upload slot, executes GPU propagation passes
        /// inside the active viewport of the pooled targets, and performs a zero-allocation
        /// readback from the oldest completed ring slot (2 frames behind in steady state).
        /// </summary>
        public bool SolveAndReadback(
            LightMap workingMap,
            Vector3[] columnMajorColors,
            LightMaskMode[] columnMajorMask,
            Rectangle processedArea,
            int iterations,
            uint staticMaskVersion,
            out Rectangle completedArea)
        {
            completedArea = Rectangle.Empty;

            if (!IsReady || workingMap == null || columnMajorColors == null || columnMajorMask == null)
                return false;

            int width = workingMap.Width;
            int height = workingMap.Height;
            if (width <= 0 || height <= 0)
                return false;

            if (!EnsureCapacity(width, height))
                return false;

            int clampedIter = Math.Max(1, Math.Min(6, iterations));
            int slot = _writeSlot;

            bool uploadDecay = _slotDecayVersion[slot] != staticMaskVersion || staticMaskVersion == 0;
            PackAndUploadInputs(workingMap, columnMajorColors, columnMajorMask, width, height, slot, uploadDecay);
            if (uploadDecay)
                _slotDecayVersion[slot] = staticMaskVersion;
            RunPropagationPasses(_emissiveRing[slot], _decayRing[slot], _readbackRing[slot], width, height, clampedIter);

            _ringAreas[slot] = processedArea;
            _ringWidth[slot] = width;
            _ringHeight[slot] = height;
            _ringReady[slot] = true;
            ActiveLightTexture = _readbackRing[slot];
            ActiveLightArea = processedArea;

            // Read the oldest completed slot (2 frames old in steady state) to stay ahead of
            // D3D9's 2-3 frame GPU command queue without stalling. On the very first frame after
            // reset, read the current slot immediately so the world is never dark for a frame.
            int oldestSlot = (slot + 1) % RingSlots;
            int middleSlot = (slot + 2) % RingSlots;
            int readSlot = _ringReady[oldestSlot] ? oldestSlot : (_ringReady[middleSlot] ? middleSlot : slot);
            _writeSlot = oldestSlot;

            int readW = _ringWidth[readSlot];
            int readH = _ringHeight[readSlot];
            int readCount = readW * readH;
            Rectangle subRect = new Rectangle(0, 0, readW, readH);

            if (_useHalfVector4)
                _readbackRing[readSlot].GetData(0, subRect, _readbackHalf, 0, readCount);
            else
                _readbackRing[readSlot].GetData(0, subRect, _readbackColor, 0, readCount);

            _lastReadbackWidth = readW;
            _lastReadbackHeight = readH;
            completedArea = _ringAreas[readSlot];
            return true;
        }

        /// <summary>
        /// Zero-allocation transfer from the solver's latest row-major readback buffer into
        /// Terraria's column-major LightMap._colors array.
        /// </summary>
        public void CopyReadbackToColumnMajor(Vector3[] dstColors, int dstW, int dstH)
        {
            int srcW = _lastReadbackWidth;
            int srcH = _lastReadbackHeight;
            if (srcW <= 0 || srcH <= 0 || dstColors == null)
                return;

            int w = Math.Min(srcW, dstW);
            int h = Math.Min(srcH, dstH);

            if (_useHalfVector4)
            {
                HalfVector4[] buf = _readbackHalf;
                for (int y = 0; y < h; y++)
                {
                    int rowBase = y * srcW;
                    for (int x = 0; x < w; x++)
                    {
                        Vector4 v = buf[rowBase + x].ToVector4();
                        int colIdx = x * dstH + y;
                        dstColors[colIdx].X = v.X;
                        dstColors[colIdx].Y = v.Y;
                        dstColors[colIdx].Z = v.Z;
                    }
                }
            }
            else
            {
                Color[] buf = _readbackColor;
                const float inv255Scale = ColorModeLightScale / 255f;
                for (int y = 0; y < h; y++)
                {
                    int rowBase = y * srcW;
                    for (int x = 0; x < w; x++)
                    {
                        Color c = buf[rowBase + x];
                        int colIdx = x * dstH + y;
                        dstColors[colIdx].X = c.R * inv255Scale;
                        dstColors[colIdx].Y = c.G * inv255Scale;
                        dstColors[colIdx].Z = c.B * inv255Scale;
                    }
                }
            }
        }

        private bool EnsureCapacity(int requiredWidth, int requiredHeight)
        {
            if (requiredWidth <= _capWidth && requiredHeight <= _capHeight && AreSurfacesIntact())
                return true;

            int newCapW = Math.Max(_capWidth, AlignCapacity(requiredWidth));
            int newCapH = Math.Max(_capHeight, AlignCapacity(requiredHeight));

            DisposeSurfaces();
            _capWidth = newCapW;
            _capHeight = newCapH;

            int capacityPixels = newCapW * newCapH;
            try
            {
                _useHalfVector4 = TryAllocateLightSurfaces(newCapW, newCapH, SurfaceFormat.HalfVector4);
                if (!_useHalfVector4)
                {
                    _log?.Warn("[GpuLightSolver] HalfVector4 RT unavailable; falling back to RGBA8 Color (2.0x scaled).");
                    if (!TryAllocateLightSurfaces(newCapW, newCapH, SurfaceFormat.Color))
                        return false;
                }

                for (int i = 0; i < RingSlots; i++)
                    _decayRing[i] = new Texture2D(_device, newCapW, newCapH, false, SurfaceFormat.Color);

                _decayUpload = new Color[capacityPixels];
                if (_useHalfVector4)
                {
                    _uploadHalf = new HalfVector4[capacityPixels];
                    _readbackHalf = new HalfVector4[capacityPixels];
                    _uploadColor = null;
                    _readbackColor = null;
                }
                else
                {
                    _uploadColor = new Color[capacityPixels];
                    _readbackColor = new Color[capacityPixels];
                    _uploadHalf = null;
                    _readbackHalf = null;
                }

                ResetReadbackRing();
                SurfaceAllocationCount++;
                _log?.Info($"[GpuLightSolver] Allocated pooled {newCapW}x{newCapH} surfaces for {requiredWidth}x{requiredHeight} (format={(_useHalfVector4 ? "HalfVector4" : "Color")}, ring={RingSlots}, allocs={SurfaceAllocationCount}).");
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _log?.Error($"[GpuLightSolver] Failed to allocate {newCapW}x{newCapH} pooled GPU surfaces: {ex.Message}");
                DisposeSurfaces();
                return false;
            }
        }

        private bool AreSurfacesIntact()
        {
            if (_pingPongA == null || _pingPongA.IsDisposed || _pingPongA.IsContentLost) return false;
            if (_pingPongB == null || _pingPongB.IsDisposed || _pingPongB.IsContentLost) return false;
            for (int i = 0; i < RingSlots; i++)
            {
                if (_emissiveRing[i] == null || _emissiveRing[i].IsDisposed) return false;
                if (_decayRing[i] == null || _decayRing[i].IsDisposed) return false;
                if (_readbackRing[i] == null || _readbackRing[i].IsDisposed || _readbackRing[i].IsContentLost) return false;
            }
            return true;
        }

        private bool TryAllocateLightSurfaces(int width, int height, SurfaceFormat format)
        {
            try
            {
                for (int i = 0; i < RingSlots; i++)
                {
                    _emissiveRing[i] = new Texture2D(_device, width, height, false, format);
                    _readbackRing[i] = new RenderTarget2D(_device, width, height, false, format, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
                }
                _pingPongA = new RenderTarget2D(_device, width, height, false, format, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
                _pingPongB = new RenderTarget2D(_device, width, height, false, format, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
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
            int height,
            int slot,
            bool uploadDecay)
        {
            int pixelCount = width * height;
            Rectangle subRect = new Rectangle(0, 0, width, height);

            // Pack tightly into the first width*height elements and upload only the active sub-rectangle.
            if (_useHalfVector4)
            {
                for (int x = 0; x < width; x++)
                {
                    int colBase = x * height;
                    for (int y = 0; y < height; y++)
                    {
                        Vector3 c = colColors[colBase + y];
                        _uploadHalf[y * width + x] = new HalfVector4(c.X, c.Y, c.Z, 1f);
                    }
                }
                _emissiveRing[slot].SetData(0, subRect, _uploadHalf, 0, pixelCount);
            }
            else
            {
                const float invScale = 255f / ColorModeLightScale;
                for (int x = 0; x < width; x++)
                {
                    int colBase = x * height;
                    for (int y = 0; y < height; y++)
                    {
                        Vector3 c = colColors[colBase + y];
                        _uploadColor[y * width + x] = new Color(
                            ClampByte(c.X * invScale),
                            ClampByte(c.Y * invScale),
                            ClampByte(c.Z * invScale),
                            (byte)255);
                    }
                }
                _emissiveRing[slot].SetData(0, subRect, _uploadColor, 0, pixelCount);
            }

            if (uploadDecay)
            {
                Color decayAir = PackDecayColor(map.LightDecayThroughAir, map.LightDecayThroughAir, map.LightDecayThroughAir);
                Color decaySolid = PackDecayColor(map.LightDecayThroughSolid, map.LightDecayThroughSolid, map.LightDecayThroughSolid);
                Color decayCracked = PackDecayColor(map.LightDecayThroughCrackedBrick, map.LightDecayThroughCrackedBrick, map.LightDecayThroughCrackedBrick);
                Color decayWater = PackDecayColor(map.LightDecayThroughWater.X, map.LightDecayThroughWater.Y, map.LightDecayThroughWater.Z);
                Color decayHoney = PackDecayColor(map.LightDecayThroughHoney.X, map.LightDecayThroughHoney.Y, map.LightDecayThroughHoney.Z);

                for (int x = 0; x < width; x++)
                {
                    int colBase = x * height;
                    for (int y = 0; y < height; y++)
                    {
                        _decayUpload[y * width + x] = SelectDecay(colMask[colBase + y], decayAir, decaySolid, decayCracked, decayWater, decayHoney);
                    }
                }
                _decayRing[slot].SetData(0, subRect, _decayUpload, 0, pixelCount);
            }
        }

        private void RunPropagationPasses(
            Texture2D emissiveTex,
            Texture2D decayTex,
            RenderTarget2D finalTarget,
            int activeWidth,
            int activeHeight,
            int iterations)
        {
            RenderTargetBinding[] prevTargets = _device.GetRenderTargets();
            Viewport prevViewport = _device.Viewport;
            BlendState prevBlend = _device.BlendState;
            DepthStencilState prevDepth = _device.DepthStencilState;
            RasterizerState prevRaster = _device.RasterizerState;

            Viewport activeViewport = new Viewport(0, 0, activeWidth, activeHeight);

            try
            {
                _device.BlendState = BlendState.Opaque;
                _device.DepthStencilState = DepthStencilState.None;
                _device.RasterizerState = RasterizerState.CullNone;

                _paramPoolTexelSize.SetValue(new Vector2(1f / _capWidth, 1f / _capHeight));
                _paramActiveTexelSize.SetValue(new Vector2(1f / activeWidth, 1f / activeHeight));
                _paramActiveUvMax.SetValue(new Vector2((float)activeWidth / _capWidth, (float)activeHeight / _capHeight));
                _paramCutoff.SetValue(_useHalfVector4 ? VanillaCutoffThreshold : VanillaCutoffThreshold / ColorModeLightScale);
                _paramDecayTex.SetValue(decayTex);

                Texture2D currentSource = emissiveTex;

                for (int iter = 0; iter < iterations; iter++)
                {
                    _device.SetRenderTarget(_pingPongA);
                    _device.Viewport = activeViewport;
                    _paramLightTex.SetValue(currentSource);
                    _effect.CurrentTechnique = _techH;
                    _effect.CurrentTechnique.Passes[0].Apply();
                    _device.DrawUserPrimitives(PrimitiveType.TriangleStrip, FullscreenQuad, 0, 2);

                    RenderTarget2D vTarget = (iter == iterations - 1) ? finalTarget : _pingPongB;
                    _device.SetRenderTarget(vTarget);
                    _device.Viewport = activeViewport;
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
        /// Exact CPU mirror of LightPropagation.fx used by automated verification tests.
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
            for (int i = 0; i < RingSlots; i++)
            {
                _emissiveRing[i]?.Dispose(); _emissiveRing[i] = null;
                _decayRing[i]?.Dispose(); _decayRing[i] = null;
                _readbackRing[i]?.Dispose(); _readbackRing[i] = null;
            }
            _pingPongA?.Dispose(); _pingPongA = null;
            _pingPongB?.Dispose(); _pingPongB = null;
            _capWidth = 0;
            _capHeight = 0;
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
            _paramPoolTexelSize = null;
            _paramActiveTexelSize = null;
            _paramActiveUvMax = null;
            _paramCutoff = null;
            _device = null;
        }
    }
}
