using System;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using RenderPipeline.Diagnostics;
using RenderPipeline.Snapshot;
using Terraria;

namespace RenderPipeline.Pipeline.Passes
{
    /// <summary>
    /// Milestone 4 snapshot-driven high-refresh entity interpolation pass.
    ///
    /// Consumes the read-only dual-buffered 60 Hz WorldSnapshotRing (Previous / Current) using
    /// the display frame's Alpha factor to apply smooth render-only positions and rotations
    /// across players, NPCs, projectiles, items, gore, and dust for the duration of Main.DoDraw.
    ///
    /// Safety invariant: every modified slot's original simulation fields are recorded into
    /// pre-allocated zero-GC structs and unconditionally restored in Main.DoDraw_Finalizer
    /// (even if an exception occurs), guaranteeing 60 Hz simulation and multiplayer determinism
    /// remain completely untouched.
    /// </summary>
    public sealed class EntityInterpolationPass : IRenderPass
    {
        private struct SavedPlayer
        {
            public int Index;
            public Vector2 Position;
            public Vector2 ItemLocation;
            public float GfxOffY;
            public float HeadRotation;
            public float BodyRotation;
            public float LegRotation;
            public float ItemRotation;
        }

        private struct SavedEntity
        {
            public int Index;
            public Vector2 Position;
            public float Rotation;
            public float GfxOffY;
        }

        private struct SavedSimple
        {
            public int Index;
            public Vector2 Position;
        }

        private struct SavedRotPos
        {
            public int Index;
            public Vector2 Position;
            public float Rotation;
        }

        private SavedPlayer[] _savedPlayers = Array.Empty<SavedPlayer>();
        private SavedEntity[] _savedNpcs = Array.Empty<SavedEntity>();
        private SavedEntity[] _savedProjectiles = Array.Empty<SavedEntity>();
        private SavedSimple[] _savedItems = Array.Empty<SavedSimple>();
        private SavedRotPos[] _savedGore = Array.Empty<SavedRotPos>();
        private SavedRotPos[] _savedDust = Array.Empty<SavedRotPos>();

        private int _savedPlayerCount;
        private int _savedNpcCount;
        private int _savedProjectileCount;
        private int _savedItemCount;
        private int _savedGoreCount;
        private int _savedDustCount;
        private bool _scopeActive;

        public RenderStage Stage => RenderStage.DynamicEntities;
        public string Id => "entity-interpolation";
        public string DisplayName => IsEnabled
            ? $"Entity Interp ({LastInterpolatedCount} ents)"
            : "Entities & Particles (Legacy Bridge)";
        public PassBackendKind BackendKind => IsEnabled ? PassBackendKind.SnapshotInterpolated : PassBackendKind.LegacyBridge;
        public bool IsEnabled { get; set; } = true;
        public bool OverridesVanilla => IsEnabled;

        public int LastInterpolatedCount { get; private set; }
        public double LastApplyUs { get; private set; }
        public bool IsScopeActive => _scopeActive;

        public void Configure(bool enabled)
        {
            if (!enabled && _scopeActive)
                EndDrawScope();
            IsEnabled = enabled;
        }

        public void OnAttach(GraphicsDevice device) { }

        public void OnDetach()
        {
            EndDrawScope();
            LastInterpolatedCount = 0;
        }

        public void ResetWorldState()
        {
            EndDrawScope();
            LastInterpolatedCount = 0;
        }

        public void Execute(ref RenderFrameContext context)
        {
            // Render-scope application happens immediately before Main.DoDraw executes via
            // BeginDrawScope / EndDrawScope so camera tracking and all entity draw layers see
            // consistent interpolated transforms and restore atomically in DoDraw_Finalizer.
        }

        public void BeginDrawScope(ref RenderFrameContext context)
        {
            if (_scopeActive)
                EndDrawScope();

            LastInterpolatedCount = 0;

            if (!IsEnabled || Main.gameMenu || Main.gamePaused || Main.dedServ)
                return;

            var ring = context.Snapshots;
            if (!context.UnlockedTimingActive || ring == null || !ring.HasValidPair)
                return;

            // Only interpolate when snapshots were captured for the current logic tick.
            if (ring.Current.LogicTickId != Main.GameUpdateCount)
                return;

            BeginDrawScopeCore(
                ring,
                context.Alpha,
                context.Profiler,
                Main.player,
                Main.npc,
                Main.projectile,
                Main.item,
                Main.gore,
                Main.dust);
        }

