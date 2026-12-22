# Terraria Render Pipeline

面向原版 Steam Terraria（1.4.6.x，XNA 4.0 `HiDef`）的独立渲染管线模组，基于 `TerrariaModder` 插件体系构建。

本项目致力于在保持游戏 60 Hz 固定逻辑仿真、联机同步与原版机制完全不变的前提下，将显示渲染从逻辑循环中解耦，以**只读双缓冲快照**与**可插拔渲染通道（`IRenderPass`）**为核心架构，替代传统的实体字段原地篡改式高刷补丁。

## 核心能力

- **高精度帧率解耦**：脱离原版垂直同步锁定，提供 `VSync (Vanilla)`、`Capped`（`Stopwatch` 休眠与自旋混合限帧，30 至 1000 FPS）以及 `Uncapped` 三种模式；逻辑更新严格维持 60 Hz，同时在每显示帧实时计算插值系数 `Alpha`。
- **零分配双缓冲世界快照**：在每个 60 Hz 逻辑帧结束时，将玩家、NPC、弹幕、掉落物、血块和粒子的状态采集至扁平化值类型结构体数组（`Previous` 与 `Current` 双缓冲）。渲染层只读取快照而不修改游戏仿真字段，并内置槽位代数（`Generation`）追踪与 256 像素瞬移阈值，避免对象池复用或传送造成拖影。
- **GPU 实时光照引擎（XNA 4.0 `HiDef`）**：内置编译自 `shaders/LightPropagation.fx` 的 Shader Model 3.0 轴向可分离光照传播着色器（单轮水平与垂直各 12 格精确介质衰减传播，默认 3 轮覆盖 36 格并可扩展至 48 格）。采用 32 格高水位显存池、三缓冲上传与延迟回读环，以及静态地形光遮罩缓存，避免相机微移引发显存重分配与 D3D9 管线阻塞；优先使用 FP16 `HalfVector4` 精度并将显存光照纹理直接暴露给下游地形着色器。显卡处于 `Reach` 或手动关闭时自动无缝回退至四阶段 CPU 节流错峰引擎。
- **世界分块 GPU 实心地形网格**：内置编译自 `shaders/ChunkTile.fx` 的 Shader Model 3.0 地形着色器与 32×32 世界坐标分块网格缓存（`TileChunkCache`）。仅在地形发生挖掘、放置、锤击斜坡、喷漆、驱动器切换或联机区块同步时按脏块增量重建常驻顶点与索引缓冲，并在绘制阶段直接对显存光照纹理执行 4 点双线性采样。斜坡、半砖、喷漆涂层、动画与发光特殊方块自动保留给原版 `TileDrawing` 叠加绘制，保证画面兼容性。
- **CPU 回退光照节流与错峰**：通过精准 IL 重定向仅拦截 `Main.DoDraw` 中的常规每帧光照调用，完整保留 `renderNow` 强制双步光照。在 GPU 光照停用或不可用时，按固定速率调度四阶段 `LightingEngine` 并在逻辑帧上自动顺延一帧，将逻辑更新、光照阶段与 `RenderToTargets` 离屏层重绘错开至不同显示帧；对 `White`、`Retro`、`Trippy` 等旧版 `LegacyLighting` 模式则保留原有游标逻辑，不篡改 `Main.renderCount`。
- **可插拔渲染管线宿主**：内置按 `RenderStage` 排序的 `RenderPassHost`，支持对单个渲染阶段执行热替换并统计各通道的微秒级耗时。当前默认通过原版桥接通道运行，为后续按阶段接入原生 GPU 渲染通道提供统一边界。
- **输入与呈现隔离**：支持亚像素相机坐标、渲染帧高频鼠标采样、相机修改器节流、绘制期动画计数器门控，以及显卡设备重置后的离屏目标安全重建。
- **实时性能诊断 HUD**：默认按 `F8` 开关，实时展示图形配置文件（`HiDef` / `Reach`）、呈现间隔、显示 FPS、60 Hz 逻辑 TPS、平均帧时间、1% Low 帧时间、最近 240 帧帧时间分布图、分段微秒耗时、快照实体计数以及各渲染通道状态。

