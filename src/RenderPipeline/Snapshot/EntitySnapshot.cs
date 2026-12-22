using Microsoft.Xna.Framework;

namespace RenderPipeline.Snapshot
{
    /// <summary>
    /// Compact blittable snapshot record for a single pooled Terraria entity slot.
    /// Laid out as a flat struct so Milestone 4 GPU vertex/instance buffers can upload
    /// previous and current frames directly without boxing or GC allocations.
    /// </summary>
    public struct EntitySample
    {
        public Vector2 Position;
        public Vector2 Velocity;
        public float Rotation;
        public float GfxOffY;
        public float Scale;
        public int Type;
        public int Direction;
        public uint Generation;
        public bool Active;
    }

    /// <summary>
    /// Extended snapshot record for Player entities including held-item swing state.
    /// </summary>
    public struct PlayerSample
    {
        public Vector2 Position;
        public Vector2 Velocity;
        public Vector2 ItemLocation;
        public float GfxOffY;
        public float HeadRotation;
        public float BodyRotation;
        public float LegRotation;
        public float ItemRotation;
        public int ItemAnimation;
        public int Direction;
        public float GravDir;
        public uint Generation;
        public bool Active;
    }

    public struct CameraSample
    {
        public Vector2 ScreenPosition;
        public Vector2 Zoom;
        public int ScreenWidth;
        public int ScreenHeight;
        public bool Valid;
    }

    public struct SnapshotCounts
    {
        public int Players;
        public int Npcs;
        public int Projectiles;
        public int Items;
        public int Gore;
        public int Dust;
    }

    /// <summary>
    /// Single-tick immutable-by-convention world render snapshot.
    /// Two instances form a double-buffered ring (Previous and Current).
    /// </summary>
    public sealed class WorldFrameSnapshot
    {
        public uint LogicTickId;
        public float GlobalTimeSeconds;
        public CameraSample Camera;
        public SnapshotCounts Counts;

        public readonly PlayerSample[] Players;
        public readonly EntitySample[] Npcs;
        public readonly EntitySample[] Projectiles;
        public readonly EntitySample[] Items;
        public readonly EntitySample[] Gore;
        public readonly EntitySample[] Dust;

        public WorldFrameSnapshot(int maxPlayers, int maxNpcs, int maxProjectiles, int maxItems, int maxGore, int maxDust)
        {
            Players = new PlayerSample[maxPlayers];
            Npcs = new EntitySample[maxNpcs];
            Projectiles = new EntitySample[maxProjectiles];
            Items = new EntitySample[maxItems];
            Gore = new EntitySample[maxGore];
            Dust = new EntitySample[maxDust];
        }

        public void Clear()
        {
            LogicTickId = 0;
            GlobalTimeSeconds = 0f;
            Camera = default;
            Counts = default;
            System.Array.Clear(Players, 0, Players.Length);
            System.Array.Clear(Npcs, 0, Npcs.Length);
            System.Array.Clear(Projectiles, 0, Projectiles.Length);
            System.Array.Clear(Items, 0, Items.Length);
            System.Array.Clear(Gore, 0, Gore.Length);
            System.Array.Clear(Dust, 0, Dust.Length);
        }
    }
}
