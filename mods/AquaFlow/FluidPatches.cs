using System;
using HarmonyLib;
using UnityEngine;

namespace AquaFlow
{
    // How the sim finds out that anything happened. Nothing here decides flow; each hook only marks
    // a pool as worth re-examining, and FluidSim works out the rest on its next tick.
    //
    // These are the four ways a slab's occupancy of space can change: it appears, it disappears, its
    // footprint changes, or its height changes. Everything the game does to terrain - placing,
    // mining, Cut, Dig, Merge, Subdivide, BoardSlice, a network update - ends at one of them.
    //
    // Every hook body is wrapped in Guard. A throw from a Harmony postfix propagates into the method
    // it patched, so a bug in this mod does not misbehave - it breaks the game's own operation. That
    // is not hypothetical: adopting a pool inside the Initialize postfix threw on a slab whose
    // corners the constructor had not assigned yet, and the visible symptom was that placing water
    // produced no block at all. A mod may be wrong; it must not be load-bearing.
    internal static class Guard
    {
        // Per call site, not one global flag. A single flag meant only the very first exception of a
        // session was ever printed, so a hook that started failing later - the interesting case,
        // "it worked once and then stopped" - left no trace at all.
        private static readonly System.Collections.Generic.HashSet<string> reported =
            new System.Collections.Generic.HashSet<string>();

        public static void Run(string where, Action body)
        {
            if (!AquaFlowMod.Active) return;
            try
            {
                body();
            }
            catch (Exception e)
            {
                // Once per site: enough to diagnose, not enough to bury the log at 5 ticks a second.
                if (reported.Add(where))
                    Debug.LogError($"[AquaFlow] {where} threw and was contained. Water driven by this " +
                                   $"hook will not advance until the world is reloaded.\n{e}");
            }
        }
    }

    [HarmonyPatch(typeof(World), "Live")]
    public static class Patch_WorldLive
    {
        static void Postfix()
        {
            // Harmony patches outlive a mod being disabled in the manager - Mono cannot unload the
            // assembly - so the Active check inside Guard is what actually stops the sim.
            Guard.Run("World.Live", FluidSim.Tick);
        }
    }

    [HarmonyPatch(typeof(Slab), "Initialize")]
    public static class Patch_SlabInitialize
    {
        static void Postfix(Slab __instance) => Guard.Run("Slab.Initialize", () =>
        {
            World world = Lord.world;
            // World generation creates every ocean slab through here, and adopting those would hand
            // the sim the whole sea before the player has even spawned. Terrain born with the world
            // is left alone; it only matters once something disturbs it.
            if (world == null || world.loading_world || world.generating_world) return;

            // Initialize also runs from the parameterless Slab ctor path used by SetType and by the
            // network layer, where the type is filled in by the caller afterwards.
            if (__instance.type == null) return;

            // Queue only. Initialize runs from the constructor, so the slab has no corners yet and
            // anything that reads its footprint here throws - see the note on Guard.
            if (__instance.type.TYPE == SlabTypes.Fluid && !FluidWorld.internalEdit)
                FluidSim.QueueAdoption(__instance);

            if (!FluidWorld.internalEdit) Wake(__instance);
        });

        internal static void Wake(Slab slab)
        {
            if (slab == null || slab.corners == null) return;

            // Radius covers the slab's own footprint plus a ring around it: a block dropped into a
            // pool displaces it, and a block mined out of a dam matters to the water behind it.
            float radius = Mathf.Max(slab.bounds_x1 - slab.bounds_x0, slab.bounds_z1 - slab.bounds_z0) * 0.5f
                           + AquaFlowMod.Config.CellSize;
            FluidSim.WakeArea(slab.x, slab.y0, slab.y1, slab.z, radius);
        }
    }

    [HarmonyPatch(typeof(Slab), "Delete")]
    public static class Patch_SlabDelete
    {
        // Prefix, not postfix: Delete nulls out corners and sets ID to -1, so by the time it returns
        // there is no footprint left to derive a wake radius from.
        static void Prefix(Slab __instance) => Guard.Run("Slab.Delete", () =>
        {
            if (__instance.deleted) return;

            FluidSim.Forget(__instance);
            FluidWorld.Forget(__instance);
            if (!FluidWorld.internalEdit) Patch_SlabInitialize.Wake(__instance);
        });
    }

    [HarmonyPatch(typeof(Slab), "SetCorners")]
    public static class Patch_SlabSetCorners
    {
        static void Postfix(Slab __instance, bool __result) => Guard.Run("Slab.SetCorners", () =>
        {
            if (!__result || FluidWorld.internalEdit) return;
            Patch_SlabInitialize.Wake(__instance);
        });
    }

    [HarmonyPatch(typeof(Slab), "ForceSetHeight")]
    public static class Patch_SlabForceSetHeight
    {
        static void Postfix(Slab __instance) => Guard.Run("Slab.ForceSetHeight", () =>
        {
            if (FluidWorld.internalEdit) return;
            Patch_SlabInitialize.Wake(__instance);
        });
    }
}
