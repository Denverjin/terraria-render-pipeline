using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Graphics.Light;
using TerrariaModder.Core.Logging;

namespace RenderPipeline.Lighting
{
    /// <summary>
    /// Isolates all reflection against Terraria's internal LightingEngine and LightMap.
    ///
    /// Splits static tile light scanning (~15 Hz or on camera margin exit) from dynamic
    /// per-frame light injection (60 Hz) so moving torches and projectiles update smoothly
    /// without paying full-screen TileLightScanner CPU cost on every logic tick.
    /// </summary>
    public sealed class LightingEngineBridge
    {
        // Vanilla ProcessScan inflates screenTileArea by AREA_PADDING (28 tiles).
        // Keeping a 20-tile safety margin allows up to 8 tiles of camera motion before
        // forcing an early static rescan while guaranteeing full propagation reach at edges.
        public const int StaticCacheSafetyPadding = 20;
        public const int DefaultStaticScanInterval = 4;

        private readonly ILogger _log;

        private FieldInfo _newEngineField;
        private FieldInfo _activeLightMapField;
        private FieldInfo _activeProcessedAreaField;
        private FieldInfo _workingLightMapField;
        private FieldInfo _workingProcessedAreaField;
        private MethodInfo _processScanMethod;
        private MethodInfo _updateLightDecayMethod;
        private MethodInfo _applyPerFrameLightsMethod;
        private MethodInfo _exportToMiniMapMethod;
        private MethodInfo _updateGlobalBrightnessMethod;
        private MethodInfo _getAreaToLightMethod;

        private FieldInfo _lightMapColorsField;
        private FieldInfo _lightMapMaskField;

        private Vector3[] _staticScanColors;
        private Rectangle _staticScanProcessedArea;
        private int _staticScanWidth;
        private int _staticScanHeight;
        private bool _staticScanValid;
        private int _solvesSinceFullScan;
        private uint _staticMaskVersion = 1;

        public bool IsBound { get; private set; }
        public long FullScanCount { get; private set; }
        public long CachedFastScanCount { get; private set; }

        public LightingEngineBridge(ILogger log = null)
        {
            _log = log;
        }

        public bool TryBind()
        {
            const BindingFlags PrivStatic = BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags PrivInst = BindingFlags.NonPublic | BindingFlags.Instance;

            Type lightingType = typeof(Terraria.Lighting);
            Type engineType = typeof(LightingEngine);
            Type mapType = typeof(LightMap);
            Type mainType = typeof(Main);

            _newEngineField = lightingType.GetField("NewEngine", PrivStatic);
            _updateGlobalBrightnessMethod = lightingType.GetMethod("UpdateGlobalBrightness", PrivStatic, null, Type.EmptyTypes, null);
            _getAreaToLightMethod = mainType.GetMethod("GetAreaToLight", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);

            _activeLightMapField = engineType.GetField("_activeLightMap", PrivInst);
            _activeProcessedAreaField = engineType.GetField("_activeProcessedArea", PrivInst);
            _workingLightMapField = engineType.GetField("_workingLightMap", PrivInst);
            _workingProcessedAreaField = engineType.GetField("_workingProcessedArea", PrivInst);

            _processScanMethod = engineType.GetMethod("ProcessScan", PrivInst, null, new[] { typeof(Rectangle) }, null);
            _updateLightDecayMethod = engineType.GetMethod("UpdateLightDecay", PrivInst, null, Type.EmptyTypes, null);
            _applyPerFrameLightsMethod = engineType.GetMethod("ApplyPerFrameLights", PrivInst, null, Type.EmptyTypes, null);
            _exportToMiniMapMethod = engineType.GetMethod("ExportToMiniMap", PrivInst, null, Type.EmptyTypes, null);

            _lightMapColorsField = mapType.GetField("_colors", PrivInst);
            _lightMapMaskField = mapType.GetField("_mask", PrivInst);

            IsBound = _newEngineField != null &&
                      _updateGlobalBrightnessMethod != null &&
                      _getAreaToLightMethod != null &&
                      _activeLightMapField != null &&
                      _activeProcessedAreaField != null &&
                      _workingLightMapField != null &&
                      _workingProcessedAreaField != null &&
                      _processScanMethod != null &&
                      _updateLightDecayMethod != null &&
                      _applyPerFrameLightsMethod != null &&
                      _exportToMiniMapMethod != null &&
                      _lightMapColorsField != null &&
                      _lightMapMaskField != null;

            if (!IsBound)
                _log?.Error("[LightingEngineBridge] Failed to bind one or more LightingEngine/LightMap members.");

            return IsBound;
        }

        public void InvalidateStaticScanCache()
        {
            _staticScanValid = false;
            _solvesSinceFullScan = DefaultStaticScanInterval;
            _staticMaskVersion++;
        }

        public static bool IsAreaWithinSafeBounds(Rectangle screenTileArea, Rectangle cachedProcessedArea)
        {
            if (cachedProcessedArea.Width <= StaticCacheSafetyPadding * 2 ||
                cachedProcessedArea.Height <= StaticCacheSafetyPadding * 2)
                return false;

            int safeLeft = cachedProcessedArea.Left + StaticCacheSafetyPadding;
            int safeTop = cachedProcessedArea.Top + StaticCacheSafetyPadding;
            int safeRight = cachedProcessedArea.Right - StaticCacheSafetyPadding;
            int safeBottom = cachedProcessedArea.Bottom - StaticCacheSafetyPadding;

            return screenTileArea.Left >= safeLeft &&
                   screenTileArea.Top >= safeTop &&
                   screenTileArea.Right <= safeRight &&
                   screenTileArea.Bottom <= safeBottom;
        }

