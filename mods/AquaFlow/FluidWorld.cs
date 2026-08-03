using System.Collections.Generic;
using UnityEngine;

namespace AquaFlow
{
    // Everything that touches game state: reading columns out of the chunk grid, and reshaping or
    // creating fluid slabs. The simulation in FluidSim never talks to Slab/World directly.
    public static class FluidWorld
    {
        private const int chunk_size = 8;

        // Raised while the sim is the one reshaping the world. FluidPatches watches the same slab
        // lifecycle hooks it uses to notice players building and digging, so without this every
        // transfer the sim makes would wake the cells around it a second time and the queue would
        // never drain. It also keeps sim-spawned slabs from being mistaken for player-placed sources.
        public static bool internalEdit;

        private static readonly Dictionary<Vector3Int, ColumnScan> cache = new Dictionary<Vector3Int, ColumnScan>();
        private static readonly Stack<ColumnScan> pool = new Stack<ColumnScan>();
        private static readonly HashSet<Slab> seen = new HashSet<Slab>();

        // The y span each slab's mesh was last built for. The slab's real y0/y1 may already have
        // moved past it - by less than cfg.MeshStep - and that gap is the whole point.
        //
        // Slab.UpdateMesh() marks a render group of the slab's MeshChunk dirty, and a MeshChunk is
        // 64x128x64 world units (MeshChunk.cs:8-10). Rebuilding it walks every slab in that group
        // (MeshChunk.cs:184+), and the game only allows five such rebuilds per frame
        // (MeshChunk.max_updates). Water changing height every tick therefore saturates that budget
        // with enormous rebuilds - which is the stutter, and why it tracked how much water was
        // moving rather than how much water existed.
        //
        // The cheap path the engine does have, GetSkippedMovedMesh, only translates existing
        // vertices (Slab.cs:1594) - it cannot express a height change - so spreading water cannot
        // use it. Rebuilding less often is the lever that remains.
        private static readonly Dictionary<Slab, Vector2> meshedSpan = new Dictionary<Slab, Vector2>();

        // Called once per tick. Scans are only valid within the tick that produced them, because the
        // tick itself reshapes the slabs they describe.
        public static void BeginTick()
        {
            foreach (ColumnScan scan in cache.Values)
            {
                scan.Clear();
                pool.Push(scan);
            }
            cache.Clear();
        }

        public static void Reset()
        {
            BeginTick();
            pool.Clear();
            meshedSpan.Clear();
        }

        // Called when a body stops changing. The last move before a pool settles is almost always
        // smaller than MeshStep, so without this the final shape would never reach the screen and
        // every pool would come to rest looking very slightly wrong.
        public static void FlushMesh(Slab slab)
        {
            if (slab == null || slab.deleted) return;
            if (!meshedSpan.TryGetValue(slab, out Vector2 meshed)) return;
            if (meshed.x == slab.y0 && meshed.y == slab.raw_y1) return;

            meshedSpan[slab] = new Vector2(slab.y0, slab.raw_y1);
            slab.UpdateMesh();
        }

        public static void Forget(Slab slab) => meshedSpan.Remove(slab);

