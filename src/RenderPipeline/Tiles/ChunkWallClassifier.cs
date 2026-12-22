using Terraria;
using Terraria.ID;

namespace RenderPipeline.Tiles
{
    /// <summary>
    /// Conservative classifier selecting standard static 32x32 background walls safe to batch
    /// into resident GPU chunk meshes. Painted, coated, animated, disco, echo, or shimmer walls
    /// stay on vanilla WallDrawing so nothing renders inaccurately.
    /// </summary>
    public static class ChunkWallClassifier
    {
        public static bool IsWallTypeEligible(ushort wall)
        {
            if (wall == 0 || wall >= WallID.Count)
                return false;

            if (Main.wallFrame[wall] != 0)
                return false;

            // Exclude special animated, disco, echo, glow-lerp, and shimmer walls.
            if (wall == 44 || wall == 242 || wall == 243 || wall == 318 ||
                (wall >= 341 && wall <= 347))
            {
                return false;
            }

            return true;
        }

        public static bool IsWallEligible(Tile tile)
        {
            if (tile == null)
                return false;

            ushort wall = tile.wall;
            if (!IsWallTypeEligible(wall))
                return false;

            if (tile.wallColor() != 0 || tile.fullbrightWall() || tile.invisibleWall())
                return false;

            if (tile.wallFrameX() < 0 || tile.wallFrameY() < 0)
                return false;

            return true;
        }

        /// <summary>
        /// Returns true when a 32x32 wall quad centered on (x, y) is guaranteed to be 100%
        /// hidden behind a 3x3 neighborhood of full opaque solid blocks.
        /// </summary>
        public static bool IsWallCompletelyOccluded(int x, int y)
        {
            if (x <= 0 || y <= 0 || x >= Main.maxTilesX - 1 || y >= Main.maxTilesY - 1)
                return false;

            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (!IsOpaqueFullSolidBlock(Main.tile[x + dx, y + dy]))
                        return false;
                }
            }
            return true;
        }

        private static bool IsOpaqueFullSolidBlock(Tile tile)
        {
            if (tile == null || !tile.active() || tile.inActive() || tile.halfBrick() || tile.slope() != 0 || tile.invisibleBlock())
                return false;

            ushort type = tile.type;
            if (type >= TileID.Count || type == 740)
                return false;

            if (!Main.tileSolid[type] || Main.tileSolidTop[type] || Main.tileFrameImportant[type])
                return false;

            if (TileID.Sets.DrawsWalls[type] || !Main.tileBlockLight[type])
                return false;

            return true;
        }
    }
}
