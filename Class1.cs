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

            HashSet<string> disabled = FoliageHost.LoadDisabledModIds();
            ModResolveReport resolveReport = ModResolver.Resolve(FoliageHost.ModsFolder, FOLIAGE_VERSION, disabled);

            FoliageLoadReport.Entries.Clear();

            HashSet<ModManifest> readySet = new HashSet<ModManifest>(resolveReport.LoadOrder);
            foreach (ModResolution res in resolveReport.All)
            {
                if (readySet.Contains(res.Manifest)) continue;
                FoliageLoadReport.Entries.Add(new ModLoadEntry
                {
                    ModId = res.Manifest.Id,
                    Manifest = res.Manifest,
                    Loaded = false,
                    ResolveStatus = res.Status,
                    ResolveReason = res.Reason
                });
            }

            foreach (ModManifest manifest in resolveReport.LoadOrder)
            {
                ModLoadEntry entry = new ModLoadEntry();
                FoliageLoadReport.Entries.Add(entry);
                ModRuntime.Load(manifest, entry);
            }
        }

        void Awake()
        {
            var harmony = new Harmony("com.monsler.foliage");
            harmony.PatchAll();
            UnityEngine.Debug.Log("Hello from Foliage v" + FOLIAGE_VERSION);

            ModTransfer.DeleteTempRoot();
            ModTransfer.Initialize();

            LoadMods();
        }
    }

    [HarmonyPatch(typeof(Soul), "DeathScreen")]
    public class DeathScreenPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Soul __instance) => FoliageEvents.RaisePlayerDeath(__instance);
    }

    [HarmonyPatch(typeof(Soul), "UpdateBrain")]
    public class UpdateBrainPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Soul __instance) => FoliageEvents.RaiseBrainUpdate(__instance);
    }

    [HarmonyPatch(typeof(Soul), "Action")]
    public class ActionPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Soul __instance) => FoliageEvents.RaiseSoulAction(__instance);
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

    [HarmonyPatch(typeof(Universe), "LoadCards")]
    public static class Patch_LoadCards
    {
        static void Postfix(Universe __instance)
        {
            FoliageRegistry.InjectCustomCards(__instance);
        }
    }

    [HarmonyPatch(typeof(Soul), "FirstBreath")]
    public class FirstBreathPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Soul __instance, Camera neweyes) => FoliageEvents.RaiseSoulFirstBreath(__instance, neweyes);
    }

    [HarmonyPatch(typeof(Menu), "Live")]
    public static class Patch_MenuLive
    {
        static bool Prefix(Menu __instance)
        {
            if (!ModManagerWindow.Visible) return true;

            if (!__instance.open || Universe.loading || (Lord.world != null && Lord.world.loading_world))
            {
                ModManagerWindow.ForceClose();
                return true;
            }

            ModManagerWindow.Update();
            FoliageUi.DrawWindows();
            return false;
        }
    }

    [HarmonyPatch(typeof(Menu), "Menu_Main")]
    public class MenuPatch
    {
        private static Window injectedInto;

        [HarmonyPostfix]
        public static void Postfix(Menu __instance)
        {
            try
            {
                Window window = AccessTools.Field(typeof(Menu), "w_uni").GetValue(__instance) as Window;

                if (window == null)
                {
                    injectedInto = null;
                    return;
                }

                if (injectedInto != window)
                {
                    Button foliageButton = new Button("foliage")
                    {
                        height_sizer = 1.25f,
                        dark = false
                    };
                    InsertButtonAfter(window, "import mods", foliageButton);

                    FoliageLoader.currentWindow = window;
                    window.Finish();
                    injectedInto = window;
                    FoliageLoader.isInitialized = true;
                }

                if (window.input && window.b == "foliage")
                    ModManagerWindow.Open(__instance.menu_x, __instance.menu_y);

                ModManagerWindow.Update();

                FoliageEvents.RaiseMenuUpdate(__instance);

                FoliageUi.DrawWindows();
            }
            catch (Exception e)
            {
                UnityEngine.Debug.Log("Foliage error: " + e.Message);
            }
        }

        private static void InsertButtonAfter(Window window, string afterButtonName, Button newButton)
        {
            Button anchor = window.GetButton(afterButtonName);
            if (anchor == null)
            {
                window.AddDown(newButton);
                return;
            }

            float insertY = anchor.local_y1 + anchor.height + window.button_spacing;
            float shift = window.button_height * newButton.height_sizer + window.button_spacing;

            foreach (Button existing in window.buttons)
            {
                if (existing.local_y1 >= insertY - 0.01f)
                    existing.local_y1 += shift;
            }

            window.Add(0f, insertY, newButton);
        }
    }
}