        public Rectangle GetAreaToLight()
        {
            return (Rectangle)_getAreaToLightMethod.Invoke(null, null);
        }

        /// <summary>
        /// Prepares LightingEngine._workingLightMap for GPU propagation.
        /// Reuses the cached static tile scan when within camera safety bounds and within
        /// staticScanInterval solves, overlaying only 60 Hz dynamic per-frame lights.
        /// </summary>
        public bool PrepareWorkingLightInput(
            Rectangle screenTileArea,
            int staticScanInterval,
            out LightMap workingMap,
            out Vector3[] workingColors,
            out LightMaskMode[] workingMask,
            out Rectangle processedArea,
            out uint staticMaskVersion)
        {
            workingMap = null;
            workingColors = null;
            workingMask = null;
            processedArea = Rectangle.Empty;
            staticMaskVersion = _staticMaskVersion;

            if (!IsBound)
                return false;

            var engine = _newEngineField.GetValue(null);
            if (engine == null)
                return false;

            Main.render = true;
            _updateGlobalBrightnessMethod.Invoke(null, null);

            int interval = Math.Max(1, staticScanInterval);
            bool canReuseStatic = _staticScanValid &&
                                  _solvesSinceFullScan < interval &&
                                  IsAreaWithinSafeBounds(screenTileArea, _staticScanProcessedArea);

            if (canReuseStatic)
            {
                workingMap = (LightMap)_workingLightMapField.GetValue(engine);
                if (workingMap != null &&
                    workingMap.Width == _staticScanWidth &&
                    workingMap.Height == _staticScanHeight)
                {
                    workingColors = (Vector3[])_lightMapColorsField.GetValue(workingMap);
                    workingMask = (LightMaskMode[])_lightMapMaskField.GetValue(workingMap);
                    int elemCount = _staticScanWidth * _staticScanHeight;

                    if (workingColors != null && workingMask != null &&
                        workingColors.Length >= elemCount &&
                        _staticScanColors != null && _staticScanColors.Length >= elemCount)
                    {
                        // Restore clean static tile emission before overlaying fresh 60 Hz dynamic lights.
                        Array.Copy(_staticScanColors, workingColors, elemCount);
                        _workingProcessedAreaField.SetValue(engine, _staticScanProcessedArea);
                        _applyPerFrameLightsMethod.Invoke(engine, null);

                        processedArea = _staticScanProcessedArea;
                        staticMaskVersion = _staticMaskVersion;
                        _solvesSinceFullScan++;
                        CachedFastScanCount++;
                        return true;
                    }
                }
            }

            // Full static tile scan path
            _processScanMethod.Invoke(engine, new object[] { screenTileArea });
            _updateLightDecayMethod.Invoke(engine, null);

            workingMap = (LightMap)_workingLightMapField.GetValue(engine);
            processedArea = (Rectangle)_workingProcessedAreaField.GetValue(engine);
            if (workingMap == null || workingMap.Width <= 0 || workingMap.Height <= 0)
                return false;

            workingColors = (Vector3[])_lightMapColorsField.GetValue(workingMap);
            workingMask = (LightMaskMode[])_lightMapMaskField.GetValue(workingMap);
            if (workingColors == null || workingMask == null)
                return false;

            // Snapshot clean static emission BEFORE ApplyPerFrameLights mutates _colors.
            int count = workingMap.Width * workingMap.Height;
            if (_staticScanColors == null || _staticScanColors.Length < count)
                _staticScanColors = new Vector3[count];
            Array.Copy(workingColors, _staticScanColors, count);
            _staticScanProcessedArea = processedArea;
            _staticScanWidth = workingMap.Width;
            _staticScanHeight = workingMap.Height;
            _staticScanValid = true;
            _solvesSinceFullScan = 1;
            _staticMaskVersion++;
            staticMaskVersion = _staticMaskVersion;
            FullScanCount++;

            _applyPerFrameLightsMethod.Invoke(engine, null);
            return true;
        }

        /// <summary>
        /// Publishes solved GPU light values back into LightingEngine._activeLightMap using a
        /// zero-allocation direct transfer from GpuLightSolver.
        /// </summary>
        public bool CommitSolvedLightMap(Rectangle processedArea, GpuLightSolver solver)
        {
            if (!IsBound || solver == null)
                return false;

            var engine = _newEngineField.GetValue(null);
            if (engine == null)
                return false;

            var activeMap = (LightMap)_activeLightMapField.GetValue(engine);
            if (activeMap == null)
                return false;

            int width = processedArea.Width;
            int height = processedArea.Height;
            if (width <= 0 || height <= 0)
                return false;

            activeMap.SetSize(width, height);
            var activeColors = (Vector3[])_lightMapColorsField.GetValue(activeMap);
            if (activeColors == null || activeColors.Length < width * height)
                return false;

            solver.CopyReadbackToColumnMajor(activeColors, width, height);
            _activeProcessedAreaField.SetValue(engine, processedArea);
            return true;
        }

        public void RunSceneMetricsAux()
        {
            Main.UpdateSceneMetrics();
        }

        public void RunMinimapExportAux()
        {
            if (!IsBound)
                return;

            if (Main.mapDelay > 0)
            {
                Main.mapDelay--;
                return;
            }

            var engine = _newEngineField.GetValue(null);
            if (engine != null)
                _exportToMiniMapMethod.Invoke(engine, null);
        }
    }
}
