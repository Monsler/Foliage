using Foliage.API;
using HarmonyLib;
using System;
using Steamworks;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Foliage
{
    // The host side of the handshake. Net.OnJoinLobby is where the game itself stamps
    // "host"/"survival"/"version" onto a lobby it just created (Net.cs:1813), so Foliage's keys go
    // on in the same place - by the time any client can see the lobby, they're already there.
    [HarmonyPatch(typeof(Net), "OnJoinLobby")]
    public static class Patch_OnJoinLobby
    {
        static void Postfix(Net __instance)
        {
            // The vanilla method bails out via LeaveLobby() when the game version doesn't match,
            // and a postfix still runs after that - so re-check rather than assume we're in a lobby.
            if (!Net.online) return;

            if (Net.host)
            {
                PublishModList(__instance.lobbyID);
                return;
            }

            ReportServerMods(__instance);
        }

        private static void PublishModList(CSteamID lobbyID)
        {
            List<ModRef> mods = ModSync.LocalMods();
            SteamMatchmaking.SetLobbyData(lobbyID, ModSync.KeyFoliage, FoliageLoader.FOLIAGE_VERSION);
            SteamMatchmaking.SetLobbyData(lobbyID, ModSync.KeyMods, ModSync.Encode(mods));
            Debug.Log($"[Foliage] Advertising {mods.Count} mod(s) on the lobby: {string.Join(", ", mods.Select(m => m.ToString()).ToArray())}");
        }

        // Advisory only, on purpose. Kicking the player out here would be a worse experience than
        // the base game gives them and, more to the point, mod transfer is the actual fix for a
        // mismatch - so this stage only tells them what's wrong, in the chat log they're already
        // looking at.
        private static void ReportServerMods(Net net)
        {
            ModCompatibilityReport report = ModSync.Compare(
                SteamMatchmaking.GetLobbyData(net.lobbyID, ModSync.KeyFoliage),
                SteamMatchmaking.GetLobbyData(net.lobbyID, ModSync.KeyMods));

            if (report.Result == ModCompatibility.Unknown || report.Result == ModCompatibility.Match)
                return;

            Color color = report.Result == ModCompatibility.Missing ? Color.red : Color.yellow;
            net.AddChatMessage(null, "foliage: mod list differs from the server", color);
            foreach (string line in ModSync.DetailedSummary(report).Split('\n'))
            {
                if (line.Length > 0) net.AddChatMessage(null, line, color);
            }
        }
    }

    // The entry point for all mod-to-mod traffic. Runs as a prefix so the game never sees the
    // packet at all: Process_Packet would otherwise drop it (harmlessly - 200 matches no case and
    // is above dont_queue), but intercepting first also means mod messages work before the world
    // has finished loading, which is exactly when a mod most wants to sync its initial state.
    [HarmonyPatch(typeof(Net), "Process_Packet")]
    public static class Patch_ProcessPacket
    {
        static bool Prefix(Net.PacketType type, ReadOnlyMemory<byte> data, CSteamID sender, ref bool __result)
        {
            if ((byte)type != FoliageNetwork.FoliagePacketType) return true;

            FoliageNetwork.Receive(data, sender);

            // false is the game's "keep reading this channel" result - returning true is reserved
            // for packets that tear the connection down (Kick), which this never is.
            __result = false;
            return false;
        }
    }

    // Puts the consent dialog in front of the join when the server runs mods the player doesn't
    // have. A prefix rather than a postfix because the decision has to happen *instead of* the
    // vanilla JoinLobby call, not after it - the whole point is to load the missing mods while
    // still in the menu, before a universe exists.
    [HarmonyPatch(typeof(Net), "Window_LobbyList")]
    public static class Patch_WindowLobbyList
    {
        static bool Prefix(Net __instance)
        {
            // The offline half of the pump. This method runs every frame the server browser is on
            // screen, which is exactly the stretch where Net.Live() isn't running and the transfer
            // still has to make progress.
            FoliageNetwork.PumpCore();

            // While the dialog is up it owns the screen, exactly like ModManagerWindow does with
            // the menu - otherwise the lobby list underneath would keep taking clicks.
            if (ModTransferWindow.Visible)
            {
                ModTransferWindow.Update();
                return false;
            }

            Window lobbyList = Traverse.Create(__instance).Field("w_lobby_list").GetValue<Window>();
            if (lobbyList == null || !lobbyList.input) return true;

            List<CSteamID> lobbies = Traverse.Create(__instance).Field("lobbies").GetValue<List<CSteamID>>();
            List<Button> buttons = Traverse.Create(__instance).Field("lobbies_buttons").GetValue<List<Button>>();
            if (lobbies == null || buttons == null) return true;

            // Same filtered ordering Patch_AddLobbyButtons builds, for the same reason.
            List<CSteamID> shown = lobbies.Where(l => SteamMatchmaking.GetLobbyOwner(l) != __instance.myID).ToList();

            for (int i = 0; i < buttons.Count && i < shown.Count; i++)
            {
                if (lobbyList.press != buttons[i]) continue;
                // Handled here or not, the vanilla method must not also run for this click - it
                // would join the lobby out from under the dialog.
                return !ModTransferWindow.InterceptJoin(shown[i]);
            }

            return true;
        }
    }

    // Drives Foliage's own channel while connected. The menu side is covered by
    // Patch_WindowLobbyList instead, because Lord skips Net.Live() entirely when offline.
    [HarmonyPatch(typeof(Net), "Live")]
    public static class Patch_NetLive
    {
        static void Postfix() => FoliageNetwork.PumpCore();
    }

    // A server's mods are guests for exactly as long as the session lasts.
    [HarmonyPatch(typeof(Net), "LeaveLobby")]
    public static class Patch_LeaveLobby
    {
        static void Postfix() => ModTransfer.CleanUp();
    }

    // Annotates each row of the server browser with what the lobby is running, read straight from
    // lobby data - no connection to the host needed, so the player sees it before committing.
    [HarmonyPatch(typeof(Net), "AddLobbyButtons")]
    public static class Patch_AddLobbyButtons
    {
        static void Postfix(Net __instance)
        {
            List<CSteamID> lobbies = Traverse.Create(__instance).Field("lobbies").GetValue<List<CSteamID>>();
            List<Button> buttons = Traverse.Create(__instance).Field("lobbies_buttons").GetValue<List<Button>>();
            if (lobbies == null || buttons == null) return;

            // Rebuilds the same filtering the vanilla loop applies (it skips the player's own
            // lobby), so index i lines up with the button it created.
            List<CSteamID> shown = lobbies.Where(l => SteamMatchmaking.GetLobbyOwner(l) != __instance.myID).ToList();

            for (int i = 0; i < buttons.Count && i < shown.Count; i++)
            {
                ModCompatibilityReport report = ModSync.Compare(
                    SteamMatchmaking.GetLobbyData(shown[i], ModSync.KeyFoliage),
                    SteamMatchmaking.GetLobbyData(shown[i], ModSync.KeyMods));

                // The label is appended to the existing last line rather than given a line of its
                // own: the button's height was already sized for two lines by AddLobbyButtons, and
                // Button renders from .name every frame (Button.cs:432), so editing it in place
                // needs no relayout - but adding a line would clip. Click handling compares button
                // references, not text (Net.Window_LobbyList), so retitling is safe.
                string marker = report.Result == ModCompatibility.Missing ? " !" : "";
                buttons[i].name += " - " + report.ShortSummary() + marker;
            }
        }
    }
}
