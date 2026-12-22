using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;

namespace RenderPipeline.Tiles
{
    public struct ChunkDrawBatch
    {
        public ushort TileType;
        public int StartIndex;
        public int PrimitiveCount;
    }

    /// <summary>
    /// Resident GPU vertex/index mesh for a single 32x32 world-space tile chunk.
    /// Holds one VertexBuffer and one IndexBuffer grouped into contiguous runs by TileType.
    /// </summary>
    public sealed class TileChunk : IDisposable
    {
        public const int Size = 32;
        public const int Shift = 5;

        public readonly int ChunkX;
        public readonly int ChunkY;

        public bool IsDirty = true;
        public bool IsBuilt;
        public bool IsEmpty;
        public long LastUsedFrame;
        public int TileCount;

        public VertexBuffer VertexBuffer { get; private set; }
        public IndexBuffer IndexBuffer { get; private set; }
        public ChunkDrawBatch[] Batches { get; private set; } = Array.Empty<ChunkDrawBatch>();

        // Bitmask of which tiles in this 32x32 chunk were baked into the GPU mesh.
        // Used by TileDrawing.DrawSingleTile prefix for O(1) ownership checks so vanilla
        // skips only the exact tiles currently present in this chunk's GPU mesh.
        private readonly ulong[] _ownedBits = new ulong[Size * Size / 64]; // 16 ulongs = 1024 bits

        public TileChunk(int chunkX, int chunkY)
        {
            ChunkX = chunkX;
            ChunkY = chunkY;
        }

        public bool OwnsTile(int tileX, int tileY)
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
            bool playerHasSpelunker,
            bool playerHasDangerSense,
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
                    if (!ChunkTileClassifier.IsTileEligible(tile, playerHasSpelunker, playerHasDangerSense))
                        continue;

                    ushort type = tile.type;
                    Texture2D tex = TileTextureAccessor.GetOrLoad(type);
                    if (tex == null || tex.Width <= 0 || tex.Height <= 0)
                        continue;

                    if (tile.frameX + 16 > tex.Width || tile.frameY + 16 > tex.Height)
                        continue;

                    if (!scratchTypeBuckets.TryGetValue(type, out var list))
                    {
                        list = new List<int>(64);
                        scratchTypeBuckets[type] = list;
                    }
                    int lx = x - (ChunkX << Shift);
                    int localIndex = (ly << Shift) | lx;
                    list.Add(localIndex);
                    _ownedBits[localIndex >> 6] |= 1UL << (localIndex & 63);
                    count++;
                }
            }

            TileCount = count;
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
                ushort type = kvp.Key;
                List<int> tiles = kvp.Value;
                Texture2D tex = TileTextureAccessor.GetOrLoad(type);
                if (tex == null || tex.Width <= 0 || tex.Height <= 0)
                    continue;
                float invW = 1f / tex.Width;
                float invH = 1f / tex.Height;

                int startIndex = scratchIndices.Count;
                for (int i = 0; i < tiles.Count; i++)
                {
                    int local = tiles[i];
                    int lx = local & (Size - 1);
                    int ly = local >> Shift;
                    int tx = baseTileX + lx;
                    int ty = baseTileY + ly;

                    Tile tile = Main.tile[tx, ty];
                    float wx0 = tx * 16f;
                    float wy0 = ty * 16f;
                    float wx1 = wx0 + 16f;
                    float wy1 = wy0 + 16f;

                    float u0 = tile.frameX * invW;
                    float v0 = tile.frameY * invH;
                    float u1 = (tile.frameX + 16) * invW;
                    float v1 = (tile.frameY + 16) * invH;

                    short vBase = (short)scratchVerts.Count;
                    scratchVerts.Add(new ChunkTileVertex(new Vector2(wx0, wy0), new Vector2(u0, v0), new Vector2(tx, ty)));
                    scratchVerts.Add(new ChunkTileVertex(new Vector2(wx1, wy0), new Vector2(u1, v0), new Vector2(tx + 1, ty)));
                    scratchVerts.Add(new ChunkTileVertex(new Vector2(wx0, wy1), new Vector2(u0, v1), new Vector2(tx, ty + 1)));
                    scratchVerts.Add(new ChunkTileVertex(new Vector2(wx1, wy1), new Vector2(u1, v1), new Vector2(tx + 1, ty + 1)));

                    scratchIndices.Add(vBase);
                    scratchIndices.Add((short)(vBase + 1));
                    scratchIndices.Add((short)(vBase + 2));
                    scratchIndices.Add((short)(vBase + 2));
                    scratchIndices.Add((short)(vBase + 1));
                    scratchIndices.Add((short)(vBase + 3));
                }

                scratchBatches.Add(new ChunkDrawBatch
                {
                    TileType = type,
                    StartIndex = startIndex,
                    PrimitiveCount = tiles.Count * 2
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
            TileCount = 0;
        }
    }
}
