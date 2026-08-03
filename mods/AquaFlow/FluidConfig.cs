namespace AquaFlow
{
    // Every knob here is read by the v2 pool simulation. Anything v1 needed and v2 does not - flow
    // distance, fall speed, per-transfer thresholds, cell budgets - is gone rather than left in the
    // file to be tuned to no effect.
    public class FluidConfig
    {
        // Seconds between simulation ticks. Rates below are per second, so changing this changes
        // smoothness, not speed.
        public float TickInterval { get; set; } = 0.2f;

        // Back to 1: at 2, anything the player builds smaller than a cell was invisible to the flood
        // fill, so water simply would not enter a 1x1 gap. v2's cost is per *pool*, not per cell -
        // one pool is one slab however many cells it covers - so the finer grid is affordable in a
        // way it was not in v1.
        //
        // Side of one simulation cell in world units. The flood fill works on this grid; the water
        // *surface* stays continuous, since a pool's level is solved as a float from its volume.
        public float CellSize { get; set; } = 1f;

        // Volume a source adds per second, in cell-areas of depth. Sets how fast a pool grows.
        public float FlowRate { get; set; } = 1.5f;

        // Largest area one pool may cover, in cells. At the default CellSize of 2 this is a pool
        // roughly seven metres across - deliberately close to Minecraft's seven-block reach, because
        // 400 cells turned out to be an enormous sheet of water rather than a puddle.
        // This is what bounds an infinite source: it
        // keeps adding water only while its pool is under this size. Unlike v1's flow-distance
        // budget it cannot be leaked past, because it is checked where the water is added.
        public int MaxPoolCells { get; set; } = 40;

        // Ticks of no growth and no level change before a pool is retired from the simulation. Its
        // slab stays in the world untouched; only the bookkeeping is released. Digging or building
        // nearby wakes it straight back up.
        public int IdleTicksToRetire { get; set; } = 25;

        // Pools tracked at once. Each pool is exactly one slab, so this also bounds how many water
        // slabs the mod will ever add to the world - which is the number that actually decides
        // performance. See the MeshGroup note in FluidPool.
        public int MaxPools { get; set; } = 64;


        // How fast water advances, in cells per second - sideways along the ground and downward
        // while a waterfall is forming. One knob for both, so a spill descends at the same rate as
        // the pool feeding it spreads and the two read as one substance moving.
        public float EdgeSpeed { get; set; } = 2f;

        // How far each convex corner of a pool is cut off, as a fraction of a cell. Off by default:
        // the chamfered outline read as rounded rather than as water. Set it to something like 0.35
        // to bring it back.
        //
        // A slab is a prism - one y0 and one y1 across its whole polygon - so a genuinely sloped
        // water surface cannot be expressed at all, whatever its shape. What can be softened is the
        // outline seen from above, and since the polygon is arbitrary this costs nothing: no extra
        // slabs, just two vertices where there was one right angle.
        public float CornerBevel { get; set; } = 0f;


        // A neighbouring floor lower than the pool's own by more than this is treated as a cliff to
        // spill over rather than ground to spread onto. Below it, the two are close enough that one
        // slab can span both without visibly filling the step.
        public float SpillDrop { get; set; } = 0.75f;

        // How far the water's underside is sunk into the floor it rests on. Without it the two
        // surfaces are exactly coplanar and the depth buffer cannot choose between them, which is
        // the shimmering z-fighting where water meets ground. Sinking rather than lifting keeps the
        // seam hidden inside the solid instead of leaving a visible gap.
        public float FloorBias { get; set; } = 0.03f;

        // How far a pool's surface may move before its mesh is rebuilt. The slab's real geometry is
        // always exact; only the rendered surface is allowed to lag, and never by more than this.
        // 0.125 is Minecraft's eighth of a block, so the stepping looks deliberate.
        public float MeshStep { get; set; } = 0.125f;

        // Player-placed water keeps feeding its pool instead of being a fixed amount - the Minecraft
        // source-block rule. With it off, a placed slab's volume is all the water there will ever be,
        // which VOIMA's continuous heights support exactly: it spreads thinner rather than vanishing.
        public bool InfiniteSources { get; set; } = true;

        // How far a column scan looks for a floor. Bounds the chunk walk behind every flood-fill
        // step, so it is the main cost knob for growth.
        public float ScanDepth { get; set; } = 10f;

        // A fluid slab with a footprint larger than CellSize^2 * this is terrain-scale water - a
        // world-generation sea or lake. Those are never adopted as pools, so sea level never moves
        // and loading a world with an ocean costs nothing.
        public float StaticBodyArea { get; set; } = 4f;
    }
}
