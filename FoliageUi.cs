using Foliage.API;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace Foliage
{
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
            // Attributed the same way FoliageBlock/FoliageCard.Register() do it, so disabling a mod
            // takes its windows down with it without mod authors passing their id around.
            Assembly caller = Assembly.GetCallingAssembly();
            window.OwnerModId = FoliageHost.AssemblyToModId.TryGetValue(caller, out string modId) ? modId : null;
            FoliageHost.Windows.Add(window);
            return window;
        }
    }

    // The mod manager dialog, built as a direct copy of the game's own settings screen structure
    // (Menu.Menu_Settings + Menu_Settings_Audio): a small headerless icon "tabs" strip at the bottom
    // (filter buttons + exit, laid out with AddRight, same size/flags as w_tabs) and a content window
    // above it (same size/flags as w_audio) showing the mod list. A third window - fixed size,
    // non-draggable/non-resizable, filling the remaining width at the same height as the list - shows
    // the selected mod's details, so picking a mod never replaces the list.
    public static class ModManagerWindow
    {
        // Mirrors Menu's private settings_size_x/settings_size_y so the list window matches the
        // settings window's exact dimensions.
        private static float ListWidth => Soul.tab_width * 5.6f;
        private static float PanelHeight => 900f - Soul.tab_width;
        private const float DetailGap = 12f;
        private const float DetailRightMargin = 40f;

        private static readonly List<string> FilterOptions = new List<string> { "All", "Loaded", "Disabled", "Error" };
        private static readonly Dictionary<string, string> FilterIconFiles = new Dictionary<string, string>
        {
            { "All", "mods_all.png" },
            { "Loaded", "mods_loaded.png" },
            { "Disabled", "mods_off.png" },
            { "Error", "mods_failed_error.png" }
        };

        private static readonly Dictionary<string, Texture2D> modIconCache = new Dictionary<string, Texture2D>();
        private static readonly Dictionary<string, Texture2D> tabIconCache = new Dictionary<string, Texture2D>();

        private static bool built;
        private static float builtX, builtY;
        private static bool visible;
        private static string currentFilter = "All";
        private static string selectedKey;

        private static Window tabsWindow;
        private static Window contentWindow;
        private static Window detailWindow;
        private static readonly Dictionary<string, string> rowKeyByLabel = new Dictionary<string, string>();
        private static Button enableToggle;
        private static bool enableToggleState;
        // Result of the most recent toggle, shown under the button. Belongs to one mod, so it is
        // cleared whenever the selection moves - see the selection handlers in Update().
        private static string toggleNotice;
        private static string repoUrl;

        private static readonly Vector4 WarningTextColor = new Vector4(1f, 0.35f, 0.35f, 1f);

        public static bool Visible => visible;

        // Called from the "foliage" button in the main menu. Mirrors how the settings screen takes
        // over: Menu.Live is patched (see Patch_MenuLive) to skip the rest of the menu entirely while
        // a mod dialog is open, so there's no floating-window-over-menu clutter.
        public static void Open(float x, float y)
        {
            visible = true;
            if (built) return;

            built = true;
            builtX = x;
            builtY = y;
            Rebuild();
        }

        // Used by Patch_MenuLive to drop the dialog if the game leaves the pre-world menu screen
        // while it's still open, so the menu never stays suppressed outside of it.
        public static void ForceClose()
        {
            if (visible) CloseDialog();
        }

        private static void CloseDialog()
        {
            visible = false;
            built = false;
            tabsWindow?.Close();
            contentWindow?.Close();
            detailWindow?.Close();
            tabsWindow = null;
            contentWindow = null;
            detailWindow = null;
        }

        private static string HeaderText => $"foliage ({FoliageLoadReport.Entries.Count(e => e.Loaded)} mods loaded)";

        // Thrown away and rebuilt on every filter change / mod selection / back navigation - the old
        // windows must be explicitly Close()d first, otherwise they stay registered in
        // Window.windows/popups forever and keep intercepting clicks meant for their replacements.
        private static void Rebuild()
        {
            tabsWindow?.Close();
            contentWindow?.Close();
            detailWindow?.Close();
            rowKeyByLabel.Clear();
            enableToggle = null;
            repoUrl = null;

            BuildTabs();
            BuildContentList();

            ModLoadEntry selected = FoliageLoadReport.Entries.FirstOrDefault(e => EntryKey(e) == selectedKey);
            detailWindow = selected != null ? BuildDetailWindow(selected) : null;
        }

        private static void BuildTabs()
        {
            // Exact copy of Menu.Menu_Settings' w_tabs construction.
            tabsWindow = new Window("tabs", false, builtX, builtY - PanelHeight, ListWidth, Soul.tab_width, 0.7f)
            {
                resizable = false,
                dragable = false,
                closable = false,
                collapsable = false,
                dark_mode = false,
                headerless = true,
                padding = 0f,
                darkness = 0.5f,
                escapable = true
            };

            foreach (string filter in FilterOptions)
            {
                Button tab = new Button(filter)
                {
                    translate = false,
                    fixed_width = Soul.tab_width,
                    fixed_height = Soul.tab_width,
                    background = filter == currentFilter,
                    tooltip = filter + " mods"
                };
                ApplyIcon(tab, FilterIconFiles.TryGetValue(filter, out string file) ? LoadTabIcon(file) : null);
                tabsWindow.AddRight(tab);
            }

            tabsWindow.latest_x += Soul.tab_width * 0.25f;
            Button exitTab = new Button("exit mods")
            {
                translate = false,
                fixed_width = Soul.tab_width,
                fixed_height = Soul.tab_width,
                background = true,
                tooltip = "close"
            };
            // Reuse the same icon the settings screen's own "exit settings" tab uses.
            ApplyIcon(exitTab, Lord.menu != null ? Lord.menu.uni_ui?.mpb_exit : null);
            tabsWindow.AddRight(exitTab);

            tabsWindow.Finish();
        }

        private static void ApplyIcon(Button button, Texture2D texture)
        {
            if (texture == null) return;
            MaterialPropertyBlock mpb = new MaterialPropertyBlock();
            mpb.SetTexture(Lord._MainTex, texture);
            button.icon = mpb;
            button.show_text = false;
        }

        private static void ApplyIcon(Button button, MaterialPropertyBlock mpb)
        {
            if (mpb == null) return;
            button.icon = mpb;
            button.show_text = false;
        }

        private static void BuildContentList()
        {
            // Exact copy of Menu.Menu_Settings_Audio's w_audio construction.
            contentWindow = new Window(HeaderText, true, builtX, builtY, ListWidth, PanelHeight, 0.8f)
            {
                resizable = false,
                dragable = false,
                escapable = false,
                closable = false,
                whole_screen_scrollable = false,
                footer_centered = true
            };

            List<ModLoadEntry> entries = FoliageLoadReport.Entries
                .Where(MatchesFilter)
                .OrderBy(e => DisplayName(e), System.StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (ModLoadEntry entry in entries)
            {
                string key = EntryKey(entry);
                string label = DisplayName(entry);
                // Keep row labels unique so window.b (which reports the clicked button's name) maps
                // back to exactly one mod, without cluttering the visible text - collisions are rare
                // for a mod list, so a plain counter suffix is enough.
                while (rowKeyByLabel.ContainsKey(label)) label += " ";
                rowKeyByLabel[label] = key;

                contentWindow.AddDown(new Button(label)
                {
                    translate = false,
                    height_sizer = 1.25f,
                    dark = false,
                    selected_background = key == selectedKey
                });
            }

            contentWindow.Finish();
        }

        // Fixed-size, non-draggable/non-resizable, filling whatever width remains to the right of the
        // list at the same height as the list - never a floating window the player can drag around.
        private static Window BuildDetailWindow(ModLoadEntry entry)
        {
            float x = builtX + ListWidth + DetailGap;
            float width = Mathf.Max(200f, Lord.bounds_right - x - DetailRightMargin);

            Window win = new Window("details", false, x, builtY, width, PanelHeight, 0.8f)
            {
                resizable = false,
                dragable = false,
                escapable = false,
                closable = false,
                whole_screen_scrollable = false,
                footer_centered = true
            };

            // Icon+name read as one centered identity block, like the mockup - AddDown always spans
            // the full window width and left-aligns a fixed-size button, so the icon is placed with
            // the low-level Add(x,y,...) at a manually centered x instead. The window's own chrome
            // title already reads "details", so nothing repeats that as a second in-body heading.
            Texture2D icon = LoadModIcon(entry);
            if (icon != null)
            {
                const float iconSize = 140f;
                win.Add((width - iconSize) * 0.5f, win.latest_y, new ImageButton("icon", icon) { fixed_height = iconSize, fixed_width = iconSize, circle_frame = false });
            }

            win.AddDown(new Button(DisplayName(entry)) { translate = false, height_sizer = 1.6f, dark = true });

            bool canToggle = entry.ResolveStatus != ModStatus.InvalidManifest && entry.ResolveStatus != ModStatus.DuplicateId;
            if (canToggle)
            {
                enableToggleState = !FoliageHost.LoadDisabledModIds().Contains(entry.ModId);
                enableToggle = new Button(enableToggleState ? "Mod enabled" : "Mod disabled")
                {
                    translate = false,
                    height_sizer = 1.4f,
                    background = true,
                    glow = enableToggleState
                };
                win.AddDown(enableToggle);

                // Whatever the last toggle actually did, in the mod's own words - "restart to
                // apply" is no longer the blanket truth, so the line only says it when the runtime
                // reports it. Blank on first open, since nothing has been toggled yet.
                if (!string.IsNullOrEmpty(toggleNotice))
                    win.AddDown(new Button(toggleNotice) { translate = false, height_sizer = 0.9f, dark = false, background = false, alignX = AlignX.Left });
            }

            win.AddDown(new Button("Version " + DisplayVersion(entry)) { translate = false, height_sizer = 1f, dark = false, background = false, alignX = AlignX.Left });

            string author = entry.Instance?.Author ?? entry.Manifest?.Author;
            if (!string.IsNullOrEmpty(author))
                win.AddDown(new Button("By " + author) { translate = false, height_sizer = 1f, dark = false, background = false, alignX = AlignX.Left });

            string description = entry.Manifest?.Description;
            if (!string.IsNullOrEmpty(description))
                win.AddDown(new Button(description) { translate = false, height_sizer = 2f, dark = false, background = false, alignX = AlignX.Left });

            win.AddDown(new Button("Status: " + StatusLine(entry)) { translate = false, height_sizer = 1.4f, dark = false, background = false, alignX = AlignX.Left });

            List<ModDependency> dependencies = entry.Manifest?.Dependencies;
            if (dependencies != null && dependencies.Count > 0)
            {
                win.AddDown(new Button("Dependencies") { translate = false, height_sizer = 1.8f, dark = false, background = false, alignX = AlignX.Left });

                List<ModDependency> satisfied = new List<ModDependency>();
                List<ModDependency> unsatisfied = new List<ModDependency>();
                foreach (ModDependency dep in dependencies)
                {
                    ModLoadEntry depEntry = FoliageLoadReport.Entries.FirstOrDefault(e => e.ModId == dep.Id);
                    bool ok = depEntry != null && depEntry.Loaded && ModVersionRange.Satisfies(depEntry.Manifest.Version, dep.VersionRange);
                    (ok ? satisfied : unsatisfied).Add(dep);
                }

                if (satisfied.Count > 0)
                {
                    win.AddDown(new Button("Satisfied:") { translate = false, height_sizer = 1.1f, dark = false, background = false, alignX = AlignX.Left });
                    foreach (ModDependency dep in satisfied) AddDependencyRow(win, dep, true);
                }
                if (unsatisfied.Count > 0)
                {
                    win.AddDown(new Button("Unsatisfied:") { translate = false, height_sizer = 1.1f, dark = false, background = false, alignX = AlignX.Left });
                    foreach (ModDependency dep in unsatisfied) AddDependencyRow(win, dep, false);
                }
            }

            if (!string.IsNullOrEmpty(entry.Manifest?.RepoUrl))
            {
                repoUrl = entry.Manifest.RepoUrl;
                win.AddDown(new Button("Open repository") { translate = false, height_sizer = 1.25f, dark = false });
            }

            win.Finish();
            return win;
        }

        // One row per dependency, two pieces: a name+author button with the dependency's own mod icon
        // set via Button.icon (the same built-in icon-beside-label rendering the settings tabs use -
        // one pill, icon and text together and vertically centered, not a separate bolted-on image),
        // and a second button with the version requirement. AddRight then NewLine() to start the next
        // row back at the left edge.
        private static void AddDependencyRow(Window win, ModDependency dep, bool satisfied)
        {
            ModLoadEntry depEntry = FoliageLoadReport.Entries.FirstOrDefault(e => e.ModId == dep.Id);
            string label = depEntry != null ? DisplayName(depEntry) : dep.Id;
            string author = depEntry?.Instance?.Author ?? depEntry?.Manifest?.Author;
            string optional = dep.Required ? "" : " (optional)";

            Button nameButton = new Button(string.IsNullOrEmpty(author) ? label : $"{label}\nBy {author}")
            {
                translate = false,
                height_sizer = 1.8f,
                dark = false,
                background = true,
                alignX = AlignX.Left
            };

            // Fall back to the "error" tab icon when the dependency mod isn't installed at all (no
            // icon.png to load), so an unsatisfied row is never blank where satisfied ones have a
            // picture.
            Texture2D icon = depEntry != null ? LoadModIcon(depEntry) : null;
            if (icon == null && !satisfied)
                icon = LoadTabIcon(FilterIconFiles["Error"]);
            if (icon != null)
            {
                MaterialPropertyBlock mpb = new MaterialPropertyBlock();
                mpb.SetTexture(Lord._MainTex, icon);
                nameButton.icon = mpb;
            }
            win.AddRight(nameButton);

            string requirement = satisfied
                ? $"required {dep.VersionRange}{optional}"
                : $"required {dep.VersionRange}{optional}\n{DependencyReason(dep, depEntry)}";

            Button requirementButton = new Button(requirement) { translate = false, height_sizer = 1.8f, dark = false, background = true };
            win.AddRight(requirementButton);

            // Tint the reason text red for anything unsatisfied - the only per-text color hook this
            // UI framework exposes (there's no simple "background color" override on Button itself).
            if (!satisfied && requirementButton.text_name != null)
            {
                requirementButton.text_name.first_color = WarningTextColor;
                requirementButton.text_name.second_color = WarningTextColor;
            }

            win.NewLine();
        }

        // The dependency's own actual status, not a guess from just its version number - "missing"
        // covers the not-installed-at-all case, StatusLine() surfaces the real reason if it exists
        // but failed to load (error text, disabled, etc.), and a version mismatch is only reported
        // once we know it's genuinely installed and loaded fine otherwise.
        private static string DependencyReason(ModDependency dep, ModLoadEntry depEntry)
        {
            if (depEntry == null) return "missing";
            if (!depEntry.Loaded) return StatusLine(depEntry);
            if (!ModVersionRange.Satisfies(depEntry.Manifest?.Version, dep.VersionRange))
                return $"installed version {depEntry.Manifest?.Version} does not satisfy {dep.VersionRange}";
            return "ok";
        }

        private static string PluginFolder => Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

        private static Texture2D LoadTabIcon(string fileName)
        {
            if (tabIconCache.TryGetValue(fileName, out Texture2D cached)) return cached;

            string path = Path.Combine(PluginFolder, "icons", fileName);
            Texture2D texture = MakeSquare(LoadPng(path));
            tabIconCache[fileName] = texture;
            return texture;
        }

        private static Texture2D LoadModIcon(ModLoadEntry entry)
        {
            string folder = entry.Manifest?.FolderPath;
            if (string.IsNullOrEmpty(folder)) return null;

            if (modIconCache.TryGetValue(folder, out Texture2D cached)) return cached;

            string iconFile = string.IsNullOrEmpty(entry.Manifest.Icon) ? "icon.png" : entry.Manifest.Icon;
            Texture2D texture = MakeSquare(LoadPng(Path.Combine(folder, iconFile)));
            modIconCache[folder] = texture;
            return texture;
        }

        private static Texture2D LoadPng(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                Texture2D texture = new Texture2D(2, 2);
                ImageConversion.LoadImage(texture, bytes);
                return texture;
            }
            catch
            {
                return null;
            }
        }

        // Button/ImageButton always draw the icon on a square quad, so a non-square source texture
        // gets uniformly stretched to fill it. Padding it out to a square canvas first (transparent
        // bars, image centered, native aspect ratio kept) makes it fit instead of stretch.
        private static Texture2D MakeSquare(Texture2D source)
        {
            if (source == null || source.width == source.height) return source;

            int size = Mathf.Max(source.width, source.height);
            Texture2D square = new Texture2D(size, size, TextureFormat.RGBA32, false);
            square.SetPixels32(new Color32[size * size]); // fully transparent
            square.SetPixels32((size - source.width) / 2, (size - source.height) / 2, source.width, source.height, source.GetPixels32());
            square.Apply();
            return square;
        }

        private static bool MatchesFilter(ModLoadEntry e)
        {
            switch (currentFilter)
            {
                case "Loaded": return e.Loaded;
                // e.ResolveStatus is a snapshot from when the game launched - the live disabled set is
                // the only thing that actually changes within a session (via the toggle), so that's
                // what the filter has to check, not the frozen launch-time status.
                case "Disabled": return FoliageHost.LoadDisabledModIds().Contains(EntryKey(e));
                case "Error": return e.FailedStage != null
                    || (e.ResolveStatus != ModStatus.Ready && e.ResolveStatus != ModStatus.Disabled);
                default: return true;
            }
        }

        // Drawn on top of whatever the menu is already doing, every frame this dialog is open. Same
        // convention Menu_Settings/_Audio use: the tabs window is pulled to the front every frame
        // with SetFirst, the content/detail windows are just kept registered via EnsureAdd.
        //
        // No text-input widgets here on purpose: Lord.TYPING (which gates player movement) is a live
        // scan of every registered window for a StringButton that's hovered or mid-edit - since this
        // dialog isn't exclusive/modal, a stray StringButton left in that state would silently freeze
        // the player the moment they walk into a world with the dialog still open. Was actually hit
        // during testing with the mod-search box - removed rather than fought.
        public static void Update()
        {
            if (tabsWindow == null || contentWindow == null) return;

            Window.SetFirst(tabsWindow);
            tabsWindow.Live();
            Window.EnsureAdd(contentWindow, false);
            Window.EnsureAdd(contentWindow);
            contentWindow.Live();
            if (detailWindow != null)
            {
                // warning_color is a decaying flash, not a persistent tint - reasserting it every
                // frame before Live()/Render() keeps the "disabled" pill solid red instead of fading.
                if (enableToggle != null && !enableToggleState)
                    enableToggle.warning_color = 1f;

                Window.EnsureAdd(detailWindow, false);
                Window.EnsureAdd(detailWindow);
                detailWindow.Live();
            }

            if (tabsWindow.close)
            {
                CloseDialog();
                return;
            }

            if (tabsWindow.input && !string.IsNullOrEmpty(tabsWindow.b))
            {
                if (tabsWindow.b == "exit mods")
                {
                    CloseDialog();
                    return;
                }

                if (FilterOptions.Contains(tabsWindow.b) && tabsWindow.b != currentFilter)
                {
                    currentFilter = tabsWindow.b;
                    selectedKey = null;
                    toggleNotice = null;
                    Rebuild();
                    return;
                }
            }

            if (contentWindow.input && !string.IsNullOrEmpty(contentWindow.b)
                && rowKeyByLabel.TryGetValue(contentWindow.b, out string clickedKey) && clickedKey != selectedKey)
            {
                selectedKey = clickedKey;
                toggleNotice = null;
                Rebuild();
                return;
            }

            if (detailWindow == null || !detailWindow.input || string.IsNullOrEmpty(detailWindow.b))
                return;

            if (detailWindow.b == "Open repository" && !string.IsNullOrEmpty(repoUrl))
                Application.OpenURL(repoUrl);

            if (enableToggle != null && (detailWindow.b == "Mod enabled" || detailWindow.b == "Mod disabled"))
            {
                // The runtime is the authority on what happened, not the button: a load can fail
                // and a disable can cascade into dependents, so the new toggle state is read back
                // from the outcome rather than assumed to be the flip of the old one.
                ModToggleResult result = ModRuntime.SetEnabled(selectedKey, !enableToggleState);

                if (result.Outcome == ModToggleOutcome.Blocked)
                {
                    // Nothing was applied, and SetEnabled already rolled the persisted choice
                    // forward - put it back so the file matches what's actually running.
                    FoliageHost.SetModEnabled(selectedKey, enableToggleState);
                }

                toggleNotice = result.Message;
                Rebuild();
            }
        }

        private static string EntryKey(ModLoadEntry entry)
            => !string.IsNullOrEmpty(entry.ModId) ? entry.ModId : entry.Manifest?.FolderPath ?? "?";

        private static string DisplayName(ModLoadEntry e) => e.Instance?.Name ?? e.Manifest?.Name ?? e.ModId ?? "?";
        private static string DisplayVersion(ModLoadEntry e) => e.Instance?.Version ?? e.Manifest?.Version ?? "?";
        private static string AuthorSuffix(ModLoadEntry e)
        {
            string author = e.Instance?.Author ?? e.Manifest?.Author;
            return string.IsNullOrEmpty(author) ? "" : $" by {author}";
        }

        private static string StatusLine(ModLoadEntry e)
        {
            if (e.Loaded) return "loaded";
            if (e.FailedStage != null) return $"error ({e.FailedStage}): {e.ErrorMessage}";

            switch (e.ResolveStatus)
            {
                case ModStatus.Disabled: return "disabled";
                case ModStatus.Ready: return "not loaded";
                default: return e.ResolveReason ?? e.ResolveStatus.ToString();
            }
        }
    }
}
