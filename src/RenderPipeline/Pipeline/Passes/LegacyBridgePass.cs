using Microsoft.Xna.Framework.Graphics;

namespace RenderPipeline.Pipeline.Passes
{
    /// <summary>
    /// Milestone 1 bridge descriptor representing a vanilla Terraria render stage
    /// that has not yet been replaced by a native GPU pass. Keeps the frame graph
    /// topology explicit and ready for stage-by-stage hot replacement.
    /// </summary>
    public sealed class LegacyBridgePass : IRenderPass
    {
        public RenderStage Stage { get; }
        public string Id { get; }
        public string DisplayName { get; }
        public PassBackendKind BackendKind => PassBackendKind.LegacyBridge;
        public bool IsEnabled { get; set; } = true;
        public bool OverridesVanilla => false;

        public LegacyBridgePass(RenderStage stage, string id, string displayName)
        {
            Stage = stage;
            Id = id;
            DisplayName = displayName;
        }

        public void OnAttach(GraphicsDevice device) { }
        public void OnDetach() { }
        public void Execute(ref RenderFrameContext context) { }
    }
}
