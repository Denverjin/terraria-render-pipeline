using System;
using Microsoft.Xna.Framework;
using Terraria;

namespace RenderPipeline.Snapshot
{
    /// <summary>
    /// Dual-buffered read-only snapshot ring captured once per 60 Hz logic tick.
    ///
    /// Unlike mutation-based interpolation mods, downstream render passes only read
    /// Previous and Current snapshots and never overwrite Terraria's simulation fields.
    /// Pool slot reuse and teleport jumps are detected via per-slot generation counters
    /// and a squared-distance threshold so renderers can snap cleanly without streaking.
    /// </summary>
    public sealed class WorldSnapshotRing
    {
        public const float TeleportThresholdSq = 256f * 256f;

        private WorldFrameSnapshot _previous;
        private WorldFrameSnapshot _current;
        private bool _hasValidPair;
        private uint _nextGeneration = 1;

        public WorldFrameSnapshot Previous => _previous;
        public WorldFrameSnapshot Current => _current;
        public bool HasValidPair => _hasValidPair;

        public WorldSnapshotRing(int maxPlayers, int maxNpcs, int maxProjectiles, int maxItems, int maxGore, int maxDust)
        {
            _previous = new WorldFrameSnapshot(maxPlayers, maxNpcs, maxProjectiles, maxItems, maxGore, maxDust);
            _current = new WorldFrameSnapshot(maxPlayers, maxNpcs, maxProjectiles, maxItems, maxGore, maxDust);
        }

        public static WorldSnapshotRing CreateForVanilla()
        {
            return new WorldSnapshotRing(
                Main.maxPlayers,
                Main.maxNPCs,
                Main.maxProjectiles,
                Main.maxItems,
                Main.maxGore,
                Main.maxDust);
        }

        public void Reset()
        {
            _previous.Clear();
            _current.Clear();
            _hasValidPair = false;
        }

        /// <summary>
        /// Capture a complete 60 Hz logic-tick snapshot directly from Terraria's arrays.
        /// Swaps Previous/Current buffers in O(1) with zero managed heap allocations.
        /// </summary>
        public void CaptureFromVanillaWorld()
        {
            bool hadPrevious = _current.Camera.Valid;
            if (hadPrevious)
            {
                var tmp = _previous;
                _previous = _current;
                _current = tmp;
            }

            var prev = _previous;
            var dst = _current;

            dst.LogicTickId = Main.GameUpdateCount;
            dst.GlobalTimeSeconds = Main.GlobalTimeWrappedHourly;
            dst.Camera = new CameraSample
            {
                ScreenPosition = Main.screenPosition,
                Zoom = Main.GameViewMatrix != null ? Main.GameViewMatrix.Zoom : Vector2.One,
                ScreenWidth = Main.screenWidth,
                ScreenHeight = Main.screenHeight,
                Valid = true
            };

            SnapshotCounts counts = default;
            counts.Players = CapturePlayers(prev.Players, dst.Players, hadPrevious);
            counts.Npcs = CaptureNpcs(prev.Npcs, dst.Npcs, hadPrevious);
            counts.Projectiles = CaptureProjectiles(prev.Projectiles, dst.Projectiles, hadPrevious);
            counts.Items = CaptureItems(prev.Items, dst.Items, hadPrevious);
            counts.Gore = CaptureGore(prev.Gore, dst.Gore, hadPrevious);
            counts.Dust = CaptureDust(prev.Dust, dst.Dust, hadPrevious);
            dst.Counts = counts;

            if (!hadPrevious)
            {
                CopySnapshot(dst, _previous);
                _hasValidPair = true;
            }
            else
            {
                _hasValidPair = true;
            }
        }

        public static bool CanInterpolate(in EntitySample prev, in EntitySample curr)
        {
            if (!prev.Active || !curr.Active || prev.Generation != curr.Generation)
                return false;
            return (curr.Position - prev.Position).LengthSquared() <= TeleportThresholdSq;
        }

        public static bool CanInterpolate(in PlayerSample prev, in PlayerSample curr)
        {
            if (!prev.Active || !curr.Active || prev.Generation != curr.Generation)
                return false;
            return (curr.Position - prev.Position).LengthSquared() <= TeleportThresholdSq;
        }

        public static Vector2 LerpPosition(in EntitySample prev, in EntitySample curr, float alpha)
        {
            return CanInterpolate(in prev, in curr)
                ? Vector2.Lerp(prev.Position, curr.Position, alpha)
                : curr.Position;
        }

        public static float LerpAngle(float from, float to, float alpha)
        {
            const float TwoPi = 6.28318530718f;
            float diff = (to - from) % TwoPi;
            if (diff > Math.PI) diff -= TwoPi;
            if (diff < -Math.PI) diff += TwoPi;
            return from + diff * alpha;
        }

        private int CapturePlayers(PlayerSample[] prev, PlayerSample[] dst, bool hadPrevious)
        {
            var src = Main.player;
            if (src == null) return 0;

            int count = Math.Min(src.Length, dst.Length);
            int active = 0;
            for (int i = 0; i < count; i++)
            {
                var p = src[i];
                if (p == null || !p.active)
                {
                    dst[i].Active = false;
                    dst[i].Generation = 0;
                    continue;
                }

                uint gen = (hadPrevious && prev[i].Active) ? prev[i].Generation : _nextGeneration++;
                dst[i] = new PlayerSample
                {
                    Position = p.position,
                    Velocity = p.velocity,
                    ItemLocation = p.itemLocation,
                    GfxOffY = p.gfxOffY,
                    HeadRotation = p.headRotation,
                    BodyRotation = p.bodyRotation,
                    LegRotation = p.legRotation,
                    ItemRotation = p.itemRotation,
                    ItemAnimation = p.itemAnimation,
                    Direction = p.direction,
                    GravDir = p.gravDir,
                    Generation = gen,
                    Active = true
                };
                active++;
            }
            return active;
        }

