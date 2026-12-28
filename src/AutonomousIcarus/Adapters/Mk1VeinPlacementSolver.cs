using System;
using System.Collections.Generic;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Core.Services;
using UnityEngine;

namespace AutonomousIcarus.Adapters
{
    /// <summary>
    /// Phase 1 Mining Machine (Mk.I, item 2301) vein-pool snapping solver.
    /// Selects the nearest unmined veinGroup of the chosen solid ore type, sweeps candidate poses
    /// using DSP's native MinerComponent.IsTargetVeinInRange, verifies belt-exit & offline entity clearance,
    /// and explicitly tolerates missed peripheral nodes for early-game accessibility.
    /// </summary>
    public sealed class Mk1VeinPlacementSolver : IVeinPlacementSolver
    {
        private const float MinerCollisionRadius = 3.2f;
        private const float BeltExitClearanceDist = 4.0f;
        private const float BeltExitCheckRadius = 2.0f;
        private static readonly float[] CandidateStandoffRadii = { 4.2f, 5.2f, 3.4f, 6.0f };
        private static readonly float[] YawTweakDegs = { 0f, -15f, 15f };
        private const int AzimuthSteps = 12;

        public PlacementResult TryFindMk1MiningAnchor(
            int targetPlanetId,
            int veinTypeId,
            TemplateSnapshot snapshot,
            IReadOnlyList<ReservedFootprint> activeFootprints)
        {
            if (veinTypeId <= 0 || veinTypeId >= (int)EVeinType.Max || veinTypeId == (int)EVeinType.Oil)
            {
                return Fail("Invalid solid ore type selected for Mining Machine (Mk.I).");
            }

            if (!UnloadedPlanetHelper.TryGetOrCreateTargetFactory(targetPlanetId, out PlanetData planet, out PlanetFactory factory, out string err))
            {
                return Fail(err);
            }

            ItemProto mk1Proto = LDB.items?.Select(ItemProto.kVeinMinerId);
            PrefabDesc mk1Desc = mk1Proto?.prefabDesc;
            if (mk1Desc == null)
            {
                return Fail("Unable to resolve Mining Machine (Mk.I) PrefabDesc from LDB.");
            }

            EVeinType targetType = (EVeinType)veinTypeId;
            if (factory.veinGroups == null || factory.veinPool == null)
            {
                return Fail($"Planet '{planet.displayName}' has no initialized vein groups.");
            }

            // Collect all eligible unmined, unreserved vein groups matching targetType.
            var candidates = new List<(int GroupIdx, Vector3 Centroid, List<VeinData> Veins)>();
            for (int g = 1; g < factory.veinGroups.Length; g++)
            {
                VeinGroup vg = factory.veinGroups[g];
                if (vg.isNull || vg.isEmpty || vg.type != targetType || vg.amount <= 0 || vg.count <= 0)
                {
                    continue;
                }

                if (IsVeinGroupReserved(targetPlanetId, g, activeFootprints))
                {
                    continue;
                }

                var groupVeins = new List<VeinData>();
                bool alreadyMined = false;
                Vector3 sumPos = Vector3.zero;

                for (int v = 1; v < factory.veinCursor && v < factory.veinPool.Length; v++)
                {
                    VeinData vd = factory.veinPool[v];
                    if (vd.id != v || vd.groupIndex != g || vd.amount <= 0)
                    {
                        continue;
                    }

                    if (vd.minerCount > 0)
                    {
                        alreadyMined = true;
                        break;
                    }

                    groupVeins.Add(vd);
                    sumPos += vd.pos;
                }

                if (alreadyMined || groupVeins.Count == 0)
                {
                    continue;
                }

                Vector3 centroid = (sumPos / groupVeins.Count).normalized * (planet.realRadius + 0.2f);
                candidates.Add((g, centroid, groupVeins));
            }

            if (candidates.Count == 0)
            {
                return Fail($"No unmined {targetType} vein groups available on '{planet.displayName}'.");
            }

            // Deterministic nearest-to-equator ordering (tie-break by group index).
            candidates.Sort((a, b) =>
            {
                int cmp = Math.Abs(a.Centroid.y).CompareTo(Math.Abs(b.Centroid.y));
                return cmp != 0 ? cmp : a.GroupIdx.CompareTo(b.GroupIdx);
            });

            int segment = Math.Max(4, planet.segment);
            int widthGrids = Math.Max(6, snapshot?.AreaWidth ?? 8);
            int heightGrids = Math.Max(6, snapshot?.AreaHeight ?? 8);

            foreach (var cand in candidates)
            {
                if (TrySolvePoseForGroup(
                    planet,
                    factory,
                    mk1Desc,
                    cand.GroupIdx,
                    cand.Centroid,
                    cand.Veins,
                    segment,
                    widthGrids,
                    heightGrids,
                    activeFootprints,
                    out ReservedFootprint solved))
                {
                    return new PlacementResult
                    {
                        Succeeded = true,
                        Footprint = solved
                    };
                }
            }

            return Fail($"Found {candidates.Count} unmined {targetType} vein group(s) on '{planet.displayName}', but all lacked valid Mk.I placement clearance.");
        }

