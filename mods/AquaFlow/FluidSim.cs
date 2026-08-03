using System.Collections.Generic;
using UnityEngine;

namespace AquaFlow
{
    // Pool-based fluid simulation.
    //
    // v1 modelled water as one slab per grid cell and drowned the renderer: every slab joins a
    // MeshGroup's flat list for a 64x128x64 region and forces the whole group's vertex buffers to be
    // rebuilt, five per frame at most (MeshChunk.max_updates). A hundred-cell puddle was a hundred
    // of those rebuilds.
    //
    // v2 models a connected body of water as one FluidPool backed by one slab. Spreading is no
    // longer "hand water to the neighbour"; it is "the surface rose, so these cells are under it" -
    // a flood fill against a level solved from the pool's volume. Growing by fifty cells costs the
    // same single SetCorners and UpdateMesh as growing by one.
    //
    // The level solve also removes a class of v1 bugs for free. There is no per-cell equalisation to
    // converge, so no long tail of thousandth-of-a-unit transfers keeping mesh chunks dirty: a pool
    // is at equilibrium by construction, because one surface level is what equilibrium means.
    public static class FluidSim
    {
        private static FluidConfig cfg;
        private static float nextTick;

        private static readonly List<FluidPool> pools = new List<FluidPool>();
        private static readonly Dictionary<Slab, FluidPool> bySlab = new Dictionary<Slab, FluidPool>();

        // Slabs seen by Patch_SlabInitialize, adopted on the next tick rather than on the spot.
        //
        // Slab.Initialize runs from the *constructor*, before the caller assigns corners - so at
        // that moment the slab has no footprint at all, and asking it for one throws. A throw from a
        // Harmony postfix propagates into Initialize and takes the whole placement down with it,
        // which is why placing water made no block appear rather than merely misbehaving.
        private static readonly List<Slab> pendingAdoption = new List<Slab>();

        // Pools that have settled. Their slabs stay in the world exactly as they are; only the
        // simulation bookkeeping is released, so a session's worth of puddles cannot exhaust
        // MaxPools and starve newly placed water of ever being adopted.
        private static readonly List<FluidPool> dormant = new List<FluidPool>();

        private static readonly List<FluidStream> streams = new List<FluidStream>();

        // Spills found while flooding, resolved after the pass so Grow never mutates the pool list
        // it is walking.
        private struct Spill
        {
            public FluidPool from;
            public Vector2Int cell;
            public float floor;
            public float lip;
            public float top;
        }
        private static readonly List<Spill> spillScratch = new List<Spill>();

        private struct Frontier { public Vector2Int cell; public float floor; }

        private static int Hash(Vector2Int c)
        {
            unchecked
            {
                int h = c.x * 73856093 ^ c.y * 19349663;
                return h & 0x7fffffff;
            }
        }
        private static readonly List<Frontier> frontierScratch = new List<Frontier>();

        private static readonly List<Vector2Int> boundaryScratch = new List<Vector2Int>();
        private static readonly HashSet<Vector2Int> boundarySeen = new HashSet<Vector2Int>();

        public static int PoolCount => pools.Count;

        public static void Configure(FluidConfig config) => cfg = config;

        public static void Reset()
        {
            pools.Clear();
            dormant.Clear();
            bySlab.Clear();
            streams.Clear();
            spillScratch.Clear();
            pendingAdoption.Clear();
            FluidWorld.Reset();
        }

        private static float CellArea => cfg.CellSize * cfg.CellSize;

        // A fluid slab the sim did not create - placed by a player, restored from a save - becomes a
        // pool seeded on the cell it sits in. World generation is filtered out before this by
        // Patch_SlabInitialize, so seas and lakes never become pools and sea level never moves.
        // Called from the Initialize postfix: records only, touches no geometry.
        public static void QueueAdoption(Slab slab)
        {
            if (cfg == null || slab == null) return;
            if (pendingAdoption.Count < cfg.MaxPools * 4) pendingAdoption.Add(slab);
        }

