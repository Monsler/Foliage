using Steamworks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using UnityEngine;

namespace Foliage.API
{
    public delegate void ModMessageHandler(CSteamID sender, byte[] data);

    public enum Delivery
    {
        // Guaranteed and in order. Use for state a mod can't recompute - inventory, config, unlocks.
        Reliable,
        // Fire and forget. Use for per-frame chatter where the next message supersedes this one.
        Unreliable
    }

    // Mod-to-mod messaging between a host and its clients - the equivalent of Forge's SimpleChannel
    // or Fabric's networking API, built on the transport the game already runs.
    //
    // How it coexists with the base game: every message goes out as a Steam P2P packet whose first
    // byte is FoliagePacketType, a value far above anything Net.PacketType defines. A vanilla client
    // receiving one falls into the default arm of Net.Process_Packet, matches nothing in the inner
    // switch, and drops it - so a Foliage host is still joinable by unmodded players, and mod
    // traffic simply goes nowhere for them. On a Foliage client, Patch_ProcessPacket intercepts the
    // byte before the game ever sees it.
    //
    // Everything here runs on the main thread: Net polls channels 0-10 from its per-frame update
    // (Net.cs:922), so handlers may touch Unity objects directly.
    public static class FoliageNetwork
    {
        // Chosen to sit above every Net.PacketType member (the highest is ChatMessage = 25) with
        // room for the game to add more without colliding.
        public const byte FoliagePacketType = 200;

        // Steam channel numbers, picked for the send mode Net.GetChannelType maps them to
        // (Net.cs:2198): 0 is reliable-with-buffering, 10 is the only unreliable one. Both are
        // inside the 0-10 range Net actually polls, which is what makes them usable at all.
        private const int ReliableChannel = 0;
        private const int UnreliableChannel = 10;

        // Foliage's own traffic rides a channel the game never touches, and Foliage pumps it itself
        // (PumpCore). That's not tidiness: Lord only calls Net.Live() while Net.online is true
        // (Lord.cs:1810), so channels 0-10 are dead the entire time the player is in the menu -
        // which is precisely when the mod transfer has to run, before JoinLobby.
        private const int CoreChannel = 15;

        private class Subscription
        {
            public string ModId;
            public ModMessageHandler Handler;
        }

        // Keyed by the fully namespaced channel name ("modid:name").
        private static readonly Dictionary<string, Subscription> channels = new Dictionary<string, Subscription>();

        public static bool IsOnline => Net.online && Lord.net != null;
        public static bool IsHost => Net.online && Net.host;

        // Reserved namespace for Foliage's own channels (mod transfer). A real mod can never claim
        // it: mod ids come from folder names under Mods/, and the loader would have to have mapped
        // an assembly to this id for CallerModId to ever return it.
        internal const string CoreModId = "foliage";

        internal static void RegisterCoreChannel(string name, ModMessageHandler handler)
            => channels[CoreModId + ":" + name] = new Subscription { ModId = CoreModId, Handler = handler };

        // Unlike the public sends, these take an explicit target and no caller attribution - the
        // transfer protocol talks to peers it isn't yet in a lobby with, so it can't lean on
        // Lord.net.hostID or Net.players the way SendToServer/SendToAll do.
        internal static bool SendCore(CSteamID target, string name, byte[] data)
            => SendFrame(target, CoreModId + ":" + name, data, EP2PSend.k_EP2PSendReliable, CoreChannel);

        private static byte[] coreBuffer = new byte[ChunkCeiling];
        private const int ChunkCeiling = 96 * 1024;

        /// <summary>
        /// Reads whatever has arrived on Foliage's own channel. Driven from both the online path
        /// (Net.Live) and the menu path (the lobby list), since neither covers the other.
        /// </summary>
        internal static void PumpCore()
        {
            uint size = 0;
            while (SteamNetworking.IsP2PPacketAvailable(out size, CoreChannel))
            {
                if (size > coreBuffer.Length) coreBuffer = new byte[size];

                uint read = 0;
                CSteamID sender;
                if (!SteamNetworking.ReadP2PPacket(coreBuffer, size, out read, out sender, CoreChannel)) break;
                if (read < 1 || coreBuffer[0] != FoliagePacketType) continue;

                Receive(new ReadOnlyMemory<byte>(coreBuffer, 1, (int)read - 1), sender);
            }
        }

        /// <summary>
        /// Opens a named channel for the calling mod. The name is namespaced with the mod's id
        /// automatically, so two mods can both use "sync" without colliding, and a message only ever
        /// reaches the mod that sent it.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void RegisterChannel(string name, ModMessageHandler handler)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("channel name cannot be empty", nameof(name));
            if (handler == null) throw new ArgumentNullException(nameof(handler));

            string modId = ModIdOf(Assembly.GetCallingAssembly());
            string key = modId + ":" + name;
            if (channels.ContainsKey(key))
            {
                new FoliageLogger(modId).Error($"Channel \"{name}\" is already registered");
                return;
            }

            channels[key] = new Subscription { ModId = modId, Handler = handler };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void UnregisterChannel(string name)
            => channels.Remove(ModIdOf(Assembly.GetCallingAssembly()) + ":" + name);

