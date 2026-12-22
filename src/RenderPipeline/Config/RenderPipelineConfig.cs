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

        [Client, Label("GPU Lighting (HiDef)"), Description("Offload Color lighting propagation to an XNA 4.0 HiDef GPU shader instead of the CPU four-stage LightingEngine.")]
        public bool GpuLighting { get; set; } = true;

        [Client, Label("GPU Lighting Rate"), Description("How often GPU lighting updates when GPU Lighting is enabled."), Options("60 Hz", "30 Hz", "15 Hz")]
        public string GpuLightingRate { get; set; } = "60 Hz";

        [Client, Label("GPU Propagation Passes"), Description("Number of horizontal+vertical GPU propagation rounds (each round propagates 12 tiles; 3 = 36 tiles, 4 = 48 tiles)."), Range(1, 5)]
        public int GpuLightingPasses { get; set; } = 3;

        [Client, Label("GPU Chunked Solid Tiles"), Description("Batch static 32x32 world-space solid terrain chunks in GPU vertex buffers and sample live GPU lighting per pixel.")]
        public bool GpuChunkTiles { get; set; } = true;

        [Client, Label("GPU Chunked Background Walls"), Description("Batch static 32x32 world-space background wall chunks in GPU vertex buffers and sample live GPU lighting per pixel.")]
        public bool GpuChunkWalls { get; set; } = true;

        [Client, Label("Chunk Rebuilds Per Frame"), Description("Maximum number of dirty 32x32 tile or wall chunks rebuilt per display frame during world panning or mining (1-16)."), Range(1, 16)]
        public int ChunkRebuildsPerFrame { get; set; } = 4;

        [Client, Label("High-Refresh Entity Interpolation"), Description("Interpolate players, NPCs, projectiles, items, gore, and dust between 60 Hz logic snapshots during rendering without mutating game simulation.")]
        public bool EntityInterpolation { get; set; } = true;

        [Client, Label("Pixel-Art Sharp Filter"), Description("Apply an XNA HiDef sharp-bilinear pixel-art filter to the composited world before UI rendering for crisp pixel edges under zoom.")]
        public bool PixelArtFilter { get; set; } = true;

        [Client, Label("Subtle Light Bloom"), Description("Add a lightweight half-resolution Gaussian bloom glow to bright light sources and magic effects without affecting UI text.")]
        public bool SubtleBloom { get; set; } = true;

        [Client, Label("Bloom Intensity (%)"), Description("Strength of the subtle light bloom pass when enabled (0-100)."), Range(0, 100)]
        public int BloomIntensity { get; set; } = 25;

        [Client, Label("CPU Fallback Lighting Rate"), Description("Four-stage Color lighting relights per second when GPU Lighting is disabled or unavailable."), Options("15 Hz (Vanilla)", "30 Hz", "60 Hz", "Every Frame")]
        public string LightingRefreshRate { get; set; } = "15 Hz (Vanilla)";

        [Client, Label("Capture World Snapshots"), Description("Extract zero-allocation dual-buffered entity snapshots every 60 Hz logic tick for downstream GPU/interpolated render passes.")]
        public bool CaptureSnapshots { get; set; } = true;

        [Client, Label("Show Profiler HUD"), Description("Display real-time FPS, 60 Hz logic tick rate, 1% low frame time, render pass timings, and snapshot counts (toggle with F8).")]
        public bool ShowProfilerHud { get; set; } = true;
    }
}