        public void BeginDrawScopeCore(
            WorldSnapshotRing ring,
            float alpha,
            FrameProfiler profiler,
            Player[] players,
            NPC[] npcs,
            Projectile[] projectiles,
            WorldItem[] items,
            Gore[] gores,
            Dust[] dusts)
        {
            if (_scopeActive)
                EndDrawScopeCore(players, npcs, projectiles, items, gores, dusts);

            LastInterpolatedCount = 0;
            if (!IsEnabled || ring == null || !ring.HasValidPair)
                return;

            float clampedAlpha = MathHelper.Clamp(alpha, 0f, 1f);
            if (clampedAlpha >= 0.995f)
                return;

            long t0 = Stopwatch.GetTimestamp();
            EnsureBuffers(ring.Current);

            _savedPlayerCount = 0;
            _savedNpcCount = 0;
            _savedProjectileCount = 0;
            _savedItemCount = 0;
            _savedGoreCount = 0;
            _savedDustCount = 0;

            var prev = ring.Previous;
            var curr = ring.Current;

            ApplyPlayers(players, prev.Players, curr.Players, clampedAlpha);
            ApplyNpcs(npcs, prev.Npcs, curr.Npcs, clampedAlpha);
            ApplyProjectiles(projectiles, prev.Projectiles, curr.Projectiles, clampedAlpha);
            ApplyItems(items, prev.Items, curr.Items, clampedAlpha);
            ApplyGore(gores, prev.Gore, curr.Gore, clampedAlpha);
            ApplyDust(dusts, prev.Dust, curr.Dust, clampedAlpha);

            int total = _savedPlayerCount + _savedNpcCount + _savedProjectileCount +
                        _savedItemCount + _savedGoreCount + _savedDustCount;
            _scopeActive = total > 0;
            LastInterpolatedCount = total;

            double us = (Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency;
            LastApplyUs = us;
            profiler?.RecordSectionMicroseconds(ProfileSection.EntityInterpolation, us);
        }

        public void EndDrawScope()
        {
            if (!_scopeActive)
                return;
            EndDrawScopeCore(Main.player, Main.npc, Main.projectile, Main.item, Main.gore, Main.dust);
        }

        public void EndDrawScopeCore(
            Player[] players,
            NPC[] npcs,
            Projectile[] projs,
            WorldItem[] items,
            Gore[] gores,
            Dust[] dusts)
        {
            if (!_scopeActive)
                return;

            try
            {
                if (players != null)
                {
                    for (int i = 0; i < _savedPlayerCount; i++)
                    {
                        ref readonly var s = ref _savedPlayers[i];
                        var p = players[s.Index];
                        if (p == null) continue;
                        p.position = s.Position;
                        p.itemLocation = s.ItemLocation;
                        p.gfxOffY = s.GfxOffY;
                        p.headRotation = s.HeadRotation;
                        p.bodyRotation = s.BodyRotation;
                        p.legRotation = s.LegRotation;
                        p.itemRotation = s.ItemRotation;
                    }
                }

                if (npcs != null)
                {
                    for (int i = 0; i < _savedNpcCount; i++)
                    {
                        ref readonly var s = ref _savedNpcs[i];
                        var n = npcs[s.Index];
                        if (n == null) continue;
                        n.position = s.Position;
                        n.rotation = s.Rotation;
                        n.gfxOffY = s.GfxOffY;
                    }
                }

                if (projs != null)
                {
                    for (int i = 0; i < _savedProjectileCount; i++)
                    {
                        ref readonly var s = ref _savedProjectiles[i];
                        var pr = projs[s.Index];
                        if (pr == null) continue;
                        pr.position = s.Position;
                        pr.rotation = s.Rotation;
                        pr.gfxOffY = s.GfxOffY;
                    }
                }

                if (items != null)
                {
                    for (int i = 0; i < _savedItemCount; i++)
                    {
                        ref readonly var s = ref _savedItems[i];
                        var it = items[s.Index];
                        if (it == null) continue;
                        it.position = s.Position;
                    }
                }

                if (gores != null)
                {
                    for (int i = 0; i < _savedGoreCount; i++)
                    {
                        ref readonly var s = ref _savedGore[i];
                        var g = gores[s.Index];
                        if (g == null) continue;
                        g.position = s.Position;
                        g.rotation = s.Rotation;
                    }
                }

                if (dusts != null)
                {
                    for (int i = 0; i < _savedDustCount; i++)
                    {
                        ref readonly var s = ref _savedDust[i];
                        var d = dusts[s.Index];
                        if (d == null) continue;
                        d.position = s.Position;
                        d.rotation = s.Rotation;
                    }
                }
            }
            finally
            {
                _savedPlayerCount = 0;
                _savedNpcCount = 0;
                _savedProjectileCount = 0;
                _savedItemCount = 0;
                _savedGoreCount = 0;
                _savedDustCount = 0;
                _scopeActive = false;
            }
        }

        private void EnsureBuffers(WorldFrameSnapshot sample)
        {
            if (_savedPlayers.Length < sample.Players.Length)
                _savedPlayers = new SavedPlayer[sample.Players.Length];
            if (_savedNpcs.Length < sample.Npcs.Length)
                _savedNpcs = new SavedEntity[sample.Npcs.Length];
            if (_savedProjectiles.Length < sample.Projectiles.Length)
                _savedProjectiles = new SavedEntity[sample.Projectiles.Length];
            if (_savedItems.Length < sample.Items.Length)
                _savedItems = new SavedSimple[sample.Items.Length];
            if (_savedGore.Length < sample.Gore.Length)
                _savedGore = new SavedRotPos[sample.Gore.Length];
            if (_savedDust.Length < sample.Dust.Length)
                _savedDust = new SavedRotPos[sample.Dust.Length];
        }

        private void ApplyPlayers(Player[] players, PlayerSample[] prev, PlayerSample[] curr, float alpha)
        {
            if (players == null) return;

            int count = Math.Min(players.Length, curr.Length);
            for (int i = 0; i < count; i++)
            {
                if (!WorldSnapshotRing.CanInterpolate(in prev[i], in curr[i]))
                    continue;

                var p = players[i];
                if (p == null || !p.active)
                    continue;

                if ((p.position - curr[i].Position).LengthSquared() > 1f)
                    continue;

                Vector2 interpPos = Vector2.Lerp(prev[i].Position, curr[i].Position, alpha);
                float interpGfxY = MathHelper.Lerp(prev[i].GfxOffY, curr[i].GfxOffY, alpha);
                float interpHead = WorldSnapshotRing.LerpAngle(prev[i].HeadRotation, curr[i].HeadRotation, alpha);
                float interpBody = WorldSnapshotRing.LerpAngle(prev[i].BodyRotation, curr[i].BodyRotation, alpha);
                float interpLeg = WorldSnapshotRing.LerpAngle(prev[i].LegRotation, curr[i].LegRotation, alpha);

                Vector2 interpItemLoc = p.itemLocation + (interpPos - curr[i].Position);
                float interpItemRot = p.itemRotation;
                if (p.itemAnimation > 0 && prev[i].ItemAnimation > 0 &&
                    (curr[i].ItemLocation - prev[i].ItemLocation).LengthSquared() <= WorldSnapshotRing.TeleportThresholdSq)
                {
                    interpItemLoc = Vector2.Lerp(prev[i].ItemLocation, curr[i].ItemLocation, alpha);
                    interpItemRot = WorldSnapshotRing.LerpAngle(prev[i].ItemRotation, curr[i].ItemRotation, alpha);
                }

                if ((interpPos - p.position).LengthSquared() < 0.0001f &&
                    Math.Abs(interpGfxY - p.gfxOffY) < 0.001f &&
                    Math.Abs(interpItemRot - p.itemRotation) < 0.0005f)
                    continue;

                _savedPlayers[_savedPlayerCount++] = new SavedPlayer
                {
                    Index = i,
                    Position = p.position,
                    ItemLocation = p.itemLocation,
                    GfxOffY = p.gfxOffY,
                    HeadRotation = p.headRotation,
                    BodyRotation = p.bodyRotation,
                    LegRotation = p.legRotation,
                    ItemRotation = p.itemRotation
                };

                p.position = interpPos;
                p.itemLocation = interpItemLoc;
                p.gfxOffY = interpGfxY;
                p.headRotation = interpHead;
                p.bodyRotation = interpBody;
                p.legRotation = interpLeg;
                p.itemRotation = interpItemRot;
            }
        }

        private void ApplyNpcs(NPC[] npcs, EntitySample[] prev, EntitySample[] curr, float alpha)
        {
            if (npcs == null) return;

            int count = Math.Min(npcs.Length, curr.Length);
            for (int i = 0; i < count; i++)
            {
                if (!WorldSnapshotRing.CanInterpolate(in prev[i], in curr[i]))
                    continue;

                var n = npcs[i];
                if (n == null || !n.active || n.type != curr[i].Type)
                    continue;

                Vector2 interpPos = Vector2.Lerp(prev[i].Position, curr[i].Position, alpha);
                float interpRot = WorldSnapshotRing.LerpAngle(prev[i].Rotation, curr[i].Rotation, alpha);
                float interpGfxY = MathHelper.Lerp(prev[i].GfxOffY, curr[i].GfxOffY, alpha);

                if ((interpPos - n.position).LengthSquared() < 0.0001f &&
                    Math.Abs(interpRot - n.rotation) < 0.0005f &&
                    Math.Abs(interpGfxY - n.gfxOffY) < 0.001f)
                    continue;

                _savedNpcs[_savedNpcCount++] = new SavedEntity
                {
                    Index = i,
                    Position = n.position,
                    Rotation = n.rotation,
                    GfxOffY = n.gfxOffY
                };

                n.position = interpPos;
                n.rotation = interpRot;
                n.gfxOffY = interpGfxY;
            }
        }

        private void ApplyProjectiles(Projectile[] projs, EntitySample[] prev, EntitySample[] curr, float alpha)
        {
            if (projs == null) return;

            int count = Math.Min(projs.Length, curr.Length);
            for (int i = 0; i < count; i++)
            {
                if (!WorldSnapshotRing.CanInterpolate(in prev[i], in curr[i]))
                    continue;

                var pr = projs[i];
                if (pr == null || !pr.active || pr.type != curr[i].Type)
                    continue;

                Vector2 interpPos = Vector2.Lerp(prev[i].Position, curr[i].Position, alpha);
                float interpRot = WorldSnapshotRing.LerpAngle(prev[i].Rotation, curr[i].Rotation, alpha);
                float interpGfxY = MathHelper.Lerp(prev[i].GfxOffY, curr[i].GfxOffY, alpha);

                if ((interpPos - pr.position).LengthSquared() < 0.0001f &&
                    Math.Abs(interpRot - pr.rotation) < 0.0005f)
                    continue;

                _savedProjectiles[_savedProjectileCount++] = new SavedEntity
                {
                    Index = i,
                    Position = pr.position,
                    Rotation = pr.rotation,
                    GfxOffY = pr.gfxOffY
                };

                pr.position = interpPos;
                pr.rotation = interpRot;
                pr.gfxOffY = interpGfxY;
            }
        }

        private void ApplyItems(WorldItem[] items, EntitySample[] prev, EntitySample[] curr, float alpha)
        {
            if (items == null) return;

            int count = Math.Min(items.Length, curr.Length);
            for (int i = 0; i < count; i++)
            {
                if (!WorldSnapshotRing.CanInterpolate(in prev[i], in curr[i]))
                    continue;

                var it = items[i];
                if (it == null || !it.active || it.type != curr[i].Type)
                    continue;

                Vector2 interpPos = Vector2.Lerp(prev[i].Position, curr[i].Position, alpha);
                if ((interpPos - it.position).LengthSquared() < 0.0001f)
                    continue;

                _savedItems[_savedItemCount++] = new SavedSimple
                {
                    Index = i,
                    Position = it.position
                };

                it.position = interpPos;
            }
        }

        private void ApplyGore(Gore[] gores, EntitySample[] prev, EntitySample[] curr, float alpha)
        {
            if (gores == null) return;

            int count = Math.Min(gores.Length, curr.Length);
            for (int i = 0; i < count; i++)
            {
                if (!WorldSnapshotRing.CanInterpolate(in prev[i], in curr[i]))
                    continue;

                var g = gores[i];
                if (g == null || !g.active || g.type != curr[i].Type)
                    continue;

                Vector2 interpPos = Vector2.Lerp(prev[i].Position, curr[i].Position, alpha);
                float interpRot = WorldSnapshotRing.LerpAngle(prev[i].Rotation, curr[i].Rotation, alpha);
                if ((interpPos - g.position).LengthSquared() < 0.0001f && Math.Abs(interpRot - g.rotation) < 0.0005f)
                    continue;

                _savedGore[_savedGoreCount++] = new SavedRotPos
                {
                    Index = i,
                    Position = g.position,
                    Rotation = g.rotation
                };

                g.position = interpPos;
                g.rotation = interpRot;
            }
        }

        private void ApplyDust(Dust[] dusts, EntitySample[] prev, EntitySample[] curr, float alpha)
        {
            if (dusts == null) return;

            int count = Math.Min(dusts.Length, curr.Length);
            for (int i = 0; i < count; i++)
            {
                if (!WorldSnapshotRing.CanInterpolate(in prev[i], in curr[i]))
                    continue;

                var d = dusts[i];
                if (d == null || !d.active || d.type != curr[i].Type)
                    continue;

                Vector2 interpPos = Vector2.Lerp(prev[i].Position, curr[i].Position, alpha);
                float interpRot = WorldSnapshotRing.LerpAngle(prev[i].Rotation, curr[i].Rotation, alpha);
                if ((interpPos - d.position).LengthSquared() < 0.0001f && Math.Abs(interpRot - d.rotation) < 0.0005f)
                    continue;

                _savedDust[_savedDustCount++] = new SavedRotPos
                {
                    Index = i,
                    Position = d.position,
                    Rotation = d.rotation
                };

                d.position = interpPos;
                d.rotation = interpRot;
            }
        }
    }
}
