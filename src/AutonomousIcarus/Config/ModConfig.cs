using BepInEx.Configuration;
using UnityEngine;

namespace AutonomousIcarus.Config
{
    public sealed class ModConfig
    {
        public ConfigEntry<KeyCode> ToggleWindowHotkey { get; }
        public ConfigEntry<bool> BypassMassConstructionCap { get; }
        public ConfigEntry<int> FixedTransitTicks { get; }
        public ConfigEntry<int> BuildingsPerFrame { get; }
        public ConfigEntry<int> MaxBlueprintBuildings { get; }
        public ConfigEntry<int> QueueEvalIntervalTicks { get; }
        public ConfigEntry<bool> EnableTerrainFlattening { get; }
        public ConfigEntry<float> OutpostIlsChargingPowerMW { get; }

        public ModConfig(ConfigFile config)
        {
            ToggleWindowHotkey = config.Bind(
                "UI",
                "ToggleWindowHotkey",
                KeyCode.F8,
                "Hotkey to toggle the Autonomous Icarus Remote Operations panel.");

            BypassMassConstructionCap = config.Bind(
                "Gameplay",
                "BypassMassConstructionCap",
                true,
                "Phase 1 MVP: bypass vanilla Mass Construction blueprint facility caps for Autonomous Icarus remote orders only (never modifies vanilla save limits or manual blueprint pasting).");

            EnableTerrainFlattening = config.Bind(
                "Gameplay",
                "EnableTerrainFlattening",
                true,
                "Enable automatic Foundation placement and terrain flattening (modData + PlatformSystem, veins left exposed). Disable to A/B test placement directly on natural terrain.");

            OutpostIlsChargingPowerMW = config.Bind(
                "Outpost",
                "OutpostIlsChargingPowerMW",
                3.0f,
                new ConfigDescription(
                    "Default max charging power (MW) configured on Deterministic Auto-Mine Outpost ILS stations (modest default for early Wind Turbines).",
                    new AcceptableValueRange<float>(1.0f, 300.0f)));

            FixedTransitTicks = config.Bind(
                "Timing",
                "FixedTransitTicks",
                1800,
                new ConfigDescription(
                    "Fixed Phase 1 transit countdown in GameMain.gameTick units (60 ticks = 1s; default 1800 = 30s).",
                    new AcceptableValueRange<int>(60, 216000)));

            BuildingsPerFrame = config.Bind(
                "Performance",
                "BuildingsPerFrame",
                16,
                new ConfigDescription(
                    "Maximum buildings stamped per frame during chunked main-thread stamping on unloaded planets.",
                    new AcceptableValueRange<int>(4, 64)));

            MaxBlueprintBuildings = config.Bind(
                "Performance",
                "MaxBlueprintBuildings",
                2000,
                new ConfigDescription(
                    "Soft Phase 1 maximum buildings allowed in a single remote blueprint order.",
                    new AcceptableValueRange<int>(10, 20000)));

            QueueEvalIntervalTicks = config.Bind(
                "Performance",
                "QueueEvalIntervalTicks",
                30,
                new ConfigDescription(
                    "How often (in game ticks) Queued orders re-check Source Hub ILS material availability.",
                    new AcceptableValueRange<int>(1, 600)));
        }
    }
}
