using System;
using System.Collections.Generic;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Core.Services;
using Xunit;

namespace AutonomousIcarus.Tests
{
    public sealed class AnchorGeometryMathTests
    {
        [Fact]
        public void BoxesOverlap_HandlesAntimeridianWraparoundCorrectly()
        {
            // Box A straddles +/-PI: centered at PI with width 0.4 rad -> [PI-0.2, -PI+0.2]
            SphericalBox boxA = AnchorGeometryMath.FromCenterAndAngularSize(AnchorGeometryMath.Pi, 0f, 0.4f, 0.2f);
            // Box B sits at -PI + 0.1 rad -> must overlap Box A!
            SphericalBox boxB = AnchorGeometryMath.FromCenterAndAngularSize(-AnchorGeometryMath.Pi + 0.1f, 0f, 0.15f, 0.2f);
            // Box C sits on opposite side of planet at 0 rad -> must NOT overlap Box A
            SphericalBox boxC = AnchorGeometryMath.FromCenterAndAngularSize(0f, 0f, 0.2f, 0.2f);

            Assert.True(AnchorGeometryMath.BoxesOverlap(boxA, boxB));
            Assert.False(AnchorGeometryMath.BoxesOverlap(boxA, boxC));
        }

        [Fact]
        public void OverlapsAnyReserved_IgnoresOtherPlanetsAndDetectsSamePlanetOverlap()
        {
            var reserved = new List<ReservedFootprint>
            {
                new ReservedFootprint
                {
                    OrderId = Guid.NewGuid(),
                    TargetPlanetId = 202,
                    StartLongitudeRad = 0.0f,
                    EndLongitudeRad = 0.2f,
                    StartLatitudeRad = -0.1f,
                    EndLatitudeRad = 0.1f
                }
            };

            var sameSpot = new SphericalBox(0.05f, 0.25f, -0.05f, 0.15f);
            Assert.True(AnchorGeometryMath.OverlapsAnyReserved(sameSpot, 202, reserved));
            Assert.False(AnchorGeometryMath.OverlapsAnyReserved(sameSpot, 203, reserved));
        }

        [Fact]
        public void ComputeSlotsInLatitudeRing_ShrinksWithEastWestCompression()
        {
            // Equator has 1000 grids; higher tropic band compressed to 500 grids; near-pole compressed to 100 grids
            int equatorSlots = AnchorGeometryMath.ComputeSlotsInLatitudeRing(1000, templateWidthGrids: 40, paddingGrids: 4);
            int midLatSlots = AnchorGeometryMath.ComputeSlotsInLatitudeRing(500, templateWidthGrids: 40, paddingGrids: 4);
            int tinyRingSlots = AnchorGeometryMath.ComputeSlotsInLatitudeRing(30, templateWidthGrids: 40, paddingGrids: 4);

            Assert.Equal(22, equatorSlots);
            Assert.Equal(11, midLatSlots);
            Assert.Equal(0, tinyRingSlots);
        }

        [Fact]
        public void IsWithinNonPolarBand_RejectsPolarCaps()
        {
            Assert.True(AnchorGeometryMath.IsWithinNonPolarBand(-0.5f, 0.5f));
            Assert.False(AnchorGeometryMath.IsWithinNonPolarBand(1.0f, 1.3f)); // 1.3 rad ~ 74.5 deg > 65 deg
        }

        [Fact]
        public void HasSufficientSoilPile_AccountsForGainAndRejectsNegativeBalance()
        {
            // Gain exceeds cost (flattening a hill) -> allowed even with 0 Soil Pile!
            Assert.True(AnchorGeometryMath.HasSufficientSoilPile(currentSandCount: 0, costSandCount: 100, getSandCount: 400, out long projectedGain));
            Assert.Equal(300, projectedGain);

            // Cost exceeds gain + current balance -> rejected cleanly
            Assert.False(AnchorGeometryMath.HasSufficientSoilPile(currentSandCount: 150, costSandCount: 400, getSandCount: 100, out long projectedDeficit));
            Assert.Equal(-150, projectedDeficit);
        }
    }
}
