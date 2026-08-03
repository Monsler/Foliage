using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Foliage.API
{
    // One mod as it travels between machines: just the identity the resolver already treats as
    // canonical. No paths, no file names - two installs agree on a mod when the ids and versions
    // agree, exactly like ModDependency does locally.
    public struct ModRef
    {
        public string Id;
        public string Version;

        public override string ToString() => Id + "@" + Version;
    }

    public enum ModCompatibility
    {
        // Every mod the server runs is installed here at a matching version.
        Match,
        // The server runs mods this client doesn't have (or has at another version).
        Missing,
        // Nothing missing, but this client runs extra mods the server doesn't. Playable, but the
        // extras can desync anything that touches world state.
        ExtraLocal,
        // The server isn't running Foliage at all, or advertises nothing.
        Unknown
    }

    public class ModCompatibilityReport
    {
        public ModCompatibility Result = ModCompatibility.Unknown;
        public string ServerFoliageVersion;
        public List<ModRef> ServerMods = new List<ModRef>();
        // Server mods this client doesn't have at all.
        public List<ModRef> Missing = new List<ModRef>();
        // Server mods this client has under a different version, as (server, local) pairs.
        public List<KeyValuePair<ModRef, ModRef>> VersionMismatch = new List<KeyValuePair<ModRef, ModRef>>();
        // Mods running here that the server doesn't have.
        public List<ModRef> ExtraLocal = new List<ModRef>();

        public bool CanJoinCleanly => Result == ModCompatibility.Match;

        // One line, sized for a lobby-list button.
        public string ShortSummary()
        {
            switch (Result)
            {
                case ModCompatibility.Unknown: return "no foliage";
                case ModCompatibility.Match: return ServerMods.Count == 0 ? "vanilla" : ServerMods.Count + " mods";
                case ModCompatibility.ExtraLocal: return ServerMods.Count + " mods, " + ExtraLocal.Count + " extra here";
                default: return "needs " + (Missing.Count + VersionMismatch.Count) + " mods";
            }
        }
    }

    // Advertises the host's Foliage mod list on the Steam lobby and compares it against the local
    // one. Deliberately read-only with respect to the game: it only ever adds new lobby-data keys
    // the base game doesn't know about, so a vanilla client reads the lobby exactly as before and a
    // Foliage client reading a vanilla lobby just gets ModCompatibility.Unknown.
    //
    // Lobby data is the right channel for this precisely because clients can read it from the
    // server browser *before* joining - the base game already does that for "host"/"survival"
    // (Net.AddLobbyButtons) - so a mismatch can be shown up front rather than discovered on entry.
    public static class ModSync
    {
        // Foliage version the host runs; doubles as the "this lobby has Foliage" marker.
        public const string KeyFoliage = "foliage";
        // Semicolon-separated "id@version". Steam caps a lobby-data value at 8192 bytes, hence
        // the deliberately terse encoding and the cap below.
        public const string KeyMods = "foliage_mods";
        private const int MaxPayloadBytes = 7500;

        public static List<ModRef> LocalMods()
        {
            return FoliageLoadReport.Entries
                .Where(e => e.Loaded)
                .Select(e => new ModRef { Id = e.ModId, Version = e.Manifest?.Version ?? "0.0.0" })
                .OrderBy(m => m.Id, StringComparer.Ordinal)
                .ToList();
        }

        public static string Encode(IEnumerable<ModRef> mods)
        {
            StringBuilder sb = new StringBuilder();
            foreach (ModRef mod in mods)
            {
                string piece = mod.ToString();
                // Truncating is better than being silently rejected by Steam for overrunning the
                // value limit, which would advertise *nothing* and make a modded server look vanilla.
                if (sb.Length + piece.Length + 1 > MaxPayloadBytes) break;
                if (sb.Length > 0) sb.Append(';');
                sb.Append(piece);
            }
            return sb.ToString();
        }

        public static List<ModRef> Decode(string payload)
        {
            List<ModRef> mods = new List<ModRef>();
            if (string.IsNullOrEmpty(payload)) return mods;

            foreach (string piece in payload.Split(';'))
            {
                if (piece.Length == 0) continue;
                int at = piece.LastIndexOf('@');
                mods.Add(at < 0
                    ? new ModRef { Id = piece, Version = "0.0.0" }
                    : new ModRef { Id = piece.Substring(0, at), Version = piece.Substring(at + 1) });
            }
            return mods;
        }

        public static ModCompatibilityReport Compare(string serverFoliageVersion, string serverPayload)
        {
            ModCompatibilityReport report = new ModCompatibilityReport
            {
                ServerFoliageVersion = serverFoliageVersion,
                ServerMods = Decode(serverPayload)
            };

            if (string.IsNullOrEmpty(serverFoliageVersion))
            {
                report.Result = ModCompatibility.Unknown;
                return report;
            }

            Dictionary<string, ModRef> local = LocalMods().ToDictionary(m => m.Id, m => m);

            foreach (ModRef serverMod in report.ServerMods)
            {
                if (!local.TryGetValue(serverMod.Id, out ModRef localMod))
                    report.Missing.Add(serverMod);
                else if (localMod.Version != serverMod.Version)
                    report.VersionMismatch.Add(new KeyValuePair<ModRef, ModRef>(serverMod, localMod));
            }

            HashSet<string> serverIds = new HashSet<string>(report.ServerMods.Select(m => m.Id));
            report.ExtraLocal = local.Values.Where(m => !serverIds.Contains(m.Id)).ToList();

            if (report.Missing.Count > 0 || report.VersionMismatch.Count > 0)
                report.Result = ModCompatibility.Missing;
            else if (report.ExtraLocal.Count > 0)
                report.Result = ModCompatibility.ExtraLocal;
            else
                report.Result = ModCompatibility.Match;

            return report;
        }

        // Multi-line, for the chat log on a mismatched join.
        public static string DetailedSummary(ModCompatibilityReport report)
        {
            StringBuilder sb = new StringBuilder();
            foreach (ModRef missing in report.Missing)
                sb.Append("missing: ").Append(missing.Id).Append(' ').Append(missing.Version).Append('\n');
            foreach (KeyValuePair<ModRef, ModRef> pair in report.VersionMismatch)
                sb.Append("version: ").Append(pair.Key.Id).Append(" server ").Append(pair.Key.Version)
                  .Append(", local ").Append(pair.Value.Version).Append('\n');
            foreach (ModRef extra in report.ExtraLocal)
                sb.Append("extra here: ").Append(extra.Id).Append('\n');
            return sb.ToString().TrimEnd('\n');
        }
    }
}