        // Called by ModRuntime when a mod is disabled - a channel outliving its mod would dispatch
        // into unpatched, unregistered code.
        internal static void UnregisterMod(string modId)
        {
            foreach (string key in channels.Where(kv => kv.Value.ModId == modId).Select(kv => kv.Key).ToList())
                channels.Remove(key);
        }

        /// <summary>Client -> host. On the host itself this delivers to its own handler directly.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool SendToServer(string channel, byte[] data, Delivery delivery = Delivery.Reliable)
        {
            if (!IsOnline) return false;

            string key = ModIdOf(Assembly.GetCallingAssembly()) + ":" + channel;

            // Looping a packet through Steam back to ourselves would work but arrive a frame later,
            // so a host-side send is handed to the handler directly - mods can then use one code
            // path for "tell the server" regardless of which side they're on.
            if (IsHost)
            {
                Dispatch(key, Lord.net.myID, data ?? new byte[0]);
                return true;
            }
            return SendRaw(Lord.net.hostID, key, data, delivery);
        }

        /// <summary>Host -> every connected client. Does nothing on a client.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int SendToAll(string channel, byte[] data, Delivery delivery = Delivery.Reliable)
        {
            if (!IsHost) return 0;

            string key = ModIdOf(Assembly.GetCallingAssembly()) + ":" + channel;
            int sent = 0;
            // ToList: a handler could join or drop a player mid-iteration, and Net.players is a
            // plain Dictionary.
            foreach (CSteamID player in Lord.net.players.Keys.ToList())
            {
                if (player == Lord.net.myID) continue;
                if (SendRaw(player, key, data, delivery)) sent++;
            }
            return sent;
        }

        /// <summary>Host -> one specific client.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool SendTo(CSteamID target, string channel, byte[] data, Delivery delivery = Delivery.Reliable)
            => IsOnline && SendRaw(target, ModIdOf(Assembly.GetCallingAssembly()) + ":" + channel, data, delivery);

        // Frame layout: [type][name length][name utf8][payload]. A single length byte caps the
        // namespaced channel name at 255 bytes, which is checked rather than silently truncated -
        // a truncated name would be dispatched to the wrong channel, or to none at all.
        private static bool SendRaw(CSteamID target, string channelKey, byte[] data, Delivery delivery)
            => SendFrame(target, channelKey, data,
                delivery == Delivery.Reliable ? EP2PSend.k_EP2PSendReliableWithBuffering : EP2PSend.k_EP2PSendUnreliable,
                delivery == Delivery.Reliable ? ReliableChannel : UnreliableChannel);

        private static bool SendFrame(CSteamID target, string channelKey, byte[] data, EP2PSend sendType, int steamChannel)
        {
            data = data ?? new byte[0];
            byte[] nameBytes = Encoding.UTF8.GetBytes(channelKey);
            if (nameBytes.Length > 255)
            {
                Debug.LogError($"[Foliage] Channel name \"{channelKey}\" is too long to send");
                return false;
            }

            byte[] frame = new byte[2 + nameBytes.Length + data.Length];
            frame[0] = FoliagePacketType;
            frame[1] = (byte)nameBytes.Length;
            Buffer.BlockCopy(nameBytes, 0, frame, 2, nameBytes.Length);
            Buffer.BlockCopy(data, 0, frame, 2 + nameBytes.Length, data.Length);

            return SteamNetworking.SendP2PPacket(target, frame, (uint)frame.Length, sendType, steamChannel);
        }

        // Called from the Process_Packet prefix with the frame minus its leading type byte.
        internal static void Receive(ReadOnlyMemory<byte> body, CSteamID sender)
        {
            if (body.Length < 1) return;

            byte[] bytes = body.ToArray();
            int nameLength = bytes[0];
            if (bytes.Length < 1 + nameLength) return;

            string channelKey = Encoding.UTF8.GetString(bytes, 1, nameLength);
            byte[] payload = new byte[bytes.Length - 1 - nameLength];
            Buffer.BlockCopy(bytes, 1 + nameLength, payload, 0, payload.Length);

            Dispatch(channelKey, sender, payload);
        }

        private static void Dispatch(string channelKey, CSteamID sender, byte[] payload)
        {
            // Not an error: the sender may simply run a mod this side doesn't have. The lobby-data
            // handshake (ModSync) is what tells players about that, not a log line per packet.
            if (!channels.TryGetValue(channelKey, out Subscription subscription)) return;

            try
            {
                subscription.Handler(sender, payload);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Foliage] Mod \"{subscription.ModId}\" threw handling channel \"{channelKey}\": {ex}");
            }
        }

        // Same attribution trick FoliageBlock/FoliageCard.Register() use, so mod authors never pass
        // their own id around. Assembly.GetCallingAssembly() has to be evaluated in the public entry
        // point itself - called from in here it would only ever report Foliage - hence every method
        // above resolving it and passing the result down, and hence the NoInlining attributes that
        // stop the JIT from collapsing the frame it reads.
        private static string ModIdOf(Assembly caller)
            => FoliageHost.AssemblyToModId.TryGetValue(caller, out string modId) ? modId : "unknown";
    }
}