        private static void Adopt(Slab slab)
        {
            if (cfg == null || slab == null || slab.deleted || bySlab.ContainsKey(slab)) return;
            if (pools.Count >= cfg.MaxPools) return;

            // By now the constructor has returned and the caller has given the slab its shape. A
            // slab that still has none was abandoned before it was finished; there is nothing to
            // adopt.
            if (slab.corners == null || slab.end <= 0) return;

            // Terrain-scale water is not a pool. Anything this large is a sea or lake: it is read as
            // a level by everything else and never simulated, so its surface cannot drift.
            if (slab.CalculateSurfaceArea() > cfg.CellSize * cfg.CellSize * cfg.StaticBodyArea) return;

            Vector2Int cell = FluidMath.CellOf(slab.x, slab.z, cfg.CellSize);
            float depth = slab.y1 - slab.y0;

            // Water placed in mid-air is put down on whatever is underneath it. Without this the
            // pool's floor would be thin air: it would hang there, and Grow would read every
            // neighbour as a cliff and spill sideways off a block floating in the sky.
            // TryFloorBelow, not SolidTopBelow: with no floor within the scan the latter answers
            // bandBottom, and dropping the pool onto that puts it on a surface that does not exist -
            // water left standing in the air. With nothing underneath, the water stays where it was
            // placed and waits for the ground to come to it.
            bool grounded = FluidWorld
                .Scan(new Vector3Int(cell.x, FluidMath.BandOf(slab.y0), cell.y), cfg)
                .TryFloorBelow(slab.y0 + FluidMath.eps, out float ground);

            float floor = grounded && ground < slab.y0 - FluidMath.eps ? ground : slab.y0;

            FluidPool pool = new FluidPool
            {
                slab = slab,
                typeID = slab.type.ID,
                infinite = cfg.InfiniteSources,
                sourceLevel = floor + depth,
                volume = depth * CellArea
            };
            pool.origin = cell;
            pool.Add(cell, floor);

            pools.Add(pool);
            bySlab[slab] = pool;
        }

        public static void Forget(Slab slab)
        {
            if (!bySlab.TryGetValue(slab, out FluidPool pool)) return;
            bySlab.Remove(slab);
            pools.Remove(pool);
            dormant.Remove(pool);
        }

        // Edits near a pool make it reconsider its shape: a wall removed lets it spread further, a
        // hole dug into its floor gives it somewhere to go.
        public static void WakeArea(float x, float y0, float y1, float z, float radius)
        {
            if (cfg == null) return;

            for (int i = 0; i < pools.Count; i++)
            {
                FluidPool pool = pools[i];
                if (!Near(pool, x, y0, y1, z, radius)) continue;
                pool.contourDirty = true;
                pool.idleTicks = 0;
            }

            // Digging beside a settled puddle has to bring it back: retirement is an optimisation,
            // and an optimisation that made water permanently inert would be a bug.
            for (int i = dormant.Count - 1; i >= 0; i--)
            {
                FluidPool pool = dormant[i];
                if (pool.slab == null || pool.slab.deleted) { dormant.RemoveAt(i); continue; }
                if (!Near(pool, x, y0, y1, z, radius)) continue;

                dormant.RemoveAt(i);
                pool.idleTicks = 0;
                pool.contourDirty = true;
                pools.Add(pool);
            }
        }

        private static bool Near(FluidPool pool, float x, float y0, float y1, float z, float radius)
        {
            if (pool.slab == null || pool.slab.deleted) return false;
            if (pool.slab.y1 < y0 - radius || pool.slab.y0 > y1 + radius) return false;
            return pool.slab.bounds_x1 >= x - radius && pool.slab.bounds_x0 <= x + radius
                && pool.slab.bounds_z1 >= z - radius && pool.slab.bounds_z0 <= z + radius;
        }

        public static void Tick()
        {
            if (cfg == null || !Net.author) return;

            World world = Lord.world;
            if (world == null || world.loading_world || world.generating_world) return;
            if (Time.time < nextTick) return;
            nextTick = Time.time + cfg.TickInterval;
            if (pools.Count == 0 && pendingAdoption.Count == 0) return;

            FluidWorld.BeginTick();

            for (int i = 0; i < pendingAdoption.Count; i++) Adopt(pendingAdoption[i]);
            pendingAdoption.Clear();

            spillScratch.Clear();

            for (int i = pools.Count - 1; i >= 0; i--)
            {
                FluidPool pool = pools[i];
                if (pool.slab == null || pool.slab.deleted)
                {
                    if (pool.slab != null) bySlab.Remove(pool.slab);
                    pools.RemoveAt(i);
                    continue;
                }
                Step(pool);
            }

            ResolveSpills();
            StepStreams();
            Retire();
        }

