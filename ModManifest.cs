using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;

namespace Foliage.API
{
    public class ModDependency
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("version")]
        public string VersionRange { get; set; } = "*";

        [JsonProperty("required")]
        public bool Required { get; set; } = true;
    }

    public class ModManifest
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("version")]
        public string Version { get; set; } = "1.0.0";

        [JsonProperty("author")]
        public string Author { get; set; } = "Unknown";

        [JsonProperty("description")]
        public string Description { get; set; } = "";

        [JsonProperty("repoUrl")]
        public string RepoUrl { get; set; } = "";

        [JsonProperty("foliageVersion")]
        public string FoliageVersion { get; set; } = "*";

        // Optional explicit dll file name relative to the mod folder. If omitted, every *.dll in the folder is loaded.
        [JsonProperty("assembly")]
        public string AssemblyFile { get; set; }

        // Icon file name relative to the mod folder, shown in the mod manager dialog. Defaults to
        // "icon.png" if the file exists; otherwise no icon is shown.
        [JsonProperty("icon")]
        public string Icon { get; set; } = "icon.png";

        [JsonProperty("dependencies")]
        public List<ModDependency> Dependencies { get; set; } = new List<ModDependency>();

        [JsonProperty("loadAfter")]
        public List<string> LoadAfter { get; set; } = new List<string>();

        [JsonProperty("loadBefore")]
        public List<string> LoadBefore { get; set; } = new List<string>();

        [JsonIgnore]
        public string FolderPath { get; set; }

        public static ModManifest Load(string manifestPath)
        {
            string json = File.ReadAllText(manifestPath);
            ModManifest manifest = JsonConvert.DeserializeObject<ModManifest>(json)
                ?? throw new InvalidDataException("manifest.json is empty or not an object");
            manifest.FolderPath = Path.GetDirectoryName(manifestPath);
            return manifest;
        }
    }

    // Minimal, dependency-free version range matcher: "*", "1.2.3", ">=1.2.3", "<=1.2.3",
    // ">1.2.3", "<1.2.3", "^1.2.3" (compatible within same major), "~1.2.3" (compatible within
    // same minor), and comma-separated combinations ("&gt;=1.0.0,&lt;2.0.0").
    public static class ModVersionRange
    {
        public static bool Satisfies(string versionStr, string range)
        {
            if (string.IsNullOrWhiteSpace(range) || range.Trim() == "*") return true;
            if (!TryParseVersion(versionStr, out Version version)) return false;

            foreach (string part in range.Split(','))
            {
                if (!SatisfiesSingle(version, part.Trim())) return false;
            }
            return true;
        }

        private static bool SatisfiesSingle(Version version, string constraint)
        {
            if (constraint.Length == 0) return true;

            if (constraint.StartsWith(">="))
                return TryParseVersion(constraint.Substring(2), out Version v) && version >= v;
            if (constraint.StartsWith("<="))
                return TryParseVersion(constraint.Substring(2), out Version v) && version <= v;
            if (constraint.StartsWith(">"))
                return TryParseVersion(constraint.Substring(1), out Version v) && version > v;
            if (constraint.StartsWith("<"))
                return TryParseVersion(constraint.Substring(1), out Version v) && version < v;
            if (constraint.StartsWith("^"))
            {
                if (!TryParseVersion(constraint.Substring(1), out Version v)) return false;
                Version upper = new Version(v.Major + 1, 0, 0);
                return version >= v && version < upper;
            }
            if (constraint.StartsWith("~"))
            {
                if (!TryParseVersion(constraint.Substring(1), out Version v)) return false;
                Version upper = new Version(v.Major, v.Minor + 1, 0);
                return version >= v && version < upper;
            }

            return TryParseVersion(constraint, out Version exact) && version == exact;
        }

        // Pads to at least Major.Minor.Build so System.Version comparisons never trip on the
        // implicit -1 it uses for unspecified components (1.2 != 1.2.0 otherwise).
        public static bool TryParseVersion(string s, out Version version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim().TrimStart('v', 'V');
            while (s.Split('.').Length < 3) s += ".0";
            return Version.TryParse(s, out version);
        }
    }
}
