using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using RenderPipeline.Config;
using RenderPipeline.Diagnostics;
using RenderPipeline.Patches;
using RenderPipeline.Pipeline;
using RenderPipeline.Pipeline.Passes;
using RenderPipeline.Snapshot;
using RenderPipeline.Timing;
using Terraria;
using TerrariaModder.Core;
using TerrariaModder.Core.Debug;
using TerrariaModder.Core.Events;
using TerrariaModder.Core.Logging;

namespace RenderPipeline
{
    /// <summary>
    /// TerrariaModder entry point for the decoupled Render Pipeline architecture.
    /// Owns service wiring, hot-reloadable configuration, pass registration, and
    /// clean Harmony attach/detach transitions.
    /// </summary>
    public class Mod : ModBase, IModLifecycle, IModStateProvider, IModActionProvider
    {
        private const string HarmonyId = "com.denverjin.terrariamodder.renderpipeline";

        private ILogger _log;
        private RenderPipelineConfig _config;
        private Harmony _harmony;

        private FrameClock _clock;
        private LightingCadence _lightingCadence;
        private WorldSnapshotRing _snapshots;
        private FrameProfiler _profiler;
        private RenderPassHost _passHost;
        private GpuLightingPass _gpuLightingPass;
        private ChunkWallPass _chunkWallPass;
        private ChunkTilePass _chunkTilePass;
        private EntityInterpolationPass _entityInterpolationPass;
        private PostProcessPass _postProcessPass;
        private ProfilerHudPass _hudPass;

        private bool _contentReady;
        private bool _resourcesReady;
        private bool _patchesApplied;
        private bool _initFailed;

        // Shared read-only config mirrors accessed by EngineHooks hot paths
        internal static bool Enabled = true;
        internal static string Mode = "Capped";
        internal static int MaxFps = 144;
        internal static bool SubPixelCamera = true;
        internal static bool MouseEveryFrame = true;
        internal static bool GpuLightingEnabled = true;
        internal static string GpuLightingRate = "60 Hz";
        internal static int GpuLightingPasses = 3;
        internal static bool GpuChunkTilesEnabled = true;
        internal static bool GpuChunkWallsEnabled = true;
        internal static int ChunkRebuildsPerFrame = 4;
        internal static bool EntityInterpolationEnabled = true;
        internal static bool PixelArtFilterEnabled = true;
        internal static bool SubtleBloomEnabled = true;
        internal static int BloomIntensity = 25;
        internal static string LightingRefreshRate = "15 Hz (Vanilla)";
        internal static bool CaptureSnapshots = true;
        internal static bool ShowProfilerHud = true;

        public RenderPassHost PassHost => _passHost;
        public WorldSnapshotRing Snapshots => _snapshots;

        public override void Initialize(ModContext context)
        {
            _log = context.Logger;
            _config = context.GetConfig<RenderPipelineConfig>();

            if (context.IsServer)
            {
                _log.Info("[RenderPipeline] Dedicated server detected; skipping client pipeline init.");
                return;
            }

            _clock = new FrameClock();
            _lightingCadence = new LightingCadence();
            _profiler = new FrameProfiler();
            _passHost = new RenderPassHost(_log);
            _gpuLightingPass = new GpuLightingPass(_log);
            _chunkWallPass = new ChunkWallPass(_gpuLightingPass, _log);
            _chunkTilePass = new ChunkTilePass(_gpuLightingPass, _log);
            _entityInterpolationPass = new EntityInterpolationPass();
            _postProcessPass = new PostProcessPass(_log);
            _hudPass = new ProfilerHudPass(_passHost);

            RegisterDefaultPasses();
            LoadConfig();

            context.RegisterStateProvider(this);
            context.RegisterActionProvider(this);
            context.RegisterKeybind(
                "toggle_hud",
                "Toggle Profiler HUD",
                "Show or hide the Render Pipeline frame-time and pass profiler overlay.",
                "F8",
                ToggleHud);

            _harmony = new Harmony(HarmonyId);
            Main.OnPostDraw += SynchronizePatches;
            FrameEvents.OnUIOverlay += RenderHudOverlay;

            _log.Info($"[RenderPipeline] Initialized (Mode={Mode}, MaxFps={MaxFps}, Lighting={LightingRefreshRate}, Hud={ShowProfilerHud})");
        }