        private static void Step(FluidPool pool)
        {
            // A source keeps adding water until its pool has covered as much ground as it is allowed
            // to. This replaces v1's flow-distance budget: the bound is on the pool's size rather
            // than on how far each transfer travelled, which is simpler and cannot be leaked past.
            float level = pool.SolveLevel(CellArea);
            if (float.IsNaN(level)) return;

            // A source tops its pool back up to the level it was placed at - no higher. Spreading
            // drops the level, which lets it feed again; a pool that cannot spread simply sits at
            // its own depth instead of rising over whatever is containing it.
            if (pool.infinite && level < pool.sourceLevel - FluidMath.eps
                && pool.CellCount < cfg.MaxPoolCells)
            {
                float room = (pool.sourceLevel - level) * pool.CellCount * CellArea;
                pool.volume += Mathf.Min(cfg.FlowRate * cfg.TickInterval * CellArea, room);
                level = pool.SolveLevel(CellArea);
            }

            bool grew = Grow(pool, level);
            if (grew) level = pool.SolveLevel(CellArea);

            bool moved = grew || pool.LevelChanged(level, cfg.MeshStep);
            pool.idleTicks = moved ? 0 : pool.idleTicks + 1;

            Sync(pool, level);
        }

        // Floods outward: a cell next to the pool whose floor lies under the current surface is
        // already submerged and joins it. A hole in the ground joins too - its floor is far below
        // the level, so it adds capacity and the level drops, which is what water pouring into a
        // hole looks like without needing a separate rule for it.
        private static bool Grow(FluidPool pool, float level)
        {
            if (pool.CellCount >= cfg.MaxPoolCells) return false;

            boundaryScratch.Clear();
            boundarySeen.Clear();

            int band = FluidMath.BandOf(level);
            float bottom = pool.LowestFloor();

            foreach (Vector2Int cell in pool.floors.Keys)
            {
                for (int d = 0; d < 4; d++)
                {
                    Vector2Int n = cell + FluidMath.directions[d];
                    if (pool.floors.ContainsKey(n) || !boundarySeen.Add(n)) continue;

                    ColumnScan here = FluidWorld.Scan(new Vector3Int(cell.x, band, cell.y), cfg);

                    // A wall standing on the boundary holds the water back until the level tops it.
                    if (here.EdgeLip(d, bottom, level) >= level - FluidMath.eps) continue;

                    ColumnScan there = FluidWorld.Scan(new Vector3Int(n.x, band, n.y), cfg);

                    // No floor found at all within the scan means we do not know what is down
                    // there, and guessing produces water standing on nothing.
                    if (!there.TryFloorBelow(level, out float floor)) continue;
                    if (floor >= level - FluidMath.eps) continue;          // ground already above the surface
                    if (there.SolidBlocks(floor, level)) continue;         // solid occupies the space

                    // Order matters here. "Someone else's water is already standing in this cell" has
                    // to be settled *before* "this is a drop", because the pool a waterfall pours
                    // into sits in exactly the cell that the drop test still sees as empty low
                    // ground. Testing for the drop first meant the spill was re-detected every tick,
                    // so the stream was created, removed and created again - water dancing from side
                    // to side and never settling.
                    if (there.FluidOverlapping(floor, level, FluidMath.eps) is FluidBody other
                        && other.slab != pool.slab) continue;

                    // A floor this far below the pool's own is a drop, not a continuation. Adopting
                    // it would stretch one slab - which has a single y0 - from the foot of the cliff
                    // up to the surface, filling the air along the cliff face with water. It becomes
                    // a waterfall instead.
                    float here_floor = pool.floors[cell];
                    if (here_floor - floor > cfg.SpillDrop)
                    {
                        spillScratch.Add(new Spill
                        {
                            from = pool,
                            cell = n,
                            floor = floor,
                            lip = Mathf.Max(here_floor, here.EdgeLip(d, bottom, level)),
                            top = level
                        });
                        continue;
                    }

                    boundaryScratch.Add(n);
                }
            }

            if (boundaryScratch.Count == 0)
            {
                if (pool.creeping.Count == 0 && pool.creep == 0f) return false;
                pool.creeping.Clear();
                pool.creepFloors.Clear();
                pool.creep = 0f;
                pool.contourDirty = true;
                return true;
            }

            // The water advances across the frontier rather than teleporting onto it. Below one full
            // cell this shows purely as a contour offset; on crossing, the cells are committed and a
            // new frontier opens up. The advance *is* the animation - a settled pool has no other
            // motion - so EdgeSpeed is a look-and-feel knob as much as a cost one.
            // The whole frontier ring advances together. Taking a fixed handful of cells per tick
            // and sorting them by coordinate - which is what the previous attempt at determinism
            // did - always picks the same side of the ring, so the pool grew as a long strip in one
            // direction instead of spreading. Committing the ring costs one retrace whatever its
            // size, so there is nothing to ration here.
            int room = cfg.MaxPoolCells - pool.CellCount;
            if (room <= 0)
            {
                pool.creeping.Clear();
                pool.creepFloors.Clear();
                pool.creep = 0f;
                return false;
            }

            frontierScratch.Clear();
            for (int i = 0; i < boundaryScratch.Count; i++)
            {
                Vector2Int n = boundaryScratch[i];
                if (FluidWorld.Scan(new Vector3Int(n.x, band, n.y), cfg).TryFloorBelow(level, out float f))
                    frontierScratch.Add(new Frontier { cell = n, floor = f });
            }
            if (frontierScratch.Count == 0) return false;

            // Order only matters when the ring will not fit in what is left of the pool's budget -
            // but with MaxPoolCells small, that is most of the time, so this path decides the shape.
            //
            // Lowest ground first, because water finds low places before high ones. Then *distance
            // from where the water was placed*, so what survives the cut is a ring rather than a
            // side. Sorting by raw coordinate here - which is what this did before - always kept the
            // same edge of the ring and the pool crawled away in one direction instead of spreading.
            if (frontierScratch.Count > room)
            {
                Vector2Int origin = pool.origin;
                frontierScratch.Sort((a, b) =>
                {
                    int c = a.floor.CompareTo(b.floor);
                    if (c != 0) return c;

                    long da = (long)(a.cell.x - origin.x) * (a.cell.x - origin.x)
                            + (long)(a.cell.y - origin.y) * (a.cell.y - origin.y);
                    long db = (long)(b.cell.x - origin.x) * (b.cell.x - origin.x)
                            + (long)(b.cell.y - origin.y) * (b.cell.y - origin.y);
                    c = da.CompareTo(db);
                    if (c != 0) return c;

                    // Equidistant cells are separated by a hash of their coordinates rather than by
                    // the coordinates themselves: still deterministic, but with no direction to it.
                    return Hash(a.cell).CompareTo(Hash(b.cell));
                });
                frontierScratch.RemoveRange(room, frontierScratch.Count - room);
            }

            pool.creeping.Clear();
            pool.creepFloors.Clear();
            for (int i = 0; i < frontierScratch.Count; i++)
            {
                pool.creeping.Add(frontierScratch[i].cell);
                // The frontier's floor is needed by the level solve, not just by the tracer: a
                // frontier cell holds water in proportion to how far it has been crossed.
                pool.creepFloors[frontierScratch[i].cell] = frontierScratch[i].floor;
            }

            pool.creep += cfg.EdgeSpeed * cfg.TickInterval;
            pool.contourDirty = true;

            if (pool.creep < 1f) return true;
            pool.creep = 0f;

            for (int i = 0; i < frontierScratch.Count; i++)
                pool.Add(frontierScratch[i].cell, frontierScratch[i].floor);

            pool.creeping.Clear();
            pool.creepFloors.Clear();
            return true;
        }