## 架构概览

```text
60 Hz 逻辑帧 (Main.DoUpdate)
   └─► WorldSnapshotRing（只读双缓冲结构体快照：Previous / Current）
          └─► RenderFrameContext（Alpha、相机坐标、GraphicsDevice、SpriteBatch、Profiler）
                 └─► RenderPassHost（按 RenderStage 排序的可插拔通道宿主）
                        ├─ SkyBackground      天空与视差背景
                        ├─ WorldLighting      世界光照（XNA HiDef GPU Ping-Pong 传播，支持 CPU 回退）
                        ├─ StaticWorldLayers  32×32 GPU 实心地形分块网格（直采显存光照）与特殊方块原版叠加
                        ├─ DynamicEntities    玩家、NPC、弹幕、物品与粒子
                        ├─ PostProcess        屏幕滤镜与后处理
                        ├─ InterfaceAndCursor 界面与高频鼠标光标
                        └─ ProfilerHud        实时性能诊断浮层
```

## 目录结构

| 路径 | 职责 |
| --- | --- |
| `src/RenderPipeline/Mod.cs` | `TerrariaModder` 入口、服务装配、配置热重载与模组生命周期管理 |
| `src/RenderPipeline/Config/` | `F6` 模组菜单配置定义（`RenderPipelineConfig`） |
| `src/RenderPipeline/Timing/` | 高精度帧时钟（`FrameClock`）与四阶段光照调度器（`LightingCadence`） |
| `src/RenderPipeline/Snapshot/` | 扁平化实体快照结构与双缓冲采集环（`WorldSnapshotRing`） |
| `src/RenderPipeline/Lighting/` | `LightingEngine` 反射桥接（`LightingEngineBridge`）与 XNA `HiDef` GPU 光照求解器（`GpuLightSolver`） |
| `src/RenderPipeline/Tiles/` | 32×32 世界分块网格（`TileChunk`）、保守方块分类器（`ChunkTileClassifier`）与 LRU 脏块缓存（`TileChunkCache`） |
| `src/RenderPipeline/Pipeline/` | `RenderStage`、`RenderFrameContext`、`IRenderPass`、`RenderPassHost`、`GpuLightingPass`、`ChunkTilePass` 及内置通道 |
| `shaders/` 与 `tools/ShaderCompiler/` | HLSL 着色器源码（`LightPropagation.fx`、`ChunkTile.fx`）与基于 Steam 原版 XNA 管线的离线 `.fxb` 编译器 |
| `src/RenderPipeline/Patches/` | 最小化 Harmony 引擎接入层（`EngineHooks`） |
| `src/RenderPipeline/Diagnostics/` | 零 GC 240 帧环形性能剖析器（`FrameProfiler`） |
| `tests/RenderPipeline.Verification/` | 单元测试与基于真实 `Terraria.exe` 的 Harmony IL 注入验证程序 |

## 构建与验证

### 环境要求

- Windows（已安装原版 Steam Terraria 1.4.6.x 与 XNA Framework 4.0）
- .NET 8 SDK（项目通过 `Directory.Build.props` 自动还原 `Microsoft.NETFramework.ReferenceAssemblies.net48`，无需额外安装 .NET Framework 4.8 Developer Pack）
- `TerrariaModder Core` 0.4.0 及以上版本的运行时程序集

### 准备本地编译引用

将以下二进制文件放入仓库根目录的 `refs/` 文件夹（该目录已在 `.gitignore` 中忽略，不会进入版本库）：

- `refs/TerrariaModder.Core.dll`（来自 `TerrariaModder/core/`）
- `refs/0Harmony.dll`（来自 `TerrariaModder/core/deps/`）
- `refs/Terraria.exe`（可选；若未放置，`Directory.Build.props` 会自动查找 Steam 默认安装目录 `C:\Program Files (x86)\Steam\steamapps\common\Terraria\Terraria.exe`）

### 编译成品包

```powershell
dotnet build src/RenderPipeline/RenderPipeline.csproj -c Release
```

