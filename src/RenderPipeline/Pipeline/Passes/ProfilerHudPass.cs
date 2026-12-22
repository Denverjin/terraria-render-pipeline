using System;
using Microsoft.Xna.Framework.Graphics;
using RenderPipeline.Diagnostics;
using TerrariaModder.Core.UI;

namespace RenderPipeline.Pipeline.Passes
{
    /// <summary>
    /// Real-time Render Pipeline diagnostic overlay rendered on FrameEvents.OnUIOverlay.
    /// Displays FPS, 60 Hz logic TPS, 1% low frame time, a 240-frame frame-time bar chart
    /// (color-coded by logic-tick vs partial render frames), active pass backends, and
    /// dual-buffered snapshot entity counts.
    /// </summary>
    public sealed class ProfilerHudPass : IRenderPass
    {
        private readonly RenderPassHost _host;

        public RenderStage Stage => RenderStage.ProfilerHud;
        public string Id => "profiler-hud";
        public string DisplayName => "Frame Profiler HUD";
        public PassBackendKind BackendKind => PassBackendKind.NativeHud;
        public bool IsEnabled { get; set; } = true;
        public bool OverridesVanilla => false;

        public ProfilerHudPass(RenderPassHost host)
        {
            _host = host;
        }

        public void OnAttach(GraphicsDevice device) { }
        public void OnDetach() { }

