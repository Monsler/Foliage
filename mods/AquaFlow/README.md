# AquaFlow

Flowing water for VOIMA, on top of the Foliage mod loader.

Vanilla `Fluid` only does buoyancy (`Fluid.Float`) — water never moves. AquaFlow adds the missing
half: water spreads, fills holes, pours over ledges and settles.

## The model

A connected body of water is one **pool**, backed by exactly one `Slab`.

That is the whole design, and it follows from what a slab is. A slab has a single `y1` across its
entire polygon — which is precisely what a still body of water is: **one surface level**. Depth
varies across a pool because the floor under each cell varies, so the level is *solved* from the
pool's volume rather than stored.

Spreading is therefore not "hand water to the neighbour" but "the surface rose, so these cells are
under it" — a flood fill against the solved level. A pool is at equilibrium by construction, because
one surface level is what equilibrium means. There is no per-cell equalisation to converge and no
long tail of ever-smaller transfers.

Water pouring into a hole needs no rule of its own: the hole's floor is far below the level, so
joining it adds capacity and the level drops.

### Why not one slab per cell

That was v1, and it could not be afforded. Every slab is appended to a `MeshGroup`'s flat slab list
for a **64×128×64** region (`MeshChunk.cs:8-10`), and any change rebuilds that whole group's vertex
buffers — five rebuilds per frame at most (`MeshChunk.max_updates`). A hundred-cell puddle meant a
hundred of those, which hung the renderer outright.

With one slab per pool, growing by fifty cells costs the same single `SetCorners` and `UpdateMesh`
as growing by one. Cost scales with how many pools are *moving*, not with how much area they cover.
It is also how VOIMA wants to be used: few slabs, arbitrary polygons.

### Shape

The pool's outline is traced from its cell set, and two things keep it from looking rasterised:

- collinear sides are merged, so a straight bank fifty cells long is **one wall**, not fifty;
- convex right angles can be chamfered by `CornerBevel`, off by default. Only convex ones —
  chamfering a reflex corner would push water into the bank it wraps;
- each boundary side is offset outward *individually* by how far the water has crept across it, so
  the edge advances smoothly onto non-integer coordinates instead of snapping a cell at a time. Per
  side, so water creeping into open ground does not also push the sides that are against a wall.

### Waterfalls

A steady waterfall is not a falling object — it is a **standing column**. So a spill is one slab, one
cell wide, from the lip it pours over down to whatever it lands in, redrawn only when one of those
two ends moves. For a settled waterfall that is never.

The column runs from the surface of the pool it pours from — the level of the source block — down to
what it lands on, not from the lip it clears; starting at the lip drew the fall beginning at ground
level with its own source floating above it.

Forming one is the exception: the column grows downward at `EdgeSpeed`, and the pool that catches it
is only created once the water has actually arrived — a catching pool made the
instant a spill is detected is a puddle that formed before anything fell into it.

This is also what stops a pool swallowing a cliff: a neighbour whose floor is more than `SpillDrop`
lower is a drop, not a continuation. Adopting it would stretch one slab — with its single `y0` —
from the foot of the cliff to the surface, filling the air along the cliff face.

A catching pool is never a source, however it is fed, or a source on a clifftop would breed one at
the bottom, and so on down every ledge.

### World generation is left alone

`Patch_SlabInitialize` ignores everything created while `loading_world || generating_world`, and any
fluid slab with a footprint over `CellSize² × StaticBodyArea` is terrain-scale water that is never
adopted. Sea level never moves, and loading a world with an ocean costs nothing.

### Settled water is retired

A pool that has not grown or changed level for `IdleTicksToRetire` ticks leaves the simulation; its
slab stays in the world untouched. Without this, pools accumulate for the whole session, `MaxPools`
fills up and newly placed water is never adopted at all — it just sits there as an ordinary block.
Digging or building nearby wakes a retired pool straight back up.

### Multiplayer

The sim runs only where `Net.author` is true. `FluidWorld.SetSpan` / `SetContour` end in
`Slab.UpdateMesh()`, which is exactly the call that emits `UpdateSlab`, so clients receive the result
without a packet type of our own.

### Failure containment

Every Harmony hook body runs inside `Guard`. A throw from a postfix propagates into the method it
patched, so a bug here does not merely misbehave — it breaks the game's own operation. That is not
hypothetical: adopting a pool inside the `Initialize` postfix threw on a slab whose corners the
constructor had not assigned yet, and the symptom was that placing water produced **no block at
all**. A mod may be wrong; it must not be load-bearing.

## Config

Written to `Foliage/Configs/AquaFlow/config.json` on first run. Rates are per second, so changing
`TickInterval` changes smoothness, not speed.

| Key | Default | Meaning |
| --- | --- | --- |
| `TickInterval` | `0.2` | Seconds per tick (5/s, as Minecraft runs water). |
| `CellSize` | `1.0` | Flood-fill grid. Anything built smaller than this is invisible to it — at `2`, water would not enter a 1×1 gap. |
| `FlowRate` | `1.5` | Volume a source adds per second, in cell-areas of depth. |
| `MaxPoolCells` | `40` | Largest area one pool may cover. This is what bounds an infinite source. |
| `MaxPools` | `64` | Pools simulated at once — also the cap on water slabs the mod adds. |
| `IdleTicksToRetire` | `25` | Ticks of stillness before a pool leaves the simulation. |
| `EdgeSpeed` | `2.0` | Cells per second water advances — sideways, and downward while a fall forms. |
| `CornerBevel` | `0` | Fraction of a cell cut off each convex corner. Off — it read as rounded rather than as water. |
| `SpillDrop` | `0.75` | A neighbouring floor lower than this becomes a waterfall, not more pool. |
| `FloorBias` | `0.03` | How far the water's underside is sunk into its floor, to stop z-fighting. |
| `MeshStep` | `0.125` | How far the surface may move before the mesh is rebuilt. |
| `InfiniteSources` | `true` | Minecraft source blocks. With it off, a placed slab's volume is all there will ever be. |
| `ScanDepth` | `10` | How far a column scan looks for a floor. |
| `StaticBodyArea` | `4.0` | Footprint over `CellSize² ×` this is sea or lake — never simulated. |

## Building and installing

```sh
dotnet build            # from mods/AquaFlow
```

Then copy `manifest.json` and `bin/Debug/AquaFlow.dll` into `<game>/Mods/AquaFlow/`.

## Known limits

- **No sloped surface.** A slab is a prism: one `y0` and one `y1` across its entire polygon, so the
  water surface cannot be tilted at all. Minecraft's sloping flow is not expressible here without
  stacking extra slabs per pool. Only the outline is softened, never the surface.
- **Holes.** A pool grown around a pillar would need a polygon with a hole, which one slab cannot
  express. Only the outer loop is kept, so the water covers the pillar. Invisible when the obstacle
  is shorter than the surface; visible when it is taller.
- **No free fall.** A steady stream is a standing column, which is right for a waterfall but not for
  a single bucket tipped into the air — that lands rather than falls.
- Cells sample their contents at five points (centre plus edge midpoints), not by area. A very thin
  diagonal wall can still leak.
- Pools never merge. Two that grow into each other stay separate slabs sitting at the same level.
- Water reaching a sea is absorbed; the sea's volume is not tracked.
