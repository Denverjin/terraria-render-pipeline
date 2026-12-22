using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace RenderPipeline.Tiles
{
    /// <summary>
    /// Compact 24-byte vertex layout for ChunkTile.fx (POSITION0 + TEXCOORD0 + TEXCOORD1).
    /// Carries world pixel coordinates, normalized tile-sheet UVs, and world tile-grid
    /// coordinates for live GPU light texture sampling.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct ChunkTileVertex : IVertexType
    {
        public Vector2 WorldPos;
        public Vector2 TileUV;
        public Vector2 LightCoord;

        public static readonly VertexDeclaration Declaration = new VertexDeclaration(
            new VertexElement(0, VertexElementFormat.Vector2, VertexElementUsage.Position, 0),
            new VertexElement(8, VertexElementFormat.Vector2, VertexElementUsage.TextureCoordinate, 0),
            new VertexElement(16, VertexElementFormat.Vector2, VertexElementUsage.TextureCoordinate, 1));

        VertexDeclaration IVertexType.VertexDeclaration => Declaration;

        public ChunkTileVertex(Vector2 worldPos, Vector2 tileUV, Vector2 lightCoord)
        {
            WorldPos = worldPos;
            TileUV = tileUV;
            LightCoord = lightCoord;
        }
    }
}