        // Moves settled pools out of the simulation. Nothing about the water changes - the slab is
        // left exactly as it is - so this is invisible in game and purely a matter of not paying for
        // scenery, and of not letting finished puddles use up the pool budget forever.
        private static void Retire()
        {
            for (int i = pools.Count - 1; i >= 0; i--)
            {
                FluidPool pool = pools[i];
                if (pool.idleTicks < cfg.IdleTicksToRetire) continue;
                if (IsStreamEndpoint(pool)) continue;   // still being fed, or still feeding

                pools.RemoveAt(i);
                dormant.Add(pool);
            }
        }

        private static bool IsStreamEndpoint(FluidPool pool)
        {
            for (int i = 0; i < streams.Count; i++)
                if (streams[i].from == pool || streams[i].to == pool) return true;
            return false;
        }

        // Turns each drop found this tick into a waterfall: a pool at the bottom to catch the water
        // and a standing column joining the two. Both are created once and then simply fed.
        private static void ResolveSpills()
        {
            // Deterministic order, lowest drop first. The boundary is walked from a hash set, so
            // without this the cell that gets to spill differs from tick to tick and the waterfall
            // wanders along the ledge.
            spillScratch.Sort((a, b) =>
            {
                int c = a.floor.CompareTo(b.floor);
                if (c != 0) return c;
                c = a.cell.x.CompareTo(b.cell.x);
                return c != 0 ? c : a.cell.y.CompareTo(b.cell.y);
            });

            for (int i = 0; i < spillScratch.Count; i++)
            {
                Spill spill = spillScratch[i];
                if (HasStream(spill.cell)) continue;
                // One waterfall per pool at a time: a ledge is not a row of parallel streams.
                if (HasStreamFrom(spill.from)) continue;
                if (pools.Count >= cfg.MaxPools || streams.Count >= cfg.MaxPools) continue;

                // Only the column is created here. The catching pool comes into being when the
                // water actually reaches the bottom - a puddle that appears the instant a spill is
                // detected is a puddle that formed before anything fell into it.
                // Top of the column is the source's own surface, not the lip it clears. Starting it
                // at the lip drew the waterfall beginning at ground level, with the water it comes
                // from floating unconnected above it.
                float top = Mathf.Max(spill.top, spill.lip + cfg.MeshStep);
                Slab column = FluidWorld.Create(spill.cell, spill.from.typeID,
                                                top - cfg.MeshStep, top, cfg);
                if (column == null) continue;

                streams.Add(new FluidStream
                {
                    slab = column,
                    cell = spill.cell,
                    from = spill.from,
                    to = null,
                    lip = spill.lip,
                    landing = spill.floor,
                    reachedY = top,
                    topY = top
                });
            }
            spillScratch.Clear();
        }

