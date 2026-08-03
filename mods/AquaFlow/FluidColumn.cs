using System.Collections.Generic;
using UnityEngine;

namespace AquaFlow
{
    // One fluid slab as the simulation sees it. Static bodies are world-generation lakes/oceans:
    // read as a level, never written to.
    public class FluidBody
    {
        public Slab slab;
        public bool isStatic;

        public float y0 => slab.y0;
        public float y1 => slab.y1;
        public float height => slab.y1 - slab.y0;
    }

    public struct SolidSpan
    {
        public float y0, y1;

        // Which of the cell's sample points this slab actually covers: bit 0 is the cell centre,
        // bits 1..4 are the midpoints of the four edges in FluidMath.directions order.
        //
        // Sampling the centre alone was not enough. A wall built exactly along a cell boundary
        // covers neither adjacent centre, so water read straight through it; so did a wall thinner
        // than half a cell. The edge samples sit precisely where such a wall stands, which is what
        // makes "is this neighbour reachable" a question about the boundary rather than about the
        // two columns either side of it.
        public byte samples;

        public SolidSpan(float y0, float y1, byte samples)
        {
            this.y0 = y0;
            this.y1 = y1;
            this.samples = samples;
        }

        public bool CoversCenter => (samples & 1) != 0;
        public bool CoversEdge(int d) => (samples & (1 << (d + 1))) != 0;
    }

    // A vertical scan of one grid cell: what solid slabs block it and what fluid sits in it, both
    // sorted bottom-up and both limited to the y band the caller asked about.
    //
    // This is deliberately re-derived from the chunk grid each tick rather than kept as a
    // persistent registry. A registry would have to be invalidated by every way a slab can change
    // shape - Cut, Merge, Dig, Subdivide, Rotate, BoardSlice, network updates - and getting one of
    // those wrong means water flowing through a wall. Scanning is O(chunks over the cell), the
    // results are cached for the duration of a tick, and it cannot go stale.
    public class ColumnScan
    {
        public readonly List<SolidSpan> solids = new List<SolidSpan>();
        public readonly List<FluidBody> fluids = new List<FluidBody>();

        public float bandBottom;

        // Highest solid surface at or below y. Returns bandBottom when the scan found no floor,
        // which callers must treat as "unknown, don't commit" rather than "bottomless".
        // Same query, but able to say "there is no floor here at all". SolidTopBelow answers
        // bandBottom in that case - a number derived from the scan band, not from anything in the
        // world - and callers that treat it as ground place water on a surface that does not exist.
        // That is the water slab left hanging in mid-air.
        public bool TryFloorBelow(float y, out float floor)
        {
            floor = bandBottom;
            bool found = false;
            for (int i = 0; i < solids.Count; i++)
            {
                if (!solids[i].CoversCenter) continue;
                float top = solids[i].y1;
                if (top <= y + FluidMath.eps && (!found || top > floor))
                {
                    floor = top;
                    found = true;
                }
            }
            return found;
        }

        public float SolidTopBelow(float y)
        {
            float best = bandBottom;
            for (int i = 0; i < solids.Count; i++)
            {
                if (!solids[i].CoversCenter) continue;
                float top = solids[i].y1;
                if (top <= y + FluidMath.eps && top > best) best = top;
            }
            return best;
        }

        // Lowest solid underside strictly above y - the ceiling a rising column would hit.
        public float SolidBottomAbove(float y)
        {
            float best = float.PositiveInfinity;
            for (int i = 0; i < solids.Count; i++)
            {
                if (!solids[i].CoversCenter) continue;
                float bottom = solids[i].y0;
                if (bottom >= y - FluidMath.eps && bottom < best) best = bottom;
            }
            return best;
        }

        // True when solid material occupies any part of [y0, y1] - i.e. water cannot exist there.
        public bool SolidBlocks(float y0, float y1)
        {
            for (int i = 0; i < solids.Count; i++)
            {
                if (!solids[i].CoversCenter) continue;
                if (solids[i].y0 < y1 - FluidMath.eps && solids[i].y1 > y0 + FluidMath.eps)
                    return true;
            }
            return false;
        }

