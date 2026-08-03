using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Foliage.API
{
    // Central hook point for the game. Foliage's own Harmony patches (in Class1.cs) do nothing but
    // raise these events - adding a new hook means adding one event + one patch here, not touching
    // the IFoliageMod contract. FoliageMod's virtual On* methods subscribe to these automatically
    // (see FoliageMod's constructor in Api.cs) so existing mods keep working unchanged; mods can
    // also subscribe directly for hooks that don't have a dedicated virtual method.
    public static class FoliageEvents
    {
        public static event Action<Soul> PlayerDeath;
        public static event Action<Soul, Camera> SoulFirstBreath;
        public static event Action<Menu> MenuUpdate;
        public static event Action<Soul> BrainUpdate;
        public static event Action<Soul> SoulAction;

        internal static void RaisePlayerDeath(Soul soul) => Invoke(PlayerDeath, soul);
        internal static void RaiseSoulFirstBreath(Soul soul, Camera camera) => Invoke(SoulFirstBreath, soul, camera);
        internal static void RaiseMenuUpdate(Menu menu) => Invoke(MenuUpdate, menu);
        internal static void RaiseBrainUpdate(Soul soul) => Invoke(BrainUpdate, soul);
        internal static void RaiseSoulAction(Soul soul) => Invoke(SoulAction, soul);

        // Drops every subscriber that lives in one of the given assemblies - used when a mod is
        // disabled at runtime, since a handler surviving its own mod would keep firing into code
        // whose patches and registry entries are already gone.
        //
        // Scoped by assembly rather than by delegate identity on purpose: it's the only way to also
        // catch subscriptions a mod made itself (FoliageEvents.PlayerDeath += ...), including
        // lambdas and local functions, whose compiler-generated closure types still live in the
        // mod's assembly. FoliageMod's own auto-wired virtuals are covered by the same sweep.
        internal static void UnsubscribeMod(ICollection<Assembly> assemblies, ICollection<object> instances)
        {
            PlayerDeath = Strip(PlayerDeath, assemblies, instances);
            SoulFirstBreath = Strip(SoulFirstBreath, assemblies, instances);
            MenuUpdate = Strip(MenuUpdate, assemblies, instances);
            BrainUpdate = Strip(BrainUpdate, assemblies, instances);
            SoulAction = Strip(SoulAction, assemblies, instances);
        }

        private static TDelegate Strip<TDelegate>(TDelegate evt, ICollection<Assembly> assemblies, ICollection<object> instances) where TDelegate : class
        {
            Delegate current = evt as Delegate;
            if (current == null) return evt;

            foreach (Delegate handler in current.GetInvocationList())
            {
                if (Owns(handler, assemblies, instances))
                    current = Delegate.Remove(current, handler);
            }

            return current as TDelegate;
        }

        private static bool Owns(Delegate handler, ICollection<Assembly> assemblies, ICollection<object> instances)
        {
            // By target first, and this is the case that actually matters for FoliageMod: its
            // constructor subscribes all five On* virtuals, and for any the mod chose not to
            // override, the delegate's Method is FoliageMod's own empty implementation - which lives
            // in Foliage.dll, not the mod's assembly, so the assembly check below would sail right
            // past it and leave a dead instance subscribed forever.
            if (instances != null && handler.Target != null && instances.Contains(handler.Target))
                return true;

            // Then by assembly, which covers everything the mod subscribed by hand: static handlers,
            // lambdas, local functions - their compiler-generated closure types are all in the mod's
            // own assembly. Module.Assembly rather than DeclaringType.Assembly, because DeclaringType
            // is null for the dynamic methods a Harmony-heavy mod can end up subscribing.
            return assemblies != null && assemblies.Contains(handler.Method.Module.Assembly);
        }

        // Runs every subscriber even if one throws, and blames the specific handler instead of
        // letting one broken mod take down every other mod's callback for the frame.
        private static void Invoke<T>(Action<T> evt, T arg)
        {
            if (evt == null) return;
            foreach (Action<T> handler in evt.GetInvocationList())
            {
                try { handler(arg); }
                catch (Exception ex) { Debug.LogError($"[Foliage] Event handler {handler.Method.DeclaringType}.{handler.Method.Name} threw: {ex}"); }
            }
        }

        private static void Invoke<T1, T2>(Action<T1, T2> evt, T1 a1, T2 a2)
        {
            if (evt == null) return;
            foreach (Action<T1, T2> handler in evt.GetInvocationList())
            {
                try { handler(a1, a2); }
                catch (Exception ex) { Debug.LogError($"[Foliage] Event handler {handler.Method.DeclaringType}.{handler.Method.Name} threw: {ex}"); }
            }
        }
    }
}
