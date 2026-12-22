using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;

namespace RenderPipeline.Tiles
{
    /// <summary>
    /// Resident GPU vertex/index mesh for a single 32x32 world-space background wall chunk.
    /// Each wall occupies a 32x32 pixel quad centered on its 16x16 tile cell (-8px offset),
    /// grouped into contiguous draw batches by wall type.
    /// </summary>
    public sealed class WallChunk : IDisposable
    {
        public const int Size = TileChunk.Size;
        public const int Shift = TileChunk.Shift;

        public readonly int ChunkX;
        public readonly int ChunkY;

        public bool IsDirty = true;
        public bool IsBuilt;
        public bool IsEmpty;
        public long LastUsedFrame;
        public int WallCount;

        public VertexBuffer VertexBuffer { get; private set; }
        public IndexBuffer IndexBuffer { get; private set; }
        public ChunkDrawBatch[] Batches { get; private set; } = Array.Empty<ChunkDrawBatch>();

        private readonly ulong[] _ownedBits = new ulong[Size * Size / 64];

        public WallChunk(int chunkX, int chunkY)
        {
            ChunkX = chunkX;
            ChunkY = chunkY;
        }

        public bool OwnsWall(int tileX, int tileY)
        {
            if (!IsBuilt || IsEmpty)
                return false;
            int lx = tileX - (ChunkX << Shift);
            int ly = tileY - (ChunkY << Shift);
            if ((uint)lx >= Size || (uint)ly >= Size)
                return false;
            int bit = (ly << Shift) | lx;
            return (_ownedBits[bit >> 6] & (1UL << (bit & 63))) != 0;
        }

