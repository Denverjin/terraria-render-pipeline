using Microsoft.Xna.Framework.Graphics;

namespace RenderPipeline.Pipeline
{
    /// <summary>
    /// Pluggable render stage unit managed by RenderPassHost.
    /// </summary>
    public interface IRenderPass
    {
        RenderStage Stage { get; }
        string Id { get; }
        string DisplayName { get; }
        PassBackendKind BackendKind { get; }
        bool IsEnabled { get; set; }

        /// <summary>
        /// True when this pass owns GPU/custom drawing and suppresses the corresponding
        /// vanilla Terraria DoDraw section. False for milestone 1 bridge descriptors.
        /// </summary>
        bool OverridesVanilla { get; }

        void OnAttach(GraphicsDevice device);
        void OnDetach();
        void Execute(ref RenderFrameContext context);
    }
}
