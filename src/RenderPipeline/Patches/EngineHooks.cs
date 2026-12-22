using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using RenderPipeline.Diagnostics;
using RenderPipeline.Pipeline;
using RenderPipeline.Pipeline.Passes;
using RenderPipeline.Snapshot;
using RenderPipeline.Timing;
using Terraria;
using Terraria.Enums;
using Terraria.GameContent.Drawing;
using Terraria.GameInput;
using Terraria.Graphics.CameraModifiers;
using Terraria.Graphics.Effects;
using TerrariaModder.Core.Logging;

namespace RenderPipeline.Patches
{
    /// <summary>
    /// Minimal Harmony boundary layer connecting Terraria's XNA loop to RenderPipeline.
    ///
    /// Design boundary:
    ///   - Decouples display timing from the 60 Hz simulation accumulator.
    ///   - Captures read-only dual-buffered world snapshots on 60 Hz logic ticks without
    ///     mutating Terraria's entity simulation fields.
    ///   - Isolates DoDraw side effects (camera damping, camera modifiers, draw-side animation
    ///     counters, and four-stage Color lighting cadence).
    ///   - Exposes clean stage hooks for RenderPassHost and real-time profiling.
    /// </summary>
    public static class EngineHooks
    {
        private const int VanillaNoRenderStage = 99;

        private static ILogger _log;
        private static FrameClock _clock;
        private static LightingCadence _lightingCadence;
        private static WorldSnapshotRing _snapshots;
        private static FrameProfiler _profiler;
        private static RenderPassHost _passHost;
        private static ChunkTilePass _chunkTilePass;
        private static ChunkWallPass _chunkWallPass;
        private static EntityInterpolationPass _entityInterpolationPass;
        private static PostProcessPass _postProcessPass;

        private static PropertyInfo _vsyncProp;
        private static MethodInfo _applyChangesMethod;
        private static MethodInfo _initTargetsMethod;

        private static bool _doUpdateVSyncPatched;
        private static bool _setDisplayModeVSyncPatched;
        private static bool _doDrawLightingPatched;
        private static bool _cameraTranspilerPatched;
        private static bool _chunkTileHooksPatched;
        private static int _chunkDirtyHooksCount;
        private static bool _chunkWallHooksPatched;
        private static int _wallDirtyHooksCount;
        private static bool _postProcessHooksPatched;
        private static bool _skipOwnedSolidTiles;
        private static bool _skipOwnedWalls;

        private static uint _updateCountBeforeDoUpdate;
        private static FrameSkipMode _savedFrameSkipMode;
        private static bool _wasOverriding;
        private static bool? _vsyncApplied;
        private static bool _renderTargetsNeedRebuild;
        private static bool _rebuildingRenderTargets;

        private static Vector2 _lastCameraModifierOffset;
        private static bool _hasCameraModifierOffset;
        private static long _drawStartTimestamp;
        private static long _lastPerfLogTimestamp;
        private static RenderFrameContext _lastFrameContext;

        public static bool VSyncWritesPatched => _doUpdateVSyncPatched && _setDisplayModeVSyncPatched;
        public static bool DoDrawLightingPatched => _doDrawLightingPatched;
        public static bool CameraTranspilerPatched => _cameraTranspilerPatched;
        public static bool ChunkTileHooksPatched => _chunkTileHooksPatched;
        public static int ChunkDirtyHooksCount => _chunkDirtyHooksCount;
        public static bool ChunkWallHooksPatched => _chunkWallHooksPatched;
        public static int WallDirtyHooksCount => _wallDirtyHooksCount;
        public static bool PostProcessHooksPatched => _postProcessHooksPatched;
        public static bool CanSuspend => !_wasOverriding && !_renderTargetsNeedRebuild && !_rebuildingRenderTargets;
        public static RenderFrameContext LastFrameContext => _lastFrameContext;

        public static void BindServices(
            ILogger log,
            FrameClock clock,
            LightingCadence lightingCadence,
            WorldSnapshotRing snapshots,
            FrameProfiler profiler,
            RenderPassHost passHost,
            ChunkTilePass chunkTilePass = null,
            ChunkWallPass chunkWallPass = null,
            EntityInterpolationPass entityInterpolationPass = null,
            PostProcessPass postProcessPass = null)
        {
            _log = log;
            _clock = clock;
            _lightingCadence = lightingCadence;
            _snapshots = snapshots;
            _profiler = profiler;
            _passHost = passHost;
            _chunkTilePass = chunkTilePass;
            _chunkWallPass = chunkWallPass;
            _entityInterpolationPass = entityInterpolationPass;
            _postProcessPass = postProcessPass;
        }

