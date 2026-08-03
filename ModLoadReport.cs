using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;

namespace Foliage.API
{
    public enum ModLoadStage
    {
        LoadAssembly,
        Patch,
        Instantiate,
        OnLoad
    }

    // One entry per discovered mod folder - populated by the resolver (rejected mods) and by the
    // loader (mods that made it to Ready). The mod manager dialog reads this directly, so it always
    // reflects the outcome of the most recent load, not just what's currently running.
    public class ModLoadEntry
    {
        public string ModId;
        public ModManifest Manifest;
        public bool Loaded;
        public ModStatus ResolveStatus;
        public string ResolveReason;
        public ModLoadStage? FailedStage;
        public string ErrorMessage;
        // The mod's primary instance, kept for the details panel. Instances is the complete set -
        // one mod folder may define several IFoliageMod types, and all of them have to be taken
        // down together when the mod is disabled.
        public IFoliageMod Instance;
        public List<IFoliageMod> Instances = new List<IFoliageMod>();

        // Live handles the runtime needs to undo the load: the mod's own Harmony instance to
        // UnpatchSelf(), and its assemblies to sweep event subscriptions by.
        public Harmony Harmony;
        public List<Assembly> Assemblies = new List<Assembly>();

        // True for a mod downloaded from a server into Mods_Temp. It's loaded from memory rather
        // than from disk so its files stay deletable, and it is unloaded and erased when the player
        // leaves that server.
        public bool IsTemporary;
    }

    public static class FoliageLoadReport
    {
        public static List<ModLoadEntry> Entries = new List<ModLoadEntry>();
    }
}
