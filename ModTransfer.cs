using Newtonsoft.Json;
using Steamworks;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace Foliage.API
{
    // One downloadable mod as the host describes it, before any bytes move. The client shows this
    // to the player and decides on it - the hash is what makes the decision meaningful, since it
    // pins exactly which bytes the consent covers.
    public class ModOffer
    {
        [JsonProperty("id")] public string Id { get; set; }
        [JsonProperty("name")] public string Name { get; set; }
        [JsonProperty("version")] public string Version { get; set; }
        [JsonProperty("author")] public string Author { get; set; }
        [JsonProperty("size")] public int SizeBytes { get; set; }
        [JsonProperty("sha256")] public string Sha256 { get; set; }

        public string SizeLabel => SizeBytes < 1024 * 1024
            ? (SizeBytes / 1024) + " KB"
            : (SizeBytes / (1024f * 1024f)).ToString("0.0") + " MB";
    }

    public enum TransferState { Idle, RequestingList, AwaitingConsent, Downloading, Installing, Done, Failed }

    // Ships mod folders from a host to a joining client, over the mod-message transport from
    // FoliageNetwork.
    //
    // Two things shape this design more than anything else:
    //
    // 1. It runs entirely from the main menu, before JoinLobby. That's the only window in which a
    //    downloaded mod can be *loaded* rather than merely stored - see ModRuntime - because the
    //    universe the player is about to enter hasn't been built yet. Steam P2P doesn't require
    //    lobby membership, and Net.OnP2PSessionRequested accepts sessions unconditionally
    //    (Net.cs:1957), so the client can talk to the host before joining it.
    //
    // 2. Downloaded mods are guests. They live under Mods_Temp/<host>/, are loaded from a byte[]
    //    rather than from disk so nothing holds a file handle, and are unloaded and deleted when the
    //    player leaves. Nothing a server sends ever lands in the player's real Mods/ folder.
    public static class ModTransfer
    {
        private const string ChannelList = "modlist";
        private const string ChannelRequest = "modreq";
        private const string ChannelChunk = "modchunk";

        // Matches the 64 KB the game itself uses for world transfer (Net.cs:1538), which is
        // comfortably inside what Steam accepts for a reliable packet.
        private const int ChunkSize = 65536;
        // A ceiling on what one server can push at a client, checked before a single chunk is
        // accepted. Without it an offer is an unbounded write to the player's disk.
        private const int MaxModBytes = 64 * 1024 * 1024;

        public static TransferState State { get; private set; } = TransferState.Idle;
        public static string StatusMessage { get; private set; } = "";
        public static List<ModOffer> PendingOffers { get; private set; } = new List<ModOffer>();
        public static float Progress { get; private set; }

        // Set once the player has accepted an offer set, so Install() can't be reached by a stray
        // packet arriving without a decision behind it.
        private static bool consentGiven;
        private static CSteamID transferPeer;
        private static readonly Dictionary<string, PartialDownload> downloads = new Dictionary<string, PartialDownload>();
        private static readonly List<string> installedModIds = new List<string>();
        private static Action<bool> onComplete;

        private class PartialDownload
        {
            public byte[][] Chunks;
            public int Received;
            public int TotalBytes;
        }

        internal static void Initialize()
        {
            FoliageNetwork.RegisterCoreChannel(ChannelList, OnListReceived);
            FoliageNetwork.RegisterCoreChannel(ChannelRequest, OnRequestReceived);
            FoliageNetwork.RegisterCoreChannel(ChannelChunk, OnChunkReceived);
        }

        // ---------------------------------------------------------------- host side

        // Answers "what have you got?" with an offer for every loaded mod. Which of them the client
        // actually needs is the client's business - it's the one that knows what it already has.
        private static void OnRequestReceived(CSteamID sender, byte[] data)
        {
            string request = Encoding.UTF8.GetString(data);

            if (request == "*")
            {
                List<ModOffer> offers = new List<ModOffer>();
                // Temporary mods are excluded: those were downloaded from someone else's server
                // under a consent that was about that server, and passing them on would launder
                // them into something this host appears to vouch for.
                foreach (ModLoadEntry entry in FoliageLoadReport.Entries.Where(e => e.Loaded && !e.IsTemporary && e.Manifest != null))
                {
                    byte[] bundle = Bundle(entry.Manifest);
                    if (bundle == null) continue;

                    offers.Add(new ModOffer
                    {
                        Id = entry.ModId,
                        Name = entry.Manifest.Name ?? entry.ModId,
                        Version = entry.Manifest.Version,
                        Author = entry.Manifest.Author,
                        SizeBytes = bundle.Length,
                        Sha256 = Hash(bundle)
                    });
                }

                FoliageNetwork.SendCore(sender, ChannelList, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(offers)));
                return;
            }

            ModLoadEntry requested = FoliageLoadReport.Entries.FirstOrDefault(e => e.Loaded && !e.IsTemporary && e.ModId == request);
            if (requested?.Manifest == null) return;

            byte[] payload = Bundle(requested.Manifest);
            if (payload == null) return;

            int totalChunks = Mathf.CeilToInt(payload.Length / (float)ChunkSize);
            for (int i = 0; i < totalChunks; i++)
            {
                int offset = i * ChunkSize;
                int length = Math.Min(ChunkSize, payload.Length - offset);

                byte[] idBytes = Encoding.UTF8.GetBytes(request);
                byte[] frame = new byte[1 + idBytes.Length + 8 + length];
                frame[0] = (byte)idBytes.Length;
                Buffer.BlockCopy(idBytes, 0, frame, 1, idBytes.Length);
                Buffer.BlockCopy(BitConverter.GetBytes(i), 0, frame, 1 + idBytes.Length, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(totalChunks), 0, frame, 5 + idBytes.Length, 4);
                Buffer.BlockCopy(payload, offset, frame, 9 + idBytes.Length, length);

                FoliageNetwork.SendCore(sender, ChannelChunk, frame);
            }
        }

        // Zips the mod folder in memory. Cached per folder+timestamp so serving ten joiners doesn't
        // re-zip ten times, and so the hash quoted in the offer is the hash of the bytes actually sent.
        private static readonly Dictionary<string, KeyValuePair<long, byte[]>> bundleCache = new Dictionary<string, KeyValuePair<long, byte[]>>();

        private static byte[] Bundle(ModManifest manifest)
        {
            try
            {
                string folder = manifest.FolderPath;
                if (!Directory.Exists(folder)) return null;

                long stamp = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                    .Aggregate(0L, (acc, f) => acc ^ File.GetLastWriteTimeUtc(f).Ticks ^ new FileInfo(f).Length);

                if (bundleCache.TryGetValue(folder, out KeyValuePair<long, byte[]> cached) && cached.Key == stamp)
                    return cached.Value;

                using (MemoryStream buffer = new MemoryStream())
                {
                    using (ZipArchive zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
                    {
                        foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                        {
                            string relative = file.Substring(folder.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                            ZipArchiveEntry zipEntry = zip.CreateEntry(relative.Replace(Path.DirectorySeparatorChar, '/'));
                            using (Stream target = zipEntry.Open())
                            using (FileStream source = File.OpenRead(file))
                                source.CopyTo(target);
                        }
                    }

                    byte[] bytes = buffer.ToArray();
                    bundleCache[folder] = new KeyValuePair<long, byte[]>(stamp, bytes);
                    return bytes;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Foliage] Failed to bundle mod \"{manifest.Id}\": {ex}");
                return null;
            }
        }

        // ---------------------------------------------------------------- client side

        /// <summary>
        /// Asks a host what it runs. The callback fires with the offers the player is missing; an
        /// empty list means nothing needs downloading.
        /// </summary>
        public static void RequestOffers(CSteamID host, Action<bool> completion)
        {
            Reset();
            transferPeer = host;
            onComplete = completion;
            State = TransferState.RequestingList;
            StatusMessage = "asking the server what it runs...";
            FoliageNetwork.SendCore(host, ChannelRequest, Encoding.UTF8.GetBytes("*"));
        }

        private static void OnListReceived(CSteamID sender, byte[] data)
        {
            if (State != TransferState.RequestingList || sender != transferPeer) return;

            List<ModOffer> offers;
            try
            {
                offers = JsonConvert.DeserializeObject<List<ModOffer>>(Encoding.UTF8.GetString(data)) ?? new List<ModOffer>();
            }
            catch (Exception ex)
            {
                Fail("the server sent an unreadable mod list: " + ex.Message);
                return;
            }

            HashSet<string> have = new HashSet<string>(ModSync.LocalMods().Select(m => m.Id + "@" + m.Version));
            PendingOffers = offers.Where(o => !have.Contains(o.Id + "@" + o.Version)).ToList();

            if (PendingOffers.Count == 0)
            {
                State = TransferState.Done;
                Finish(true);
                return;
            }

            if (PendingOffers.Any(o => o.SizeBytes > MaxModBytes))
            {
                Fail("the server offers a mod larger than the " + (MaxModBytes / (1024 * 1024)) + " MB limit");
                return;
            }

            State = TransferState.AwaitingConsent;
            StatusMessage = PendingOffers.Count + " mod(s) to download";
        }

        /// <summary>Called by the consent dialog once the player has agreed to the offer list.</summary>
        public static void AcceptAndDownload()
        {
            if (State != TransferState.AwaitingConsent) return;

            consentGiven = true;
            State = TransferState.Downloading;
            Progress = 0f;
            StatusMessage = "downloading...";

            foreach (ModOffer offer in PendingOffers)
                FoliageNetwork.SendCore(transferPeer, ChannelRequest, Encoding.UTF8.GetBytes(offer.Id));
        }

        /// <summary>Called by the consent dialog when the player declines.</summary>
        public static void Decline()
        {
            // Finish before Reset - Reset clears onComplete, so the caller would never hear back.
            Finish(false);
            Reset();
        }

        private static void OnChunkReceived(CSteamID sender, byte[] frame)
        {
            // Every one of these is a precondition for writing attacker-controlled bytes to disk, so
            // they're checked per chunk rather than once at the start: consent must exist, and the
            // bytes must come from the peer the consent was about.
            if (!consentGiven || State != TransferState.Downloading || sender != transferPeer) return;
            if (frame.Length < 9) return;

            int idLength = frame[0];
            if (frame.Length < 9 + idLength) return;

            string modId = Encoding.UTF8.GetString(frame, 1, idLength);
            int chunkIndex = BitConverter.ToInt32(frame, 1 + idLength);
            int totalChunks = BitConverter.ToInt32(frame, 5 + idLength);
            int dataOffset = 9 + idLength;
            int dataLength = frame.Length - dataOffset;

            ModOffer offer = PendingOffers.FirstOrDefault(o => o.Id == modId);
            if (offer == null) return;
            if (totalChunks <= 0 || chunkIndex < 0 || chunkIndex >= totalChunks) return;
            if ((long)totalChunks * ChunkSize > MaxModBytes) return;

            if (!downloads.TryGetValue(modId, out PartialDownload download))
            {
                download = new PartialDownload { Chunks = new byte[totalChunks][] };
                downloads[modId] = download;
            }

            if (download.Chunks.Length != totalChunks || download.Chunks[chunkIndex] != null) return;

            byte[] chunk = new byte[dataLength];
            Buffer.BlockCopy(frame, dataOffset, chunk, 0, dataLength);
            download.Chunks[chunkIndex] = chunk;
            download.Received++;
            download.TotalBytes += dataLength;

            if (download.TotalBytes > offer.SizeBytes)
            {
                Fail($"\"{modId}\" sent more data than it offered");
                return;
            }

            int receivedTotal = downloads.Values.Sum(d => d.Received);
            int expectedTotal = PendingOffers.Sum(o => Mathf.CeilToInt(o.SizeBytes / (float)ChunkSize));
            Progress = expectedTotal == 0 ? 1f : Mathf.Clamp01(receivedTotal / (float)expectedTotal);

            if (download.Received < totalChunks) return;
            if (downloads.Count < PendingOffers.Count) return;
            if (downloads.Values.Any(d => d.Chunks.Any(c => c == null))) return;

            InstallAll();
        }

        private static void InstallAll()
        {
            State = TransferState.Installing;
            StatusMessage = "installing...";

            string root = TempFolderFor(transferPeer);
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
                Directory.CreateDirectory(root);
            }
            catch (Exception ex)
            {
                Fail("could not prepare the temporary mods folder: " + ex.Message);
                return;
            }

            foreach (KeyValuePair<string, PartialDownload> pair in downloads)
            {
                byte[] payload = Concat(pair.Value.Chunks);
                ModOffer offer = PendingOffers.First(o => o.Id == pair.Key);

                // The hash the player consented to, against the bytes that actually arrived. A
                // mismatch means the download isn't what was described, so none of it is trusted.
                if (Hash(payload) != offer.Sha256)
                {
                    Fail($"\"{pair.Key}\" failed its integrity check");
                    CleanUp();
                    return;
                }

                if (!Unpack(payload, Path.Combine(root, SafeFolderName(pair.Key))))
                {
                    Fail($"\"{pair.Key}\" could not be unpacked");
                    CleanUp();
                    return;
                }
            }

            LoadInstalled(root);

            State = TransferState.Done;
            StatusMessage = "ready";
            Progress = 1f;
            Finish(true);
        }

        // Resolves the freshly written folder exactly like the Mods/ folder is resolved at launch,
        // so downloaded mods get the same dependency and version checks as any other mod, and then
        // loads them through the same ModRuntime path the manager's toggle uses.
        private static void LoadInstalled(string root)
        {
            ModResolveReport report = ModResolver.Resolve(root, FoliageLoader.FOLIAGE_VERSION, FoliageHost.LoadDisabledModIds());

            foreach (ModManifest manifest in report.LoadOrder)
            {
                ModLoadEntry entry = ModRuntime.FindEntry(manifest.Id);
                if (entry != null && entry.Loaded) continue;

                if (entry == null)
                {
                    entry = new ModLoadEntry();
                    FoliageLoadReport.Entries.Add(entry);
                }

                entry.IsTemporary = true;
                ModRuntime.Load(manifest, entry);
                if (entry.Loaded) installedModIds.Add(manifest.Id);
            }
        }

        private static bool Unpack(byte[] payload, string destination)
        {
            try
            {
                Directory.CreateDirectory(destination);
                using (MemoryStream buffer = new MemoryStream(payload))
                using (ZipArchive zip = new ZipArchive(buffer, ZipArchiveMode.Read))
                {
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        if (entry.Length == 0 && entry.FullName.EndsWith("/")) continue;

                        string target = Path.GetFullPath(Path.Combine(destination, entry.FullName));

                        // Zip-slip guard: an entry named "../../something" would otherwise write
                        // anywhere on disk the game can reach, which is the whole point of an archive
                        // arriving from a stranger.
                        if (!target.StartsWith(Path.GetFullPath(destination), StringComparison.Ordinal))
                        {
                            Debug.LogError($"[Foliage] Rejected archive entry escaping its folder: {entry.FullName}");
                            return false;
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        using (Stream source = entry.Open())
                        using (FileStream file = File.Create(target))
                            source.CopyTo(file);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Foliage] Failed to unpack a downloaded mod: {ex}");
                return false;
            }
        }

        // ---------------------------------------------------------------- teardown

        /// <summary>
        /// Unloads everything that came from a server and deletes it. Called when the player leaves
        /// the lobby, so a server's mods never outlive the session that supplied them.
        /// </summary>
        public static void CleanUp()
        {
            foreach (string modId in installedModIds.ToList())
            {
                ModLoadEntry entry = ModRuntime.FindEntry(modId);
                if (entry != null)
                {
                    ModRuntime.Unload(entry, "Downloaded from a server, removed on leaving");
                    FoliageLoadReport.Entries.Remove(entry);
                }
            }
            installedModIds.Clear();

            DeleteTempRoot();
            Reset();
        }

        /// <summary>
        /// Clears out anything a previous session left behind. Mono can't unload assemblies, so a
        /// crash mid-session leaves loaded DLLs on disk that this session has no business keeping -
        /// they're deleted at startup, before anything scans the folder.
        /// </summary>
        public static void DeleteTempRoot()
        {
            try
            {
                if (Directory.Exists(FoliageHost.TempModsFolder))
                    Directory.Delete(FoliageHost.TempModsFolder, true);
            }
            catch (Exception ex)
            {
                // Expected on Windows if a previous run is still holding a handle. Not fatal: the
                // folder isn't scanned unless a transfer puts something there this session.
                Debug.LogWarning($"[Foliage] Could not remove the temporary mods folder: {ex.Message}");
            }
        }

        private static string TempFolderFor(CSteamID host)
            => Path.Combine(FoliageHost.TempModsFolder, host.m_SteamID.ToString());

        private static void Fail(string reason)
        {
            State = TransferState.Failed;
            StatusMessage = reason;
            Debug.LogError("[Foliage] Mod transfer failed: " + reason);
            Finish(false);
        }

        private static void Finish(bool success)
        {
            Action<bool> callback = onComplete;
            onComplete = null;
            callback?.Invoke(success);
        }

        private static void Reset()
        {
            State = TransferState.Idle;
            StatusMessage = "";
            Progress = 0f;
            consentGiven = false;
            transferPeer = CSteamID.Nil;
            PendingOffers = new List<ModOffer>();
            downloads.Clear();
            onComplete = null;
        }

        // ---------------------------------------------------------------- helpers

        private static byte[] Concat(byte[][] chunks)
        {
            byte[] result = new byte[chunks.Sum(c => c.Length)];
            int offset = 0;
            foreach (byte[] chunk in chunks)
            {
                Buffer.BlockCopy(chunk, 0, result, offset, chunk.Length);
                offset += chunk.Length;
            }
            return result;
        }

        private static string Hash(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        // The mod id becomes a folder name, and it arrives from the network - anything that could
        // steer the path elsewhere is stripped rather than trusted.
        private static string SafeFolderName(string modId)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in modId)
                sb.Append(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_');
            string name = sb.ToString();
            return name.Length == 0 ? "mod" : name;
        }
    }
}
