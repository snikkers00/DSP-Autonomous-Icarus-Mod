using System;
using System.Collections.Generic;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Core.Services;
using UnityEngine;

namespace AutonomousIcarus.Adapters
{
    /// <summary>
    /// Non-overlapping open-grid anchor allocator for non-mining blueprints.
    /// Accounts for DSP east-west tropic grid compression via BlueprintUtils.GetLongitudeSegmentCount,
    /// avoids polar distortion zones, checks persisted ReservedFootprint bounds, avoids existing entities
    /// via PlanetFactory.HasAnyEntityInAreaOffline, and steers clear of exposed mineral veins.
    /// </summary>
    public sealed class OpenGridAnchorAllocator : IAnchorAllocator
    {
        private const int FootprintPaddingGrids = 4;
        private const float VeinClearanceRadius = 4.5f;

        public PlacementResult TryAllocateOpenGridAnchor(
            int targetPlanetId,
            TemplateSnapshot snapshot,
            IReadOnlyList<ReservedFootprint> activeFootprints)
        {
            if (!UnloadedPlanetHelper.TryGetOrCreateTargetFactory(targetPlanetId, out PlanetData planet, out PlanetFactory factory, out string err))
            {
                return Fail(err);
            }

            int segment = Math.Max(4, planet.segment);
            int widthGrids = Math.Max(4, snapshot?.AreaWidth ?? 8);
            int heightGrids = Math.Max(4, snapshot?.AreaHeight ?? 8);
            int stepLatGrids = heightGrids + FootprintPaddingGrids;

            float latRadPerGrid = BlueprintUtils.GetLatitudeRadPerGrid(segment);
            float footprintLatRad = (heightGrids + FootprintPaddingGrids) * latRadPerGrid;
            float surfaceRadius = planet.realRadius + 0.2f;

            // Search outward from equator (0, +1, -1, +2, -2, ...) while staying within +/-65 deg non-polar band.
            int maxBands = Mathf.FloorToInt(AnchorGeometryMath.DefaultMaxBuildLatitudeRad / Math.Max(1e-4f, stepLatGrids * latRadPerGrid));

            for (int bandStep = 0; bandStep <= maxBands; bandStep++)
            {
                int signs = bandStep == 0 ? 1 : 2;
                for (int s = 0; s < signs; s++)
                {
                    int signedBand = (s == 0) ? bandStep : -bandStep;
                    float centerLatRad = signedBand * stepLatGrids * latRadPerGrid;

                    float minLat = centerLatRad - footprintLatRad * 0.5f;
                    float maxLat = centerLatRad + footprintLatRad * 0.5f;
                    if (!AnchorGeometryMath.IsWithinNonPolarBand(minLat, maxLat))
                    {
                        continue;
                    }

                    // Query compressed longitude grid count at the higher-|lat| edge of the footprint!
                    float worstLat = Math.Abs(minLat) > Math.Abs(maxLat) ? minLat : maxLat;
                    int lngSegCount = BlueprintUtils.GetLongitudeSegmentCount(worstLat, segment);
                    int lngGridsInRing = lngSegCount * 5;
                    int slotCount = AnchorGeometryMath.ComputeSlotsInLatitudeRing(lngGridsInRing, widthGrids, FootprintPaddingGrids);
                    if (slotCount <= 0)
                    {
                        continue;
                    }

                    float lngRadPerGrid = BlueprintUtils.GetLongitudeRadPerGrid(worstLat, segment);
                    float footprintLngRad = (widthGrids + FootprintPaddingGrids) * lngRadPerGrid;
                    float lngStepRad = AnchorGeometryMath.TwoPi / slotCount;

                    for (int slot = 0; slot < slotCount; slot++)
                    {
                        float centerLngRad = AnchorGeometryMath.NormalizeLongitudeRad(-AnchorGeometryMath.Pi + (slot + 0.5f) * lngStepRad);
                        SphericalBox box = AnchorGeometryMath.FromCenterAndAngularSize(centerLngRad, centerLatRad, footprintLngRad, footprintLatRad);

                        if (AnchorGeometryMath.OverlapsAnyReserved(box, targetPlanetId, activeFootprints))
                        {
                            continue;
                        }

                        Vector3 rawDir = BlueprintUtils.GetDir(centerLngRad, centerLatRad);
                        Vector3 snappedDir = BlueprintUtils.GetSnappedPoint(rawDir, segment).normalized;
                        Vector3 anchorPos = snappedDir * surfaceRadius;

                        float halfDiagMeters = Mathf.Sqrt(widthGrids * widthGrids + heightGrids * heightGrids) * 0.65f + 2f;

                        if (HasEntityOverlapOffline(factory, anchorPos, halfDiagMeters))
                        {
                            continue;
                        }

                        if (HasExposedVeinInsideFootprint(factory, anchorPos, halfDiagMeters + VeinClearanceRadius))
                        {
                            continue;
                        }

                        return new PlacementResult
                        {
                            Succeeded = true,
                            Footprint = new ReservedFootprint
                            {
                                TargetPlanetId = targetPlanetId,
                                StartLongitudeRad = box.StartLongitudeRad,
                                EndLongitudeRad = box.EndLongitudeRad,
                                StartLatitudeRad = box.StartLatitudeRad,
                                EndLatitudeRad = box.EndLatitudeRad,
                                AnchorX = anchorPos.x,
                                AnchorY = anchorPos.y,
                                AnchorZ = anchorPos.z,
                                AnchorYawDeg = 0f,
                                TargetVeinGroupIndex = -1
                            }
                        };
                    }
                }
            }

            return Fail($"No non-overlapping open grid slot found on '{planet.displayName}' for {widthGrids}x{heightGrids} blueprint.");
        }

        private static bool HasEntityOverlapOffline(PlanetFactory factory, Vector3 center, float radius)
        {
            int cursor = 0;
            return factory.HasAnyEntityInAreaOffline(center, radius, false, ref cursor);
        }

        private static bool HasExposedVeinInsideFootprint(PlanetFactory factory, Vector3 center, float checkRadius)
        {
            if (factory.veinPool == null) return false;
            float sqrRadius = checkRadius * checkRadius;

            for (int v = 1; v < factory.veinCursor && v < factory.veinPool.Length; v++)
            {
                VeinData vd = factory.veinPool[v];
                if (vd.id != v || vd.amount <= 0) continue;

                if ((vd.pos - center).sqrMagnitude <= sqrRadius)
                {
                    return true;
                }
            }

            return false;
        }

        private static PlacementResult Fail(string msg) => new PlacementResult { Succeeded = false, ErrorMessage = msg };
    }
}