        private static bool HasStreamFrom(FluidPool pool)
        {
            for (int i = 0; i < streams.Count; i++)
                if (streams[i].from == pool) return true;
            return false;
        }

        private static bool HasStream(Vector2Int cell)
        {
            for (int i = 0; i < streams.Count; i++)
                if (streams[i].cell == cell) return true;
            return false;
        }

        // Runs each waterfall. A stream first grows downward from the lip at the same rate water spreads; only once
        // it has landed does it create the pool that catches it and start moving volume. It carries
        // solely what stands above the lip, so it stops on its own when its source falls below the
        // edge instead of siphoning a pool dry.
        private static void StepStreams()
        {
            for (int i = streams.Count - 1; i >= 0; i--)
            {
                FluidStream stream = streams[i];

                if (stream.slab == null || stream.slab.deleted
                    || stream.from.slab == null || stream.from.slab.deleted
                    || (stream.to != null && (stream.to.slab == null || stream.to.slab.deleted)))
                {
                    if (stream.slab != null && !stream.slab.deleted) FluidWorld.Remove(stream.slab);
                    streams.RemoveAt(i);
                    continue;
                }

                float top = stream.from.SolveLevel(CellArea);
                float head = top - stream.lip;

                if (float.IsNaN(top) || head <= FluidMath.eps)
                {
                    // Source dropped below the edge: the waterfall is over.
                    FluidWorld.Remove(stream.slab);
                    streams.RemoveAt(i);
                    continue;
                }

                // The column's head follows the surface it pours from, so lowering the source lowers
                // the top of the fall with it.
                stream.topY = Mathf.Max(top, stream.lip + cfg.MeshStep);

                if (!stream.Landed)
                {
                    stream.reachedY = Mathf.Max(stream.landing,
                                                stream.reachedY - cfg.EdgeSpeed * cfg.CellSize * cfg.TickInterval);
                    Draw(stream);
                    continue;
                }

                if (stream.to == null && !CatchPool(stream)) { streams.RemoveAt(i); continue; }

                float carried = Mathf.Min(cfg.FlowRate * cfg.TickInterval * CellArea,
                                          head * stream.from.wet.Count * CellArea);
                stream.from.volume -= carried;
                stream.to.volume += carried;
                stream.to.idleTicks = 0;

                float bottom = stream.to.SolveLevel(CellArea);
                if (float.IsNaN(bottom) || bottom < stream.to.LowestFloor()) bottom = stream.to.LowestFloor();

                // Hysteresis: torn down only when the lower pool is clearly above the lip, not at
                // the exact crossing, or the stream flickers on and off around the boundary.
                if (bottom >= stream.lip + cfg.MeshStep)
                {
                    FluidWorld.Remove(stream.slab);
                    streams.RemoveAt(i);
                    continue;
                }

                stream.reachedY = bottom;
                Draw(stream);
            }
        }

