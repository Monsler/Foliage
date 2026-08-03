using System.Collections.Generic;
using UnityEngine;

namespace AquaFlow
{
    // A connected body of water backed by exactly one Slab.
    //
    // This is the difference between v1 and v2, and it is the whole performance story. v1 gave every
    // grid cell its own slab, so a pool of radius 7 was ~113 slabs; each one is appended to a
    // MeshGroup's flat slab list for a 64x128x64 region (Slab.cs:1300) and forces that entire
    // group's vertex buffers to be rebuilt, at five rebuilds per frame (MeshChunk.max_updates).
    // Spreading water simply could not be afforded that way.
    //
    // A pool instead owns one slab whose polygon is retraced from its cell set. Growing by fifty
    // cells costs one SetCorners and one UpdateMesh - the same as growing by one - so cost scales
    // with how many *pools* are moving, not with how much area they cover. It also happens to be
    // how VOIMA wants to be used: few slabs, arbitrary polygons.
    //
    // The physical model comes free with it. A slab has a single y1 across its whole footprint,
    // which is exactly what a still body of water is: one surface level. Depth varies because the
    // floor under each cell varies, and the level is solved from the volume rather than stored.
    public class FluidPool
    {
        public Slab slab;
        public int typeID;

        // The cell the water was placed in. Used to order growth radially when the frontier will not
        // fit: without a spatial reference the tie-break falls back to raw coordinates, which always
        // favours the same side and makes the pool crawl off in one direction.
        public Vector2Int origin;

        // Cell -> height of the floor under it. The floor is what makes depth vary across a pool
        // that shares one surface level.
        public readonly Dictionary<Vector2Int, float> floors = new Dictionary<Vector2Int, float>();

        // Water volume in height-units: the sum over cells of (level - floor), so one unit is one
        // cell filled to a depth of one. Kept as the source of truth because the slab's y0/y1 can
        // only express the level, not how much water is under it.
        public float volume;

        public bool infinite;

        // The level an infinite source holds. A source is not a pump: it replaces water that spread
        // away from it, but it never pressurises its own pool above the depth it was placed at.
        // Without this a pool with nowhere left to spread - walled in, say - kept accepting volume
        // and simply rose until it climbed over the wall.
        public float sourceLevel;

        // Cells currently under the surface. A cell whose floor is above the level is part of the
        // pool's reach but holds nothing, and drawing it would push the slab's box out of the water
        // line and across dry ground.
        // A set, not a list: TraceContour asks Contains once per cell edge, and on a list that is a
        // linear scan - quadratic in the pool's area, in the one routine this design exists to keep
        // cheap.
        public readonly HashSet<Vector2Int> wet = new HashSet<Vector2Int>();
        public int lastWetCount = -1;

        // Set when the cell set changed, so the contour is only retraced when it actually moved.
        public bool contourDirty = true;

        // Ticks this pool has done nothing. Settled water is just scenery, so it is retired from the
        // simulation and its budget handed back - without this, pools accumulate for the lifetime of
        // the session, MaxPools fills up, and newly placed water is never adopted at all. That is
        // the "after about ten pours it just places as an ordinary block" failure.
        public int idleTicks;

        // Cells the water is currently advancing into, and how far across them it has got (0..1).
        // A cell is only committed to `floors` once the water has crossed it entirely; until then it
        // shows as an offset on the boundary. This is what turns a rasterised edge that jumps a whole
        // cell at a time into one that creeps, and it is why the polygon's coordinates stop being
        // multiples of the cell size.
        public readonly HashSet<Vector2Int> creeping = new HashSet<Vector2Int>();
        public readonly Dictionary<Vector2Int, float> creepFloors = new Dictionary<Vector2Int, float>();
        public float creep;

        private float lastLevel = float.NaN;

        private struct Weighted { public float floor; public float weight; }
        private readonly List<Weighted> weighted = new List<Weighted>();

        public int CellCount => floors.Count;

        public void Add(Vector2Int cell, float floor)
        {
            if (floors.ContainsKey(cell)) return;
            floors[cell] = floor;
            contourDirty = true;
        }