        private void RegisterDefaultPasses()
        {
            _passHost.RegisterOrReplace(new LegacyBridgePass(RenderStage.SkyBackground, "legacy-sky", "Sky & Parallax (Legacy Bridge)"));
            _passHost.RegisterOrReplace(_gpuLightingPass);
            _passHost.RegisterOrReplace(_chunkWallPass);
            _passHost.RegisterOrReplace(_chunkTilePass);
            _passHost.RegisterOrReplace(_entityInterpolationPass);
            _passHost.RegisterOrReplace(_postProcessPass);
            _passHost.RegisterOrReplace(new LegacyBridgePass(RenderStage.InterfaceAndCursor, "legacy-ui", "Interface & High-Rate Cursor"));
            _passHost.RegisterOrReplace(_hudPass);
        }

        private void LoadConfig()
        {
            if (_config == null) return;
            Enabled = _config.Enabled;
            Mode = _config.Mode;
            MaxFps = _config.MaxFps;
            SubPixelCamera = _config.SubPixelCamera;
            MouseEveryFrame = _config.MouseEveryFrame;
            GpuLightingEnabled = _config.GpuLighting;
            GpuLightingRate = _config.GpuLightingRate;
            GpuLightingPasses = _config.GpuLightingPasses;
            GpuChunkTilesEnabled = _config.GpuChunkTiles;
            GpuChunkWallsEnabled = _config.GpuChunkWalls;
            ChunkRebuildsPerFrame = _config.ChunkRebuildsPerFrame;
            EntityInterpolationEnabled = _config.EntityInterpolation;
            PixelArtFilterEnabled = _config.PixelArtFilter;
            SubtleBloomEnabled = _config.SubtleBloom;
            BloomIntensity = _config.BloomIntensity;
            LightingRefreshRate = _config.LightingRefreshRate;
            CaptureSnapshots = _config.CaptureSnapshots;
            ShowProfilerHud = _config.ShowProfilerHud;

            _gpuLightingPass?.Configure(GpuLightingEnabled, GpuLightingPasses, GpuLightingRate);
            _chunkTilePass?.Configure(GpuChunkTilesEnabled, ChunkRebuildsPerFrame);
            _chunkWallPass?.Configure(GpuChunkWallsEnabled, ChunkRebuildsPerFrame);
            _entityInterpolationPass?.Configure(EntityInterpolationEnabled);
            _postProcessPass?.Configure(PixelArtFilterEnabled, SubtleBloomEnabled, BloomIntensity);
            _lightingCadence?.Configure(LightingCadence.ParseOption(LightingRefreshRate));
            if (_hudPass != null)
                _hudPass.IsEnabled = ShowProfilerHud;
        }

        public void OnConfigChanged()
        {
            LoadConfig();
            _log?.Info($"[RenderPipeline] Config reloaded (Enabled={Enabled}, Mode={Mode}, MaxFps={MaxFps}, GpuLight={GpuLightingEnabled}/{GpuLightingRate}/{GpuLightingPasses}x, Tiles={GpuChunkTilesEnabled}, Walls={GpuChunkWallsEnabled}, Interp={EntityInterpolationEnabled}, Sharp={PixelArtFilterEnabled}, Bloom={SubtleBloomEnabled}/{BloomIntensity}%, Hud={ShowProfilerHud})");
        }

        private void ToggleHud()
        {
            ShowProfilerHud = !ShowProfilerHud;
            if (_hudPass != null)
                _hudPass.IsEnabled = ShowProfilerHud;
            if (_config != null)
            {
                _config.ShowProfilerHud = ShowProfilerHud;
                _config.Save();
            }
        }

