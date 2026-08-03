using Foliage.API;
using Steamworks;
using System.Collections.Generic;
using UnityEngine;

namespace Foliage
{
    // The consent gate in front of ModTransfer. Nothing is downloaded, written, or loaded until the
    // player has seen exactly what a server wants to run on their machine and said yes: a mod is
    // arbitrary code from a stranger, so the decision is explicit, per-server, and never remembered.
    //
    // Sits between the server browser and JoinLobby. That placement is what lets a downloaded mod be
    // loaded at all rather than merely stored - the universe hasn't been built yet, so a mod
    // arriving here is in the same position as one toggled on in the mod manager.
    public static class ModTransferWindow
    {
        private static Window window;
        private static CSteamID pendingLobby;
        private static bool active;

        public static bool Visible => active;

        /// <summary>
        /// Entry point from the lobby-list click. Returns true if it took over the join - the caller
        /// must then not join itself; the lobby is entered later, once the player has decided.
        /// </summary>
        public static bool InterceptJoin(CSteamID lobby)
        {
            if (active) return true;

            CSteamID host = SteamMatchmaking.GetLobbyOwner(lobby);

            ModCompatibilityReport report = ModSync.Compare(
                SteamMatchmaking.GetLobbyData(lobby, ModSync.KeyFoliage),
                SteamMatchmaking.GetLobbyData(lobby, ModSync.KeyMods));

            // Nothing missing, or a server that isn't running Foliage at all - join exactly as the
            // base game would, with no dialog in the way.
            if (report.Result != ModCompatibility.Missing) return false;

            pendingLobby = lobby;
            active = true;

            ModTransfer.RequestOffers(host, success =>
            {
                // Nothing left to fetch (the server's mods turned out to already be installed) -
                // go straight in rather than showing an empty dialog.
                if (success && ModTransfer.State == TransferState.Done) JoinNow();
                Rebuild();
            });

            Rebuild();
            return true;
        }

        private static void JoinNow()
        {
            active = false;
            window?.Close();
            window = null;
            SteamMatchmaking.JoinLobby(pendingLobby);
        }

        private static void Cancel()
        {
            active = false;
            window?.Close();
            window = null;
            // Anything already written for this attempt is removed - declining has to leave the
            // machine exactly as it was.
            ModTransfer.CleanUp();
        }

        public static void Update()
        {
            if (!active) return;

            if (window == null) Rebuild();
            if (window == null) return;

            Window.SetFirst(window);
            Window.EnsureAdd(window, false);
            Window.EnsureAdd(window);
            window.Live();

            if (window.close)
            {
                Cancel();
                return;
            }

            // The dialog is rebuilt whenever the transfer moves to another stage, so its progress
            // and status text track the download without polling anything.
            if (lastState != ModTransfer.State)
            {
                lastState = ModTransfer.State;
                Rebuild();
                return;
            }

            if (!window.input || string.IsNullOrEmpty(window.b)) return;

            switch (window.b)
            {
                case "download and join":
                    ModTransfer.AcceptAndDownload();
                    Rebuild();
                    break;
                case "join anyway":
                    // Explicitly allowed: the player may know the missing mods are cosmetic. The
                    // server decides what actually happens next, not us.
                    ModTransfer.Decline();
                    JoinNow();
                    break;
                case "cancel":
                    Cancel();
                    break;
            }
        }

        private static TransferState lastState = TransferState.Idle;

        private static void Rebuild()
        {
            window?.Close();
            window = null;
            if (!active) return;

            window = new Window("server mods", false, 0f, 0f, 760f, 620f)
            {
                resizable = false,
                dragable = false
            };

            switch (ModTransfer.State)
            {
                case TransferState.RequestingList:
                    window.AddDown(Label("asking the server what it runs...", 1.2f));
                    window.AddDown(new Button("cancel") { translate = false, height_sizer = 1.3f });
                    break;

                case TransferState.AwaitingConsent:
                    BuildConsentBody();
                    break;

                case TransferState.Downloading:
                case TransferState.Installing:
                    window.AddDown(Label(ModTransfer.StatusMessage, 1.2f));
                    window.AddDown(Label(Mathf.RoundToInt(ModTransfer.Progress * 100f) + "%", 1.6f));
                    window.AddDown(new Button("cancel") { translate = false, height_sizer = 1.3f });
                    break;

                case TransferState.Failed:
                    window.AddDown(Label("could not get the server's mods", 1.4f));
                    window.AddDown(Label(ModTransfer.StatusMessage, 1f));
                    window.AddDown(new Button("join anyway") { translate = false, height_sizer = 1.3f });
                    window.AddDown(new Button("cancel") { translate = false, height_sizer = 1.3f });
                    break;

                default:
                    window.AddDown(Label(ModTransfer.StatusMessage, 1.2f));
                    window.AddDown(new Button("cancel") { translate = false, height_sizer = 1.3f });
                    break;
            }

            window.Finish();
        }

        private static void BuildConsentBody()
        {
            List<ModOffer> offers = ModTransfer.PendingOffers;

            window.AddDown(Label("this server runs mods you don't have", 1.4f));
            // Stated plainly rather than softened. A mod is code that runs with the game's full
            // access to the machine, and the player is the only one who can judge whether this
            // particular server is worth that.
            window.AddDown(Label("mods are programs. they run with the same access as the game itself.", 1f));
            window.AddDown(Label("only accept from servers you trust.", 1f));

            int totalBytes = 0;
            foreach (ModOffer offer in offers)
            {
                totalBytes += offer.SizeBytes;
                window.AddDown(Label($"{offer.Name} {offer.Version} by {offer.Author} - {offer.SizeLabel}", 1.1f));
                // The hash is what the consent is actually pinned to: ModTransfer refuses to install
                // anything whose bytes don't match it, so showing it makes the promise checkable.
                window.AddDown(Label("sha256 " + offer.Sha256.Substring(0, 16) + "...", 0.85f));
            }

            window.AddDown(Label($"{offers.Count} mod(s), {totalBytes / 1024} KB total", 1.1f));
            window.AddDown(Label("they are deleted when you leave this server.", 1f));

            window.AddDown(new Button("download and join") { translate = false, height_sizer = 1.4f, glow = true });
            window.AddDown(new Button("join anyway") { translate = false, height_sizer = 1.2f });
            window.AddDown(new Button("cancel") { translate = false, height_sizer = 1.2f });
        }

        private static Button Label(string text, float size) => new Button(text)
        {
            translate = false,
            height_sizer = size,
            dark = false,
            background = false,
            alignX = AlignX.Left
        };
    }
}