        public void Rebuild(
            GraphicsDevice device,
            Dictionary<ushort, List<int>> scratchTypeBuckets,
            List<ChunkTileVertex> scratchVerts,
            List<short> scratchIndices,
            List<ChunkDrawBatch> scratchBatches)
        {
            DisposeGpuBuffers();
            Array.Clear(_ownedBits, 0, _ownedBits.Length);
            scratchTypeBuckets.Clear();
            scratchVerts.Clear();
            scratchIndices.Clear();
            scratchBatches.Clear();

            int startX = Math.Max(0, ChunkX << Shift);
            int startY = Math.Max(0, ChunkY << Shift);
            int endX = Math.Min(Main.maxTilesX, (ChunkX + 1) << Shift);
            int endY = Math.Min(Main.maxTilesY, (ChunkY + 1) << Shift);

            int count = 0;
            for (int y = startY; y < endY; y++)
            {
                int ly = y - (ChunkY << Shift);
                for (int x = startX; x < endX; x++)
                {
                    Tile tile = Main.tile[x, y];
                    if (!ChunkWallClassifier.IsWallEligible(tile))
                        continue;

                    if (ChunkWallClassifier.IsWallCompletelyOccluded(x, y))
                        continue;

                    ushort wallType = tile.wall;
                    Texture2D tex = WallTextureAccessor.GetOrLoad(wallType);
                    if (tex == null || tex.Width <= 0 || tex.Height <= 0)
                        continue;

                    int fx = tile.wallFrameX();
                    int fy = tile.wallFrameY();
                    if (fx + 32 > tex.Width || fy + 32 > tex.Height)
                        continue;

                    if (!scratchTypeBuckets.TryGetValue(wallType, out var list))
                    {
                        list = new List<int>(64);
                        scratchTypeBuckets[wallType] = list;
                    }

                    int lx = x - (ChunkX << Shift);
                    int localIndex = (ly << Shift) | lx;
                    list.Add(localIndex);
                    _ownedBits[localIndex >> 6] |= 1UL << (localIndex & 63);
                    count++;
                }
            }

            WallCount = count;
            if (count == 0)
            {
                IsEmpty = true;
                IsBuilt = true;
                IsDirty = false;
                Batches = Array.Empty<ChunkDrawBatch>();
                return;
            }

            int baseTileX = ChunkX << Shift;
            int baseTileY = ChunkY << Shift;

            foreach (var kvp in scratchTypeBuckets)
            {
                ushort wallType = kvp.Key;
                List<int> cells = kvp.Value;
                Texture2D tex = WallTextureAccessor.GetOrLoad(wallType);
                if (tex == null || tex.Width <= 0 || tex.Height <= 0)
                    continue;

                float invW = 1f / tex.Width;
                float invH = 1f / tex.Height;

                int startIndex = scratchIndices.Count;
                for (int i = 0; i < cells.Count; i++)
                {
                    int local = cells[i];
                    int lx = local & (Size - 1);
                    int ly = local >> Shift;
                    int tx = baseTileX + lx;
                    int ty = baseTileY + ly;

                    Tile tile = Main.tile[tx, ty];
                    int fx = tile.wallFrameX();
                    int fy = tile.wallFrameY();

                    float wx0 = tx * 16f - 8f;
                    float wy0 = ty * 16f - 8f;
                    float wx1 = wx0 + 32f;
                    float wy1 = wy0 + 32f;

                    float u0 = fx * invW;
                    float v0 = fy * invH;
                    float u1 = (fx + 32) * invW;
                    float v1 = (fy + 32) * invH;

                    // Light coordinates span (-0.5..+1.5) around the tile cell so the 32x32 wall
                    // quad center maps onto (tx + 0.5, ty + 0.5) in ChunkTile.fx.
                    short vBase = (short)scratchVerts.Count;
                    scratchVerts.Add(new ChunkTileVertex(new Vector2(wx0, wy0), new Vector2(u0, v0), new Vector2(tx - 0.5f, ty - 0.5f)));
                    scratchVerts.Add(new ChunkTileVertex(new Vector2(wx1, wy0), new Vector2(u1, v0), new Vector2(tx + 1.5f, ty - 0.5f)));
                    scratchVerts.Add(new ChunkTileVertex(new Vector2(wx0, wy1), new Vector2(u0, v1), new Vector2(tx - 0.5f, ty + 1.5f)));
                    scratchVerts.Add(new ChunkTileVertex(new Vector2(wx1, wy1), new Vector2(u1, v1), new Vector2(tx + 1.5f, ty + 1.5f)));

                    scratchIndices.Add(vBase);
                    scratchIndices.Add((short)(vBase + 1));
                    scratchIndices.Add((short)(vBase + 2));
                    scratchIndices.Add((short)(vBase + 2));
                    scratchIndices.Add((short)(vBase + 1));
                    scratchIndices.Add((short)(vBase + 3));
                }

                scratchBatches.Add(new ChunkDrawBatch
                {
                    TileType = wallType,
                    StartIndex = startIndex,
                    PrimitiveCount = cells.Count * 2
                });
            }

            VertexBuffer = new VertexBuffer(device, ChunkTileVertex.Declaration, scratchVerts.Count, BufferUsage.WriteOnly);
            VertexBuffer.SetData(scratchVerts.ToArray());

            IndexBuffer = new IndexBuffer(device, IndexElementSize.SixteenBits, scratchIndices.Count, BufferUsage.WriteOnly);
            IndexBuffer.SetData(scratchIndices.ToArray());

            Batches = scratchBatches.ToArray();
            IsEmpty = false;
            IsBuilt = true;
            IsDirty = false;
        }

        private void DisposeGpuBuffers()
        {
            VertexBuffer?.Dispose(); VertexBuffer = null;
            IndexBuffer?.Dispose(); IndexBuffer = null;
            Batches = Array.Empty<ChunkDrawBatch>();
        }

        public void Dispose()
        {
            DisposeGpuBuffers();
            IsBuilt = false;
            IsDirty = true;
            IsEmpty = false;
            WallCount = 0;
        }
    }
}
