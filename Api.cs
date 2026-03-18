using HarmonyLib;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
            if (string.IsNullOrEmpty(name)) return new Vector3Int(0, 0, 0); 

            if (nameToIdMap.TryGetValue(name.ToLowerInvariant(), out Vector3Int id))
            {
                return id;
            }
            return new Vector3Int(0, 0, 0);
        }

        public static void SyncWithGame(Universe universe)
        {
            foreach (var entry in universe.texture_name_to_id)
            {
                nameToIdMap[entry.Key.ToLowerInvariant()] = entry.Value;
            }
        }
    }

    public static class FoliageRegistry
    {
        private static List<FoliageBlock> customBlocks = new List<FoliageBlock>();
        private static Dictionary<int, FoliageBlock> idToBlockMap = new Dictionary<int, FoliageBlock>();

        public static FoliageBlock GetCustomBlockBySlabId(int id)
        {
            return idToBlockMap.TryGetValue(id, out var block) ? block : null;
        }

        public static void RegisterBlock(FoliageBlock block)
        {
            customBlocks.Add(block);
        }

        public static void InjectCustomSlabs(Universe universe)
        {
            var currentSlabs = universe.slab_types.ToList();

            foreach (var fb in customBlocks)
            {
                SlabType newSlab = new SlabType();

                newSlab.Set(universe, currentSlabs.Count, null, fb.ID);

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
            FoliageRegistry.RegisterBlock(this);
        }
    }
    public class UiWindow
    {
        public bool isVisible = true;
        public Window window;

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

    public static class FoliageHost
    {
        public static List<IFoliageMod> LoadedMods = new List<IFoliageMod>();
        public static List<UiWindow> Windows = new List<UiWindow>();
        public static string ConfigPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Foliage", "Configs");
        public static string ModsFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Mods");

        public static void RegisterMod(IFoliageMod mod)
        {
            LoadedMods.Add(mod);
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

            foreach (var modDir in Directory.GetDirectories(ModsFolder))
            {
                string[] files = Directory.GetFiles(modDir, "*.png", SearchOption.AllDirectories);

                foreach (var file in files)
                {
                    PendingTextures.Add(new FileCombo(file, modDir.Length + 1));
                    UnityEngine.Debug.Log($"[Foliage] Resource found: {Path.GetFileName(file)} in {Path.GetFileName(modDir)}");
                }
            }
        }
    }

    public class FoliageUi
    {
        public static void DrawWindows()
        {
            foreach (UiWindow win in FoliageHost.Windows)
            {
                if (win.isVisible)
                {
                    Window.SetFirst(win.window);
                    win.window.Live();
                }
            }
        }
        public static UiWindow AddWindow(string title, bool canTranslate, bool isCloseable, float posX, float posY, float width = 500.0f, float height = 400.0f, bool isVisible = true)
        {
            var window = new UiWindow(title, canTranslate, isCloseable, posX, posY, width, height, isVisible);
            FoliageHost.Windows.Add(window);
            return window;
        }
    }
}