        public void Execute(ref RenderFrameContext context)
        {
            if (!IsEnabled || context.Profiler == null || context.Clock == null)
                return;

            const int panelWidth = 348;
            const int graphHeight = 56;
            int passRows = _host != null ? _host.Entries.Count : 0;
            int panelHeight = 209 + graphHeight + passRows * 14;

            int x = Math.Max(12, UIRenderer.ScreenWidth - panelWidth - 16);
            int y = 64;

            UIRenderer.DrawPanel(x, y, panelWidth, panelHeight, 14, 18, 28, 215);
            UIRenderer.DrawRectOutline(x, y, panelWidth, panelHeight, 75, 130, 195, 220, 1);

            int cx = x + 10;
            int cy = y + 8;

            string title = $"RenderPipeline v0.1 | {context.GraphicsProfile} | {context.PresentationInterval}";
            UIRenderer.DrawTextShadow(title, cx, cy, 130, 210, 255);
            cy += 18;

            string gpuDesc = string.IsNullOrEmpty(context.AdapterDescription) ? "Unknown GPU" : context.AdapterDescription;
            if (gpuDesc.Length > 44) gpuDesc = gpuDesc.Substring(0, 41) + "...";
            UIRenderer.DrawTextSmall($"GPU: {gpuDesc}", cx, cy, 200, 225, 255);
            cy += 15;

            var prof = context.Profiler;
            var clk = context.Clock;
            string rateLine = $"FPS:{prof.DisplayFps:F0} TPS:{prof.LogicTps:F0} Avg:{prof.AvgFrameMs:F2} 1%:{prof.OnePercentLowMs:F2} Pk:{prof.PeakFrameMs:F1}ms";
            UIRenderer.DrawTextSmall(rateLine, cx, cy, 235, 240, 248);
            cy += 15;

            string timingLine = $"Alpha: {context.Alpha:F2}  Unlocked: {(context.UnlockedTimingActive ? "ON" : "OFF")}  Cam: ({context.CameraScreenPosition.X:F1}, {context.CameraScreenPosition.Y:F1})";
            UIRenderer.DrawTextSmall(timingLine, cx, cy, 185, 205, 225);
            cy += 15;

            if (_host != null && _host.IsStageOverridden(RenderStage.WorldLighting))
            {
                var gpuPass = _host.GetPass(RenderStage.WorldLighting) as GpuLightingPass;
                string gpuLine = gpuPass != null
                    ? $"Light GPU: {gpuPass.DisplayName} {gpuPass.LastSolveUs:F0}us A:{gpuPass.SurfaceAllocationCount} C:{gpuPass.CachedFastScanCount}/{gpuPass.FullScanCount + gpuPass.CachedFastScanCount}"
                    : "Light GPU: Active";
                UIRenderer.DrawTextSmall(gpuLine, cx, cy, 125, 245, 175);
                cy += 15;
            }
            else if (context.LightingCadence != null)
            {
                var lc = context.LightingCadence;
                string lightLine = $"Light CPU: {(lc.IsEnabled ? lc.FullRelightsPerSecond + "Hz" : "EveryFrame")}  Run/Skip: {lc.ExecutedStages}/{lc.SkippedStages}";
                UIRenderer.DrawTextSmall(lightLine, cx, cy, 255, 220, 135);
                cy += 15;
            }

            // Chunked GPU solid tiles & background walls summary
            var chunkPass = _host?.GetPass(RenderStage.StaticWorldLayers) as ChunkTilePass;
            var wallPass = _host?.GetPass(RenderStage.BackgroundWalls) as ChunkWallPass;
            bool tileOn = chunkPass != null && chunkPass.OverridesVanilla;
            bool wallOn = wallPass != null && wallPass.OverridesVanilla;
            if (tileOn || wallOn)
            {
                string tInfo = tileOn ? $"T:{chunkPass.VisibleChunkCount}/{chunkPass.LastDrawCalls}dc" : "T:Leg";
                string wInfo = wallOn ? $"W:{wallPass.VisibleChunkCount}/{wallPass.LastDrawCalls}dc" : "W:Leg";
                double totalUs = (tileOn ? chunkPass.LastDrawUs : 0.0) + (wallOn ? wallPass.LastDrawUs : 0.0);
                UIRenderer.DrawTextSmall($"Chunks GPU: {tInfo}  {wInfo}  ({totalUs:F0}us)", cx, cy, 125, 245, 205);
            }
            else
            {
                UIRenderer.DrawTextSmall("Chunks GPU: Legacy Tile/Wall Fallback", cx, cy, 200, 195, 165);
            }
            cy += 15;

            // Section timings in microseconds
            string secLine = $"Lt:{prof.GetSectionMicroseconds(ProfileSection.LightingStage):F0} Ch:{prof.GetSectionMicroseconds(ProfileSection.ChunkTileDraw):F0} In:{prof.GetSectionMicroseconds(ProfileSection.EntityInterpolation):F0} PP:{prof.GetSectionMicroseconds(ProfileSection.PostProcess):F0} Dr:{prof.GetSectionMicroseconds(ProfileSection.VanillaDoDraw):F0}us";
            UIRenderer.DrawTextSmall(secLine, cx, cy, 165, 235, 180);
            cy += 15;

            if (context.Snapshots != null && context.Snapshots.HasValidPair)
            {
                var c = context.Snapshots.Current.Counts;
                string snapLine = $"Snap[{context.Snapshots.Current.LogicTickId}] P:{c.Players} N:{c.Npcs} Pr:{c.Projectiles} I:{c.Items} G:{c.Gore} D:{c.Dust}";
                UIRenderer.DrawTextSmall(snapLine, cx, cy, 195, 195, 215);
                cy += 16;
            }
            else
            {
                UIRenderer.DrawTextSmall("Snapshot: waiting for logic tick...", cx, cy, 160, 160, 175);
                cy += 16;
            }

            // Frame-time histogram (240 bars, 1px wide, capped at 25ms scale; 16.67ms & 6.94ms reference lines)
            int gx = cx;
            int gy = cy;
            int gw = Math.Min(FrameProfiler.HistoryCapacity, panelWidth - 20);
            UIRenderer.DrawRect(gx, gy, gw, graphHeight, 8, 10, 16, 220);
            UIRenderer.DrawRectOutline(gx, gy, gw, graphHeight, 55, 70, 95, 200, 1);

            const float maxScaleMs = 25f;
            int y60 = gy + graphHeight - (int)(16.67f / maxScaleMs * graphHeight);
            int y144 = gy + graphHeight - (int)(6.94f / maxScaleMs * graphHeight);
            UIRenderer.DrawRect(gx + 1, y60, gw - 2, 1, 200, 95, 95, 110);
            UIRenderer.DrawRect(gx + 1, y144, gw - 2, 1, 90, 190, 120, 110);

            int samples = prof.SampleCount;
            int drawCount = Math.Min(samples, gw - 2);
            int startOffset = samples - drawCount;
            // Combine pairs of adjacent frames into 2px bars (max-pooled so spikes stay visible) to halve HUD DrawCalls.
            for (int i = 0; i < drawCount; i += 2)
            {
                float ms = prof.GetHistoryFrameMs(startOffset + i, out bool isTick);
                if (i + 1 < drawCount)
                {
                    float ms2 = prof.GetHistoryFrameMs(startOffset + i + 1, out bool isTick2);
                    if (ms2 > ms) ms = ms2;
                    isTick = isTick || isTick2;
                }
                int barW = (i + 1 < drawCount) ? 2 : 1;
                int barH = Math.Max(1, Math.Min(graphHeight - 2, (int)(ms / maxScaleMs * (graphHeight - 2))));
                int bx = gx + 1 + i;
                int by = gy + graphHeight - 1 - barH;
                if (ms > 16.7f)
                    UIRenderer.DrawRect(bx, by, barW, barH, 235, 90, 85, 230);
                else if (isTick)
                    UIRenderer.DrawRect(bx, by, barW, barH, 245, 195, 80, 230);
                else
                    UIRenderer.DrawRect(bx, by, barW, barH, 80, 195, 245, 220);
            }
            cy += graphHeight + 8;

            UIRenderer.DrawTextSmall("Frame Graph (Orange=60Hz Tick, Blue=Partial, Red>16.7ms)", cx, cy, 150, 165, 185);
            cy += 15;

            UIRenderer.DrawTextSmall("Registered Render Passes:", cx, cy, 130, 210, 255);
            cy += 15;

            if (_host != null)
            {
                for (int i = 0; i < _host.Entries.Count; i++)
                {
                    var e = _host.Entries[i];
                    var p = e.Pass;
                    string tag = p.BackendKind == PassBackendKind.LegacyBridge ? "LEG"
                        : p.BackendKind == PassBackendKind.GpuShader ? "GPU"
                        : p.BackendKind == PassBackendKind.GpuInstanced ? "INST"
                        : p.BackendKind == PassBackendKind.SnapshotInterpolated ? "INTP"
                        : "HUD";
                    string row = $"[{(int)p.Stage}:{tag}] {p.DisplayName} ({e.EmaUs:F0}us)";
                    byte r = p.BackendKind == PassBackendKind.LegacyBridge ? (byte)175 : (byte)120;
                    byte g = p.BackendKind == PassBackendKind.LegacyBridge ? (byte)185 : (byte)245;
                    byte b = p.BackendKind == PassBackendKind.LegacyBridge ? (byte)200 : (byte)165;
                    UIRenderer.DrawTextSmall(row, cx + 4, cy, r, g, b);
                    cy += 14;
                }
            }
        }
    }
}
