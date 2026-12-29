using System;
using System.Collections.Generic;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Core.Services;
using Xunit;

namespace AutonomousIcarus.Tests
{
    public sealed class OutpostPowerMathTests
    {
        [Fact]
        public void TryCalculateWindTurbineCount_RejectsNearZeroWindStrength()
        {
            bool ok = OutpostPowerMath.TryCalculateWindTurbineCount(
                minerWorkEnergyPerTick: 7000,
                ilsChargingEnergyPerTick: 50000,
                windTurbineGenEnergyPerTick: 5000,
                planetWindStrength: 0.0f,
                out int count,
                out string err);

            Assert.False(ok);
            Assert.Equal(0, count);
            Assert.Contains("wind strength", err, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void TryCalculateWindTurbineCount_ScalesWithWindStrengthAnd25PercentHeadroom()
        {
            // 1x Miner (7000/tick = 420kW) + 1x ILS (50000/tick = 3.0MW) = 57000/tick
            // With 25% headroom -> 71250/tick; 100% wind Wind Turbine = 5000/tick -> ceil(14.25) = 15 turbines
            bool ok100 = OutpostPowerMath.TryCalculateWindTurbineCount(7000, 50000, 5000, 1.0f, out int count100, out _);
            Assert.True(ok100);
            Assert.Equal(15, count100);

            // At 150% wind -> 7500/tick per turbine -> ceil(71250 / 7500) = 10 turbines
            bool ok150 = OutpostPowerMath.TryCalculateWindTurbineCount(7000, 50000, 5000, 1.5f, out int count150, out _);
            Assert.True(ok150);
            Assert.Equal(10, count150);

            // At 50% wind -> 2500/tick per turbine -> ceil(71250 / 2500) = 29 turbines
            bool ok50 = OutpostPowerMath.TryCalculateWindTurbineCount(7000, 50000, 5000, 0.5f, out int count50, out _);
            Assert.True(ok50);
            Assert.Equal(29, count50);
        }

        [Fact]
        public void AutoOutpostPlan_SerializeDeserialize_RoundTripsLosslessly()
        {
            var plan = new AutoOutpostPlan
            {
                TargetPlanetId = 202,
                VeinTypeId = 4,
                VeinGroupIndex = 7,
                OreItemId = 1006,
                BeltItemId = 2002,
                CoveredVeinCount = 6,
                PlanetWindStrength = 1.2f,
                IlsChargingEnergyPerTick = 50000,
                IlsInputSlotIndex = 0,
                Miner = new OutpostBuildingPose { ItemId = 2301, X = 100f, Y = 50f, Z = 165f, YawDeg = 42.5f },
                Ils = new OutpostBuildingPose { ItemId = 2104, X = 115f, Y = 55f, Z = 155f, YawDeg = 222.5f },
                Belts = new List<OutpostBuildingPose>
                {
                    new OutpostBuildingPose { ItemId = 2002, X = 102f, Y = 51f, Z = 163f, YawDeg = 42.5f },
                    new OutpostBuildingPose { ItemId = 2002, X = 105f, Y = 52f, Z = 161f, YawDeg = 42.5f }
                },
                WindTurbines = new List<OutpostBuildingPose>
                {
                    new OutpostBuildingPose { ItemId = 2203, X = 110f, Y = 60f, Z = 158f, YawDeg = 0f }
                },
                CoveredVeinIds = new List<int> { 11, 12, 13, 14, 15, 16 }
            };

            string text = plan.SerializeToText();
            byte[] compressed = SnapshotCodec.CompressUtf8(text);
            string sha = SnapshotCodec.ComputeSha256Hex(text);

            Assert.True(SnapshotCodec.VerifySnapshotIntegrity(compressed, sha, out string decoded));
            Assert.True(AutoOutpostPlan.TryDeserializeFromText(decoded, out AutoOutpostPlan parsed));
            Assert.Equal(202, parsed.TargetPlanetId);
            Assert.Equal(7, parsed.VeinGroupIndex);
            Assert.Equal(1006, parsed.OreItemId);
            Assert.Equal(2002, parsed.BeltItemId);
            Assert.Equal(50000, parsed.IlsChargingEnergyPerTick);
            Assert.Equal(2, parsed.Belts.Count);
            Assert.Single(parsed.WindTurbines);
            Assert.Equal(6, parsed.CoveredVeinIds.Count);
            Assert.Equal(5, parsed.TotalBuildingCount);
        }
    }
}