        public static ColumnScan Scan(Vector3Int key, FluidConfig cfg)
        {
            if (cache.TryGetValue(key, out ColumnScan cached)) return cached;

            ColumnScan scan = pool.Count > 0 ? pool.Pop() : new ColumnScan();
            cache[key] = scan;

            World world = Lord.world;
            Vector2Int cell = new Vector2Int(key.x, key.z);
            float centerY = FluidMath.BandCenter(key.y);
            float bottom = centerY - cfg.ScanDepth;
            float top = centerY + cfg.ScanDepth;
            scan.bandBottom = bottom;

            Vector2 center = FluidMath.CenterOf(cell, cfg.CellSize);
            float half = cfg.CellSize * 0.5f;

            // A cell is one unit wide against 8-unit chunks, so this is normally a single chunk
            // column; the loop only widens if CellSize was raised past a chunk boundary.
            int cx0 = Mathf.FloorToInt((center.x - half) / chunk_size);
            int cx1 = Mathf.FloorToInt((center.x + half) / chunk_size);
            int cz0 = Mathf.FloorToInt((center.y - half) / chunk_size);
            int cz1 = Mathf.FloorToInt((center.y + half) / chunk_size);
            int cy0 = Mathf.FloorToInt(bottom / chunk_size);
            int cy1 = Mathf.FloorToInt(top / chunk_size);

            seen.Clear();
            float staticArea = cfg.CellSize * cfg.CellSize * cfg.StaticBodyArea;

            for (int cy = cy0; cy <= cy1; cy++)
            for (int cxi = cx0; cxi <= cx1; cxi++)
            for (int czi = cz0; czi <= cz1; czi++)
            {
                Chunk chunk = world.GetChunk(cxi, cy, czi);
                if (chunk?.slabs == null) continue;

                foreach (KeyValuePair<Slab, List<int>> entry in chunk.slabs)
                {
                    Slab slab = entry.Key;
                    if (slab.deleted || slab.corners == null) continue;
                    if (slab.y1 < bottom || slab.y0 > top) continue;
                    if (!seen.Add(slab)) continue;

                    bool fluid = slab.type.TYPE == SlabTypes.Fluid;
                    if (!fluid && !slab.type.touchable) continue;

                    // Fluid is only ever sampled at the centre - a body is "in" the cell it fills,
                    // and a puddle clipping an edge is the neighbouring cell's business. Solids need
                    // the edge samples too, so a wall standing on a cell boundary is seen as the
                    // barrier it is rather than as terrain belonging to neither side.
                    byte samples = 0;
                    for (int s = fluid ? 0 : 4; s >= 0; s--)
                    {
                        if (s == 0)
                        {
                            if (slab.BoundsOverlap(center.x, center.y) && slab.OverlapXZ(center.x, center.y))
                                samples |= 1;
                            continue;
                        }

                        Vector2Int dir = FluidMath.directions[s - 1];
                        float ex = center.x + dir.x * half;
                        float ez = center.y + dir.y * half;

                        // Probed on both sides of the boundary, not on it. The edge midpoint lies
                        // exactly on a cell edge, and a point-in-polygon test against a wall whose
                        // own face lies on that same line is a coin toss - which is how water walked
                        // through obstacles. Nudging inwards catches a wall filling this cell,
                        // outwards catches one filling the neighbour, and the line itself is covered
                        // by both.
                        const float nudge = 0.02f;
                        if (Covers(slab, ex - dir.x * nudge, ez - dir.y * nudge)
                            || Covers(slab, ex + dir.x * nudge, ez + dir.y * nudge))
                            samples |= (byte)(1 << s);
                    }

                    if (samples == 0) continue;

                    if (fluid)
                    {
                        scan.fluids.Add(new FluidBody
                        {
                            slab = slab,
                            isStatic = slab.CalculateSurfaceArea() > staticArea
                        });
                    }
                    else
                    {
                        scan.solids.Add(new SolidSpan(slab.y0, slab.y1, samples));
                    }
                }
            }

            scan.solids.Sort((a, b) => a.y0.CompareTo(b.y0));
            scan.fluids.Sort((a, b) => a.y0.CompareTo(b.y0));
            return scan;
        }

        private static bool Covers(Slab slab, float x, float z)
            => slab.BoundsOverlap(x, z) && slab.OverlapXZ(x, z);

        // Drops a cell's cached scan so a caller that just reshaped it re-reads the truth instead of
        // the state from before its own write.
        public static void Invalidate(Vector3Int key)
        {
            if (cache.TryGetValue(key, out ColumnScan scan))
            {
                scan.Clear();
                pool.Push(scan);
                cache.Remove(key);
            }
        }

        // Resizes a fluid slab in place. Chunk membership is keyed by the y span, so the slab has to
        // leave the chunk grid before the span changes and re-enter after.
        public static void SetSpan(Slab slab, float y0, float y1, FluidConfig cfg, bool forceMesh = false)
        {
            World world = Lord.world;
            internalEdit = true;
            try
            {
                // Chunk membership is a pure function of bounds_x/z - which never change, our
                // footprint is a fixed square - and of the slab's y span in units of Chunk.size.
                // Water usually moves a fraction of a unit, so the span is usually identical and
                // both calls below are two triple-nested chunk walks that re-register the slab
                // exactly where it already was. Skipping them is most of the per-column cost of a
                // tick, and it is the reason the stutter tracked how much water was moving.
                bool rechunk = !SameChunkSpan(slab.y0, slab.raw_y1, y0, y1);

                if (rechunk) world.RemoveFromChunks(slab);
                slab.y0 = y0;

                // raw_y1, not the y1 property, and this is a performance fix rather than a style
                // choice. The setter calls World.FindNewRecordSlab() whenever the shrinking slab
                // happens to be the world's tallest, and that walks every slab in the world. Water
                // placed up high becomes the record slab, so each tick of it draining cost a full
                // world scan per column - which is what made the camera lurch when a lot of water
                // was in motion. record_slab only feeds world_height_limit (World.cs:508), so
                // raising it when we grow and leaving it alone when we shrink is accurate enough.
                // Load.cs:487 assigns raw_y1 the same way.
                slab.raw_y1 = y1;
                if (slab.raw_grounded && (world.record_slab == null || y1 > world.record_slab.y1))
                    world.record_slab = slab;
                // Slab.Live() lerps uv_offset.y towards y0 whenever they differ, which both animates
                // the texture as if the block were rising and keeps ShouldLive() true forever - a
                // permanent per-frame cost on every puddle. Water that moved because the sim moved it
                // has no settling animation to play.
                slab.uv_offset.y = y0;
                if (rechunk) world.AddToChunks(slab);
                RefreshMass(slab);
                // Fluid must not be subject to Slab gravity: an ungrounded slab accelerates downwards
                // on its own and would fight the sim for control of y0. Guarded because the setter
                // does real work (ShouldLive, living-set and record bookkeeping) even when the value
                // is unchanged, and this runs for every column every tick.
                if (!slab.raw_grounded) slab.grounded = true;

                // The geometry above is always exact - collision, buoyancy and the sim's own volume
                // accounting read y0/y1 directly, so nothing drifts. Only the *mesh* is allowed to
                // lag, and never by more than MeshStep.
                if (forceMesh || rechunk || !meshedSpan.TryGetValue(slab, out Vector2 meshed)
                    || Mathf.Abs(meshed.x - y0) >= cfg.MeshStep
                    || Mathf.Abs(meshed.y - y1) >= cfg.MeshStep)
                {
                    meshedSpan[slab] = new Vector2(y0, y1);
                    slab.UpdateMesh();
                }
            }
            finally
            {
                internalEdit = false;
            }
        }

