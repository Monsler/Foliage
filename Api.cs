using HarmonyLib;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace Foliage.API
{
    public interface IFoliageMod
    {
        string Name { get; }
        string Description { get; }
        string Version { get; }
        string Author { get; }
        string RepoUrl { get; }
        void OnLoad();
        void OnDestroy();
    }

    public abstract class FoliageMod : IFoliageMod
    {
        private FoliageLogger _logger;
        public abstract string Name { get; }
        public abstract string Version { get; }

        public Harmony Harmony { get; internal set; }

        protected FoliageMod()
        {
            FoliageEvents.PlayerDeath += OnUpdatePlayerDeath;
            FoliageEvents.SoulFirstBreath += OnFirstBreath;
            FoliageEvents.MenuUpdate += OnUpdateMenu;
            FoliageEvents.BrainUpdate += OnUpdateBrain;
            FoliageEvents.SoulAction += OnAction;
        }

        public FoliageLogger logger
        {
            get
            {
                if (_logger == null)
                {
                    _logger = new FoliageLogger(Name);
                }

                return _logger;
            }
        }
        public virtual string Description => "No description";
        public virtual string Author => "Unknown";
        public virtual string RepoUrl => "";
        public virtual void OnLoad() {}
        public virtual void OnDestroy() { }

        public virtual void OnUpdatePlayerDeath(Soul soul) { }
        public virtual void OnFirstBreath(Soul soul, Camera camera) { }
        public virtual void OnUpdateMenu(Menu menu) { }
        public virtual void OnUpdateBrain(Soul soul) { }
        public virtual void OnAction(Soul soul) { }

        public void SaveConfig(object config)
        {
            try
            {
                string dir = Path.Combine(FoliageHost.ConfigPath, Name);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string path = Path.Combine(dir, "config.json");

                string json = JsonConvert.SerializeObject(config, Formatting.Indented);
                File.WriteAllText(path, json);
            }
            catch (Exception e)
            {
                logger.Error($"Failed to save config: {e.Message}");
            }
        }

        public T LoadConfig<T>() where T : new()
        {
            string path = Path.Combine(FoliageHost.ConfigPath, Name, "config.json");

            if (!File.Exists(path))
            {
                T newConfig = new T();
                SaveConfig(newConfig);
                return newConfig;
            }

            try
            {
                string json = File.ReadAllText(path);
                return JsonConvert.DeserializeObject<T>(json);
            }
            catch (Exception e)
            {
                logger.Error($"Failed to load config:\n{e.Message}.\n\nUsing defaults.");
                return new T();
            }
        }
    }

    public static class TextureRegistry
    {
        private static Dictionary<string, Vector3Int> nameToIdMap = new Dictionary<string, Vector3Int>();

        public static Vector3Int GetTextureId(string name)
        {
            TryGetTextureId(name, out Vector3Int id);
            return id;
        }

        public static bool TryGetTextureId(string name, out Vector3Int id)
        {
            id = new Vector3Int(0, 0, 0);
            if (string.IsNullOrEmpty(name)) return false;

            return nameToIdMap.TryGetValue(name.ToLowerInvariant(), out id);
        }

        public static void SyncWithGame(Universe universe)
        {
            foreach (var entry in universe.texture_name_to_id)
            {
                nameToIdMap[entry.Key.ToLowerInvariant()] = entry.Value;
            }
        }
    }

    public class ContentRegistry<T>
    {
        private readonly Dictionary<string, T> byNamespacedId = new Dictionary<string, T>();

        public bool Register(string modId, string localName, T definition, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(localName))
            {
                error = "content id cannot be empty";
                return false;
            }

            string namespacedId = $"{modId}:{localName}";
            if (byNamespacedId.ContainsKey(namespacedId))
            {
                error = $"\"{namespacedId}\" is already registered";
                return false;
            }

            byNamespacedId[namespacedId] = definition;
            return true;
        }

        public int UnregisterMod(string modId)
        {
            string prefix = modId + ":";
            List<string> owned = byNamespacedId.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (string key in owned) byNamespacedId.Remove(key);
            return owned.Count;
        }

        public IEnumerable<KeyValuePair<string, T>> InDeterministicOrder()
            => byNamespacedId.OrderBy(kv => kv.Key, StringComparer.Ordinal);
    }

    public static class FoliageRegistry
    {
        public static readonly ContentRegistry<FoliageBlock> Blocks = new ContentRegistry<FoliageBlock>();
        public static readonly ContentRegistry<FoliageCard> Cards = new ContentRegistry<FoliageCard>();

        private static Dictionary<int, FoliageBlock> idToBlockMap = new Dictionary<int, FoliageBlock>();
        private static Dictionary<int, FoliageCard> idToCardMap = new Dictionary<int, FoliageCard>();

        public static FoliageBlock GetCustomBlockBySlabId(int id)
        {
            return idToBlockMap.TryGetValue(id, out var block) ? block : null;
        }

        public static FoliageCard GetCustomCardById(int id)
        {
            return idToCardMap.TryGetValue(id, out var card) ? card : null;
        }

        internal static bool RegisterBlock(string modId, FoliageBlock block, out string error)
            => Blocks.Register(modId, block.ID, block, out error);

        internal static bool RegisterCard(string modId, FoliageCard card, out string error)
            => Cards.Register(modId, card.ID, card, out error);

        public static void UnregisterMod(string modId)
        {
            int removed = Blocks.UnregisterMod(modId) + Cards.UnregisterMod(modId);
            if (removed > 0)
                Debug.Log($"[Foliage] Removed {removed} content registration(s) from \"{modId}\"");
        }

        public static void InjectCustomSlabs(Universe universe)
        {
            List<SlabType> currentSlabs = universe.slab_types.ToList();
            idToBlockMap.Clear();

            foreach (KeyValuePair<string, FoliageBlock> kv in Blocks.InDeterministicOrder())
            {
                FoliageBlock fb = kv.Value;
                SlabType newSlab = new SlabType();

                newSlab.Set(universe, currentSlabs.Count, null, kv.Key);

                Vector3Int topTexData = TextureRegistry.GetTextureId(fb.TopTexture);
                topTexData.z = 0;

                Vector3Int sideTexData = TextureRegistry.GetTextureId(fb.SideTexture);
                sideTexData.z = 0;

                Vector3Int bottomTexData = TextureRegistry.GetTextureId(fb.BottomTexture);
                bottomTexData.z = 0;

                newSlab.bottom_transparent = false;
                newSlab.top_transparent = false;
                newSlab.wall_transparent = false;

                newSlab.top_texture = topTexData.x;
                newSlab.wall_texture = sideTexData.x;
                newSlab.bottom_texture = bottomTexData.x;

                newSlab.unit_health = fb.Health;
                newSlab.friction = fb.Friction;

                newSlab.FirstBreath();

                newSlab.top_id = new RenderType(topTexData, true, true, 0, false);
                newSlab.wall_id = new RenderType(sideTexData, true, true, 0, false);
                newSlab.bottom_id = new RenderType(bottomTexData, true, true, 0, false);

                currentSlabs.Add(newSlab);
                idToBlockMap[newSlab.ID] = fb;
            }

            universe.slab_types = currentSlabs.ToArray();
        }

        public static void InjectCustomCards(Universe universe)
        {
            List<CardType> currentCards = universe.card_types.ToList();
            idToCardMap.Clear();

            foreach (KeyValuePair<string, FoliageCard> kv in Cards.InDeterministicOrder())
            {
                FoliageCard fc = kv.Value;
                CardType newCard = fc.Factory != null ? fc.Factory() : new CardType();

                newCard.TYPE = fc.Kind;
                newCard.Set(universe, currentCards.Count, null, kv.Key);

                if (!TextureRegistry.TryGetTextureId(fc.IdleTexture, out Vector3Int idleTexData))
                {
                    Debug.LogError($"[Foliage] Card \"{kv.Key}\" wants texture \"{fc.IdleTexture}\" but no " +
                                   "such texture was loaded - skipping this card rather than rendering " +
                                   "an out-of-range slice.");
                    continue;
                }

                newCard.idle = new int[1] { idleTexData.x };
                newCard.idle_timings = new float[1];
                newCard.resolution_group = idleTexData.y;
                newCard.directions = 1;

                newCard.maxhealth = fc.Health;
                newCard.damage = fc.Damage;
                newCard.radius = fc.Radius;
                newCard.height = fc.Height;
                newCard.equipable = fc.Equipable;

                newCard.Base_FirstBreath(add_recipe: false);
                newCard.FirstBreath();

                currentCards.Add(newCard);
                idToCardMap[newCard.ID] = fc;
            }

            universe.card_types = currentCards.ToArray();
        }
    }

    public class FoliageBlock
    {
        public string ID { get; set; }
        public string DisplayName { get; set; }

        public string TopTexture { get; set; }
        public string SideTexture { get; set; }
        public string BottomTexture { get; set; }
        public Color Tint { get; set; } = Color.white;

        public float Health { get; set; } = 24f;
        public float Friction { get; set; } = 4.2f;

        public Action<Soul, Vector3Int> OnActivated { get; set; }
        public Action<Soul, Vector3Int> OnStepped { get; set; }

        public string StepSound { get; set; } = "bear_step_hard1";

        public void Register()
        {
            Assembly caller = Assembly.GetCallingAssembly();
            string modId = FoliageHost.AssemblyToModId.TryGetValue(caller, out string id) ? id : "unknown";
            if (!FoliageRegistry.RegisterBlock(modId, this, out string error))
                new FoliageLogger(modId).Error($"Failed to register block \"{ID}\": {error}");
        }
    }

    public class FoliageCard
    {
        public string ID { get; set; }
        public string DisplayName { get; set; }
        public CardTypes Kind { get; set; } = CardTypes.Blank;
        public string IdleTexture { get; set; }

        public int Health { get; set; } = 10;
        public int Damage { get; set; }
        public float Radius { get; set; } = 0.42f;
        public float Height { get; set; } = 2f;
        public bool Equipable { get; set; } = true;

        public Func<CardType> Factory { get; set; }

        public void Register()
        {
            Assembly caller = Assembly.GetCallingAssembly();
            string modId = FoliageHost.AssemblyToModId.TryGetValue(caller, out string id) ? id : "unknown";
            if (!FoliageRegistry.RegisterCard(modId, this, out string error))
                new FoliageLogger(modId).Error($"Failed to register card \"{ID}\": {error}");
        }
    }
    public class UiWindow
    {
        public bool isVisible = true;
        public Window window;

        public string OwnerModId { get; internal set; }

        public UiWindow(string title, bool canTranslate, bool isCloseable, float posX, float posY, float width = 500.0f, float height = 400.0f, bool visible = true)
        {
            isVisible = visible;
            window = new Window(title, canTranslate, posX, posY, width, height);
        }
    }


    public class FoliageLogger
    {
        private string _modName;

        public FoliageLogger(string name) => _modName = name;

        public void Info(string message) => UnityEngine.Debug.Log($"[Foliage][{_modName}] {message}");
        public void Error(string message) => UnityEngine.Debug.LogError($"[Foliage][{_modName}] {message}");
        public void Warn(string message) => UnityEngine.Debug.LogWarning($"[Foliage][{_modName}] {message}");
    }

    public class ModListData
    {
        public List<string> Disabled { get; set; } = new List<string>();
    }

    public static class FoliageHost
    {
        public static List<IFoliageMod> LoadedMods = new List<IFoliageMod>();
        public static Dictionary<string, IFoliageMod> ModsById = new Dictionary<string, IFoliageMod>();
        public static Dictionary<Assembly, string> AssemblyToModId = new Dictionary<Assembly, string>();
        public static List<UiWindow> Windows = new List<UiWindow>();
        public static string ConfigPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Foliage", "Configs");
        public static string ModsFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Mods");
        public static string TempModsFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Foliage", "Mods_Temp");
        public static string ModListPath => Path.Combine(ConfigPath, "modlist.json");

        public static void RegisterMod(string modId, IFoliageMod mod)
        {
            LoadedMods.Add(mod);
            ModsById[modId] = mod;
        }

        public static void UnregisterMod(string modId, IEnumerable<IFoliageMod> instances)
        {
            ModsById.Remove(modId);

            if (instances != null)
            {
                HashSet<IFoliageMod> owned = new HashSet<IFoliageMod>(instances);
                LoadedMods.RemoveAll(owned.Contains);
            }

            Windows.RemoveAll(w => w.OwnerModId == modId);
        }

        public static HashSet<string> LoadDisabledModIds()
        {
            try
            {
                if (!File.Exists(ModListPath)) return new HashSet<string>();
                ModListData data = JsonConvert.DeserializeObject<ModListData>(File.ReadAllText(ModListPath));
                return new HashSet<string>(data?.Disabled ?? new List<string>());
            }
            catch
            {
                return new HashSet<string>();
            }
        }

        public static void SetModEnabled(string modId, bool enabled)
        {
            HashSet<string> disabled = LoadDisabledModIds();
            if (enabled) disabled.Remove(modId); else disabled.Add(modId);

            ModListData data = new ModListData { Disabled = disabled.ToList() };
            if (!Directory.Exists(ConfigPath)) Directory.CreateDirectory(ConfigPath);
            File.WriteAllText(ModListPath, JsonConvert.SerializeObject(data, Formatting.Indented));
        }

        public static string GetFoliageVersion()
        {
            return FoliageLoader.FOLIAGE_VERSION;
        }

        public static Window GetDeathScreenWindow(Soul soul)
        {
            Window window = AccessTools.Field(typeof(Menu), "w_death").GetValue(soul) as Window;
            return window;
        }

        public static List<FileCombo> PendingTextures = new List<FileCombo>();

        public static void DiscoverTextures()
        {
            if (!Directory.Exists(ModsFolder)) return;

            PendingTextures.Clear();

            List<string> modDirs = Directory.GetDirectories(ModsFolder).ToList();
            if (Directory.Exists(TempModsFolder))
            {
                foreach (string hostFolder in Directory.GetDirectories(TempModsFolder))
                    modDirs.AddRange(Directory.GetDirectories(hostFolder));
            }

            foreach (var modDir in modDirs)
            {
                string[] files = Directory.GetFiles(modDir, "*.png", SearchOption.AllDirectories);

                foreach (var file in files)
                {
                    PendingTextures.Add(new FileCombo(file, modDir.Length));
                    UnityEngine.Debug.Log($"[Foliage] Resource found: {Path.GetFileName(file)} in {Path.GetFileName(modDir)}");
                }
            }
        }
    }

}