        // Solves the surface level from the volume: the height L for which the water standing above
        // each floor sums to `volume`. Cells whose floor is above L simply hold nothing, which is
        // what lets one pool span a slope and only cover the part of it that is actually submerged.
        // Solves the surface level from the volume: the height L at which the water standing above
        // each floor sums to `volume`.
        //
        // Frontier cells count in proportion to how far the water has crossed them. That weighting
        // is not cosmetic - it is what makes the edge advance continuous. Counting a frontier cell
        // as absent and then, on commit, suddenly as a full cell hands the pool a whole ring of new
        // capacity for the same volume, and the level drops a visible step before the source refills
        // it. That was water appearing to jump back a tick and then forward two.
        public float SolveLevel(float cellArea)
        {
            if (floors.Count == 0) return float.NaN;

            weighted.Clear();
            foreach (KeyValuePair<Vector2Int, float> kv in floors)
                weighted.Add(new Weighted { floor = kv.Value, weight = 1f });

            if (creep > 0f)
                foreach (KeyValuePair<Vector2Int, float> kv in creepFloors)
                    weighted.Add(new Weighted { floor = kv.Value, weight = creep });

            weighted.Sort((a, b) => a.floor.CompareTo(b.floor));

            float target = volume / cellArea;

            // Walk the floors upward, carrying the total weight submerged so far. Each step's
            // capacity is that weight times the step's height, so the level lands inside the first
            // step the volume cannot fill.
            float filled = 0f;
            float area = weighted[0].weight;

            for (int k = 1; k < weighted.Count; k++)
            {
                float step = weighted[k].floor - weighted[k - 1].floor;
                float capacity = step * area;
                if (filled + capacity >= target && area > 0f)
                    return weighted[k - 1].floor + (target - filled) / area;
                filled += capacity;
                area += weighted[k].weight;
            }

            if (area <= 0f) return weighted[weighted.Count - 1].floor;
            return weighted[weighted.Count - 1].floor + (target - filled) / area;
        }

        public float LowestFloor()
        {
            float min = float.PositiveInfinity;
            foreach (float f in floors.Values) if (f < min) min = f;
            return min;
        }

        public void CollectWet(float level)
        {
            wet.Clear();
            foreach (KeyValuePair<Vector2Int, float> kv in floors)
                if (kv.Value < level - FluidMath.eps) wet.Add(kv.Key);
        }

        public float LowestWetFloor(float level)
        {
            float min = float.PositiveInfinity;
            foreach (KeyValuePair<Vector2Int, float> kv in floors)
                if (kv.Value < level - FluidMath.eps && kv.Value < min) min = kv.Value;
            return float.IsPositiveInfinity(min) ? LowestFloor() : min;
        }

        public bool LevelChanged(float level, float step)
            => float.IsNaN(lastLevel) || Mathf.Abs(level - lastLevel) >= step;

        public void MarkLevel(float level) => lastLevel = level;

        // One side of one cell on the pool's boundary, kept as a line rather than as two points.
        // Every such edge is axis-aligned, so it is fully described by the direction it faces and by
        // the single coordinate it sits at - and that is what makes offsetting it trivial.
        private struct Edge
        {
            public Vector2 a, b;
            public int dir;        // index into FluidMath.directions: the outward normal
            public float offset;   // how far outward this particular side has crept
        }

        private static readonly List<Edge> edgeList = new List<Edge>();