        private void EnsureResourcesAndApplyPatches()
        {
            if (_patchesApplied || _harmony == null || _initFailed)
                return;

            try
            {
                if (!_resourcesReady)
                {
                    if (!EngineHooks.InitializeReflection())
                    {
                        _initFailed = true;
                        return;
                    }
                    _snapshots = WorldSnapshotRing.CreateForVanilla();
                    EngineHooks.BindServices(
                        _log,
                        _clock,
                        _lightingCadence,
                        _snapshots,
                        _profiler,
                        _passHost,
                        _chunkTilePass,
                        _chunkWallPass,
                        _entityInterpolationPass,
                        _postProcessPass);
                    _resourcesReady = true;
                }

                EngineHooks.ResetTransientState();
                EngineHooks.ApplyAll(_harmony);
                _patchesApplied = true;
                _log.Info("[RenderPipeline] Render pipeline hooks active.");
            }
            catch (Exception ex)
            {
                _harmony.UnpatchAll(HarmonyId);
                _initFailed = true;
                _log.Error($"[RenderPipeline] Failed to apply hooks: {ex}");
            }
        }

        private void SynchronizePatches(GameTime gameTime)
        {
            if (!_contentReady || _harmony == null)
                return;

            try
            {
                if (Enabled && Mode != "VSync (Vanilla)" && !Main.gameMenu)
                {
                    EnsureResourcesAndApplyPatches();
                    return;
                }

                if (!_patchesApplied || !EngineHooks.CanSuspend)
                    return;

                _harmony.UnpatchAll(HarmonyId);
                _passHost?.DetachAll();
                _patchesApplied = false;
                EngineHooks.ResetTransientState();
                _log.Info("[RenderPipeline] Hooks suspended; vanilla frame pacing active.");
            }
            catch (Exception ex)
            {
                _contentReady = false;
                _initFailed = true;
                _log.Error($"[RenderPipeline] SynchronizePatches failed: {ex}");
            }
        }

