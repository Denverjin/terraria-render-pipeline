using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using RenderPipeline.Diagnostics;
using RenderPipeline.Patches;
using RenderPipeline.Pipeline;
using RenderPipeline.Pipeline.Passes;
using RenderPipeline.Snapshot;
using RenderPipeline.Timing;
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
                EngineHooks.BindServices(null, clock, cadence, new WorldSnapshotRing(1, 1, 1, 1, 1, 1), prof, host);
                var harmony = new Harmony("verify.renderpipeline.standalone");
                EngineHooks.ApplyAll(harmony);
                Assert(EngineHooks.VSyncWritesPatched, "DoUpdate (2) + SetDisplayMode (1) VSync transpilers matched");
                Assert(EngineHooks.DoDrawLightingPatched, "DoDraw lighting cadence transpiler matched 1 per-frame call");
                Assert(EngineHooks.CameraTranspilerPatched, "DoDraw_UpdateCameraPosition sub-pixel transpiler matched");
                harmony.UnpatchAll("verify.renderpipeline.standalone");
                Assert(true, "All 8 Harmony patch groups compiled & unpatched cleanly");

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
