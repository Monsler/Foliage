using Foliage.API;
using HarmonyLib;

namespace AquaFlow
{
    public class AquaFlowMod : FoliageMod
    {
        public override string Name => "AquaFlow";
        public override string Version => "1.0.0";
        public override string Author => "Monsler";
        public override string Description =>
            "Flowing water. Fluid slabs fall, spread and settle on a fixed tick, deforming as they go.";

        public static FluidConfig Config { get; private set; } = new FluidConfig();

        // Read by every patch before it does anything. Harmony patches stay applied for the lifetime
        // of the process even after Foliage unloads a mod (Mono cannot unload the assembly), so this
        // is what actually stops the sim when the player disables AquaFlow in the mod manager.
        public static bool Active { get; private set; }

        public override void OnLoad()
        {
            Config = LoadConfig<FluidConfig>();
            FluidSim.Configure(Config);
            FluidSim.Reset();

            Harmony.PatchAll(typeof(AquaFlowMod).Assembly);
            Active = true;

            logger.Info($"Flowing water enabled - {1f / Config.TickInterval:0.#} ticks/s, " +
                        $"cell {Config.CellSize}, " +
                        (Config.InfiniteSources ? "infinite sources" : "conserved volume"));
        }

        public override void OnDestroy()
        {
            Active = false;
            // The queue holds Slab references. Keeping them past unload would pin slabs from a world
            // the player has already left.
            FluidSim.Reset();
        }
    }
}
