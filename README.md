# Terraria Render Pipeline

Independent decoupled rendering layer for vanilla Steam Terraria (1.4.6.x, XNA 4.0 `HiDef`), packaged as a standalone `TerrariaModder` plugin (`id: render-pipeline`, `incompatible_with: ["fps-unlocked"]`).

## Architecture Overview

```
60 Hz Simulation (Main.DoUpdate)
   └─► WorldSnapshotRing (Double-buffered, zero-allocation struct snapshots: Prev / Curr)
          └─► RenderFrameContext (Alpha, Camera, GraphicsDevice, SpriteBatch, Profiler)
                 └─► RenderPassHost (Stage-ordered pluggable IRenderPass slots)
                        ├─ [0] SkyBackground      (Milestone 1: Legacy Bridge)
                        ├─ [1] WorldLighting      (Milestone 1: 4-Stage Cadence Bridge -> Milestone 2: GPU Ping-Pong Shader)
                        ├─ [2] StaticWorldLayers  (Milestone 1: Legacy Bridge -> Milestone 3: Chunked GPU Tile Mesh)
                        ├─ [3] DynamicEntities    (Milestone 1: Legacy Bridge -> Milestone 4: GPU Vertex-Interpolated Instancing)
                        ├─ [4] PostProcess        (Milestone 1: Legacy Bridge -> Milestone 5: Pixel-Art AA / Bloom)
                        ├─ [6] InterfaceAndCursor (High-rate mouse & UI isolation)
                        └─ [7] ProfilerHud        (Native HUD: FPS, TPS, 1% Low, 240-frame graph, pass timings)
```

## Milestone Roadmap

- **Milestone 1 (Implemented — Skeleton)**:
  - High-precision display pacing (`FrameClock`) decoupled from Terraria's fixed 60 Hz logic accumulator.
  - Zero-allocation dual-buffered snapshot ring (`WorldSnapshotRing`) with per-slot generation tracking and teleport guards, never mutating simulation fields.
  - Stage-ordered `RenderPassHost` with hot-swappable `IRenderPass` slots and microsecond per-pass telemetry.
  - Minimal `EngineHooks` Harmony boundary (VSync intercept, `SuppressDraw` unlock, four-stage Color lighting cadence transpiler, sub-pixel camera transpiler, draw-side animation gating, responsive mouse, render-target recovery).
  - Real-time `ProfilerHudPass` (`F8` toggle) showing display FPS, 60 Hz TPS, 1% low frame time, 240-frame histogram, active pass backends, and snapshot entity counts.
- **Milestone 2**: Replace `WorldLighting` slot with an XNA 4.0 `HiDef` GPU Ping-Pong lighting propagation shader.
- **Milestone 3**: Replace `StaticWorldLayers` slot with fixed-coordinate dirty-tracked GPU tile/wall chunk meshes.
- **Milestone 4**: Replace `DynamicEntities` slot with GPU vertex-interpolated instanced rendering for Dust/Gore/Items/Projectiles/NPCs plus an entity-bound command replay bridge for complex players/bosses/dyes.
- **Milestone 5**: Optional modern post-processing (Pixel-Art AA scaling, HDR Bloom, smooth liquid visuals).

## Standalone Build & Verification

Place local binary references (gitignored) into `refs/`:
- `refs/TerrariaModder.Core.dll` (from TerrariaModder Core 0.4.4+)
- `refs/0Harmony.dll` (from TerrariaModder Core `deps/`)
- `refs/Terraria.exe` (optional; falls back to Steam's default install directory automatically)

Build the ready-to-install mod folder (`dist/render-pipeline/`):
```powershell
dotnet build src/RenderPipeline/RenderPipeline.csproj -c Release
```

Run the built-in unit & real `Terraria.exe` Harmony JIT verification suite:
```powershell
dotnet run --project tests/RenderPipeline.Verification/RenderPipeline.Verification.csproj -c Release
```

## Deployment & Controls

1. Install TerrariaModder Core (`0.4.4+`) into your Steam Terraria folder.
2. Copy `dist/render-pipeline/` into `<Terraria>/TerrariaModder/mods/render-pipeline/` (remove or disable `fps-unlocked`).
3. Launch via `TerrariaInjector.exe`.
4. Press `F6` for Mod Menu settings and `F8` to toggle the real-time Render Pipeline Profiler HUD.
