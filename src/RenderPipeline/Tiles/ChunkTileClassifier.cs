using Terraria;
using Terraria.ID;

namespace RenderPipeline.Tiles
{
    /// <summary>
    /// Conservative classifier selecting standard 16x16 solid terrain tiles safe to batch
    /// into resident GPU chunk meshes. Any tile with slopes, half-brick geometry, paint,
    /// coatings, animation frames, liquids, or special draw overlays stays on vanilla
    /// TileDrawing so nothing disappears or renders incorrectly.
    /// </summary>
    public static class ChunkTileClassifier
    {
        public static bool IsTypeEligible(ushort type)
        {
            if (type >= TileID.Count)
                return false;

            if (TileID.Sets.DrawTileInSolidLayer[type].HasValue && !TileID.Sets.DrawTileInSolidLayer[type].Value)
                return false;

            if (!Main.tileSolid[type] || Main.tileSolidTop[type] || Main.tileFrameImportant[type])
                return false;

            if (Main.tileFrame[type] != 0)
                return false;

            if (TileID.Sets.HasOutlines[type] || TileID.Sets.DrawsWalls[type])
                return false;

            // Exclude animated, disco, echo, glowmask, or custom-drawn solid types that rely on
            // specialized DrawSingleTile / GetTileDrawData logic.
            switch (type)
            {
                case TileID.Spikes:
                case TileID.WoodenSpikes:
                case TileID.ConveyorBeltLeft:
                case TileID.ConveyorBeltRight:
                case TileID.Bubble:
                case TileID.MagicalIceBlock:
                case TileID.TeamBlockRed:
                case TileID.TeamBlockGreen:
                case TileID.TeamBlockBlue:
                case TileID.TeamBlockYellow:
                case TileID.TeamBlockPink:
                case TileID.TeamBlockWhite:
                case TileID.ClosedDoor:
                case TileID.TallGateClosed:
                case TileID.TrapdoorClosed:
                case TileID.GrateClosed:
                case TileID.RainbowBrick:
                case TileID.EchoBlock:
                case TileID.Hellstone:
                case TileID.HellstoneBrick:
                case TileID.Meteorite:
                case TileID.MeteoriteBrick:
                case TileID.Demonite:
                case TileID.Crimtane:
                case TileID.Chlorophyte:
                case TileID.LunarOre:
                case TileID.LunarBrick:
                case TileID.SolarBrick:
                case TileID.VortexBrick:
                case TileID.NebulaBrick:
                case TileID.StardustBrick:
                case TileID.ShimmerBlock:
                case TileID.ShimmerBrick:
                    return false;
            }

            return true;
        }

        public static bool IsTileEligible(Tile tile, bool playerHasSpelunker, bool playerHasDangerSense)
        {
            if (tile == null || !tile.active())
                return false;

            ushort type = tile.type;
            if (!IsTypeEligible(type))
                return false;

            if (tile.slope() != 0 || tile.halfBrick() || tile.inActive())
                return false;

            if (tile.color() != 0 || tile.fullbrightBlock() || tile.invisibleBlock())
                return false;

            if (tile.liquid > 0)
                return false;

            if (tile.frameX < 0 || tile.frameY < 0)
                return false;

            if (playerHasSpelunker && Main.IsTileSpelunkable(type, tile.frameX, tile.frameY))
                return false;

            if (playerHasDangerSense && (type == TileID.CrispyHoneyBlock || type == TileID.Hellstone || type == TileID.HellstoneBrick || type == TileID.Meteorite))
                return false;

            return true;
        }
    }
}
