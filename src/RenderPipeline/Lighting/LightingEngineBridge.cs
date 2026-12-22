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
    /// Reuses vanilla tile light scanning, biome/buff decay parameters, per-frame dynamic lights,
    /// scene metrics, and minimap light export while allowing GpuLightSolver to replace the
    /// expensive CPU LightMap.Blur() propagation step.
    /// </summary>
    public sealed class LightingEngineBridge
    {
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

        public bool IsBound { get; private set; }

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

        public Rectangle GetAreaToLight()
        {
            return (Rectangle)_getAreaToLightMethod.Invoke(null, null);
        }

        /// <summary>
        /// Runs vanilla tile scanning, biome/buff decay parameter setup, and dynamic per-frame
        /// light injection into LightingEngine._workingLightMap without running CPU Blur().
        /// </summary>
        public bool PrepareWorkingLightInput(
            Rectangle screenTileArea,
            out LightMap workingMap,
            out Vector3[] workingColors,
            out LightMaskMode[] workingMask,
            out Rectangle processedArea)
        {
            workingMap = null;
            workingColors = null;
            workingMask = null;
            processedArea = Rectangle.Empty;

            if (!IsBound)
                return false;

            var engine = _newEngineField.GetValue(null);
            if (engine == null)
                return false;

            Main.render = true;
            _updateGlobalBrightnessMethod.Invoke(null, null);
            _processScanMethod.Invoke(engine, new object[] { screenTileArea });
            _updateLightDecayMethod.Invoke(engine, null);
            _applyPerFrameLightsMethod.Invoke(engine, null);

            workingMap = (LightMap)_workingLightMapField.GetValue(engine);
            processedArea = (Rectangle)_workingProcessedAreaField.GetValue(engine);
            if (workingMap == null || workingMap.Width <= 0 || workingMap.Height <= 0)
                return false;

            workingColors = (Vector3[])_lightMapColorsField.GetValue(workingMap);
            workingMask = (LightMaskMode[])_lightMapMaskField.GetValue(workingMap);
            return workingColors != null && workingMask != null;
        }

        /// <summary>
        /// Publishes solved GPU light values back into LightingEngine._activeLightMap so
        /// vanilla TileDrawing / entity draw calls and third-party mods read updated Lighting.GetColor().
        /// </summary>
        public bool CommitSolvedLightMap(Rectangle processedArea, Action<Vector3[], int, int> writeColumnMajorColors)
        {
            if (!IsBound || writeColumnMajorColors == null)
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

            writeColumnMajorColors(activeColors, width, height);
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
