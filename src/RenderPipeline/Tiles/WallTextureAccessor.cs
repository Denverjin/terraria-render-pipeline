using System;
using System.Reflection;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;

namespace RenderPipeline.Tiles
{
    /// <summary>
    /// Fast cached accessor for Terraria's TextureAssets.Wall[type] textures without requiring a
    /// compile-time reference to Terraria's embedded ReLogic assembly. Resolves each wall type's
    /// underlying Texture2D once and serves subsequent lookups from a flat Texture2D[] array.
    /// </summary>
    internal static class WallTextureAccessor
    {
        private static readonly Texture2D[] Cache = new Texture2D[WallID.Count + 64];
        private static Array _wallAssetsArray;
        private static PropertyInfo _isLoadedProp;
        private static PropertyInfo _valueProp;
        private static bool _bound;

        private static bool EnsureBound()
        {
            if (_bound)
                return _wallAssetsArray != null && _valueProp != null;

            _bound = true;
            var field = typeof(TextureAssets).GetField("Wall", BindingFlags.Public | BindingFlags.Static);
            _wallAssetsArray = field?.GetValue(null) as Array;
            if (_wallAssetsArray == null || _wallAssetsArray.Length == 0)
                return false;

            Type elemType = _wallAssetsArray.GetType().GetElementType();
            if (elemType == null)
                return false;

            _isLoadedProp = elemType.GetProperty("IsLoaded", BindingFlags.Public | BindingFlags.Instance);
            _valueProp = elemType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
            return _valueProp != null;
        }

        public static void ClearCache()
        {
            Array.Clear(Cache, 0, Cache.Length);
        }

        public static Texture2D GetOrLoad(ushort wallType)
        {
            if (wallType < Cache.Length)
            {
                Texture2D cached = Cache[wallType];
                if (cached != null && !cached.IsDisposed)
                    return cached;
            }

            if (!EnsureBound() || wallType >= _wallAssetsArray.Length)
                return null;

            object asset = _wallAssetsArray.GetValue(wallType);
            if (asset == null)
                return null;

            if (_isLoadedProp != null && !(bool)_isLoadedProp.GetValue(asset, null))
                Main.instance?.LoadWall(wallType);

            var tex = _valueProp.GetValue(asset, null) as Texture2D;
            if (tex != null && !tex.IsDisposed && wallType < Cache.Length)
                Cache[wallType] = tex;
            return tex;
        }
    }
}
