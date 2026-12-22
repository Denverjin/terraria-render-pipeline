using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using RenderPipeline.Diagnostics;
using RenderPipeline.Snapshot;
using RenderPipeline.Timing;

namespace RenderPipeline.Pipeline
{
    /// <summary>
    /// Immutable per-display-frame view handed to every active IRenderPass.
    /// Passes read snapshot data and timing from here rather than mutating game state.
    /// </summary>
    public struct RenderFrameContext
    {
        public GraphicsDevice GraphicsDevice;
        public SpriteBatch SpriteBatch;
        public WorldSnapshotRing Snapshots;
        public FrameClock Clock;
        public FrameProfiler Profiler;
        public LightingCadence LightingCadence;

        public float Alpha;
        public bool IsLogicTickFrame;
        public bool UnlockedTimingActive;
        public Vector2 CameraScreenPosition;
        public int ScreenWidth;
        public int ScreenHeight;
        public GraphicsProfile GraphicsProfile;
        public string PresentationInterval;
        public string AdapterDescription;

        // Published by GpuLightingPass for downstream GPU tile/entity shaders.
        public RenderTarget2D ActiveLightTexture;
        public Rectangle ActiveLightArea;
        public int LightCapacityWidth;
        public int LightCapacityHeight;
        public bool LightUsingFp16;
    }
}
