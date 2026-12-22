using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework.Graphics;

namespace RenderPipeline.Tiles
{
    /// <summary>
    /// World-space 32x32 chunk cache with dirty invalidation, per-frame rebuild budgeting,
    /// and LRU eviction. Tracks which exact tiles belong to ready GPU chunks so vanilla
    /// TileDrawing skips only ready tiles and seamlessly covers chunks still building.
    /// </summary>
    public sealed class TileChunkCache : IDisposable
    {
        public const int MaxCachedChunks = 160;
        public const int DefaultMaxRebuildsPerFrame = 4;

        private readonly Dictionary<long, TileChunk> _chunks = new Dictionary<long, TileChunk>(MaxCachedChunks);
        private readonly Dictionary<ushort, List<int>> _scratchBuckets = new Dictionary<ushort, List<int>>(32);
        private readonly List<ChunkTileVertex> _scratchVerts = new List<ChunkTileVertex>(TileChunk.Size * TileChunk.Size * 4);
        private readonly List<short> _scratchIndices = new List<short>(TileChunk.Size * TileChunk.Size * 6);
        private readonly List<ChunkDrawBatch> _scratchBatches = new List<ChunkDrawBatch>(32);
        private readonly List<TileChunk> _visibleChunks = new List<TileChunk>(48);

        private bool _lastSpelunkerState;
        private bool _lastDangerSenseState;
        private long _frameCounter;

        public int CachedChunkCount => _chunks.Count;
        public int LastVisibleChunkCount { get; private set; }
        public int LastRebuiltCount { get; private set; }
        public long TotalRebuilds { get; private set; }
        public IReadOnlyList<TileChunk> VisibleChunks => _visibleChunks;

        public static long PackKey(int chunkX, int chunkY)
        {
            return ((long)chunkX << 32) | (uint)chunkY;
        }

        public static void TileToChunk(int tileX, int tileY, out int chunkX, out int chunkY)
        {
            chunkX = tileX >> TileChunk.Shift;
            chunkY = tileY >> TileChunk.Shift;
        }

        public bool IsTileOwnedByReadyChunk(int tileX, int tileY)
        {
            long key = PackKey(tileX >> TileChunk.Shift, tileY >> TileChunk.Shift);
            if (!_chunks.TryGetValue(key, out var chunk))
                return false;
            return chunk.OwnsTile(tileX, tileY);
        }

        public void MarkTileDirty(int tileX, int tileY, int radius = 1)
        {
            int minCx = (tileX - radius) >> TileChunk.Shift;
            int maxCx = (tileX + radius) >> TileChunk.Shift;
            int minCy = (tileY - radius) >> TileChunk.Shift;
            int maxCy = (tileY + radius) >> TileChunk.Shift;

            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    if (_chunks.TryGetValue(PackKey(cx, cy), out var chunk))
                        chunk.IsDirty = true;
                }
            }
        }

        public void MarkAreaDirty(int minTileX, int minTileY, int maxTileX, int maxTileY)
        {
            int minCx = minTileX >> TileChunk.Shift;
            int maxCx = maxTileX >> TileChunk.Shift;
            int minCy = minTileY >> TileChunk.Shift;
            int maxCy = maxTileY >> TileChunk.Shift;

            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    if (_chunks.TryGetValue(PackKey(cx, cy), out var chunk))
                        chunk.IsDirty = true;
                }
            }
        }

        public void InvalidateAll()
        {
            foreach (var chunk in _chunks.Values)
                chunk.IsDirty = true;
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

        /// <summary>
        /// Gathers visible chunks for the current tile viewport, rebuilds up to maxRebuildsPerFrame
        /// dirty chunks, and evicts oldest offscreen chunks if cache capacity is exceeded.
        /// Returns true if any chunk was rebuilt this frame (signaling vanilla tileTarget to refresh).
        /// </summary>
        public bool PrepareVisibleChunks(
            GraphicsDevice device,
            int minTileX,
            int minTileY,
            int maxTileX,
            int maxTileY,
            bool playerHasSpelunker,
            bool playerHasDangerSense,
            int maxRebuildsPerFrame = DefaultMaxRebuildsPerFrame)
        {
            _frameCounter++;
            _visibleChunks.Clear();
            LastRebuiltCount = 0;

            // Potion toggle changes tile eligibility (ores/hazards); trigger smooth lazy rebuild.
            if (playerHasSpelunker != _lastSpelunkerState || playerHasDangerSense != _lastDangerSenseState)
            {
                _lastSpelunkerState = playerHasSpelunker;
                _lastDangerSenseState = playerHasDangerSense;
                InvalidateAll();
            }

            int minCx = Math.Max(0, minTileX >> TileChunk.Shift);
            int maxCx = Math.Max(minCx, maxTileX >> TileChunk.Shift);
            int minCy = Math.Max(0, minTileY >> TileChunk.Shift);
            int maxCy = Math.Max(minCy, maxTileY >> TileChunk.Shift);

            int budget = Math.Max(1, maxRebuildsPerFrame);
            int rebuilt = 0;

            for (int cy = minCy; cy <= maxCy; cy++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    long key = PackKey(cx, cy);
                    if (!_chunks.TryGetValue(key, out var chunk))
                    {
                        chunk = new TileChunk(cx, cy);
                        _chunks[key] = chunk;
                    }

                    chunk.LastUsedFrame = _frameCounter;
                    if (chunk.IsDirty && rebuilt < budget && device != null && !device.IsDisposed)
                    {
                        chunk.Rebuild(
                            device,
                            playerHasSpelunker,
                            playerHasDangerSense,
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
