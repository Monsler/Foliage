using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Foliage.API
{
    public enum ModStatus
    {
        Ready,
        Disabled,
        InvalidManifest,
        DuplicateId,
        IncompatibleFoliageVersion,
        MissingDependency,
        IncompatibleDependency,
        CyclicDependency
    }

    public class ModResolution
    {
        public ModManifest Manifest;
        public ModStatus Status;
        public string Reason;
    }

    public class ModResolveReport
    {
        public List<ModManifest> LoadOrder = new List<ModManifest>();
        public List<ModResolution> All = new List<ModResolution>();
    }

    // Reads every Mods/<modid>/manifest.json, resolves dependencies/load order, and decides
    // which mods are safe to load - all before any mod assembly is touched.
    public static class ModResolver
    {
        public static ModResolveReport Resolve(string modsFolder, string currentFoliageVersion, ISet<string> disabledIds)
        {
            ModResolveReport report = new ModResolveReport();
            if (!Directory.Exists(modsFolder)) return report;

            Dictionary<string, ModResolution> resolutions = new Dictionary<string, ModResolution>();

            foreach (string dir in Directory.GetDirectories(modsFolder))
            {
                string manifestPath = Path.Combine(dir, "manifest.json");
                if (!File.Exists(manifestPath)) continue;

                ModManifest manifest;
                try
                {
                    manifest = ModManifest.Load(manifestPath);
                }
                catch (Exception ex)
                {
                    report.All.Add(new ModResolution
                    {
                        Manifest = new ModManifest { Id = Path.GetFileName(dir), Name = Path.GetFileName(dir), FolderPath = dir },
                        Status = ModStatus.InvalidManifest,
                        Reason = "Failed to parse manifest.json: " + ex.Message
                    });
                    continue;
                }

                if (string.IsNullOrWhiteSpace(manifest.Id))
                {
                    report.All.Add(new ModResolution { Manifest = manifest, Status = ModStatus.InvalidManifest, Reason = "manifest.json is missing \"id\"" });
                    continue;
                }

                if (resolutions.ContainsKey(manifest.Id))
                {
                    report.All.Add(new ModResolution { Manifest = manifest, Status = ModStatus.DuplicateId, Reason = $"Another mod folder already uses id \"{manifest.Id}\"" });
                    continue;
                }

                resolutions[manifest.Id] = new ModResolution { Manifest = manifest, Status = ModStatus.Ready, Reason = null };
            }

            foreach (string id in disabledIds ?? new HashSet<string>())
            {
                if (resolutions.TryGetValue(id, out ModResolution res))
                {
                    res.Status = ModStatus.Disabled;
                    res.Reason = "Disabled by user";
                }
            }

            foreach (ModResolution res in resolutions.Values)
            {
                if (res.Status != ModStatus.Ready) continue;
                if (!ModVersionRange.Satisfies(currentFoliageVersion, res.Manifest.FoliageVersion))
                {
                    res.Status = ModStatus.IncompatibleFoliageVersion;
                    res.Reason = $"Requires Foliage {res.Manifest.FoliageVersion}, running {currentFoliageVersion}";
                }
            }

            foreach (ModResolution res in resolutions.Values)
            {
                if (res.Status != ModStatus.Ready) continue;

                foreach (ModDependency dep in res.Manifest.Dependencies ?? new List<ModDependency>())
                {
                    bool present = resolutions.TryGetValue(dep.Id, out ModResolution depRes) && depRes.Status == ModStatus.Ready;

                    if (!present)
                    {
                        if (!dep.Required) continue;
                        res.Status = ModStatus.MissingDependency;
                        res.Reason = $"Missing required dependency \"{dep.Id}\" ({dep.VersionRange})";
                        break;
                    }

                    if (!ModVersionRange.Satisfies(depRes.Manifest.Version, dep.VersionRange))
                    {
                        if (!dep.Required) continue;
                        res.Status = ModStatus.IncompatibleDependency;
                        res.Reason = $"Requires \"{dep.Id}\" {dep.VersionRange}, found {depRes.Manifest.Version}";
                        break;
                    }
                }
            }

            List<string> ready = resolutions.Values.Where(r => r.Status == ModStatus.Ready).Select(r => r.Manifest.Id).ToList();
            Dictionary<string, HashSet<string>> mustLoadBefore = ready.ToDictionary(id => id, id => new HashSet<string>());

            void AddEdge(string before, string after)
            {
                if (mustLoadBefore.ContainsKey(after) && mustLoadBefore.ContainsKey(before))
                    mustLoadBefore[after].Add(before);
            }

            foreach (string id in ready)
            {
                ModManifest manifest = resolutions[id].Manifest;
                foreach (ModDependency dep in manifest.Dependencies ?? new List<ModDependency>())
                    AddEdge(dep.Id, id);
                foreach (string afterId in manifest.LoadAfter ?? new List<string>())
                    AddEdge(afterId, id);
                foreach (string beforeId in manifest.LoadBefore ?? new List<string>())
                    AddEdge(id, beforeId);
            }

            List<string> sorted = new List<string>();
            Dictionary<string, int> visitState = new Dictionary<string, int>(); // 0=unvisited 1=visiting 2=done
            bool hasCycle = false;

            void Visit(string id)
            {
                visitState.TryGetValue(id, out int state);
                if (state == 2) return;
                if (state == 1) { hasCycle = true; return; }

                visitState[id] = 1;
                foreach (string prerequisite in mustLoadBefore[id])
                    Visit(prerequisite);
                visitState[id] = 2;
                sorted.Add(id);
            }

            foreach (string id in ready) Visit(id);

            if (hasCycle)
            {
                foreach (string id in ready)
                {
                    resolutions[id].Status = ModStatus.CyclicDependency;
                    resolutions[id].Reason = "Cyclic dependency / load-order constraint among enabled mods";
                }
            }
            else
            {
                report.LoadOrder = sorted.Select(id => resolutions[id].Manifest).ToList();
            }

            report.All.AddRange(resolutions.Values);
            return report;
        }
    }
}