        public static bool InitializeReflection()
        {
            _vsyncProp = typeof(GraphicsDeviceManager).GetProperty(
                nameof(GraphicsDeviceManager.SynchronizeWithVerticalRetrace),
                BindingFlags.Public | BindingFlags.Instance);
            _applyChangesMethod = typeof(GraphicsDeviceManager).GetMethod(
                nameof(GraphicsDeviceManager.ApplyChanges),
                BindingFlags.Public | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            _initTargetsMethod = typeof(Main).GetMethod(
                "InitTargets",
                BindingFlags.NonPublic | BindingFlags.Instance,
                null, Type.EmptyTypes, null);

            if (_vsyncProp == null || _applyChangesMethod == null || _initTargetsMethod == null)
            {
                _log?.Error("[EngineHooks] Missing required XNA/Main graphics reflection targets.");
                return false;
            }
            return true;
        }

        public static void ApplyAll(Harmony harmony)
        {
            TrySyncTargetFrameTime();
            _vsyncApplied = GetAppliedVSync();
            _doUpdateVSyncPatched = false;
            _setDisplayModeVSyncPatched = false;
            _doDrawLightingPatched = false;
            _cameraTranspilerPatched = false;
            _chunkTileHooksPatched = false;
            _chunkDirtyHooksCount = 0;
            _chunkWallHooksPatched = false;
            _wallDirtyHooksCount = 0;
            _postProcessHooksPatched = false;
            _skipOwnedSolidTiles = false;
            _skipOwnedWalls = false;

            // 1. SuppressDraw: allow partial display frames between 60 Hz logic ticks.
            var suppressDraw = FindSuppressDraw();
            if (suppressDraw != null)
            {
                harmony.Patch(suppressDraw,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(SuppressDraw_Prefix)));
            }

            // 2. Main.Update postfix: manage VSync & FrameSkipMode state transitions.
            var updateMethod = typeof(Main).GetMethod("Update",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null, new[] { typeof(GameTime) }, null);
            if (updateMethod != null)
            {
                harmony.Patch(updateMethod,
                    postfix: new HarmonyMethod(typeof(EngineHooks), nameof(Update_Postfix)));
            }

            // 3. Main.DoUpdate: software limiter, logic-tick detection, snapshot capture, VSync intercept.
            var doUpdateMethod = typeof(Main).GetMethod("DoUpdate",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null, new[] { typeof(GameTime).MakeByRefType() }, null);
            if (doUpdateMethod != null)
            {
                harmony.Patch(doUpdateMethod,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(DoUpdate_Prefix)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(EngineHooks), nameof(DoUpdate_Postfix)) { priority = Priority.Last },
                    transpiler: new HarmonyMethod(typeof(EngineHooks), nameof(DoUpdate_VSync_Transpiler)));
            }

            // 4. Main.SetDisplayMode: prevent vanilla display switches from re-enabling VSync unexpectedly.
            var setDisplayModeMethod = typeof(Main).GetMethod(nameof(Main.SetDisplayMode),
                BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly,
                null, new[] { typeof(int), typeof(int), typeof(bool) }, null);
            if (setDisplayModeMethod != null)
            {
                harmony.Patch(setDisplayModeMethod,
                    transpiler: new HarmonyMethod(typeof(EngineHooks), nameof(SetDisplayMode_VSync_Transpiler)));
            }

            // 5. Main.Draw: rebuild render targets safely after GraphicsDeviceManager.ApplyChanges().
            var drawMethod = typeof(Main).GetMethod("Draw",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (drawMethod != null)
            {
                harmony.Patch(drawMethod,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(MainDraw_Prefix)) { priority = Priority.First });
            }

            // 6. Main.DoDraw: frame timing, pass execution hooks, lighting cadence transpiler, draw-animation gating.
            var doDrawMethod = FindDoDraw();
            if (doDrawMethod != null)
            {
                harmony.Patch(doDrawMethod,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(DoDraw_Prefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(EngineHooks), nameof(DoDraw_Finalizer)) { priority = Priority.Last },
                    transpiler: new HarmonyMethod(typeof(EngineHooks), nameof(DoDraw_Lighting_Transpiler)));
            }

            // 7. Camera sub-pixel support & draw-rate damping normalization.
            var cameraMethod = typeof(Main).GetMethod("DoDraw_UpdateCameraPosition",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (cameraMethod != null)
            {
                harmony.Patch(cameraMethod,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(CameraPosition_Prefix)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(EngineHooks), nameof(CameraPosition_Postfix)) { priority = Priority.Last },
                    transpiler: new HarmonyMethod(typeof(EngineHooks), nameof(CameraPosition_Transpiler)));
            }

            var cameraModifiers = typeof(CameraModifierStack).GetMethod(nameof(CameraModifierStack.ApplyTo),
                BindingFlags.Public | BindingFlags.Instance);
            if (cameraModifiers != null)
            {
                harmony.Patch(cameraModifiers,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(CameraModifiers_Prefix)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(EngineHooks), nameof(CameraModifiers_Postfix)) { priority = Priority.Last });
            }

            // 8. Gate draw-side animation counters so high refresh rates do not accelerate UI/effect timers.
            foreach (string name in new[] { "DoDraw", "DrawInventory", "DrawInterface_24_InterfaceLogic2", "GUIChatDraw", "GUIHotbarDrawInner" })
            {
                var method = AccessTools.Method(typeof(Main), name);
                if (method != null)
                {
                    harmony.Patch(method,
                        transpiler: new HarmonyMethod(typeof(EngineHooks), nameof(DrawAnimations_Transpiler)));
                }
            }

            // 9. Milestone 3 chunked GPU solid terrain & background wall rendering, selective skips, and dirty invalidation.
            ApplyChunkTileHooks(harmony);
            ApplyChunkWallHooks(harmony);

            // 10. Milestone 5 pixel-art post-processing (FilterManager capture & present).
            ApplyPostProcessHooks(harmony);