        private void RenderHudOverlay()
        {
            if (!ShowProfilerHud || !_patchesApplied || Main.gameMenu || _hudPass == null)
                return;

            long t0 = Stopwatch.GetTimestamp();
            var ctx = EngineHooks.LastFrameContext;
            _passHost.ExecuteStageRange(RenderStage.ProfilerHud, RenderStage.ProfilerHud, ref ctx);
            double us = (Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency;
            _profiler?.RecordSectionMicroseconds(ProfileSection.ProfilerHud, us);
        }

        public void OnContentReady(ModContext context)
        {
            _contentReady = true;
        }

        public void OnWorldLoad()
        {
            _snapshots?.Reset();
            _gpuLightingPass?.ResetWorldState();
            _chunkWallPass?.ResetWorldState();
            _chunkTilePass?.ResetWorldState();
            _entityInterpolationPass?.ResetWorldState();
            _postProcessPass?.ResetWorldState();
            EngineHooks.ResetTransientState();
        }

        public void OnWorldUnload()
        {
            _snapshots?.Reset();
            _gpuLightingPass?.ResetWorldState();
            _chunkWallPass?.ResetWorldState();
            _chunkTilePass?.ResetWorldState();
            _entityInterpolationPass?.ResetWorldState();
            _postProcessPass?.ResetWorldState();
            EngineHooks.ResetTransientState();
        }

        public override void Unload()
        {
            Main.OnPostDraw -= SynchronizePatches;
            FrameEvents.OnUIOverlay -= RenderHudOverlay;
            _contentReady = false;
            _passHost?.DetachAll();
            _harmony?.UnpatchAll(HarmonyId);
            _patchesApplied = false;
            _snapshots?.Reset();
            _clock?.Dispose();
            EngineHooks.ResetTransientState();
            _log?.Info("[RenderPipeline] Unloaded.");
        }

        public Dictionary<string, object> GetModState()
        {
            return new Dictionary<string, object>
            {
                { "enabled", Enabled },
                { "patchesApplied", _patchesApplied },
                { "mode", Mode },
                { "maxFps", MaxFps },
                { "subPixelCamera", SubPixelCamera },
                { "gpuLightingEnabled", GpuLightingEnabled },
                { "gpuLightingReady", _gpuLightingPass != null && _gpuLightingPass.IsSolverReady },
                { "gpuLightingActive", _passHost != null && _passHost.IsStageOverridden(RenderStage.WorldLighting) },
                { "gpuLightingRate", GpuLightingRate },
                { "gpuLightingPasses", GpuLightingPasses },
                { "gpuLightingSolvedFrames", _gpuLightingPass?.SolvedFrames ?? 0L },
                { "gpuChunkTilesEnabled", GpuChunkTilesEnabled },
                { "gpuChunkTilesActive", _chunkTilePass != null && _chunkTilePass.OverridesVanilla },
                { "gpuChunkVisible", _chunkTilePass?.VisibleChunkCount ?? 0 },
                { "gpuChunkCached", _chunkTilePass?.CachedChunkCount ?? 0 },
                { "gpuChunkDrawCalls", _chunkTilePass?.LastDrawCalls ?? 0 },
                { "gpuChunkWallsEnabled", GpuChunkWallsEnabled },
                { "gpuChunkWallsActive", _chunkWallPass != null && _chunkWallPass.OverridesVanilla },
                { "gpuWallVisible", _chunkWallPass?.VisibleChunkCount ?? 0 },
                { "gpuWallDrawCalls", _chunkWallPass?.LastDrawCalls ?? 0 },
                { "entityInterpolationEnabled", EntityInterpolationEnabled },
                { "entityInterpolatedCount", _entityInterpolationPass?.LastInterpolatedCount ?? 0 },
                { "pixelArtFilterEnabled", PixelArtFilterEnabled },
                { "subtleBloomEnabled", SubtleBloomEnabled },
                { "bloomIntensity", BloomIntensity },
                { "postProcessActive", _postProcessPass != null && _postProcessPass.IsActiveForRendering },
                { "lightingRefreshRate", LightingRefreshRate },
                { "captureSnapshots", CaptureSnapshots },
                { "showProfilerHud", ShowProfilerHud },
                { "displayFps", _profiler?.DisplayFps ?? 0f },
                { "logicTps", _profiler?.LogicTps ?? 0f },
                { "avgFrameMs", _profiler?.AvgFrameMs ?? 0f },
                { "onePercentLowMs", _profiler?.OnePercentLowMs ?? 0f },
                { "alpha", _clock?.Alpha ?? 0f },
                { "graphicsProfile", EngineHooks.GetGraphicsProfile().ToString() },
                { "adapterDescription", EngineHooks.GetAdapterDescription() },
                { "presentationInterval", EngineHooks.GetPresentationInterval() },
                { "vsyncPatched", _patchesApplied && EngineHooks.VSyncWritesPatched },
                { "lightingPatched", _patchesApplied && EngineHooks.DoDrawLightingPatched },
                { "cameraPatched", _patchesApplied && EngineHooks.CameraTranspilerPatched },
                { "chunkTilesPatched", _patchesApplied && EngineHooks.ChunkTileHooksPatched },
                { "chunkWallsPatched", _patchesApplied && EngineHooks.ChunkWallHooksPatched },
                { "postProcessPatched", _patchesApplied && EngineHooks.PostProcessHooksPatched },
                { "snapshotTickId", _snapshots != null && _snapshots.HasValidPair ? _snapshots.Current.LogicTickId : 0u }
            };
        }

        public List<ModActionInfo> GetActions()
        {
            return new List<ModActionInfo>
            {
                new ModActionInfo("set_mode", "Set frame rate mode",
                    new ModActionParam("mode", "string", true, "VSync (Vanilla), Capped, or Uncapped")),
                new ModActionInfo("toggle_hud", "Toggle real-time frame profiler HUD")
            };
        }

        public ModActionResult ExecuteAction(string name, Dictionary<string, string> args)
        {
            switch (name)
            {
                case "set_mode":
                    string mode = args != null && args.ContainsKey("mode") ? args["mode"] : null;
                    if (mode != "VSync (Vanilla)" && mode != "Capped" && mode != "Uncapped")
                        return ModActionResult.Fail("Mode must be VSync (Vanilla), Capped, or Uncapped.");
                    Mode = mode;
                    if (_config != null) { _config.Mode = mode; _config.Save(); }
                    return ModActionResult.Ok($"Frame rate mode set to {Mode}");
                case "toggle_hud":
                    ToggleHud();
                    return ModActionResult.Ok($"Profiler HUD {(ShowProfilerHud ? "shown" : "hidden")}");
                default:
                    return null;
            }
        }
    }
}