        private static bool TrySolvePoseForGroup(
            PlanetData planet,
            PlanetFactory factory,
            PrefabDesc mk1Desc,
            int groupIdx,
            Vector3 centroid,
            List<VeinData> veins,
            int segment,
            int widthGrids,
            int heightGrids,
            IReadOnlyList<ReservedFootprint> activeFootprints,
            out ReservedFootprint bestFootprint)
        {
            bestFootprint = null;
            int bestCovered = 0;

            Vector3 up = centroid.normalized;
            Vector3 east = Vector3.Cross(Vector3.up, up);
            if (east.sqrMagnitude < 1e-4f)
            {
                east = Vector3.right;
            }
            east.Normalize();
            Vector3 north = Vector3.Cross(up, east).normalized;

            float surfaceRadius = planet.realRadius + 0.2f;

            for (int rIdx = 0; rIdx < CandidateStandoffRadii.Length; rIdx++)
            {
                float standoff = CandidateStandoffRadii[rIdx];
                for (int a = 0; a < AzimuthSteps; a++)
                {
                    float angleRad = (AnchorGeometryMath.TwoPi * a) / AzimuthSteps;
                    Vector3 offsetDir = east * Mathf.Cos(angleRad) + north * Mathf.Sin(angleRad);
                    Vector3 candidatePos = (centroid + offsetDir * standoff).normalized * surfaceRadius;

                    // Compute base spherical yaw facing from candidatePos inward toward centroid
                    Vector3 toCentroid = centroid - candidatePos;
                    Vector3 localUp = candidatePos.normalized;
                    Vector3 tangentToCentroid = Vector3.ProjectOnPlane(toCentroid, localUp);
                    if (tangentToCentroid.sqrMagnitude < 1e-4f)
                    {
                        continue;
                    }
                    tangentToCentroid.Normalize();

                    Quaternion zeroYawRot = Maths.SphericalRotation(candidatePos, 0f);
                    Vector3 zeroForward = zeroYawRot * Vector3.forward;
                    Vector3 zeroRight = zeroYawRot * Vector3.right;
                    float baseYawDeg = Mathf.Atan2(
                        Vector3.Dot(tangentToCentroid, zeroRight),
                        Vector3.Dot(tangentToCentroid, zeroForward)) * Mathf.Rad2Deg;

                    for (int yIdx = 0; yIdx < YawTweakDegs.Length; yIdx++)
                    {
                        float yawDeg = baseYawDeg + YawTweakDegs[yIdx];
                        Quaternion rot = Maths.SphericalRotation(candidatePos, yawDeg);
                        var pose = new Pose(candidatePos, rot);

                        int covered = 0;
                        for (int v = 0; v < veins.Count; v++)
                        {
                            if (MinerComponent.IsTargetVeinInRange(veins[v].pos, pose, mk1Desc))
                            {
                                covered++;
                            }
                        }

                        if (covered <= bestCovered)
                        {
                            continue;
                        }

                        // Offline collision sanity check for miner body + belt exit behind miner
                        int cursor = 0;
                        if (factory.HasAnyEntityInAreaOffline(candidatePos, MinerCollisionRadius, false, ref cursor))
                        {
                            continue;
                        }

                        Vector3 beltExitPos = (candidatePos - (rot * Vector3.forward) * BeltExitClearanceDist).normalized * surfaceRadius;
                        cursor = 0;
                        if (factory.HasAnyEntityInAreaOffline(beltExitPos, BeltExitCheckRadius, false, ref cursor))
                        {
                            continue;
                        }

                        SphericalBox box = BuildFootprintBox(candidatePos, segment, widthGrids, heightGrids);
                        if (AnchorGeometryMath.OverlapsAnyReserved(box, planet.id, activeFootprints))
                        {
                            continue;
                        }

                        bestCovered = covered;
                        bestFootprint = new ReservedFootprint
                        {
                            TargetPlanetId = planet.id,
                            StartLongitudeRad = box.StartLongitudeRad,
                            EndLongitudeRad = box.EndLongitudeRad,
                            StartLatitudeRad = box.StartLatitudeRad,
                            EndLatitudeRad = box.EndLatitudeRad,
                            AnchorX = candidatePos.x,
                            AnchorY = candidatePos.y,
                            AnchorZ = candidatePos.z,
                            AnchorYawDeg = yawDeg,
                            TargetVeinGroupIndex = groupIdx
                        };
                    }
                }
            }

            // Explicitly accept >= 1 covered vein (tolerating missed peripheral veins in Phase 1).
            return bestCovered >= 1 && bestFootprint != null;
        }

        private static SphericalBox BuildFootprintBox(Vector3 pos, int segment, int widthGrids, int heightGrids)
        {
            Vector3 npos = pos.normalized;
            float lng = BlueprintUtils.GetLongitudeRad(npos);
            float lat = BlueprintUtils.GetLatitudeRad(npos);
            float lngRadPerGrid = BlueprintUtils.GetLongitudeRadPerGrid(lat, segment);
            float latRadPerGrid = BlueprintUtils.GetLatitudeRadPerGrid(segment);

            return AnchorGeometryMath.FromCenterAndAngularSize(
                lng,
                lat,
                (widthGrids + 2) * lngRadPerGrid,
                (heightGrids + 2) * latRadPerGrid);
        }

        private static bool IsVeinGroupReserved(int planetId, int groupIdx, IReadOnlyList<ReservedFootprint> activeFootprints)
        {
            if (activeFootprints == null) return false;
            for (int i = 0; i < activeFootprints.Count; i++)
            {
                ReservedFootprint fp = activeFootprints[i];
                if (fp != null && fp.TargetPlanetId == planetId && fp.TargetVeinGroupIndex == groupIdx)
                {
                    return true;
                }
            }
            return false;
        }

        private static PlacementResult Fail(string msg) => new PlacementResult { Succeeded = false, ErrorMessage = msg };
    }
}
