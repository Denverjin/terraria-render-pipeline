using System;
using System.Reflection;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;

namespace RenderPipeline.Tiles
{
    /// <summary>
    /// Fast cached accessor for Terraria's TextureAssets.Tile[type] textures without requiring a
    /// compile-time reference to Terraria's embedded ReLogic assembly. Resolves each tile type's
    /// underlying Texture2D once and serves subsequent lookups from a flat Texture2D[] array.
    /// </summary>
    internal static class TileTextureAccessor
    {
        private static readonly Texture2D[] Cache = new Texture2D[TileID.Count + 64];
        private static Array _tileAssetsArray;
        private static PropertyInfo _isLoadedProp;
        private static PropertyInfo _valueProp;
        private static bool _bound;

        private static bool EnsureBound()
        {
            if (_bound)
                return _tileAssetsArray != null && _valueProp != null;

            _bound = true;
            var field = typeof(TextureAssets).GetField("Tile", BindingFlags.Public | BindingFlags.Static);
            _tileAssetsArray = field?.GetValue(null) as Array;
            if (_tileAssetsArray == null || _tileAssetsArray.Length == 0)
                return false;

            Type elemType = _tileAssetsArray.GetType().GetElementType();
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

        public static Texture2D GetOrLoad(ushort type)
        {
            if (type < Cache.Length)
            {
                Texture2D cached = Cache[type];
                if (cached != null && !cached.IsDisposed)
                    return cached;
            }

            if (!EnsureBound() || type >= _tileAssetsArray.Length)
                return null;

            object asset = _tileAssetsArray.GetValue(type);
            if (asset == null)
                return null;

            if (_isLoadedProp != null && !(bool)_isLoadedProp.GetValue(asset, null))
                Main.instance?.LoadTiles(type);

            var tex = _valueProp.GetValue(asset, null) as Texture2D;
            if (tex != null && !tex.IsDisposed && type < Cache.Length)
                Cache[type] = tex;
            return tex;
        }
    }
}