        // Both spans are tested with FloorToInt and with the C# cast, because World.AddToChunks
        // truncates (World.cs:2463) where World.RemoveFromChunks floors (World.cs:2796). They agree
        // above y=0 and disagree below it; requiring both to be unchanged means the skip is correct
        // whichever of the two the game would have used.
        private static bool SameChunkSpan(float oldY0, float oldY1, float newY0, float newY1)
        {
            const float size = chunk_size;
            return Mathf.FloorToInt(oldY0 / size) == Mathf.FloorToInt(newY0 / size)
                && Mathf.FloorToInt(oldY1 / size) == Mathf.FloorToInt(newY1 / size)
                && (int)(oldY0 / size) == (int)(newY0 / size)
                && (int)(oldY1 / size) == (int)(newY1 / size);
        }

        // Reshapes a pool's slab: new footprint and new y span in one write, one mesh rebuild. This
        // is the call that makes v2 affordable - a pool that grew by fifty cells pays exactly what a
        // pool that grew by one pays.
        public static void SetContour(Slab slab, Vector2[] corners, float y0, float y1, FluidConfig cfg)
        {
            World world = Lord.world;
            internalEdit = true;
            try
            {
                world.RemoveFromChunks(slab);
                slab.y0 = y0;
                slab.raw_y1 = y1;
                slab.uv_offset.y = y0;

                // legal_check off: the contour is a traced cell boundary, already simple and
                // clockwise. update_network off because SetCorners would send a slab whose height we
                // are still in the middle of writing; UpdateMesh below sends the finished one.
                if (!slab.SetCorners(corners, legal_check: false, update_network: false))
                {
                    // Refused - keep the slab consistent with the chunk grid rather than leaving it
                    // half-updated, and let the next tick try again.
                    world.AddToChunks(slab);
                    return;
                }

                if (slab.raw_grounded && (world.record_slab == null || y1 > world.record_slab.y1))
                    world.record_slab = slab;

                RefreshMass(slab);
                if (!slab.raw_grounded) slab.grounded = true;
                meshedSpan[slab] = new Vector2(y0, y1);
                slab.UpdateMesh();
            }
            finally
            {
                internalEdit = false;
            }
        }

        public static Slab Create(Vector2Int cell, int typeID, float y0, float y1, FluidConfig cfg)
        {
            World world = Lord.world;
            Vector2 center = FluidMath.CenterOf(cell, cfg.CellSize);

            internalEdit = true;
            try
            {
                Slab slab = world.SpawnSlab(typeID, y0, y1, center.x, center.y);
                if (slab == null) return null;

                // legal_check off because the shape is a known-good axis-aligned square, and
                // update_network off because UpdateMesh below sends the finished slab once rather
                // than sending a half-built one here and a corrected one a moment later.
                if (!slab.SetCorners(FluidMath.SquareCorners(cell, cfg.CellSize), legal_check: false, update_network: false))
                {
                    slab.Delete(do_drops: false, show_particles: false, update_network: false);
                    return null;
                }

                slab.uv_offset.y = y0;
                RefreshMass(slab);
                slab.grounded = true;
                meshedSpan[slab] = new Vector2(y0, y1);
                slab.UpdateMesh();
                return slab;
            }
            finally
            {
                internalEdit = false;
            }
        }

        public static void Remove(Slab slab)
        {
            meshedSpan.Remove(slab);
            internalEdit = true;
            try
            {
                // do_drops false on both counts: draining water is not a mining event, and GiveDrops
                // would spawn slab cards for every sliver the sim cleans up.
                slab.Delete(do_drops: false, show_particles: false, update_network: true);
            }
            finally
            {
                internalEdit = false;
            }
        }

        // Slab.UpdateMass() is the game's version of this, but it interprets any shrink as damage -
        // it calls DealDamage and accumulates droppable_mass. Water losing height is not being mined,
        // so the mass is recomputed directly and health pinned to full instead.
        private static void RefreshMass(Slab slab)
        {
            slab.mass = slab.CalculateSurfaceArea() * (slab.y1 - slab.y0);
            slab.droppable_mass = 0f;
            slab.health = slab.maxhealth;
        }
    }
}