        // Traces the pool's boundary as a single clockwise polygon.
        //
        // Two things make the result a real shape rather than a rasterised one. Collinear runs are
        // merged, so a straight bank fifty cells long is one wall and not fifty. And each boundary
        // side is offset outward *individually* by how far the water has crept past it, so the edge
        // advances smoothly and lands on non-integer coordinates instead of snapping a whole cell at
        // a time. The offset is per side precisely so that water creeping into open ground does not
        // also push the sides that are up against a wall.
        //
        // Directed edges are emitted with the interior on the left, so they chain head-to-tail into
        // closed loops with no sorting. A hole - a pool grown around a pillar - forms a second loop,
        // and only the largest is kept; see the note in README.
        public static Vector2[] TraceContour(ICollection<Vector2Int> cells, float cellSize,
                                             ICollection<Vector2Int> creeping, float creep,
                                             float bevel)
        {
            var edges = new Dictionary<Vector2, Edge>(cells.Count * 2);

            foreach (Vector2Int c in cells)
            {
                float x0 = c.x * cellSize, z0 = c.y * cellSize;
                float x1 = x0 + cellSize, z1 = z0 + cellSize;

                for (int d = 0; d < 4; d++)
                {
                    Vector2Int n = c + FluidMath.directions[d];
                    if (cells.Contains(n)) continue;

                    // Only a side the water is actually free to advance across creeps. A side facing
                    // rock stays exactly where the rock is.
                    float off = (creeping != null && creeping.Contains(n)) ? creep : 0f;

                    Vector2 a, b;
                    switch (d)
                    {
                        case 0:  a = new Vector2(x1, z0); b = new Vector2(x1, z1); break;  // +x
                        case 1:  a = new Vector2(x0, z1); b = new Vector2(x0, z0); break;  // -x
                        case 2:  a = new Vector2(x1, z1); b = new Vector2(x0, z1); break;  // +z
                        default: a = new Vector2(x0, z0); b = new Vector2(x1, z0); break;  // -z
                    }
                    edges[a] = new Edge { a = a, b = b, dir = d, offset = off };
                }
            }

            if (edges.Count < 4) return null;

            List<Edge> best = null;
            float bestArea = 0f;
            var visited = new HashSet<Vector2>();

            foreach (Vector2 start in edges.Keys)
            {
                if (visited.Contains(start)) continue;

                edgeList.Clear();
                Vector2 at = start;
                for (int guard = 0; guard <= edges.Count; guard++)
                {
                    if (!visited.Add(at)) break;
                    if (!edges.TryGetValue(at, out Edge e)) break;
                    edgeList.Add(e);
                    at = e.b;
                    if (at == start) break;
                }

                if (edgeList.Count < 4) continue;

                float area = Mathf.Abs(SignedArea(edgeList));
                if (area > bestArea)
                {
                    bestArea = area;
                    best = new List<Edge>(edgeList);
                }
            }

            if (best == null) return null;

            MergeCollinear(best);
            if (best.Count < 3) return null;

            // Each side is pushed out along its own normal, and every vertex is simply where two
            // consecutive pushed sides now cross. Both are axis-aligned, so the crossing is just
            // "x from the vertical one, z from the horizontal one" - no line intersection needed,
            // and it is exact for both convex and reflex corners.
            Vector2[] corners = new Vector2[best.Count + 1];
            for (int i = 0; i < best.Count; i++)
            {
                Edge cur = best[i];
                Edge next = best[(i + 1) % best.Count];
                corners[i] = Cross(Push(cur, cellSize), Push(next, cellSize), cur.b);
            }
            corners[best.Count] = corners[0];

            Slab.EnsureClockwise(corners);
            return bevel > 0f ? Bevel(corners, bevel * cellSize) : corners;
        }

        // Cuts each convex right angle into two vertices, turning a staircase outline into a
        // chamfered one. This is the only softening available: a slab is a prism with a single y1
        // over its whole footprint, so the *surface* cannot be sloped at whatever shape - but the
        // outline can, and because the polygon is arbitrary it costs no extra slabs.
        //
        // Only convex corners are cut. Chamfering a reflex corner would push the outline into the
        // solid it is wrapped around, and water would eat into the bank.
        private static Vector2[] Bevel(Vector2[] loop, float bevel)
        {
            int n = loop.Length - 1;
            if (n < 4) return loop;

            var outv = new List<Vector2>(n * 2);

            for (int i = 0; i < n; i++)
            {
                Vector2 prev = loop[(i - 1 + n) % n];
                Vector2 cur = loop[i];
                Vector2 next = loop[(i + 1) % n];

                Vector2 inDir = cur - prev;
                Vector2 outDir = next - cur;
                float inLen = inDir.magnitude;
                float outLen = outDir.magnitude;

                if (inLen <= FluidMath.eps || outLen <= FluidMath.eps) { outv.Add(cur); continue; }

                inDir /= inLen;
                outDir /= outLen;

                // Clockwise winding: a negative cross product is a convex turn.
                float cross = inDir.x * outDir.y - inDir.y * outDir.x;
                if (cross >= 0f) { outv.Add(cur); continue; }

                // Never take more than half of either neighbouring side, or consecutive chamfers on
                // a short side would overrun each other and fold the outline over itself.
                float d = Mathf.Min(bevel, Mathf.Min(inLen, outLen) * 0.5f);
                if (d <= FluidMath.eps) { outv.Add(cur); continue; }

                outv.Add(cur - inDir * d);
                outv.Add(cur + outDir * d);
            }

            if (outv.Count < 3) return loop;

            Vector2[] result = new Vector2[outv.Count + 1];
            outv.CopyTo(result);
            result[outv.Count] = result[0];
            return result;
        }

