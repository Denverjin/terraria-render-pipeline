using System;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using RenderPipeline.Diagnostics;
using RenderPipeline.Lighting;
using Terraria;
using TerrariaModder.Core.Logging;

namespace RenderPipeline.Pipeline.Passes
{
    /// <summary>
    /// Milestone 2 GPU real-time lighting pass for Terraria's Color lighting mode.
    ///
    /// Runs at the beginning of DoDraw (before Main clears/captures screenTarget so switching
    /// XNA RenderTarget2D surfaces never triggers D3D9 DiscardContents corruption), offloads
    /// LightMap propagation to LightPropagation.fx, updates LightingEngine._activeLightMap via
    /// zero-stall double-buffered readback, preserves scene metrics & minimap export cadence,
    /// and exposes the GPU light RenderTarget2D directly for downstream tile shaders.
    /// </summary>
    public sealed class GpuLightingPass : IRenderPass
    {
        private const int VanillaNoRenderStage = 99;

        private readonly ILogger _log;
        private readonly LightingEngineBridge _bridge;
        private readonly GpuLightSolver _solver;

        private bool _attached;
        private bool _solverReady;
        private bool _pendingSolve;
        private int _logicTickDivisor = 1;
        private int _logicTicksSinceSolve;
        private int _solveSequence;
        private long _lastPausedSolveStamp;

        public RenderStage Stage => RenderStage.WorldLighting;
        public string Id => "gpu-lighting";
        public string DisplayName => _solverReady
            ? $"GPU Lighting ({(_solver.UsingFp16 ? "FP16" : "RGBA8")} {Iterations}x)"
            : "GPU Lighting (Fallback)";
        public PassBackendKind BackendKind => _solverReady ? PassBackendKind.GpuShader : PassBackendKind.LegacyBridge;
        public bool IsEnabled { get; set; } = true;

        /// <summary>
        /// Only overrides vanilla CPU LightingEngine when enabled, initialized on HiDef,
        /// bound to LightingEngine internals, and Terraria is currently in LightMode.Color.
        /// </summary>
        public bool OverridesVanilla
        {
            get
            {
                if (!IsEnabled || !_attached || !_solverReady || !_bridge.IsBound)
                    return false;
                try { return Terraria.Lighting.UsingNewLighting; }
                catch { return false; }
            }
        }

        public int Iterations { get; set; } = 3;
        public long SolvedFrames { get; private set; }
        public double LastSolveUs { get; private set; }
        public int SurfaceAllocationCount => _solver.SurfaceAllocationCount;
        public long FullScanCount => _bridge.FullScanCount;
        public long CachedFastScanCount => _bridge.CachedFastScanCount;
        public RenderTarget2D ActiveLightTexture => _solver.ActiveLightTexture;
        public Rectangle ActiveLightArea => _solver.ActiveLightArea;
        public int LightCapacityWidth => _solver.CapacityWidth;
        public int LightCapacityHeight => _solver.CapacityHeight;
        public bool LightUsingFp16 => _solver.UsingFp16;
        public bool IsSolverReady => _solverReady;

        public GpuLightingPass(ILogger log = null)
        {
            _log = log;
            _bridge = new LightingEngineBridge(log);
            _solver = new GpuLightSolver(log);
        }

        public void Configure(bool enabled, int iterations, string rateOption)
        {
            IsEnabled = enabled;
            Iterations = Math.Max(1, Math.Min(5, iterations));
            _logicTickDivisor = ParseTickDivisor(rateOption);
        }

        public static int ParseTickDivisor(string rateOption)
        {
            if (string.IsNullOrEmpty(rateOption))
                return 1;

            switch (rateOption.Trim())
            {
                case "30 Hz":
                case "30":
                    return 2;
                case "15 Hz":
                case "15":
                    return 4;
                default:
                    return 1; // 60 Hz (Every Logic Tick)
            }
        }

        public void ResetWorldState()
        {
            _pendingSolve = true;
            _logicTicksSinceSolve = _logicTickDivisor;
            _solveSequence = 0;
            _lastPausedSolveStamp = 0;
            _bridge.InvalidateStaticScanCache();
            _solver.ResetReadbackRing();
        }

        public void OnAttach(GraphicsDevice device)
        {
            _attached = true;
            if (!_bridge.IsBound)
                _bridge.TryBind();

            _solverReady = _bridge.IsBound && _solver.Initialize(device);
            ResetWorldState();
            _log?.Info($"[GpuLightingPass] Attached (ready={_solverReady}, fp16={_solver.UsingFp16}, iterations={Iterations})");
        }

