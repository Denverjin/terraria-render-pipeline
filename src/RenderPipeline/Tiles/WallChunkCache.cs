using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework.Graphics;

namespace RenderPipeline.Tiles
{
    /// <summary>
    /// World-space 32x32 background wall chunk cache with dirty invalidation, per-frame
    /// rebuild budgeting, and LRU eviction.
    /// </summary>
    public sealed class WallChunkCache : IDisposable
    {
        public const int MaxCachedChunks = 160;
        public const int DefaultMaxRebuildsPerFrame = 4;

        private readonly Dictionary<long, WallChunk> _chunks = new Dictionary<long, WallChunk>(MaxCachedChunks);
        private readonly Dictionary<ushort, List<int>> _scratchBuckets = new Dictionary<ushort, List<int>>(32);
        private readonly List<ChunkTileVertex> _scratchVerts = new List<ChunkTileVertex>(WallChunk.Size * WallChunk.Size * 4);
        private readonly List<short> _scratchIndices = new List<short>(WallChunk.Size * WallChunk.Size * 6);
        private readonly List<ChunkDrawBatch> _scratchBatches = new List<ChunkDrawBatch>(32);
        private readonly List<WallChunk> _visibleChunks = new List<WallChunk>(48);

        private long _frameCounter;

        public int CachedChunkCount => _chunks.Count;
        public int LastVisibleChunkCount { get; private set; }
        public int LastRebuiltCount { get; private set; }
        public long TotalRebuilds { get; private set; }
        public IReadOnlyList<WallChunk> VisibleChunks => _visibleChunks;

        public bool IsWallOwnedByReadyChunk(int tileX, int tileY)
        {
            long key = TileChunkCache.PackKey(tileX >> WallChunk.Shift, tileY >> WallChunk.Shift);
            if (!_chunks.TryGetValue(key, out var chunk))
                return false;
            return chunk.OwnsWall(tileX, tileY);
        }

        public void MarkTileDirty(int tileX, int tileY, int radius = 1)
        {
            int minCx = (tileX - radius) >> WallChunk.Shift;
            int maxCx = (tileX + radius) >> WallChunk.Shift;
            int minCy = (tileY - radius) >> WallChunk.Shift;
            int maxCy = (tileY + radius) >> WallChunk.Shift;

            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    if (_chunks.TryGetValue(TileChunkCache.PackKey(cx, cy), out var chunk))
                        chunk.IsDirty = true;
                }
            }
        }

        public void MarkAreaDirty(int minTileX, int minTileY, int maxTileX, int maxTileY)
        {
            int minCx = minTileX >> WallChunk.Shift;
            int maxCx = maxTileX >> WallChunk.Shift;
            int minCy = minTileY >> WallChunk.Shift;
            int maxCy = maxTileY >> WallChunk.Shift;

            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    if (_chunks.TryGetValue(TileChunkCache.PackKey(cx, cy), out var chunk))
                        chunk.IsDirty = true;
                }
            }
        }

        public void Clear()
        {
            foreach (var chunk in _chunks.Values)
                chunk.Dispose();
            _chunks.Clear();
            _visibleChunks.Clear();
            LastVisibleChunkCount = 0;
            LastRebuiltCount = 0;
        }

        public bool PrepareVisibleChunks(
            GraphicsDevice device,
            int minTileX,
            int minTileY,
            int maxTileX,
            int maxTileY,
            int maxRebuildsPerFrame = DefaultMaxRebuildsPerFrame)
        {
            _frameCounter++;
            _visibleChunks.Clear();
            LastRebuiltCount = 0;

            int minCx = Math.Max(0, minTileX >> WallChunk.Shift);
            int maxCx = Math.Max(minCx, maxTileX >> WallChunk.Shift);
            int minCy = Math.Max(0, minTileY >> WallChunk.Shift);
            int maxCy = Math.Max(minCy, maxTileY >> WallChunk.Shift);

            int budget = Math.Max(1, maxRebuildsPerFrame);
            int rebuilt = 0;

            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    long key = TileChunkCache.PackKey(cx, cy);
                    if (!_chunks.TryGetValue(key, out var chunk))
                    {
                        chunk = new WallChunk(cx, cy);
                        _chunks[key] = chunk;
                    }

                    chunk.LastUsedFrame = _frameCounter;
                    if (chunk.IsDirty && rebuilt < budget && device != null && !device.IsDisposed)
                    {
                        chunk.Rebuild(
                            device,
                            _scratchBuckets,
                            _scratchVerts,
                            _scratchIndices,
                            _scratchBatches);
                        rebuilt++;
                        TotalRebuilds++;
                    }

                    if (chunk.IsBuilt && !chunk.IsEmpty && chunk.VertexBuffer != null && !chunk.VertexBuffer.IsDisposed)
                        _visibleChunks.Add(chunk);
                }
            }

            LastVisibleChunkCount = _visibleChunks.Count;
            LastRebuiltCount = rebuilt;

            if (_chunks.Count > MaxCachedChunks)
                EvictOldestChunks();

            return rebuilt > 0;
        }

        private void EvictOldestChunks()
        {
            int toRemove = _chunks.Count - MaxCachedChunks;
            while (toRemove > 0)
            {
                long oldestKey = 0;
                long oldestFrame = long.MaxValue;
                bool found = false;

                foreach (var kvp in _chunks)
                {
                    if (kvp.Value.LastUsedFrame < oldestFrame)
                    {
                        oldestFrame = kvp.Value.LastUsedFrame;
                        oldestKey = kvp.Key;
                        found = true;
                    }
                }

                if (!found) break;
                _chunks[oldestKey].Dispose();
                _chunks.Remove(oldestKey);
                toRemove--;
            }
        }

        public void Dispose()
        {
            Clear();
        }
    }
}
