using BepInEx;
using Foliage.API;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace Foliage
{
    [BepInPlugin("com.monsler.foliage", "Foliage", FOLIAGE_VERSION)]
    public class FoliageLoader : BaseUnityPlugin
    {
        public const string FOLIAGE_VERSION = "1.0.0";
        public static bool isInitialized = false;
        public static Window currentWindow;
        
        private void LoadMods()
        {
            
            if (!Directory.Exists(FoliageHost.ModsFolder)) Directory.CreateDirectory(FoliageHost.ModsFolder);
            if (!Directory.Exists(FoliageHost.ConfigPath)) Directory.CreateDirectory(FoliageHost.ConfigPath);

            foreach (string file in Directory.GetFiles(FoliageHost.ModsFolder, "*.dll"))
            {
                try
                {
                    Assembly mod = Assembly.LoadFrom(file);
                    try
                    {
                        var types = mod.GetTypes().Where(t => typeof(IFoliageMod).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract);

                        foreach (var kind in types)
                        {
                            IFoliageMod userMod = (IFoliageMod)Activator.CreateInstance(kind);
                            FoliageHost.RegisterMod(userMod);
                            userMod.OnLoad();
                            var modName = userMod.Name;
                            var modVersion = userMod.Version;
                            Debug.Log("[Foliage] Loaded Mod " + modName + "(" + modVersion + ")");

                            
                        }
                    }
                    catch (Exception ex)
                    {
                        UnityEngine.Debug.Log("Foliage failed to load mod \"" + file + "\":\n" + ex.Message);
                    }
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.Log("Foliage failed to load mod \"" + file + "\":\n" + ex.Message);
                }
            }
        }

        void Awake()
        {
            var harmony = new Harmony("com.monsler.foliage");
            harmony.PatchAll();
            UnityEngine.Debug.Log("Hello from Foliage v" + FOLIAGE_VERSION);
            LoadMods();
        }
    }

    [HarmonyPatch(typeof(Soul), "DeathScreen")]
    public class DeathScreenPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Soul __instance)
        {
            foreach(FoliageMod mod in FoliageHost.LoadedMods) {
                mod.OnUpdatePlayerDeath(__instance);
            }
        }
    }

    [HarmonyPatch(typeof(Soul), "UpdateBrain")]
    public class UpdateBrainPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Soul __instance)
        {
            foreach (FoliageMod mod in FoliageHost.LoadedMods)
            {
                mod.OnUpdateBrain(__instance);
            }
        }
    }

    [HarmonyPatch(typeof(Soul), "Action")]
    public class ActionPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Soul __instance)
        {
            foreach (FoliageMod mod in FoliageHost.LoadedMods)
            {
                mod.OnAction(__instance);
            }
        }
    }

    [HarmonyPatch(typeof(Universe), "FinishTextures")]
    public static class Patch_FinishTextures
    {
        static void Postfix(Universe __instance)
        {
            TextureRegistry.SyncWithGame(__instance);
        }
    }

    [HarmonyPatch(typeof(Universe), "LoadTextures")]
    public static class Patch_LoadTextures
    {
        static void Prefix(Universe __instance)
        {
            if (Lord.copy_uni == null && Universe.png_files != null)
            {
                FoliageHost.DiscoverTextures();

                foreach (var fc in FoliageHost.PendingTextures)
                {
                    if (!Universe.png_files.Any(x => x.name == fc.name))
                    {
                        Universe.png_files.Add(fc);
                    }
                }
            }
        }
    }

    [HarmonyPatch(typeof(Universe), "LoadSlabs")]
    public static class Patch_LoadSlabs
    {
        static void Postfix(Universe __instance)
        {
            FoliageRegistry.InjectCustomSlabs(__instance);
        }
    }

    [HarmonyPatch(typeof(Soul), "FirstBreath")]
    public class FirstBreathPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Soul __instance, Camera neweyes)
        {
            foreach (FoliageMod mod in FoliageHost.LoadedMods)
            {
                mod.OnFirstBreath(__instance, neweyes);
            }
        }
    }

    [HarmonyPatch(typeof(Menu), "Menu_Main")]
    public class MenuPatch
    {
        private static bool isInitialized = false;
        private static Window modsWindow;
        private static bool showMods = false;

        [HarmonyPostfix]
        public static void Postfix(Menu __instance)
        {
            try
            {
                Window window = AccessTools.Field(typeof(Menu), "w_uni").GetValue(__instance) as Window;

                if (window == null)
                {
                    isInitialized = false;
                    return;
                }

                if (!isInitialized)
                {
                    window.AddDown(new Button("foliage")
                    {
                        height_sizer = 1.25f,
                        dark = false
                    });
                    FoliageLoader.currentWindow = window;
                    modsWindow = new Window("foliage ("+FoliageHost.LoadedMods.Count+" mods)", true, __instance.menu_x, __instance.menu_y, 500, 400, 1);
                    modsWindow.closable = false;

                    foreach(IFoliageMod mod in FoliageHost.LoadedMods)
                    {
                        Button modButton = new Button(mod.Name + " (Version " + mod.Version + ")")
                        {
                            height_sizer = 1.25f,
                            dark = false,
                            confirmable = true
                        };
                        
                        modsWindow.AddDown(modButton);
                    }
                    modsWindow.Finish();
                    window.Finish(); 
                    isInitialized = true;
                    FoliageLoader.isInitialized = true;
                }

                string clickedButton = AccessTools.PropertyGetter(typeof(Window), "b")?.Invoke(window, null) as string;
                bool hasInput = (bool)(AccessTools.PropertyGetter(typeof(Window), "input")?.Invoke(window, null) ?? false);

                if (hasInput && clickedButton == "foliage")
                {
                    showMods = !showMods;
                }

                if (showMods)
                {
                    Window.SetFirst(modsWindow);
                    modsWindow.Live();
                }

                foreach(FoliageMod mod in FoliageHost.LoadedMods)
                {
                    mod.OnUpdateMenu(__instance);
                }

                FoliageUi.DrawWindows();
            }
            catch (Exception e)
            {
                UnityEngine.Debug.Log("Foliage error: " + e.Message);
            }
        }
    }
}