        private int CaptureNpcs(EntitySample[] prev, EntitySample[] dst, bool hadPrevious)
        {
            var src = Main.npc;
            if (src == null) return 0;

            int count = Math.Min(src.Length, dst.Length);
            int active = 0;
            for (int i = 0; i < count; i++)
            {
                var n = src[i];
                if (n == null || !n.active)
                {
                    dst[i].Active = false;
                    dst[i].Generation = 0;
                    continue;
                }

                uint gen = (hadPrevious && prev[i].Active && prev[i].Type == n.type)
                    ? prev[i].Generation
                    : _nextGeneration++;

                dst[i] = new EntitySample
                {
                    Position = n.position,
                    Velocity = n.velocity,
                    Rotation = n.rotation,
                    GfxOffY = n.gfxOffY,
                    Scale = n.scale,
                    Type = n.type,
                    Direction = n.direction,
                    Generation = gen,
                    Active = true
                };
                active++;
            }
            return active;
        }

        private int CaptureProjectiles(EntitySample[] prev, EntitySample[] dst, bool hadPrevious)
        {
            var src = Main.projectile;
            if (src == null) return 0;

            int count = Math.Min(src.Length, dst.Length);
            int active = 0;
            for (int i = 0; i < count; i++)
            {
                var pr = src[i];
                if (pr == null || !pr.active)
                {
                    dst[i].Active = false;
                    dst[i].Generation = 0;
                    continue;
                }

                uint gen = (hadPrevious && prev[i].Active && prev[i].Type == pr.type)
                    ? prev[i].Generation
                    : _nextGeneration++;

                dst[i] = new EntitySample
                {
                    Position = pr.position,
                    Velocity = pr.velocity,
                    Rotation = pr.rotation,
                    GfxOffY = pr.gfxOffY,
                    Scale = pr.scale,
                    Type = pr.type,
                    Direction = pr.direction,
                    Generation = gen,
                    Active = true
                };
                active++;
            }
            return active;
        }

        private int CaptureItems(EntitySample[] prev, EntitySample[] dst, bool hadPrevious)
        {
            var src = Main.item;
            if (src == null) return 0;

            int count = Math.Min(src.Length, dst.Length);
            int active = 0;
            for (int i = 0; i < count; i++)
            {
                var it = src[i];
                if (it == null || !it.active)
                {
                    dst[i].Active = false;
                    dst[i].Generation = 0;
                    continue;
                }

                uint gen = (hadPrevious && prev[i].Active && prev[i].Type == it.type)
                    ? prev[i].Generation
                    : _nextGeneration++;

                dst[i] = new EntitySample
                {
                    Position = it.position,
                    Velocity = it.velocity,
                    Rotation = 0f,
                    GfxOffY = 0f,
                    Scale = 1f,
                    Type = it.type,
                    Direction = it.direction,
                    Generation = gen,
                    Active = true
                };
                active++;
            }
            return active;
        }

        private int CaptureGore(EntitySample[] prev, EntitySample[] dst, bool hadPrevious)
        {
            var src = Main.gore;
            if (src == null) return 0;

            int count = Math.Min(src.Length, dst.Length);
            int active = 0;
            for (int i = 0; i < count; i++)
            {
                var g = src[i];
                if (g == null || !g.active)
                {
                    dst[i].Active = false;
                    dst[i].Generation = 0;
                    continue;
                }

                uint gen = (hadPrevious && prev[i].Active && prev[i].Type == g.type)
                    ? prev[i].Generation
                    : _nextGeneration++;

                dst[i] = new EntitySample
                {
                    Position = g.position,
                    Velocity = g.velocity,
                    Rotation = g.rotation,
                    GfxOffY = 0f,
                    Scale = g.scale,
                    Type = g.type,
                    Direction = 1,
                    Generation = gen,
                    Active = true
                };
                active++;
            }
            return active;
        }

        private int CaptureDust(EntitySample[] prev, EntitySample[] dst, bool hadPrevious)
        {
            var src = Main.dust;
            if (src == null) return 0;

            int count = Math.Min(src.Length, dst.Length);
            int active = 0;
            for (int i = 0; i < count; i++)
            {
                var d = src[i];
                if (d == null || !d.active)
                {
                    dst[i].Active = false;
                    dst[i].Generation = 0;
                    continue;
                }

                uint gen = (hadPrevious && prev[i].Active && prev[i].Type == d.type)
                    ? prev[i].Generation
                    : _nextGeneration++;

                dst[i] = new EntitySample
                {
                    Position = d.position,
                    Velocity = d.velocity,
                    Rotation = d.rotation,
                    GfxOffY = 0f,
                    Scale = d.scale,
                    Type = d.type,
                    Direction = 1,
                    Generation = gen,
                    Active = true
                };
                active++;
            }
            return active;
        }

        private static void CopySnapshot(WorldFrameSnapshot src, WorldFrameSnapshot dst)
        {
            dst.LogicTickId = src.LogicTickId;
            dst.GlobalTimeSeconds = src.GlobalTimeSeconds;
            dst.Camera = src.Camera;
            dst.Counts = src.Counts;
            Array.Copy(src.Players, dst.Players, src.Players.Length);
            Array.Copy(src.Npcs, dst.Npcs, src.Npcs.Length);
            Array.Copy(src.Projectiles, dst.Projectiles, src.Projectiles.Length);
            Array.Copy(src.Items, dst.Items, src.Items.Length);
            Array.Copy(src.Gore, dst.Gore, src.Gore.Length);
            Array.Copy(src.Dust, dst.Dust, src.Dust.Length);
        }
    }
}