        private static void Draw(FluidStream stream)
        {
            if (!stream.NeedsRedraw(stream.topY, stream.reachedY, cfg.MeshStep)) return;
            FluidWorld.SetSpan(stream.slab, stream.reachedY - cfg.FloorBias, stream.topY, cfg, forceMesh: true);
            stream.MarkDrawn(stream.topY, stream.reachedY);
        }

        private static bool CatchPool(FluidStream stream)
        {
            if (pools.Count >= cfg.MaxPools) return false;

            FluidPool below = new FluidPool
            {
                typeID = stream.from.typeID,
                infinite = false,          // never a source, or a clifftop source breeds one per ledge
                sourceLevel = stream.landing,
                volume = 0f
            };
            below.origin = stream.cell;
            below.Add(stream.cell, stream.landing);

            Slab slab = FluidWorld.Create(stream.cell, stream.from.typeID,
                                          stream.landing, stream.landing + cfg.MeshStep, cfg);
            if (slab == null) return false;

            below.slab = slab;
            pools.Add(below);
            bySlab[slab] = below;
            stream.to = below;
            return true;
        }

        // Pushes the pool's state onto its slab. Both halves are guarded: the polygon is retraced
        // only when the cell set changed, and the height written only when it moved far enough to be
        // worth a mesh rebuild.
        private static void Sync(FluidPool pool, float level)
        {
            Slab slab = pool.slab;

            // Only the submerged cells are drawn. A pool that has reached up a slope keeps those dry
            // cells in its reach - it will cover them if it rises - but its slab stops at the
            // waterline instead of standing over dry ground.
            pool.CollectWet(level);
            if (pool.wet.Count == 0) return;

            // Rendered bottom only - the pool's stored floors stay exact, so the level solve and the
            // volume accounting are unaffected by the bias.
            float bottom = pool.LowestWetFloor(level) - cfg.FloorBias;

            if (pool.contourDirty || pool.creep > 0f || pool.wet.Count != pool.lastWetCount)
            {
                Vector2[] corners = FluidPool.TraceContour(pool.wet, cfg.CellSize, pool.creeping, pool.creep, cfg.CornerBevel);
                pool.contourDirty = false;
                pool.lastWetCount = pool.wet.Count;

                if (corners != null)
                {
                    FluidWorld.SetContour(slab, corners, bottom, level, cfg);
                    pool.MarkLevel(level);
                    return;
                }
            }

            if (pool.LevelChanged(level, cfg.MeshStep))
            {
                FluidWorld.SetSpan(slab, bottom, level, cfg, forceMesh: true);
                pool.MarkLevel(level);
            }
        }
    }
}
