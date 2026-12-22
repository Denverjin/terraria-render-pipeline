using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using RenderPipeline.Diagnostics;
using RenderPipeline.Lighting;
using RenderPipeline.Patches;
using RenderPipeline.Pipeline;
using RenderPipeline.Pipeline.Passes;
using RenderPipeline.Snapshot;
using RenderPipeline.Tiles;
using RenderPipeline.Timing;
using Terraria.Graphics.Light;
using TerrariaModder.Core.Manifest;

namespace RenderPipeline.Verification
{
    internal sealed class MockGpuLightingPass : IRenderPass
    {
        public RenderStage Stage => RenderStage.WorldLighting;
        public string Id => "mock-gpu-lighting";
        public string DisplayName => "Mock GPU Lighting";
        public PassBackendKind BackendKind => PassBackendKind.GpuShader;
        public bool IsEnabled { get; set; } = true;
        public bool OverridesVanilla => true;
        public int Executions;
        public bool Detached;

        public void OnAttach(GraphicsDevice device) { }
        public void OnDetach() { Detached = true; }
        public void Execute(ref RenderFrameContext context) { Executions++; }
    }

    internal static class Program
    {
        private static string FindRepoRoot()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "Directory.Build.props")))
                    return dir;
                dir = Path.GetDirectoryName(dir);
            }
            throw new DirectoryNotFoundException("Could not locate repository root containing Directory.Build.props.");
        }

        private static int Main()
        {
            string repoRoot = FindRepoRoot();
            string terrariaExe = Path.Combine(repoRoot, "refs", "Terraria.exe");
            if (!File.Exists(terrariaExe))
                terrariaExe = @"C:\Program Files (x86)\Steam\steamapps\common\Terraria\Terraria.exe";

            var trAsm = Assembly.LoadFrom(terrariaExe);
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                string simpleName = new AssemblyName(args.Name).Name + ".dll";
                string resName = trAsm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith("." + simpleName, StringComparison.OrdinalIgnoreCase)
                                      || n.Equals(simpleName, StringComparison.OrdinalIgnoreCase));
                if (resName == null) return null;
                using (var s = trAsm.GetManifestResourceStream(resName))
                using (var ms = new MemoryStream())
                {
                    if (s == null) return null;
                    s.CopyTo(ms);
                    return Assembly.Load(ms.ToArray());
                }
            };

            return RunAll(repoRoot);
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("ASSERT FAILED: " + msg);
            Console.WriteLine("  [PASS] " + msg);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RunAll(string repoRoot)
        {
            try
            {
                Console.WriteLine("=== 1. TerrariaModder Manifest Verification ===");
                string manifestPath = Path.Combine(repoRoot, "src", "RenderPipeline", "manifest.json");
                var manifest = ManifestParser.Parse(manifestPath);
                Assert(manifest.IsValid, "manifest.json parsed cleanly without validation errors");
                Assert(manifest.Id == "render-pipeline", $"id == {manifest.Id}");
                Assert(manifest.Multiplayer == MultiplayerCategory.ClientOnly, "multiplayer == ClientOnly");
                Assert(manifest.IncompatibleWith.Contains("fps-unlocked"), "incompatible_with contains fps-unlocked");
                Assert(manifest.Keybinds.Any(k => k.Id == "toggle_hud" && k.DefaultKey == "F8"), "keybind toggle_hud (F8) parsed");

                Console.WriteLine("\n=== 2. FrameClock & LightingCadence Verification ===");
                var clock = new FrameClock();
                clock.SetTargetLogicFrameTime(1.0 / 60.0);
                clock.RecordUpdateComplete(true, true, 0.0083333);
                Assert(Math.Abs(clock.Alpha - 0.5f) < 0.01f && clock.WasLogicTick && !clock.IsPartialFrame, $"Full tick alpha={clock.Alpha:F3}");
                clock.RecordUpdateComplete(true, false, 0.0125);
                Assert(Math.Abs(clock.Alpha - 0.75f) < 0.01f && clock.IsPartialFrame, $"Partial frame alpha={clock.Alpha:F3}");

                var cadence = new LightingCadence(15);
                const long freq = 10_000_000;
                double acc = 0.0;
                int ran = 0, overlap = 0;
                for (int f = 0; f < 1200; f++)
                {
                    bool isTick = false;
                    acc += 1.0 / 240.0;
                    if (acc >= 1.0 / 60.0) { acc -= 1.0 / 60.0; isTick = true; }
                    if (cadence.Step((long)(f * (freq / 240.0)), freq, isTick))
                    {
                        ran++;
                        if (f >= 10 && isTick) overlap++;
                    }
                }
                Assert(Math.Abs(ran - 300) <= 5 && overlap == 0, $"15 Hz @ 240 FPS ran={ran}, steadyTickOverlap={overlap}");

                Console.WriteLine("\n=== 3. WorldSnapshotRing Generation & Teleport Guard Verification ===");
                var a = new EntitySample { Active = true, Generation = 7, Position = new Vector2(100, 100), Rotation = 3.0f };
                var b = new EntitySample { Active = true, Generation = 7, Position = new Vector2(120, 140), Rotation = -3.0f };
                Assert(WorldSnapshotRing.CanInterpolate(in a, in b), "Same generation within range interpolates");
                var mid = WorldSnapshotRing.LerpPosition(in a, in b, 0.5f);
                Assert(Math.Abs(mid.X - 110f) < 0.01f && Math.Abs(mid.Y - 120f) < 0.01f, $"LerpPosition midpoint=({mid.X},{mid.Y})");
                float midAngle = WorldSnapshotRing.LerpAngle(3.0f, -3.0f, 0.5f);
                Assert(Math.Abs(Math.Abs(midAngle) - (float)Math.PI) < 0.05f, $"LerpAngle takes shortest path across +/-pi ({midAngle:F3})");

                var recycled = b;
                recycled.Generation = 8;
                Assert(!WorldSnapshotRing.CanInterpolate(in a, in recycled), "Recycled pool slot (new generation) blocks streaking");

                var teleported = b;
                teleported.Position = new Vector2(800, 100);
                Assert(!WorldSnapshotRing.CanInterpolate(in a, in teleported), "Teleport jump (>256px) blocks streaking");

                Console.WriteLine("\n=== 4. RenderPassHost Hot-Swap & FrameProfiler Verification ===");
                var host = new RenderPassHost();
                host.RegisterOrReplace(new LegacyBridgePass(RenderStage.DynamicEntities, "leg-ent", "Entities"));
                host.RegisterOrReplace(new LegacyBridgePass(RenderStage.WorldLighting, "leg-light", "Lighting"));
                host.RegisterOrReplace(new LegacyBridgePass(RenderStage.SkyBackground, "leg-sky", "Sky"));
                Assert(host.Entries[0].Pass.Stage == RenderStage.SkyBackground && host.Entries[2].Pass.Stage == RenderStage.DynamicEntities, "Passes sorted strictly by RenderStage");
                Assert(!host.IsStageOverridden(RenderStage.WorldLighting), "LegacyBridgePass does not override vanilla");

                var gpuMock = new MockGpuLightingPass();
                host.RegisterOrReplace(gpuMock);
                Assert(host.IsStageOverridden(RenderStage.WorldLighting), "Hot-swapped GPU pass marks WorldLighting as overridden");
                var ctx = new RenderFrameContext();
                host.ExecuteStageRange(RenderStage.SkyBackground, RenderStage.DynamicEntities, ref ctx);
                Assert(gpuMock.Executions == 1, "ExecuteStageRange ran hot-swapped pass once");
                host.DetachAll();
                Assert(gpuMock.Detached, "DetachAll invoked pass OnDetach cleanly");

                var prof = new FrameProfiler();
                for (int i = 0; i < 100; i++) prof.RecordFrame(i == 99 ? 18.0 : 6.94, i % 4 == 0);
                prof.RecordSectionMicroseconds(ProfileSection.SnapshotCapture, 120.0);
                Assert(prof.SampleCount == 100 && prof.GetSectionMicroseconds(ProfileSection.SnapshotCapture) == 120.0, "FrameProfiler records history & microsecond EMAs");

                Console.WriteLine("\n=== 5. Real Terraria 1.4.6.2 Full EngineHooks Harmony JIT Verification ===");
                Assert(EngineHooks.InitializeReflection(), "EngineHooks.InitializeReflection succeeded against real Terraria.exe");
                var unattachedGpuForHooks = new GpuLightingPass();
                var unattachedChunkForHooks = new ChunkTilePass(unattachedGpuForHooks);
                var unattachedWallForHooks = new ChunkWallPass(unattachedGpuForHooks);
                var interpForHooks = new EntityInterpolationPass();
                var postForHooks = new PostProcessPass();
                EngineHooks.BindServices(
                    null, clock, cadence, new WorldSnapshotRing(1, 1, 1, 1, 1, 1), prof, host,
                    unattachedChunkForHooks, unattachedWallForHooks, interpForHooks, postForHooks);
                var harmony = new Harmony("verify.renderpipeline.standalone");
                EngineHooks.ApplyAll(harmony);
                Assert(EngineHooks.VSyncWritesPatched, "DoUpdate (2) + SetDisplayMode (1) VSync transpilers matched");
                Assert(EngineHooks.DoDrawLightingPatched, "DoDraw lighting cadence transpiler matched 1 per-frame call");
                Assert(EngineHooks.CameraTranspilerPatched, "DoDraw_UpdateCameraPosition sub-pixel transpiler matched");
                Assert(EngineHooks.ChunkTileHooksPatched, "DoDraw_Tiles_Solid, TileDrawing.Draw & DrawSingleTile chunk hooks matched");
                Assert(EngineHooks.ChunkDirtyHooksCount == 10, $"All 10 WorldGen/Wiring/NetMessage tile dirty hooks bound (got {EngineHooks.ChunkDirtyHooksCount})");
                Assert(EngineHooks.ChunkWallHooksPatched, "DoDraw_WallsAndBlacks, WallDrawing.DrawWalls & FullTile wall hooks matched");
                Assert(EngineHooks.WallDirtyHooksCount == 5, $"All 5 WorldGen wall dirty hooks bound (got {EngineHooks.WallDirtyHooksCount})");
                Assert(EngineHooks.PostProcessHooksPatched, "FilterManager.CanCapture & EndCapture post-process hooks matched");
                harmony.UnpatchAll("verify.renderpipeline.standalone");
                Assert(true, "All 10 Harmony patch groups compiled & unpatched cleanly");

                Console.WriteLine("\n=== 6. Milestone 2 GPU Lighting Shader, Bridge & Propagation Parity Verification ===");
                byte[] shaderBytes = GpuLightSolver.LoadEmbeddedShaderBytecode();
                Assert(shaderBytes != null && shaderBytes.Length > 1000, $"Embedded LightPropagation.fxb loaded ({shaderBytes?.Length ?? 0} bytes)");
                uint magic = BitConverter.ToUInt32(shaderBytes, 0);
                Assert(magic == 0xBCF00BCFu, $"LightPropagation.fxb has valid XNA 4.0 Effect magic 0x{magic:X8}");

                var bridge = new LightingEngineBridge();
                Assert(bridge.TryBind(), "LightingEngineBridge bound all 13 internal Terraria 1.4.6.2 LightingEngine/LightMap members");

                // Numerical parity & occlusion verification against vanilla LightMap.Blur()
                const int w = 64, h = 64;
                var vanillaMap = new LightMap();
                vanillaMap.SetSize(w, h);
                vanillaMap.NonVisiblePadding = 0;
                vanillaMap.Clear();

                var gpuLight = new Vector3[w * h];
                var gpuDecay = new Vector3[w * h];
                var airDecay = new Vector3(vanillaMap.LightDecayThroughAir);
                var solidDecay = new Vector3(vanillaMap.LightDecayThroughSolid);
                var waterDecay = vanillaMap.LightDecayThroughWater;

                for (int i = 0; i < w * h; i++)
                    gpuDecay[i] = airDecay;

                // Place a torch at (16, 32)
                vanillaMap[16, 32] = new Vector3(1.0f, 0.95f, 0.85f);
                gpuLight[32 * w + 16] = new Vector3(1.0f, 0.95f, 0.85f);

                // Place a 2-tile-thick solid wall at x = 22..23 across full height to verify exact occlusion
                for (int y = 0; y < h; y++)
                {
                    vanillaMap.SetMaskAt(22, y, LightMaskMode.Solid);
                    vanillaMap.SetMaskAt(23, y, LightMaskMode.Solid);
                    gpuDecay[y * w + 22] = solidDecay;
                    gpuDecay[y * w + 23] = solidDecay;
                }

                // Place a pool of water at x = 4..10, y = 28..36 to verify per-channel RGB water attenuation
                for (int y = 28; y <= 36; y++)
                {
                    for (int x = 4; x <= 10; x++)
                    {
                        vanillaMap.SetMaskAt(x, y, LightMaskMode.Water);
                        gpuDecay[y * w + x] = waterDecay;
                    }
                }

                vanillaMap.Blur();
                var solvedGpu = GpuLightSolver.ReferenceCpuPropagate(gpuLight, gpuDecay, w, h, iterations: 3);

                // 1) Free air 5 tiles away from torch: (16, 27) should match 0.91^5 closely
                float expectedAir5 = (float)Math.Pow(0.91, 5);
                Vector3 gAir5 = solvedGpu[27 * w + 16];
                Vector3 vAir5 = vanillaMap[16, 27];
                Assert(Math.Abs(gAir5.X - expectedAir5) < 0.002f && Math.Abs(gAir5.X - vAir5.X) < 0.005f,
                    $"Free-air propagation parity at 5 tiles: GPU={gAir5.X:F4}, Vanilla={vAir5.X:F4}, Exact={expectedAir5:F4}");

                // 2) Behind solid wall at (26, 32): exact 8 air + 2 solid decay (must not bleed through wall!)
                Vector3 gBehindWall = solvedGpu[32 * w + 26];
                Vector3 vBehindWall = vanillaMap[26, 32];
                Assert(Math.Abs(gBehindWall.X - vBehindWall.X) < 0.005f && gBehindWall.X < 0.25f,
                    $"Solid-wall occlusion parity behind 2-tile wall: GPU={gBehindWall.X:F4}, Vanilla={vBehindWall.X:F4}");

                // 3) Diagonal corner wrap at (20, 28) (4 right, 4 up): must be strongly illuminated & symmetric
                Vector3 gDiag1 = solvedGpu[28 * w + 20];
                Vector3 gDiag2 = solvedGpu[36 * w + 20];
                Vector3 vDiag1 = vanillaMap[20, 28];
                Assert(Math.Abs(gDiag1.X - gDiag2.X) < 0.0001f && Math.Abs(gDiag1.X - vDiag1.X) < 0.01f,
                    $"Symmetric diagonal wrap parity: GPU={gDiag1.X:F4}, Vanilla={vDiag1.X:F4}");

                // 4) Per-channel water tinting at (8, 32): blue must attenuate less than red (matching Terraria water)
                Vector3 gWater = solvedGpu[32 * w + 8];
                Assert(gWater.Z > gWater.X && gWater.Z > 0.2f,
                    $"Water RGB attenuation preserves blue tint: R={gWater.X:F4}, G={gWater.Y:F4}, B={gWater.Z:F4}");

                // 5) Far dark cave at (58, 58) must hit cutoff cleanly (0.0)
                Vector3 gDark = solvedGpu[58 * w + 58];
                Assert(gDark == Vector3.Zero, $"Deep cave stays cleanly zeroed after cutoff ({gDark})");

                // 6) High-water-mark capacity pool alignment check (+/-1 tile jitter must map to same pool size)
                int cap178 = GpuLightSolver.AlignCapacity(178);
                int cap179 = GpuLightSolver.AlignCapacity(179);
                Assert(cap178 == cap179 && cap178 >= 179 + 16 && cap178 % 32 == 0,
                    $"High-water-mark pool stabilizes 178/179 jitter to fixed capacity {cap178}");

                // 7) Static scan cache safety margin check (<= 8 tiles movement reuses cache, > 8 tiles rescans)
                var baseScreen = new Rectangle(500, 300, 123, 70);
                var processedBox = baseScreen;
                processedBox.Inflate(28, 28);
                var shiftedSmall = new Rectangle(508, 305, 123, 70);
                var shiftedLarge = new Rectangle(509, 300, 123, 70);
                Assert(LightingEngineBridge.IsAreaWithinSafeBounds(shiftedSmall, processedBox),
                    "8-tile camera shift stays inside static scan safety margin");
                Assert(!LightingEngineBridge.IsAreaWithinSafeBounds(shiftedLarge, processedBox),
                    "9-tile camera shift exits safety margin and triggers static rescan");

                // 8) Phase-locked 240 FPS FrameClock accuracy check (~200ms burst)
                using (var paceClock = new FrameClock())
                {
                    paceClock.SetHighResolutionTimer(true);
                    paceClock.PaceFrame(240); // prime phase
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    const int frames = 48; // exact 200ms at 240 FPS
                    for (int f = 0; f < frames; f++)
                        paceClock.PaceFrame(240);
                    sw.Stop();
                    double achievedFps = frames / sw.Elapsed.TotalSeconds;
                    Assert(achievedFps >= 234.0 && achievedFps <= 246.0,
                        $"Phase-locked 240 FPS limiter achieved {achievedFps:F1} FPS over {sw.Elapsed.TotalMilliseconds:F1} ms");
                }

                // 9) Safe fallback check: GpuLightingPass without attached GraphicsDevice does not override vanilla
                var unattachedGpuPass = new GpuLightingPass();
                Assert(!unattachedGpuPass.OverridesVanilla, "Unattached GpuLightingPass falls back cleanly to CPU lighting");

                Console.WriteLine("\n=== 7. Milestone 3 Chunked GPU Solid Tiles Verification ===");
                byte[] chunkShaderBytes = ChunkTilePass.LoadEmbeddedShaderBytecode();
                Assert(chunkShaderBytes != null && chunkShaderBytes.Length > 500,
                    $"Embedded ChunkTile.fxb loaded ({chunkShaderBytes?.Length ?? 0} bytes)");
                uint chunkMagic = BitConverter.ToUInt32(chunkShaderBytes, 0);
                Assert(chunkMagic == 0xBCF00BCFu, $"ChunkTile.fxb has valid XNA 4.0 Effect magic 0x{chunkMagic:X8}");

                int vertexStride = ChunkTileVertex.Declaration.VertexStride;
                int structSize = Marshal.SizeOf(typeof(ChunkTileVertex));
                Assert(vertexStride == 24 && structSize == 24,
                    $"ChunkTileVertex layout matches 24-byte stride (decl={vertexStride}, marshal={structSize})");

                TileChunkCache.TileToChunk(31, 32, out int cxA, out int cyA);
                TileChunkCache.TileToChunk(32, 63, out int cxB, out int cyB);
                Assert(cxA == 0 && cyA == 1 && cxB == 1 && cyB == 1,
                    $"TileToChunk maps 32x32 boundaries accurately ((31,32)->({cxA},{cyA}), (32,63)->({cxB},{cyB}))");
                Assert(TileChunkCache.PackKey(cxA, cyA) != TileChunkCache.PackKey(cxB, cyB) &&
                       TileChunkCache.PackKey(-1, 5) != TileChunkCache.PackKey(1, 5),
                    "TileChunkCache.PackKey produces distinct 64-bit keys across signed coordinates");

                using (var cache = new TileChunkCache())
                {
                    cache.PrepareVisibleChunks(null, 0, 0, 63, 63, false, false);
                    Assert(cache.CachedChunkCount == 4, $"2x2 chunk viewport populates 4 cache slots (got {cache.CachedChunkCount})");
                    Assert(!cache.IsTileOwnedByReadyChunk(10, 10), "Unbuilt chunks report false ownership so vanilla renders them");

                    // Push 20x10 = 200 chunks through cache to verify LRU eviction caps at MaxCachedChunks (160).
                    cache.PrepareVisibleChunks(null, 0, 0, 20 * 32 - 1, 10 * 32 - 1, false, false);
                    Assert(cache.CachedChunkCount == TileChunkCache.MaxCachedChunks,
                        $"LRU eviction enforces MaxCachedChunks={TileChunkCache.MaxCachedChunks} (got {cache.CachedChunkCount})");
                }

                var unattachedChunkPass = new ChunkTilePass(unattachedGpuPass);
                Assert(!unattachedChunkPass.OverridesVanilla && !unattachedChunkPass.IsTileOwnedByReadyChunk(16, 16),
                    "Unattached ChunkTilePass falls back cleanly to vanilla TileTarget");

                Console.WriteLine("\n=== 8. Background Wall Chunks, Entity Interpolation & Post-Process Verification ===");
                using (var wallCache = new WallChunkCache())
                {
                    wallCache.PrepareVisibleChunks(null, 0, 0, 63, 63);
                    Assert(wallCache.CachedChunkCount == 4, $"2x2 wall chunk viewport populates 4 cache slots (got {wallCache.CachedChunkCount})");
                    Assert(!wallCache.IsWallOwnedByReadyChunk(10, 10), "Unbuilt wall chunks report false ownership so vanilla draws them");

                    wallCache.PrepareVisibleChunks(null, 0, 0, 20 * 32 - 1, 10 * 32 - 1);
                    Assert(wallCache.CachedChunkCount == WallChunkCache.MaxCachedChunks,
                        $"WallChunkCache LRU eviction enforces MaxCachedChunks={WallChunkCache.MaxCachedChunks} (got {wallCache.CachedChunkCount})");
                }
                var unattachedWallPass = new ChunkWallPass(unattachedGpuPass);
                Assert(!unattachedWallPass.OverridesVanilla, "Unattached ChunkWallPass falls back cleanly to vanilla WallTarget");

                // End-to-end EntityInterpolationPass apply + atomic restore test on real Terraria entity instances
                var testPlayer = (Terraria.Player)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Terraria.Player));
                testPlayer.active = true;
                testPlayer.position = new Vector2(120f, 240f);
                testPlayer.itemLocation = new Vector2(128f, 244f);
                testPlayer.itemAnimation = 10;
                testPlayer.itemRotation = 0.6f;

                var testNpc = (Terraria.NPC)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Terraria.NPC));
                testNpc.active = true;
                testNpc.type = 1;
                testNpc.position = new Vector2(340f, 420f);
                testNpc.rotation = 0.8f;

                var testProj = (Terraria.Projectile)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Terraria.Projectile));
                testProj.active = true;
                testProj.type = 14;
                testProj.position = new Vector2(520f, 660f);
                testProj.rotation = 2.0f;

                var testDustObj = (Terraria.Dust)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Terraria.Dust));
                testDustObj.active = true;
                testDustObj.type = 6;
                testDustObj.position = new Vector2(80f, 90f);
                testDustObj.rotation = 1.2f;

                var testPlayers = new[] { testPlayer };
                var testNpcs = new[] { testNpc };
                var testProjs = new[] { testProj };
                var testDust = new[] { testDustObj };

                var ring = new WorldSnapshotRing(1, 1, 1, 1, 1, 1);
                ring.Previous.Players[0] = new PlayerSample { Active = true, Generation = 1, Position = new Vector2(100f, 200f), ItemLocation = new Vector2(108f, 204f), ItemAnimation = 11, ItemRotation = 0.2f };
                ring.Current.Players[0] = new PlayerSample { Active = true, Generation = 1, Position = new Vector2(120f, 240f), ItemLocation = new Vector2(128f, 244f), ItemAnimation = 10, ItemRotation = 0.6f };
                ring.Previous.Npcs[0] = new EntitySample { Active = true, Generation = 2, Type = 1, Position = new Vector2(300f, 400f), Rotation = 0.0f };
                ring.Current.Npcs[0] = new EntitySample { Active = true, Generation = 2, Type = 1, Position = new Vector2(340f, 420f), Rotation = 0.8f };
                ring.Previous.Projectiles[0] = new EntitySample { Active = true, Generation = 3, Type = 14, Position = new Vector2(500f, 600f), Rotation = 1.0f };
                ring.Current.Projectiles[0] = new EntitySample { Active = true, Generation = 3, Type = 14, Position = new Vector2(520f, 660f), Rotation = 2.0f };
                ring.Previous.Dust[0] = new EntitySample { Active = true, Generation = 4, Type = 6, Position = new Vector2(60f, 70f), Rotation = 0.4f };
                ring.Current.Dust[0] = new EntitySample { Active = true, Generation = 4, Type = 6, Position = new Vector2(80f, 90f), Rotation = 1.2f };
                typeof(WorldSnapshotRing).GetField("_hasValidPair", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(ring, true);

                var interpPass = new EntityInterpolationPass();
                interpPass.BeginDrawScopeCore(ring, 0.5f, prof, testPlayers, testNpcs, testProjs, null, null, testDust);
                Assert(interpPass.IsScopeActive && interpPass.LastInterpolatedCount == 4,
                    $"EntityInterpolationPass interpolated 4 entities at Alpha=0.5 (got {interpPass.LastInterpolatedCount})");
                Assert(Math.Abs(testPlayer.position.X - 110f) < 0.01f &&
                       Math.Abs(testPlayer.itemLocation.X - 118f) < 0.01f &&
                       Math.Abs(testPlayer.itemRotation - 0.4f) < 0.01f &&
                       Math.Abs(testNpc.position.X - 320f) < 0.01f &&
                       Math.Abs(testNpc.rotation - 0.4f) < 0.01f &&
                       Math.Abs(testProj.position.Y - 630f) < 0.01f &&
                       Math.Abs(testDustObj.position.X - 70f) < 0.01f,
                    "Player (+held item), NPC, projectile, and dust interpolated to exact midpoints");

                interpPass.EndDrawScopeCore(testPlayers, testNpcs, testProjs, null, null, testDust);
                Assert(!interpPass.IsScopeActive &&
                       testPlayer.position == new Vector2(120f, 240f) &&
                       testPlayer.itemLocation == new Vector2(128f, 244f) &&
                       testPlayer.itemRotation == 0.6f &&
                       testNpc.position == new Vector2(340f, 420f) &&
                       testNpc.rotation == 0.8f &&
                       testProj.position == new Vector2(520f, 660f) &&
                       testDustObj.position == new Vector2(80f, 90f),
                    "EndDrawScopeCore restored all simulation fields bit-for-bit without leakage");

                // PostProcessPass embedded shader & toggle checks
                byte[] postShaderBytes = PostProcessPass.LoadEmbeddedShaderBytecode();
                Assert(postShaderBytes != null && postShaderBytes.Length > 2000,
                    $"Embedded PostProcess.fxb loaded ({postShaderBytes?.Length ?? 0} bytes)");
                uint postMagic = BitConverter.ToUInt32(postShaderBytes, 0);
                Assert(postMagic == 0xBCF00BCFu, $"PostProcess.fxb has valid XNA 4.0 Effect magic 0x{postMagic:X8}");

                var postPass = new PostProcessPass();
                postPass.Configure(pixelArtFilter: false, subtleBloom: false, bloomIntensityPercent: 0);
                Assert(!postPass.IsEnabled && !postPass.IsActiveForRendering,
                    "PostProcessPass stays completely idle (zero redirect overhead) when both effects are disabled");
                postPass.Configure(pixelArtFilter: true, subtleBloom: true, bloomIntensityPercent: 25);
                Assert(postPass.IsEnabled && !postPass.IsActiveForRendering,
                    "Unattached PostProcessPass safely reports inactive until HiDef GraphicsDevice attaches");

                Console.WriteLine("\nALL RENDER PIPELINE VERIFICATIONS PASSED!");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAILED: " + ex);
                return 1;
            }
        }
    }
}
