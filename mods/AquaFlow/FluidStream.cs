using UnityEngine;

namespace AquaFlow
{
    // A waterfall: the link between a pool that has water above a lip and a pool at the bottom of
    // the drop it spills over.
    //
    // A steady stream is not a falling object, it is a standing column - so it needs no per-frame
    // motion and no integration. One slab, one cell wide, spanning from the upper pool's surface
    // down to the lower pool's. It is rewritten only when one of those two ends actually moves,
    // which for a settled waterfall is never.
    //
    // This is also what keeps a pool from swallowing a cliff. Without it, Grow would simply adopt
    // the cell at the bottom of the drop, and since a slab has one y0 for its whole polygon, the
    // pool would render as a solid block of water filling the air along the cliff face.
    public class FluidStream
    {
        public Slab slab;
        public Vector2Int cell;

        public FluidPool from;

        // Created only once the water has actually arrived at the bottom. A catching pool that
        // appears the moment the spill is detected is a puddle that forms before anything has
        // fallen into it.
        public FluidPool to;

        // Where the falling water has got to. The column extends downward from the lip at EdgeSpeed
        // rather than existing at full height from the first tick, so a waterfall starts as a lip
        // spilling over and reaches the ground a moment later.
        public float reachedY;

        // The floor this stream is heading for.
        public float landing;

        // Top of the drawn column: the surface of the pool it pours from, which is the level of the
        // source block itself. Drawing from the lip instead started the waterfall at ground level,
        // leaving the water it came from hanging above it unconnected.
        public float topY;

        public bool Landed => reachedY <= landing + FluidMath.eps;

        // Height water has to clear to leave the upper pool. Only the part of that pool standing
        // above this can spill, which is what makes a stream stop when its source drops below the
        // lip rather than siphoning the pool dry.
        public float lip;

        private float lastTop = float.NaN;
        private float lastBottom = float.NaN;

        public bool NeedsRedraw(float top, float bottom, float step)
            => float.IsNaN(lastTop)
               || Mathf.Abs(top - lastTop) >= step
               || Mathf.Abs(bottom - lastBottom) >= step;

        public void MarkDrawn(float top, float bottom)
        {
            lastTop = top;
            lastBottom = bottom;
        }
    }
}
