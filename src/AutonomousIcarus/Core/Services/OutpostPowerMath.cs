using System;

namespace AutonomousIcarus.Core.Services
{
    /// <summary>
    /// Pure-C# power sizing math for Deterministic Mining Outpost mode.
    /// Reads real DSP per-tick energy stats (60 ticks/sec) and planet windStrength with 25% headroom.
    /// </summary>
    public static class OutpostPowerMath
    {
        public const float MinimumViableWindStrength = 0.05f;
        public const double DefaultHeadroomMultiplier = 1.25;
        public const int TicksPerSecond = 60;

        public static long MegawattsToEnergyPerTick(float megawatts)
        {
            double watts = Math.Max(0.1, megawatts) * 1_000_000.0;
            return (long)Math.Round(watts / TicksPerSecond);
        }

        public static bool TryCalculateWindTurbineCount(
            long minerWorkEnergyPerTick,
            long ilsChargingEnergyPerTick,
            long windTurbineGenEnergyPerTick,
            float planetWindStrength,
            out int turbineCount,
            out string error,
            double headroomMultiplier = DefaultHeadroomMultiplier)
        {
            turbineCount = 0;

            if (planetWindStrength < MinimumViableWindStrength)
            {
                error = $"Target planet wind strength ({planetWindStrength * 100f:F0}%) is too low for Wind Turbines (minimum {MinimumViableWindStrength * 100f:F0}%).";
                return false;
            }

            if (windTurbineGenEnergyPerTick <= 0)
            {
                error = "Wind Turbine generation power from LDB is invalid (<= 0).";
                return false;
            }

            double effectiveWindGen = windTurbineGenEnergyPerTick * (double)planetWindStrength;
            double totalDemand = Math.Max(1.0, (minerWorkEnergyPerTick + ilsChargingEnergyPerTick) * Math.Max(1.0, headroomMultiplier));

            turbineCount = Math.Max(2, (int)Math.Ceiling(totalDemand / effectiveWindGen));
            error = string.Empty;
            return true;
        }
    }
}
