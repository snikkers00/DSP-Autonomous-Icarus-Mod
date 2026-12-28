using AutonomousIcarus.Adapters;
using HarmonyLib;

namespace AutonomousIcarus.Patches
{
    /// <summary>
    /// Enforces Phase 1 Rule #7 during headless stamping on unloaded planets:
    /// prevents CreateEntityLogicComponents -> EntityAutoReplenishIfNeeded from pulling
    /// Logistics Drones, Vessels, Warpers, or fuel out of Icarus's inventory on Planet 1.
    /// </summary>
    internal static class HeadlessStampGuardPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlanetFactory), nameof(PlanetFactory.EntityAutoReplenishIfNeeded))]
        private static bool PlanetFactory_EntityAutoReplenishIfNeeded_Prefix()
        {
            return !UnloadedFactoryBlueprintStamper.IsStampingHeadless;
        }
    }
}