        // The line a side lies on after being pushed outward: (isVertical, coordinate).
        private static (bool vertical, float at) Push(Edge e, float cellSize)
        {
            Vector2Int nrm = FluidMath.directions[e.dir];
            bool vertical = nrm.x != 0;

            // Capped below half a cell, and this is a correctness bound rather than a taste one. In
            // a channel one cell wide the two facing sides are pushed towards each other; let them
            // travel half a cell each and they meet, past that they cross, and a crossed rectilinear
            // outline is a bow-tie - which is what the stray triangles and long thin slivers on the
            // surface were.
            float d = Mathf.Min(e.offset, 0.49f) * cellSize;
            float at = vertical ? e.a.x + nrm.x * d : e.a.y + nrm.y * d;
            return (vertical, at);
        }

        // Where two consecutive pushed sides meet. Both are axis-aligned, so when they differ in
        // orientation this is simply "x from the vertical one, z from the horizontal one" - exact for
        // convex and reflex corners alike, with no line intersection to compute.
        //
        // They can also be parallel, because collinear sides are deliberately not merged across the
        // wrap from the last side back to the first. Two parallel lines have no crossing, and the
        // old code silently built a point out of two coordinates of the same axis - a vertex flung
        // far away from the outline, which is what drew the long thin slivers over the surface.
        // Parallel sides share a real corner, so that corner, pushed along their common normal, is
        // the answer.
        private static Vector2 Cross((bool vertical, float at) p, (bool vertical, float at) q,
                                     Vector2 shared)
        {
            if (p.vertical != q.vertical)
                return p.vertical ? new Vector2(p.at, q.at) : new Vector2(q.at, p.at);

            return p.vertical ? new Vector2(p.at, shared.y) : new Vector2(shared.x, p.at);
        }

        private static float SignedArea(List<Edge> p)
        {
            float sum = 0f;
            for (int i = 0; i < p.Count; i++)
                sum += (p[i].b.x - p[i].a.x) * (p[i].b.y + p[i].a.y);
            return sum * 0.5f;
        }

        // Sides that face the same way, sit on the same line and have crept the same distance are
        // one wall. Without this the polygon carries a vertex per cell along every straight bank,
        // and Slab's overlap tests are linear in wall count.
        private static void MergeCollinear(List<Edge> p)
        {
            // Deliberately not merging across the wrap from the last side to the first: removing
            // index 0 mid-walk shifts every remaining index under the loop. The cost is one
            // redundant vertex on the seam, which is nothing; the bug would be a corrupted polygon.
            for (int i = 0; i + 1 < p.Count && p.Count > 3; i++)
            {
                Edge cur = p[i];
                Edge next = p[i + 1];
                if (cur.dir != next.dir || !Mathf.Approximately(cur.offset, next.offset)) continue;

                cur.b = next.b;
                p[i] = cur;
                p.RemoveAt(i + 1);
                i--;
            }
        }

        private static float SignedArea(List<Vector2> p)
        {
            float sum = 0f;
            for (int i = 0; i < p.Count; i++)
            {
                Vector2 a = p[i], b = p[(i + 1) % p.Count];
                sum += (b.x - a.x) * (b.y + a.y);
            }
            return sum * 0.5f;
        }

    }
}