        // Height of the lip water must clear to reach the neighbour in direction d, considering only
        // barriers that stand in the range [y0, y1]. Returns y0 when the way is clear.
        //
        // A height rather than a yes/no, because a dam is not simply impassable: water below the
        // lip is held back, water above it spills over. Returning the lip lets the caller transfer
        // exactly the part of the column that clears it, which is what makes a wall one block high
        // hold back a puddle but not a flood.
        public float EdgeLip(int d, float y0, float y1)
        {
            float lip = y0;
            for (int i = 0; i < solids.Count; i++)
            {
                if (!solids[i].CoversEdge(d)) continue;
                if (solids[i].y0 >= y1 - FluidMath.eps || solids[i].y1 <= y0 + FluidMath.eps) continue;
                if (solids[i].y1 > lip) lip = solids[i].y1;
            }
            return lip;
        }

        // The fluid body whose span overlaps [y0, y1], widened by tol so a body resting exactly on
        // the query boundary still counts as the same connected surface.
        public FluidBody FluidOverlapping(float y0, float y1, float tol)
        {
            for (int i = 0; i < fluids.Count; i++)
            {
                FluidBody f = fluids[i];
                if (f.y0 < y1 + tol && f.y1 > y0 - tol) return f;
            }
            return null;
        }

        // Highest support under y, counting standing water as support: water pours onto a pool's
        // surface, it does not fall through it.
        public float SupportBelow(float y) => SupportBelow(y, out _);

        // supporter is the fluid body providing the support, or null when it is solid ground. The
        // caller needs the distinction because landing on a static body (a sea) is not the same
        // event as landing on a simulated pool - see FluidSim.Spread.
        public float SupportBelow(float y, out FluidBody supporter)
        {
            supporter = null;
            float best = SolidTopBelow(y);
            for (int i = 0; i < fluids.Count; i++)
            {
                float top = fluids[i].y1;
                if (top <= y + FluidMath.eps && top > best)
                {
                    best = top;
                    supporter = fluids[i];
                }
            }
            return best;
        }

        public void Clear()
        {
            solids.Clear();
            fluids.Clear();
        }
    }

    public static class FluidMath
    {
        // Slab.minimum_height is 0.01; staying an order of magnitude under it keeps comparisons
        // from arguing with geometry the game considers degenerate.
        public const float eps = 0.001f;

        // Water this far down fell out of the world rather than onto anything, and is deleted.
        public const float world_bottom = -512f;

        // Cells are identified by (x, band, z), where the band is a vertical slice of the world.
        // Two pools stacked in the same column - a cistern above a cellar - are separate work items
        // that must not deduplicate against each other, and the band is also what bounds the chunk
        // scan. It matches Chunk.size so a scan covers whole chunks.
        public const float band_size = 8f;

        public static int BandOf(float y) => Mathf.FloorToInt(y / band_size);

        public static float BandCenter(int band) => (band + 0.5f) * band_size;

        // Shared by the column scan and the flow step so edge sample bits and neighbour indices
        // always mean the same direction.
        public static readonly Vector2Int[] directions =
        {
            new Vector2Int(1, 0), new Vector2Int(-1, 0),
            new Vector2Int(0, 1), new Vector2Int(0, -1)
        };

        public static Vector2Int CellOf(float x, float z, float cell)
            => new Vector2Int(Mathf.FloorToInt(x / cell), Mathf.FloorToInt(z / cell));

        public static Vector3Int KeyOf(float x, float y, float z, float cell)
            => new Vector3Int(Mathf.FloorToInt(x / cell), BandOf(y), Mathf.FloorToInt(z / cell));

        public static Vector2 CenterOf(Vector2Int c, float cell)
            => new Vector2((c.x + 0.5f) * cell, (c.y + 0.5f) * cell);

        // corners[4] == corners[0] and clockwise winding are both load-bearing: Slab treats
        // corners.Length - 1 as the wall count and every overlap test assumes clockwise.
        public static Vector2[] SquareCorners(Vector2Int c, float cell)
        {
            float x0 = c.x * cell, z0 = c.y * cell;
            float x1 = x0 + cell, z1 = z0 + cell;
            Vector2[] corners = new Vector2[5]
            {
                new Vector2(x0, z0),
                new Vector2(x0, z1),
                new Vector2(x1, z1),
                new Vector2(x1, z0),
                Vector2.zero
            };
            corners[4] = corners[0];
            Slab.EnsureClockwise(corners);
            return corners;
        }
    }
}
