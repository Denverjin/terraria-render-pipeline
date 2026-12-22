using TerrariaModder.Core.Config;

namespace RenderPipeline.Config
{
    public class RenderPipelineConfig : ModConfig
    {
        public override int Version => 1;

        [Client, Label("Enabled"), Description("Enable the decoupled Render Pipeline runtime.")]
        public bool Enabled { get; set; } = true;

        [Client, Label("Frame Rate Mode"), Description("VSync (Vanilla) restores native presentation; Capped uses high-precision Stopwatch pacing; Uncapped renders without a software cap."), Options("VSync (Vanilla)", "Capped", "Uncapped")]
        public string Mode { get; set; } = "Capped";

        [Client, Label("Max FPS (Capped)"), Description("Target frame rate limit when Frame Rate Mode is set to Capped (30-1000)."), Range(30, 1000)]
        public int MaxFps { get; set; } = 144;

        [Client, Label("Sub-Pixel Camera"), Description("Allow fractional screenPosition coordinates instead of vanilla integer pixel snapping while unlocked timing is active.")]
        public bool SubPixelCamera { get; set; } = true;

        [Client, Label("Responsive Mouse"), Description("Sample hardware mouse coordinates every display frame while the window is focused.")]
        public bool MouseEveryFrame { get; set; } = true;

        [Client, Label("Lighting Refresh"), Description("Four-stage Color lighting relights per second for the legacy bridge. Staggered off logic-tick frames until GPU Lighting replaces it."), Options("15 Hz (Vanilla)", "30 Hz", "60 Hz", "Every Frame")]
        public string LightingRefreshRate { get; set; } = "15 Hz (Vanilla)";

        [Client, Label("Capture World Snapshots"), Description("Extract zero-allocation dual-buffered entity snapshots every 60 Hz logic tick for downstream GPU/interpolated render passes.")]
        public bool CaptureSnapshots { get; set; } = true;

        [Client, Label("Show Profiler HUD"), Description("Display real-time FPS, 60 Hz logic tick rate, 1% low frame time, render pass timings, and snapshot counts (toggle with F8).")]
        public bool ShowProfilerHud { get; set; } = true;
    }
}
