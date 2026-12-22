namespace RenderPipeline.Pipeline
{
    /// <summary>
    /// Ordered stages of the Terraria 2D frame graph.
    /// Milestone 1 populates world stages with LegacyBridgePass descriptors while
    /// Milestones 2-5 replace them one by one with native GPU passes.
    /// </summary>
    public enum RenderStage
    {
        SkyBackground = 0,
        WorldLighting = 1,
        StaticWorldLayers = 2,
        DynamicEntities = 3,
        PostProcess = 4,
        WorldOverlays = 5,
        InterfaceAndCursor = 6,
        ProfilerHud = 7
    }

    public enum PassBackendKind
    {
        LegacyBridge = 0,
        GpuShader = 1,
        GpuInstanced = 2,
        NativeHud = 3
    }
}
