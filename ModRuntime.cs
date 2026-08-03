using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace Foliage.API
{
    public enum ModToggleOutcome
    {
        // The change took effect immediately - patches applied/reverted, OnLoad/OnDestroy ran.
        Applied,
        // The choice was written to modlist.json but can only take effect on the next launch.
        RequiresRestart,
        // Nothing was changed at all; Message says why.
        Blocked
    }

    public class ModToggleResult
    {
        public ModToggleOutcome Outcome;
        public string Message;
        // Mods other than the one the player clicked that were unloaded/loaded alongside it,
        // because they depend on it.
        public List<string> AffectedModIds = new List<string>();
    }

    // Owns the lifecycle of an individual mod: loading it into the running game and taking it back
    // out again. Mono can never actually unload an assembly, so "unload" here means undoing
    // everything the mod did - Harmony patches, event subscriptions, registry entries, UI windows -
    // and dropping the instance. The assembly itself stays resident, which is exactly what makes
    // re-enabling free: Assembly.LoadFrom on the same path hands back the very same Assembly object.
    //
    // The one thing that genuinely still needs a restart is swapping a mod's DLL on disk. Content
    // (blocks/cards/textures) does not: the manager is only reachable from the pre-world menu, and
    // entering a universe from there always runs Lord.LoadUniverse -> new Universe(), which resets
    // loaded_slabs/loaded_cards/loaded_textures and re-runs the injection postfixes. So a registry
    // that changed while the player was in the menu is simply what the next universe is built from.
    public static class ModRuntime
    {
        public static ModLoadEntry FindEntry(string modId)
            => FoliageLoadReport.Entries.FirstOrDefault(e => e.ModId == modId);

        public static ModToggleResult SetEnabled(string modId, bool enable)
        {
            // The player's choice is persisted regardless of whether it can be applied live -
            // "restart to apply" must still survive the restart it's asking for.
            FoliageHost.SetModEnabled(modId, enable);

            ModLoadEntry entry = FindEntry(modId);
            if (entry == null)
                return new ModToggleResult { Outcome = ModToggleOutcome.RequiresRestart, Message = "Mod folder appeared after launch - restart to load it" };

            // The dialog lives in the pre-world menu and Patch_MenuLive force-closes it the moment
            // anything starts loading, so this should be unreachable - it's here so that a future
            // caller from inside a world can't silently renumber slab IDs under a live save.
            if (Lord.playing_world)
                return new ModToggleResult { Outcome = ModToggleOutcome.RequiresRestart, Message = "Leave the world first - mods only toggle from the menu" };

            return enable ? Enable(entry) : Disable(entry);
        }

        private static ModToggleResult Disable(ModLoadEntry entry)
        {
            if (!entry.Loaded)
                return new ModToggleResult { Outcome = ModToggleOutcome.Applied, Message = "Mod disabled" };

            // Dependents go first: a mod that's mid-callback into a dependency it no longer has is
            // strictly worse than a mod that was cleanly taken down with it.
            List<ModLoadEntry> dependents = LoadedDependentsOf(entry.ModId);

            ModToggleResult result = new ModToggleResult { Outcome = ModToggleOutcome.Applied, Message = "Mod disabled" };
            foreach (ModLoadEntry dependent in dependents)
            {
                // Not marked disabled in modlist.json on purpose - the player didn't turn these off,
                // they just can't run without what the player did turn off. Re-enabling the
                // dependency and clicking them again brings them straight back.
                Unload(dependent, $"Unloaded with its dependency \"{entry.ModId}\"");
                result.AffectedModIds.Add(dependent.ModId);
            }

            Unload(entry);

            if (result.AffectedModIds.Count > 0)
                result.Message = "Disabled, along with " + string.Join(", ", result.AffectedModIds.ToArray());
            return result;
        }

        private static ModToggleResult Enable(ModLoadEntry entry)
        {
            if (entry.Loaded)
                return new ModToggleResult { Outcome = ModToggleOutcome.Applied, Message = "Mod enabled" };

            // Anything the resolver rejected for a reason other than "the player turned it off"
            // (bad manifest, duplicate id, wrong Foliage version) is still rejected now.
            if (entry.ResolveStatus != ModStatus.Ready && entry.ResolveStatus != ModStatus.Disabled && entry.ResolveStatus != ModStatus.MissingDependency)
                return new ModToggleResult { Outcome = ModToggleOutcome.Blocked, Message = entry.ResolveReason ?? entry.ResolveStatus.ToString() };

            if (entry.Manifest == null)
                return new ModToggleResult { Outcome = ModToggleOutcome.RequiresRestart, Message = "No manifest was read at launch - restart to load it" };

            foreach (ModDependency dep in entry.Manifest.Dependencies ?? new List<ModDependency>())
            {
                if (!dep.Required) continue;
                ModLoadEntry depEntry = FindEntry(dep.Id);
                if (depEntry == null || !depEntry.Loaded)
                    return new ModToggleResult { Outcome = ModToggleOutcome.Blocked, Message = $"Requires \"{dep.Id}\", which isn't loaded" };
                if (!ModVersionRange.Satisfies(depEntry.Manifest?.Version, dep.VersionRange))
                    return new ModToggleResult { Outcome = ModToggleOutcome.Blocked, Message = $"Requires \"{dep.Id}\" {dep.VersionRange}, found {depEntry.Manifest?.Version}" };
            }

            Load(entry.Manifest, entry);

            if (!entry.Loaded)
            {
                return new ModToggleResult
                {
                    Outcome = ModToggleOutcome.Blocked,
                    Message = entry.ErrorMessage != null ? $"Failed to load ({entry.FailedStage}): {entry.ErrorMessage}" : "Mod exposes no IFoliageMod type"
                };
            }

            return new ModToggleResult { Outcome = ModToggleOutcome.Applied, Message = "Mod enabled" };
        }

        // Every loaded mod that would be left with a dangling required dependency if modId went
        // away, transitively, returned so that dependents always precede what they depend on.
        private static List<ModLoadEntry> LoadedDependentsOf(string modId)
        {
            List<ModLoadEntry> ordered = new List<ModLoadEntry>();
            HashSet<string> doomed = new HashSet<string> { modId };

            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (ModLoadEntry candidate in FoliageLoadReport.Entries)
                {
                    if (!candidate.Loaded || doomed.Contains(candidate.ModId)) continue;

                    bool needsDoomed = (candidate.Manifest?.Dependencies ?? new List<ModDependency>())
                        .Any(d => d.Required && doomed.Contains(d.Id));
                    if (!needsDoomed) continue;

                    doomed.Add(candidate.ModId);
                    ordered.Add(candidate);
                    grew = true;
                }
            }

            ordered.Reverse();
            return ordered;
        }

        public static void Load(ModManifest manifest, ModLoadEntry entry)
        {
            entry.ModId = manifest.Id;
            entry.Manifest = manifest;
            entry.ResolveStatus = ModStatus.Ready;
            entry.ResolveReason = null;
            entry.FailedStage = null;
            entry.ErrorMessage = null;

            try
            {
                string[] dllFiles = manifest.AssemblyFile != null
                    ? new[] { Path.Combine(manifest.FolderPath, manifest.AssemblyFile) }
                    : Directory.GetFiles(manifest.FolderPath, "*.dll");

                // Temporary mods are loaded from a byte[] rather than from the file, because
                // LoadFrom keeps a handle open and Windows then refuses to delete the folder when
                // the player leaves the server - which is the one thing a temporary mod must do.
                // The cost is that each Load(byte[]) is a distinct assembly identity, so joining
                // the same modded server repeatedly accumulates copies in memory; Mono can't unload
                // them either way, and the alternative is undeletable files.
                //
                // For installed mods, LoadFrom returns the identical Assembly instance on a
                // re-enable rather than a second copy, so their statics survive a disable/enable cycle.
                entry.Assemblies = entry.IsTemporary
                    ? dllFiles.Select(f => Assembly.Load(File.ReadAllBytes(f))).ToList()
                    : dllFiles.Select(Assembly.LoadFrom).ToList();
                foreach (Assembly asm in entry.Assemblies)
                    FoliageHost.AssemblyToModId[asm] = manifest.Id;
            }
            catch (Exception ex)
            {
                entry.Assemblies = new List<Assembly>();
                entry.FailedStage = ModLoadStage.LoadAssembly;
                entry.ErrorMessage = ex.Message;
                Debug.LogError($"[Foliage] Mod \"{manifest.Id}\" failed to load its assembly: {ex}");
                return;
            }

            // Every mod gets its own Harmony instance so it can bring its own [HarmonyPatch]
            // classes (auto-applied here) or patch things manually from OnLoad() - and so that
            // disabling it can revert exactly its patches via UnpatchSelf(), touching nobody else's.
            entry.Harmony = new Harmony("com.monsler.foliage.mod." + manifest.Id);
            foreach (Assembly asm in entry.Assemblies)
            {
                try
                {
                    entry.Harmony.PatchAll(asm);
                }
                catch (Exception ex)
                {
                    entry.FailedStage = ModLoadStage.Patch;
                    entry.ErrorMessage = ex.Message;
                    Debug.LogError($"[Foliage] Mod \"{manifest.Id}\" failed to apply Harmony patches: {ex}");
                }
            }

            foreach (Assembly asm in entry.Assemblies)
                InstantiateModTypes(manifest, asm, entry);

            if (entry.Instance != null)
                Debug.Log($"[Foliage] Loaded mod \"{entry.Instance.Name}\" ({entry.Instance.Version}) [{manifest.Id}]");
        }

        private static void InstantiateModTypes(ModManifest manifest, Assembly asm, ModLoadEntry entry)
        {
            IEnumerable<Type> types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t != null);
            }

            foreach (Type kind in types.Where(t => typeof(IFoliageMod).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract))
            {
                IFoliageMod userMod;
                try
                {
                    userMod = (IFoliageMod)Activator.CreateInstance(kind);
                    if (userMod is FoliageMod foliageMod) foliageMod.Harmony = entry.Harmony;
                }
                catch (Exception ex)
                {
                    entry.FailedStage = ModLoadStage.Instantiate;
                    entry.ErrorMessage = ex.Message;
                    Debug.LogError($"[Foliage] Mod \"{manifest.Id}\" failed to instantiate {kind}: {ex}");
                    continue;
                }

                try
                {
                    FoliageHost.RegisterMod(manifest.Id, userMod);
                    entry.Instances.Add(userMod);
                    userMod.OnLoad();
                    entry.Instance = userMod;
                    entry.Loaded = true;
                }
                catch (Exception ex)
                {
                    entry.FailedStage = ModLoadStage.OnLoad;
                    entry.ErrorMessage = ex.Message;
                    Debug.LogError($"[Foliage] Mod \"{manifest.Id}\" threw in OnLoad(): {ex}");
                }
            }
        }

        // Reverts everything Load() and the mod itself put into the running game. Deliberately
        // best-effort per step: one mod throwing from OnDestroy() must not leave its patches applied
        // or its event handlers subscribed.
        public static void Unload(ModLoadEntry entry, string reason = "Disabled by user")
        {
            if (entry == null) return;

            foreach (IFoliageMod instance in entry.Instances)
            {
                try { instance.OnDestroy(); }
                catch (Exception ex) { Debug.LogError($"[Foliage] Mod \"{entry.ModId}\" threw in OnDestroy(): {ex}"); }
            }

            // Before Harmony: a handler firing into a half-unpatched mod is the exact race this
            // ordering exists to avoid.
            FoliageEvents.UnsubscribeMod(
                new HashSet<Assembly>(entry.Assemblies ?? new List<Assembly>()),
                new HashSet<object>(entry.Instances.Cast<object>()));

            try { entry.Harmony?.UnpatchSelf(); }
            catch (Exception ex) { Debug.LogError($"[Foliage] Mod \"{entry.ModId}\" failed to revert its Harmony patches: {ex}"); }

            FoliageNetwork.UnregisterMod(entry.ModId);
            FoliageRegistry.UnregisterMod(entry.ModId);
            FoliageHost.UnregisterMod(entry.ModId, entry.Instances);

            entry.Harmony = null;
            entry.Instances.Clear();
            entry.Instance = null;
            entry.Loaded = false;
            entry.FailedStage = null;
            entry.ErrorMessage = null;
            entry.ResolveStatus = ModStatus.Disabled;
            entry.ResolveReason = reason;

            Debug.Log($"[Foliage] Unloaded mod \"{entry.ModId}\"");
        }
    }
}