构建产物会自动输出到 `dist/render-pipeline/`，其中包含可直接安装的 `RenderPipeline.dll`、`manifest.json` 与本说明文件。

### 运行自动化验证

```powershell
dotnet run --project tests/RenderPipeline.Verification/RenderPipeline.Verification.csproj -c Release
```

验证套件会依次校验 `manifest.json` 解析结果、`FrameClock` 与 `LightingCadence` 调度精度、`WorldSnapshotRing` 的槽位代数与瞬移保护、`RenderPassHost` 热替换行为，并直接加载本机 `Terraria.exe` 执行全部 Harmony 补丁的动态编译与卸载测试。

## 安装与使用

1. 在 Steam Terraria 目录中安装 `TerrariaModder Core`（0.4.4 或更高版本）。
2. 将构建生成的 `dist/render-pipeline/` 文件夹复制到 `<Terraria>\TerrariaModder\mods\render-pipeline\`。
3. 本模组在 `manifest.json` 中声明了与 `fps-unlocked` 互斥（`incompatible_with`），安装前请移除或禁用 `fps-unlocked`。
4. 通过 `TerrariaInjector.exe` 启动游戏（多人联机下标记为 `client-only`，仅影响本地客户端渲染）。

### 快捷键与配置项

- **`F6`**：打开 `TerrariaModder` 模组菜单调整配置，所有选项支持局内实时生效。
- **`F8`**：一键显示或隐藏性能诊断 HUD。

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `Enabled` | `true` | 启用或停用渲染管线（关闭后自动卸载补丁并恢复原版节奏） |
| `Frame Rate Mode` | `Capped` | 帧率模式：`VSync (Vanilla)`、`Capped`、`Uncapped` |
| `Max FPS (Capped)` | `144` | `Capped` 模式下的目标帧率上限（30 至 1000） |
| `Sub-Pixel Camera` | `true` | 解锁帧率时放开相机亚像素坐标，关闭则保持整数像素对齐 |
| `Responsive Mouse` | `true` | 窗口处于前台时在每个显示帧采样硬件鼠标坐标 |
| `GPU Lighting (HiDef)` | `true` | 启用基于 XNA 4.0 `HiDef` 着色器的 GPU 实时光照引擎 |
| `GPU Lighting Rate` | `60 Hz` | GPU 光照更新频率：`60 Hz`、`30 Hz`、`15 Hz` |
| `GPU Propagation Passes` | `3` | GPU 水平与垂直传播轮数（每轮传播 12 格；3 轮为 36 格，4 轮为 48 格） |
| `GPU Chunked Solid Tiles` | `true` | 启用 32×32 世界分块常驻 GPU 实心地形网格与实时显存光照采样 |
| `Chunk Rebuilds Per Frame` | `4` | 每显示帧允许增量重建的最大脏块数量（1 至 16） |
| `CPU Fallback Lighting Rate` | `15 Hz (Vanilla)` | GPU 光照停用或不可用时，CPU 四阶段 `Color` 光照每秒完整刷新次数 |
| `Capture World Snapshots` | `true` | 在每个 60 Hz 逻辑帧采集只读双缓冲世界快照 |
| `Show Profiler HUD` | `true` | 是否显示实时性能诊断 HUD |

## 后续演进方向

当前版本已完成基础管线、双缓冲快照、副作用隔离、XNA `HiDef` GPU 实时光照引擎、32×32 GPU 实心地形分块网格与诊断 HUD。后续计划基于现有的 `IRenderPass` 槽位继续扩展原生 GPU 渲染能力：

- **背景墙分块网格**：将背景墙（`wallTarget`）同样迁移至常驻 GPU 脏块网格并直采显存光照纹理，进一步削减 `RenderToTargets` CPU 开销。
- **GPU 顶点插值合批与桥接重放**：由显卡直接消费双缓冲快照完成高频实体与粒子插值，并通过命令流录制兼容复杂角色与模组自定义绘制。
- **现代像素画后处理**：按需扩展像素艺术缩放抗锯齿与轻量泛光效果。