        public void OnDetach()
        {
            _attached = false;
            _solverReady = false;
            _solver.Dispose();
        }

        public void Execute(ref RenderFrameContext context)
        {
            if (!OverridesVanilla || Main.gameMenu || Main.dedServ)
                return;

            // Teleport / black-fade reset: drop stale readback ring data so the previous
            // world location cannot flash for one frame; let vanilla renderNow handle it.
            if (Main.renderNow)
            {
                ResetWorldState();
                return;
            }

            // Keep Main.renderCount neutral by default; only schedule a cached layer redraw when
            // new solved light data is committed to _activeLightMap.
            bool shouldSolveNow = DecideSolveThisFrame(ref context);
            if (!shouldSolveNow)
            {
                Main.renderCount = VanillaNoRenderStage;
                PublishLightContext(ref context);
                return;
            }

            long t0 = Stopwatch.GetTimestamp();
            try
            {
                Rectangle area = _bridge.GetAreaToLight();
                if (!_bridge.PrepareWorkingLightInput(
                        area,
                        LightingEngineBridge.DefaultStaticScanInterval,
                        out var workingMap,
                        out var workingColors,
                        out var workingMask,
                        out var processedArea,
                        out uint staticMaskVersion))
                {
                    return;
                }

                if (_solver.SolveAndReadback(
                        workingMap,
                        workingColors,
                        workingMask,
                        processedArea,
                        Iterations,
                        staticMaskVersion,
                        out var completedArea))
                {
                    _bridge.CommitSolvedLightMap(completedArea, _solver);
                    SolvedFrames++;
                    _solveSequence++;

                    // Maintain vanilla's two auxiliary responsibilities (biome/buff metrics and
                    // minimap fog-of-war lighting) at ~15 Hz cadence.
                    int auxPhase = _solveSequence & 3;
                    if (auxPhase == 0)
                        _bridge.RunSceneMetricsAux();
                    else if (auxPhase == 2)
                        _bridge.RunMinimapExportAux();

                    // Drive vanilla RenderToTargets layer refresh until Milestone 3 replaces tiles:
                    // alternate tile/wall layer (3) with water (1) and background (2) so moving
                    // light updates world tiles smoothly without redundant redraws on partial frames.
                    Main.renderCount = auxPhase == 1 ? 1 : (auxPhase == 3 ? 2 : 3);
                }

                PublishLightContext(ref context);
            }
            catch (Exception ex)
            {
                _log?.Error($"[GpuLightingPass] Frame solve failed, falling back to CPU lighting: {ex.Message}");
                _solverReady = false;
            }
            finally
            {
                double us = (Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency;
                LastSolveUs = us;
                context.Profiler?.RecordSectionMicroseconds(ProfileSection.LightingStage, us);
            }
        }

        private void PublishLightContext(ref RenderFrameContext context)
        {
            context.ActiveLightTexture = _solver.ActiveLightTexture;
            context.ActiveLightArea = _solver.ActiveLightArea;
            context.LightCapacityWidth = _solver.CapacityWidth;
            context.LightCapacityHeight = _solver.CapacityHeight;
            context.LightUsingFp16 = _solver.UsingFp16;
        }

        private bool DecideSolveThisFrame(ref RenderFrameContext context)
        {
            if (Main.gamePaused)
            {
                long now = Stopwatch.GetTimestamp();
                if (_lastPausedSolveStamp == 0 || (now - _lastPausedSolveStamp) >= Stopwatch.Frequency / 15)
                {
                    _lastPausedSolveStamp = now;
                    return true;
                }
                return false;
            }

            if (context.IsLogicTickFrame)
            {
                _logicTicksSinceSolve++;
                if (_logicTicksSinceSolve >= _logicTickDivisor)
                {
                    // If a previous solve was still pending (e.g. <= 60 FPS), run immediately so
                    // lighting never starves. Above 60 FPS, stagger the solve onto the next partial frame.
                    if (_pendingSolve || !context.UnlockedTimingActive)
                    {
                        _pendingSolve = false;
                        _logicTicksSinceSolve = 0;
                        return true;
                    }
                    _pendingSolve = true;
                }
                return false;
            }

            if (_pendingSolve)
            {
                _pendingSolve = false;
                _logicTicksSinceSolve = 0;
                return true;
            }

            return false;
        }
    }
}