            _log?.Info($"[EngineHooks] Applied all hooks (VSync={VSyncWritesPatched}, Lighting={DoDrawLightingPatched}, Camera={CameraTranspilerPatched}, ChunkTiles={ChunkTileHooksPatched}/{ChunkDirtyHooksCount}, ChunkWalls={ChunkWallHooksPatched}/{WallDirtyHooksCount}, PostProcess={PostProcessHooksPatched})");
        }

        private static void ApplyChunkTileHooks(Harmony harmony)
        {
            bool solidDrawPatched = false;
            bool tileDrawPatched = false;
            bool drawSinglePatched = false;

            var solidTilesMethod = typeof(Main).GetMethod(
                "DoDraw_Tiles_Solid",
                BindingFlags.NonPublic | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            if (solidTilesMethod != null)
            {
                harmony.Patch(solidTilesMethod,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(DoDraw_Tiles_Solid_Prefix)) { priority = Priority.First });
                solidDrawPatched = true;
            }

            var tileDrawMethod = typeof(TileDrawing).GetMethod(
                nameof(TileDrawing.Draw),
                BindingFlags.Public | BindingFlags.Instance,
                null, new[] { typeof(bool), typeof(bool), typeof(int) }, null);
            if (tileDrawMethod != null)
            {
                harmony.Patch(tileDrawMethod,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(TileDrawing_Draw_Prefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(EngineHooks), nameof(TileDrawing_Draw_Finalizer)) { priority = Priority.Last });
                tileDrawPatched = true;
            }

            var drawSingleMethod = typeof(TileDrawing).GetMethod(
                "DrawSingleTile",
                BindingFlags.NonPublic | BindingFlags.Instance,
                null, new[] { typeof(Vector2), typeof(Vector2), typeof(int), typeof(int) }, null);
            if (drawSingleMethod != null)
            {
                harmony.Patch(drawSingleMethod,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(TileDrawing_DrawSingleTile_Prefix)) { priority = Priority.First });
                drawSinglePatched = true;
            }

            _chunkTileHooksPatched = solidDrawPatched && tileDrawPatched && drawSinglePatched;

            // Dirty chunk invalidation hooks covering mining, placement, framing, hammering, painting, wiring, and multiplayer sync.
            var dirtyIJ = new HarmonyMethod(typeof(EngineHooks), nameof(MarkTileDirty_IJ_Postfix));
            var dirtyXY = new HarmonyMethod(typeof(EngineHooks), nameof(MarkTileDirty_XY_Postfix));

            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.SquareTileFrame),
                new[] { typeof(int), typeof(int), typeof(bool) }, dirtyIJ);
            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.KillTile),
                new[] { typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(bool) }, dirtyIJ);
            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.PlaceTile),
                new[] { typeof(int), typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(int), typeof(int) }, dirtyIJ);
            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.PoundTile),
                new[] { typeof(int), typeof(int) }, dirtyIJ);
            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.SlopeTile),
                new[] { typeof(int), typeof(int), typeof(int), typeof(bool), typeof(bool) }, dirtyIJ);
            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.paintTile),
                new[] { typeof(int), typeof(int), typeof(byte), typeof(bool), typeof(bool) }, dirtyXY);
            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.paintCoatTile),
                new[] { typeof(int), typeof(int), typeof(byte), typeof(bool), typeof(bool) }, dirtyXY);
            PatchPostfixIfFound(harmony, typeof(Wiring), nameof(Wiring.ActuateForced),
                new[] { typeof(int), typeof(int) }, dirtyIJ);
            PatchPostfixIfFound(harmony, typeof(Wiring), nameof(Wiring.Actuate),
                new[] { typeof(int), typeof(int) }, dirtyIJ);
            PatchPostfixIfFound(harmony, typeof(NetMessage), nameof(NetMessage.DecompressTileBlock_Inner),
                new[] { typeof(BinaryReader), typeof(int), typeof(int), typeof(int), typeof(int) },
                new HarmonyMethod(typeof(EngineHooks), nameof(MarkAreaDirty_Decompress_Postfix)));
        }

        private static void PatchPostfixIfFound(Harmony harmony, Type type, string methodName, Type[] argTypes, HarmonyMethod postfix, ref int counter)
        {
            var m = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, argTypes, null);
            if (m != null)
            {
                harmony.Patch(m, postfix: postfix);
                counter++;
            }
        }

        private static void PatchPostfixIfFound(Harmony harmony, Type type, string methodName, Type[] argTypes, HarmonyMethod postfix)
        {
            PatchPostfixIfFound(harmony, type, methodName, argTypes, postfix, ref _chunkDirtyHooksCount);
        }

        private static void ApplyChunkWallHooks(Harmony harmony)
        {
            bool wallsDrawPatched = false;
            bool wallLoopPatched = false;
            bool fullTilePatched = false;

            var wallsAndBlacksMethod = typeof(Main).GetMethod(
                "DoDraw_WallsAndBlacks",
                BindingFlags.NonPublic | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            if (wallsAndBlacksMethod != null)
            {
                harmony.Patch(wallsAndBlacksMethod,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(DoDraw_WallsAndBlacks_Prefix)) { priority = Priority.First });
                wallsDrawPatched = true;
            }

            var drawWallsMethod = typeof(WallDrawing).GetMethod(
                nameof(WallDrawing.DrawWalls),
                BindingFlags.Public | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            if (drawWallsMethod != null)
            {
                harmony.Patch(drawWallsMethod,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(WallDrawing_DrawWalls_Prefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(EngineHooks), nameof(WallDrawing_DrawWalls_Finalizer)) { priority = Priority.Last });
                wallLoopPatched = true;
            }

            var fullTileMethod = typeof(WallDrawing).GetMethod(
                "FullTile",
                BindingFlags.NonPublic | BindingFlags.Instance,
                null, new[] { typeof(int), typeof(int) }, null);
            if (fullTileMethod != null)
            {
                harmony.Patch(fullTileMethod,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(WallDrawing_FullTile_Prefix)) { priority = Priority.First });
                fullTilePatched = true;
            }

            _chunkWallHooksPatched = wallsDrawPatched && wallLoopPatched && fullTilePatched;

            var dirtyWallIJ = new HarmonyMethod(typeof(EngineHooks), nameof(MarkWallDirty_IJ_Postfix));
            var dirtyWallXY = new HarmonyMethod(typeof(EngineHooks), nameof(MarkWallDirty_XY_Postfix));

            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.PlaceWall),
                new[] { typeof(int), typeof(int), typeof(int), typeof(bool) }, dirtyWallIJ, ref _wallDirtyHooksCount);
            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.KillWall),
                new[] { typeof(int), typeof(int), typeof(bool) }, dirtyWallIJ, ref _wallDirtyHooksCount);
            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.SquareWallFrame),
                new[] { typeof(int), typeof(int), typeof(bool) }, dirtyWallIJ, ref _wallDirtyHooksCount);
            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.paintWall),
                new[] { typeof(int), typeof(int), typeof(byte), typeof(bool), typeof(bool) }, dirtyWallXY, ref _wallDirtyHooksCount);
            PatchPostfixIfFound(harmony, typeof(WorldGen), nameof(WorldGen.paintCoatWall),
                new[] { typeof(int), typeof(int), typeof(byte), typeof(bool), typeof(bool) }, dirtyWallXY, ref _wallDirtyHooksCount);
        }

        private static void ApplyPostProcessHooks(Harmony harmony)
        {
            bool canCapturePatched = false;
            bool endCapturePatched = false;

            var canCaptureMethod = typeof(FilterManager).GetMethod(
                nameof(FilterManager.CanCapture),
                BindingFlags.Public | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            if (canCaptureMethod != null)
            {
                harmony.Patch(canCaptureMethod,
                    postfix: new HarmonyMethod(typeof(EngineHooks), nameof(FilterManager_CanCapture_Postfix)) { priority = Priority.Last });
                canCapturePatched = true;
            }

            var endCaptureMethod = typeof(FilterManager).GetMethod(
                nameof(FilterManager.EndCapture),
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Vector2), typeof(Vector2), typeof(Vector2) },
                null);
            if (endCaptureMethod != null)
            {
                harmony.Patch(endCaptureMethod,
                    prefix: new HarmonyMethod(typeof(EngineHooks), nameof(FilterManager_EndCapture_Prefix)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(EngineHooks), nameof(FilterManager_EndCapture_Postfix)) { priority = Priority.Last });
                endCapturePatched = true;
            }

            _postProcessHooksPatched = canCapturePatched && endCapturePatched;
        }

        public static void ResetTransientState()
        {
            _hasCameraModifierOffset = false;
            _lastCameraModifierOffset = Vector2.Zero;
            _drawStartTimestamp = 0;
            _lastPerfLogTimestamp = 0;
            _skipOwnedSolidTiles = false;
            _skipOwnedWalls = false;
            _entityInterpolationPass?.EndDrawScope();
            _clock?.Reset();
            _lightingCadence?.Reset();
            _profiler?.Reset();
        }

        public static string GetPresentationInterval()
        {
            try
            {
                return Main.instance?.GraphicsDevice?.PresentationParameters?.PresentationInterval.ToString()
                    ?? "Unavailable";
            }
            catch
            {
                return "Unavailable";
            }
        }

        private static void TrySyncTargetFrameTime()
        {
            try
            {
                _clock?.SetTargetLogicFrameTime(Main.TARGET_FRAME_TIME);
            }
            catch
            {
                // Headless verification or pre-Main initialization uses the default 1/60 s step.
            }
        }

        public static GraphicsProfile GetGraphicsProfile()
        {
            try
            {
                return Main.instance?.GraphicsDevice?.GraphicsProfile ?? GraphicsProfile.Reach;
            }
            catch
            {
                return GraphicsProfile.Reach;
            }
        }

        public static string GetAdapterDescription()
        {
            try
            {
                string desc = Main.instance?.GraphicsDevice?.Adapter?.Description;
                return string.IsNullOrWhiteSpace(desc) ? "Unknown GPU" : desc.Trim();
            }
            catch
            {
                return "Unknown GPU";
            }
        }

        public static bool ShouldUseUnlockedTiming()
        {
            return VSyncWritesPatched &&
                   _applyChangesMethod != null &&
                   _initTargetsMethod != null &&
                   Mod.Enabled &&
                   Mod.Mode != "VSync (Vanilla)" &&
                   !Main.gameMenu;
        }

        #region Timing & VSync

        public static bool SuppressDraw_Prefix()
        {
            return !ShouldUseUnlockedTiming();
        }

        public static IEnumerable<CodeInstruction> DoUpdate_VSync_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = ReplaceVSyncWrites(instructions, out int replaced);
            _doUpdateVSyncPatched = replaced == 2;
            return codes;
        }

        public static IEnumerable<CodeInstruction> SetDisplayMode_VSync_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = ReplaceVSyncWrites(instructions, out int replaced);
            _setDisplayModeVSyncPatched = replaced == 1;
            return codes;
        }

        private static List<CodeInstruction> ReplaceVSyncWrites(IEnumerable<CodeInstruction> instructions, out int replaced)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo replacement = AccessTools.Method(typeof(EngineHooks), nameof(SetTerrariaVSyncRequest));
            replaced = 0;

            if (replacement == null)
                return codes;

            foreach (var code in codes)
            {
                string called = code.operand?.ToString() ?? "";
                if ((code.opcode != OpCodes.Call && code.opcode != OpCodes.Callvirt) ||
                    called.IndexOf("set_SynchronizeWithVerticalRetrace", StringComparison.Ordinal) < 0)
                    continue;

                code.opcode = OpCodes.Call;
                code.operand = replacement;
                replaced++;
            }

            return codes;
        }

        public static void SetTerrariaVSyncRequest(GraphicsDeviceManager graphics, bool requested)
        {
            if (graphics == null) return;
            if (ShouldUseUnlockedTiming())
                requested = false;

            try
            {
                if (graphics.SynchronizeWithVerticalRetrace != requested)
                    graphics.SynchronizeWithVerticalRetrace = requested;
            }
            catch (Exception ex)
            {
                _log?.Debug($"[EngineHooks] VSync request error: {ex.Message}");
            }
        }

        public static void Update_Postfix()
        {
            try
            {
                bool shouldOverride = ShouldUseUnlockedTiming();
                if (shouldOverride && !_wasOverriding)
                {
                    _savedFrameSkipMode = Main.FrameSkipMode;
                    _wasOverriding = true;
                    _clock?.SetHighResolutionTimer(true);
                    ResetTransientState();
                    _log?.Info($"[EngineHooks] Unlocked pipeline active - Mode={Mod.Mode}, MaxFps={Mod.MaxFps}");
                }
                else if (!shouldOverride && _wasOverriding)
                {
                    Main.FrameSkipMode = _savedFrameSkipMode;
                    _wasOverriding = false;
                    _clock?.SetHighResolutionTimer(false);
                    SetVSync(true);
                    ResetTransientState();
                    _log?.Info("[EngineHooks] Unlocked pipeline deactivated; vanilla pacing restored");
                }

                if (!shouldOverride)
                    return;

                SetVSync(false);
                Main.FrameSkipMode = FrameSkipMode.Off;
            }
            catch (Exception ex)
            {
                _log?.Debug($"[EngineHooks] Update_Postfix: {ex.Message}");
            }
        }

        private static void SetVSync(bool enabled)
        {
            var gdm = Main.graphics;
            if (gdm == null || _vsyncProp == null) return;

            bool requested = (bool)_vsyncProp.GetValue(gdm, null);
            bool? applied = GetAppliedVSync();
            if (applied.HasValue)
                _vsyncApplied = applied;
            else if (!_vsyncApplied.HasValue)
                _vsyncApplied = requested;

            if (_vsyncApplied.HasValue && _vsyncApplied.Value == enabled)
            {
                if (requested != enabled)
                    _vsyncProp.SetValue(gdm, enabled, null);
                return;
            }

            if (_applyChangesMethod == null || _initTargetsMethod == null)
                return;

            if (requested != enabled)
                _vsyncProp.SetValue(gdm, enabled, null);

            _applyChangesMethod.Invoke(gdm, null);
            _renderTargetsNeedRebuild = true;
            _vsyncApplied = GetAppliedVSync();
        }

        private static bool? GetAppliedVSync()
        {
            string interval = GetPresentationInterval();
            if (interval == "Unavailable") return null;
            return interval != PresentInterval.Immediate.ToString();
        }

        public static bool MainDraw_Prefix()
        {
            if (TerrariaModder.Core.PluginLoader.IsShuttingDown)
                return false;

            if (!_renderTargetsNeedRebuild || _rebuildingRenderTargets)
                return true;

            if (!RebuildRenderTargets())
                return false;

            _renderTargetsNeedRebuild = false;
            return true;
        }

        private static bool RebuildRenderTargets()
        {
            if (Main.instance == null || Main.dedServ || _initTargetsMethod == null)
                return false;

            _rebuildingRenderTargets = true;
            bool prevPrevent = Main.PreventUpdatingTargets;
            try
            {
                Main.PreventUpdatingTargets = true;
                _initTargetsMethod.Invoke(Main.instance, null);
                Main.instance.ResetAllContentBasedRenderTargets();
                _chunkTilePass?.ResetWorldState();
                _chunkWallPass?.ResetWorldState();
                _postProcessPass?.ResetWorldState();
                return true;
            }
            catch (Exception ex)
            {
                _log?.Error($"[EngineHooks] Render target rebuild failed: {ex.Message}");
                return false;
            }
            finally
            {
                Main.PreventUpdatingTargets = prevPrevent;
                _rebuildingRenderTargets = false;
            }
        }

        #endregion

        #region Update & Snapshot Capture

        public static void DoUpdate_Prefix()
        {
            try
            {
                if (ShouldUseUnlockedTiming() && Mod.Mode == "Capped")
                    _clock?.PaceFrame(Mod.MaxFps);

                _updateCountBeforeDoUpdate = Main.GameUpdateCount;
            }
            catch (Exception ex)
            {
                _log?.Debug($"[EngineHooks] DoUpdate_Prefix: {ex.Message}");
            }
        }

        public static void DoUpdate_Postfix()
        {
            try
            {
                bool timingActive = ShouldUseUnlockedTiming();
                bool didLogicTick = Main.GameUpdateCount != _updateCountBeforeDoUpdate;
                _clock?.RecordUpdateComplete(timingActive, didLogicTick, Main.UpdateTimeAccumulator);

                if (didLogicTick && Mod.CaptureSnapshots && !Main.gameMenu && !Main.gamePaused && _snapshots != null)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    _snapshots.CaptureFromVanillaWorld();
                    double us = (Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency;
                    _profiler?.RecordSectionMicroseconds(ProfileSection.SnapshotCapture, us);
                }
            }
            catch (Exception ex)
            {
                _log?.Debug($"[EngineHooks] DoUpdate_Postfix: {ex.Message}");
            }
        }

        #endregion

        #region Draw Lifecycle & Lighting Cadence

        public static bool DoDraw_Prefix()
        {
            try
            {
                long preStart = Stopwatch.GetTimestamp();
                _clock?.BeginDrawFrame();

                if (_clock != null)
                {
                    _profiler?.RecordFrame(_clock.LastFrameDurationMs, _clock.WasLogicTick);
                }

                if (_clock != null && _clock.UnlockedTimingActive)
                    UpdateRenderMouse();

                var device = Main.instance?.GraphicsDevice;
                if (device != null)
                    _passHost?.AttachAll(device);

                _lastFrameContext = new RenderFrameContext
                {
                    GraphicsDevice = device,
                    SpriteBatch = Main.spriteBatch,
                    Snapshots = _snapshots,
                    Clock = _clock,
                    Profiler = _profiler,
                    LightingCadence = _lightingCadence,
                    Alpha = _clock != null ? _clock.Alpha : 1f,
                    IsLogicTickFrame = _clock == null || _clock.WasLogicTick,
                    UnlockedTimingActive = _clock != null && _clock.UnlockedTimingActive,
                    CameraScreenPosition = Main.screenPosition,
                    ScreenWidth = Main.screenWidth,
                    ScreenHeight = Main.screenHeight,
                    GraphicsProfile = GetGraphicsProfile(),
                    PresentationInterval = GetPresentationInterval(),
                    AdapterDescription = GetAdapterDescription()
                };

                // Execute custom pre-world / world passes (GPU lighting, chunk warm-up, etc.).
                long passStart = Stopwatch.GetTimestamp();
                _passHost?.ExecuteStageRange(RenderStage.SkyBackground, RenderStage.InterfaceAndCursor, ref _lastFrameContext);
                double passUs = (Stopwatch.GetTimestamp() - passStart) * 1_000_000.0 / Stopwatch.Frequency;
                _profiler?.RecordSectionMicroseconds(ProfileSection.CustomPasses, passUs);

                // Apply snapshot-driven render-only entity interpolation right before Main.DoDraw
                // (so camera tracking and every entity draw layer observe smooth interpolated positions,
                // and DoDraw_Finalizer unconditionally restores exact simulation fields).
                _entityInterpolationPass?.BeginDrawScope(ref _lastFrameContext);

                double preUs = (Stopwatch.GetTimestamp() - preStart) * 1_000_000.0 / Stopwatch.Frequency;
                _profiler?.RecordSectionMicroseconds(ProfileSection.PreDrawHooks, preUs);
                _drawStartTimestamp = Stopwatch.GetTimestamp();
            }
            catch (Exception ex)
            {
                _log?.Debug($"[EngineHooks] DoDraw_Prefix: {ex.Message}");
            }
            return true;
        }

        public static Exception DoDraw_Finalizer(Exception __exception)
        {
            // Unconditionally restore interpolated entity positions before returning to Main.DoUpdate.
            _entityInterpolationPass?.EndDrawScope();

            if (_drawStartTimestamp != 0)
            {
                double drawUs = (Stopwatch.GetTimestamp() - _drawStartTimestamp) * 1_000_000.0 / Stopwatch.Frequency;
                _profiler?.RecordSectionMicroseconds(ProfileSection.VanillaDoDraw, drawUs);
                _drawStartTimestamp = 0;
            }

            _lastFrameContext.CameraScreenPosition = Main.screenPosition;
            MaybeLogPerfSummary();

            if (__exception != null)
                _log?.Error($"[EngineHooks] Main.DoDraw threw {__exception.GetType().Name}: {__exception.Message}");

            return __exception;
        }

        private static void MaybeLogPerfSummary()
        {
            if (_log == null || _profiler == null || _clock == null || !_clock.UnlockedTimingActive)
                return;

            long now = Stopwatch.GetTimestamp();
            if (_lastPerfLogTimestamp == 0)
            {
                _lastPerfLogTimestamp = now;
                return;
            }
            if ((now - _lastPerfLogTimestamp) < Stopwatch.Frequency * 5)
                return;

            _lastPerfLogTimestamp = now;
            var gpuPass = _passHost?.GetPass(RenderStage.WorldLighting) as Pipeline.Passes.GpuLightingPass;
            string lightTag = (gpuPass != null && gpuPass.OverridesVanilla)
                ? $"GPU({gpuPass.DisplayName},allocs={gpuPass.SurfaceAllocationCount},scan={gpuPass.FullScanCount}/{gpuPass.CachedFastScanCount})"
                : "CPU";
            string chunkTag = (_chunkTilePass != null && _chunkTilePass.OverridesVanilla)
                ? $"Tiles(V={_chunkTilePass.VisibleChunkCount},DC={_chunkTilePass.LastDrawCalls})"
                : "Tiles(Legacy)";
            string wallTag = (_chunkWallPass != null && _chunkWallPass.OverridesVanilla)
                ? $"Walls(V={_chunkWallPass.VisibleChunkCount},DC={_chunkWallPass.LastDrawCalls})"
                : "Walls(Legacy)";
            string interpTag = (_entityInterpolationPass != null && _entityInterpolationPass.IsEnabled)
                ? $"Interp({_entityInterpolationPass.LastInterpolatedCount})"
                : "Interp(Off)";
            string ppTag = (_postProcessPass != null && _postProcessPass.IsActiveForRendering)
                ? _postProcessPass.DisplayName
                : "PP(Off)";
            _log.Info(
                $"[perf] GPU='{_lastFrameContext.AdapterDescription}' {_lastFrameContext.ScreenWidth}x{_lastFrameContext.ScreenHeight} {_lastFrameContext.GraphicsProfile} | " +
                $"FPS={_profiler.DisplayFps:F1} TPS={_profiler.LogicTps:F1} Avg={_profiler.AvgFrameMs:F2}ms 1%={_profiler.OnePercentLowMs:F2}ms Pk={_profiler.PeakFrameMs:F1}ms | " +
                $"Snap={_profiler.GetSectionMicroseconds(ProfileSection.SnapshotCapture):F0}us " +
                $"Light={_profiler.GetSectionMicroseconds(ProfileSection.LightingStage):F0}us " +
                $"Chunk={_profiler.GetSectionMicroseconds(ProfileSection.ChunkTileDraw):F0}us " +
                $"Interp={_profiler.GetSectionMicroseconds(ProfileSection.EntityInterpolation):F0}us " +
                $"PP={_profiler.GetSectionMicroseconds(ProfileSection.PostProcess):F0}us " +
                $"Draw={_profiler.GetSectionMicroseconds(ProfileSection.VanillaDoDraw):F0}us | {lightTag} | {chunkTag} | {wallTag} | {interpTag} | {ppTag}");
        }

        public static IEnumerable<CodeInstruction> DoDraw_Lighting_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo gatedTarget = AccessTools.Method(typeof(EngineHooks), nameof(LightTilesGated));
            if (gatedTarget == null)
                return codes;

            var lightCalls = new List<int>();
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Call &&
                    codes[i].operand is MethodInfo mi &&
                    mi.Name == nameof(Terraria.Lighting.LightTiles) &&
                    mi.DeclaringType == typeof(Terraria.Lighting))
                {
                    lightCalls.Add(i);
                }
            }

            // Exclude the renderNow forced double-pass calls fenced by Main.renderCount = 99.
            var perFrameCalls = new List<int>();
            foreach (int idx in lightCalls)
            {
                if (!IsNearMainStaticFieldStore(codes, idx, "renderCount", 6))
                    perFrameCalls.Add(idx);
            }

            if (perFrameCalls.Count == 1)
            {
                codes[perFrameCalls[0]].operand = gatedTarget;
                _doDrawLightingPatched = true;
            }
            else
            {
                _doDrawLightingPatched = false;
                _log?.Warn($"[EngineHooks] Unexpected LightTiles layout in Main.DoDraw (total={lightCalls.Count}, perFrame={perFrameCalls.Count})");
            }

            return codes;
        }

        public static void LightTilesGated(Rectangle area)
        {
            // When GpuLightingPass overrides WorldLighting, propagation already ran safely at
            // DoDraw_Prefix (before screenTarget capture) and configured Main.renderCount.
            if (_passHost != null && _passHost.IsStageOverridden(RenderStage.WorldLighting))
                return;

            if (_clock == null || !_clock.UnlockedTimingActive || _lightingCadence == null || !_lightingCadence.IsEnabled)
            {
                RunTimedVanillaLighting(area);
                return;
            }

            if (Terraria.Lighting.UsingNewLighting)
            {
                if (_lightingCadence.Step(Stopwatch.GetTimestamp(), Stopwatch.Frequency, _clock.WasLogicTick))
                {
                    RunTimedVanillaLighting(area);
                }
                else
                {
                    Main.renderCount = VanillaNoRenderStage;
                }
                return;
            }

            // LegacyLighting (White/Retro/Trippy) uses Main.renderCount as its own phase cursor.
            if (_clock.WasLogicTick || Main.gamePaused)
            {
                RunTimedVanillaLighting(area);
            }
        }

        private static void RunTimedVanillaLighting(Rectangle area)
        {
            long t0 = Stopwatch.GetTimestamp();
            Terraria.Lighting.LightTiles(area);
            double us = (Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency;
            _profiler?.RecordSectionMicroseconds(ProfileSection.LightingStage, us);
        }

        #endregion

        #region Camera, Animations & High-Rate Mouse

        public static void CameraPosition_Prefix(out Vector3 __state, ref float ___cameraLerp)
        {
            __state = new Vector3(Main.cameraX, Main.cameraY, ___cameraLerp);
            if (_clock != null && _clock.UnlockedTimingActive && ___cameraLerp > 0f && ___cameraLerp < 1f)
                ___cameraLerp = 1f - (float)Math.Pow(1f - ___cameraLerp, _clock.DrawElapsedTicks);
        }

        public static void CameraPosition_Postfix(Vector3 __state, ref float ___cameraLerp)
        {
            if (_clock == null || !_clock.UnlockedTimingActive) return;
            if (___cameraLerp != 0f) ___cameraLerp = __state.Z;
            if (_clock.IsPartialFrame)
            {
                Main.cameraX = __state.X;
                Main.cameraY = __state.Y;
            }
        }

        public static bool CameraModifiers_Prefix(ref Vector2 cameraPosition, out Vector2 __state)
        {
            __state = cameraPosition;
            if (_clock == null || !_clock.UnlockedTimingActive || !_clock.IsPartialFrame)
                return true;

            if (_hasCameraModifierOffset)
                cameraPosition += _lastCameraModifierOffset;
            return false;
        }

        public static void CameraModifiers_Postfix(ref Vector2 cameraPosition, Vector2 __state)
        {
            if (_clock == null || !_clock.UnlockedTimingActive || _clock.IsPartialFrame)
                return;

            _lastCameraModifierOffset = cameraPosition - __state;
            _hasCameraModifierOffset = true;
        }

        public static IEnumerable<CodeInstruction> CameraPosition_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            int patched = 0;

            for (int i = 0; i < codes.Count - 1; i++)
            {
                if (codes[i].opcode == OpCodes.Conv_I4 && codes[i + 1].opcode == OpCodes.Conv_R4)
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = AccessTools.Method(typeof(EngineHooks), nameof(SnapCameraCoordinate));
                    codes[i + 1].opcode = OpCodes.Nop;
                    patched++;
                }
            }

            _cameraTranspilerPatched = patched >= 2;
            return codes;
        }

        public static float SnapCameraCoordinate(float value)
        {
            bool subPixel = _clock != null && _clock.UnlockedTimingActive && Mod.SubPixelCamera;
            return subPixel ? value : (int)value;
        }

        public static float GateDrawFloat(float next, float current) =>
            _clock != null && _clock.IsPartialFrame ? current : next;

        public static int GateDrawInt(int next, int current) =>
            _clock != null && _clock.IsPartialFrame ? current : next;

        public static float GateDrawStep(float step) =>
            _clock != null && _clock.IsPartialFrame ? 0f : step;

        public static IEnumerable<CodeInstruction> DrawAnimations_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var fields = new HashSet<string>
            {
                "essScale", "essDir", "armorAlpha", "invAlpha", "invDir", "textBlinkerCount", "textBlinkerState"
            };

            foreach (var code in instructions)
            {
                if (code.opcode == OpCodes.Stsfld &&
                    code.operand is FieldInfo field &&
                    field.DeclaringType == typeof(Main) &&
                    fields.Contains(field.Name))
                {
                    var previous = new CodeInstruction(OpCodes.Ldsfld, field);
                    previous.labels.AddRange(code.labels);
                    previous.blocks.AddRange(code.blocks);
                    code.labels.Clear();
                    code.blocks.Clear();
                    yield return previous;
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(EngineHooks),
                        field.FieldType == typeof(float) ? nameof(GateDrawFloat) : nameof(GateDrawInt)));
                }
                yield return code;
                if (code.opcode == OpCodes.Ldc_R4 && code.operand is float step && step == 0.05f)
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(EngineHooks), nameof(GateDrawStep)));
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        private static void UpdateRenderMouse()
        {
            if (!Mod.MouseEveryFrame) return;
            if (Main.instance == null || !Main.instance.IsActive) return;
            if (PlayerInput.UsingGamepad) return;
            if (Environment.OSVersion.Platform == PlatformID.Win32NT &&
                GetForegroundWindow() != Main.instance.Window.Handle)
                return;

            try
            {
                var mouseState = Mouse.GetState();
                var scale = PlayerInput.RawMouseScale;
                PlayerInput.MouseX = (int)(mouseState.X * scale.X);
                PlayerInput.MouseY = (int)(mouseState.Y * scale.Y);
                PlayerInput.UpdateMainMouse();
            }
            catch { }
        }

        #endregion

        #region Chunked GPU Solid Tiles

        public static void DoDraw_Tiles_Solid_Prefix()
        {
            var pass = _chunkTilePass;
            if (pass == null || !pass.OverridesVanilla)
                return;

            pass.RenderSolidChunks(ref _lastFrameContext);
        }

        public static void TileDrawing_Draw_Prefix(bool solidLayer, out bool __state)
        {
            __state = _skipOwnedSolidTiles;
            var pass = _chunkTilePass;
            _skipOwnedSolidTiles = solidLayer && pass != null && pass.OverridesVanilla;
        }

        public static Exception TileDrawing_Draw_Finalizer(Exception __exception, bool __state)
        {
            _skipOwnedSolidTiles = __state;
            return __exception;
        }

        public static bool TileDrawing_DrawSingleTile_Prefix(int tileX, int tileY)
        {
            if (!_skipOwnedSolidTiles)
                return true;
            return !_chunkTilePass.IsTileOwnedByReadyChunkFast(tileX, tileY);
        }

        public static void MarkTileDirty_IJ_Postfix(int i, int j)
        {
            _chunkTilePass?.MarkTileDirty(i, j, 1);
            _chunkWallPass?.MarkTileDirty(i, j, 1);
        }

        public static void MarkTileDirty_XY_Postfix(int x, int y)
        {
            _chunkTilePass?.MarkTileDirty(x, y, 1);
            _chunkWallPass?.MarkTileDirty(x, y, 1);
        }

        public static void MarkAreaDirty_Decompress_Postfix(int xStart, int yStart, int width, int height)
        {
            _chunkTilePass?.MarkAreaDirty(xStart - 1, yStart - 1, xStart + width + 1, yStart + height + 1);
            _chunkWallPass?.MarkAreaDirty(xStart - 1, yStart - 1, xStart + width + 1, yStart + height + 1);
        }

        public static void DoDraw_WallsAndBlacks_Prefix()
        {
            var pass = _chunkWallPass;
            if (pass == null || !pass.OverridesVanilla)
                return;

            // Main.DoDraw_WallsAndBlacks is entered with Main.spriteBatch active (Deferred).
            Main.spriteBatch.End();
            try
            {
                pass.RenderWallChunks(ref _lastFrameContext);
            }
            finally
            {
                Main.spriteBatch.Begin(
                    SpriteSortMode.Deferred,
                    BlendState.AlphaBlend,
                    Main.DefaultSamplerState,
                    DepthStencilState.None,
                    Main.Rasterizer,
                    null,
                    Main.Transform);
            }
        }

        public static void WallDrawing_DrawWalls_Prefix(out bool __state)
        {
            __state = _skipOwnedWalls;
            var pass = _chunkWallPass;
            _skipOwnedWalls = pass != null && pass.OverridesVanilla;
        }

        public static Exception WallDrawing_DrawWalls_Finalizer(Exception __exception, bool __state)
        {
            _skipOwnedWalls = __state;
            return __exception;
        }

        public static bool WallDrawing_FullTile_Prefix(int x, int y, ref bool __result)
        {
            if (!_skipOwnedWalls)
                return true;
            if (_chunkWallPass.IsWallOwnedByReadyChunkFast(x, y))
            {
                __result = true;
                return false;
            }
            return true;
        }

        public static void MarkWallDirty_IJ_Postfix(int i, int j)
        {
            _chunkWallPass?.MarkTileDirty(i, j, 1);
        }

        public static void MarkWallDirty_XY_Postfix(int x, int y)
        {
            _chunkWallPass?.MarkTileDirty(x, y, 1);
        }

        #endregion

        #region Post-Processing (FilterManager)

        public static void FilterManager_CanCapture_Postfix(ref bool __result)
        {
            if (!__result &&
                _postProcessPass != null &&
                _postProcessPass.IsActiveForRendering &&
                !Main.gameMenu &&
                !Main.mapFullscreen)
            {
                __result = true;
            }
        }

        public static void FilterManager_EndCapture_Prefix(ref RenderTarget2D finalTexture, Vector2 screenSize, out bool __state)
        {
            __state = false;
            if (finalTexture != null)
                return;

            var pass = _postProcessPass;
            if (pass != null && pass.TryBeginRedirect(screenSize, out var captureTarget))
            {
                finalTexture = captureTarget;
                __state = true;
            }
        }

        public static void FilterManager_EndCapture_Postfix(bool __state)
        {
            if (!__state)
                return;
            _postProcessPass?.ApplyAndPresentToBackbuffer(_profiler);
        }

        #endregion

        #region Helpers

        private static MethodInfo FindSuppressDraw()
        {
            Type type = typeof(Main);
            while (type != null)
            {
                var method = type.GetMethod("SuppressDraw",
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (method != null) return method;
                type = type.BaseType;
            }
            return null;
        }

        private static MethodInfo FindDoDraw()
        {
            foreach (var m in typeof(Main).GetMethods(BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (m.Name == "DoDraw" && m.GetParameters().Length == 1)
                    return m;
            }
            return null;
        }

        private static bool IsNearMainStaticFieldStore(List<CodeInstruction> codes, int index, string fieldName, int window)
        {
            int start = Math.Max(0, index - window);
            int end = Math.Min(codes.Count - 1, index + window);
            for (int i = start; i <= end; i++)
            {
                if (codes[i].opcode == OpCodes.Stsfld &&
                    codes[i].operand is FieldInfo fi &&
                    fi.DeclaringType == typeof(Main) &&
                    fi.Name == fieldName)
                {
                    return true;
                }
            }
            return false;
        }

        #endregion
    }
}
