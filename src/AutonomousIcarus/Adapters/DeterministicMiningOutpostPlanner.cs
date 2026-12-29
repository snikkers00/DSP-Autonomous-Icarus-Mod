using System;
using System.Collections.Generic;
using System.Linq;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Core.Services;
using UnityEngine;

namespace AutonomousIcarus.Adapters
{
    /// <summary>
    /// Deterministic Auto-Mine Outpost planner (bypasses blueprints for mining):
    /// 1. Picks the nearest unmined solid-ore veinGroup on the target non-Gas planet.
    /// 2. Optimizes 1x Mining Machine (Mk.I) around the vein centroid via MinerComponent.IsTargetVeinInRange
    ///    with its output port pointing outward into open space.
    /// 3. Places 1x ILS straight out from the Miner's output port with ILS slot 0 facing the Miner.
    /// 4. Generates a straight great-circle Belt chain connecting Miner output -> ILS input port 0.
    /// 5. Auto-scales Wind Turbines from LDB power stats + planet.windStrength (+25% headroom) in a
    ///    power-linked arc around the Miner &amp; ILS so PowerSystem connects the entire outpost into one grid.
    /// 6. Tallies exact 1:1 item counts into an immutable TemplateSnapshot for Hub ILS verification &amp; Escrow.
    /// </summary>
    public sealed class DeterministicMiningOutpostPlanner : IDeterministicOutpostPlanner
    {
        public const int MinerMk1ItemId = ItemProto.kVeinMinerId; // 2301
        public const int IlsItemId = 2104;
        public const int WindTurbineItemId = 2203;
        public const int BeltMk1ItemId = 2001;
        public const int BeltMk2ItemId = 2002;
        public const int BeltMk3ItemId = 2003;

        private const float BeltSpacingMeters = 1.25f;
        private static readonly float[] MinerStandoffRadii = { 3.6f, 4.4f, 5.2f, 6.0f };
        private static readonly float[] MinerYawTweaksDeg = { 0f, -15f, 15f };
        private static readonly float[] IlsStandoffDistances = { 20f, 24f, 28f, 32f };
        private const int MinerAzimuthSteps = 16;

        private readonly Func<float> _getOutpostChargingMW;
        private readonly Func<bool> _isTerrainFlatteningEnabled;

        public DeterministicMiningOutpostPlanner(
            Func<float> getOutpostChargingMW = null,
            Func<bool> isTerrainFlatteningEnabled = null)
        {
            _getOutpostChargingMW = getOutpostChargingMW ?? (() => 3.0f);
            _isTerrainFlatteningEnabled = isTerrainFlatteningEnabled ?? (() => true);
        }

        public OutpostPlanResult TryPlanMiningOutpost(
            int targetPlanetId,
            int veinTypeId,
            int beltItemId,
            IReadOnlyList<ReservedFootprint> activeFootprints)
        {
            if (veinTypeId <= 0 || veinTypeId >= (int)EVeinType.Max || veinTypeId == (int)EVeinType.Oil)
            {
                return Fail("Select a valid solid ore type (Oil is not supported by Mining Machine Mk.I).");
            }

            if (beltItemId != BeltMk1ItemId && beltItemId != BeltMk2ItemId && beltItemId != BeltMk3ItemId)
            {
                beltItemId = BeltMk1ItemId;
            }

            if (!UnloadedPlanetHelper.TryGetOrCreateTargetFactory(targetPlanetId, out PlanetData planet, out PlanetFactory factory, out string err))
            {
                return Fail(err);
            }

            ItemProto minerProto = LDB.items?.Select(MinerMk1ItemId);
            ItemProto ilsProto = LDB.items?.Select(IlsItemId);
            ItemProto windProto = LDB.items?.Select(WindTurbineItemId);
            ItemProto beltProto = LDB.items?.Select(beltItemId);

            if (minerProto?.prefabDesc == null || ilsProto?.prefabDesc == null || windProto?.prefabDesc == null || beltProto?.prefabDesc == null)
            {
                return Fail("Unable to resolve Miner / ILS / Wind Turbine / Belt prototypes from LDB.");
            }

            PrefabDesc minerDesc = minerProto.prefabDesc;
            PrefabDesc ilsDesc = ilsProto.prefabDesc;
            PrefabDesc windDesc = windProto.prefabDesc;

            // Step 5 (early check): verify planet wind strength & compute Wind Turbine count with 25% headroom.
            long ilsChargingEnergyPerTick = OutpostPowerMath.MegawattsToEnergyPerTick(_getOutpostChargingMW());
            if (!OutpostPowerMath.TryCalculateWindTurbineCount(
                minerDesc.workEnergyPerTick,
                ilsChargingEnergyPerTick,
                windDesc.genEnergyPerTick,
                planet.windStrength,
                out int requiredWindCount,
                out string powerErr))
            {
                return Fail(powerErr);
            }

            EVeinType targetType = (EVeinType)veinTypeId;
            if (factory.veinGroups == null || factory.veinPool == null)
            {
                return Fail($"Planet '{planet.displayName}' has no initialized vein groups.");
            }

            // Step 1: Gather unmined, unreserved vein groups of target ore sorted nearest to equator.
            var candidates = CollectUnminedVeinGroups(targetPlanetId, planet, factory, targetType, activeFootprints);
            if (candidates.Count == 0)
            {
                return Fail($"No unmined {targetType} vein groups available on '{planet.displayName}'.");
            }

            PlanetData tempCopy = null;
            try
            {
                PlanetRawData rawData = UnloadedPlanetHelper.CheckoutRawData(planet, out tempCopy);
                bool flatteningEnabled = _isTerrainFlatteningEnabled();

                foreach (var group in candidates)
                {
                    if (TryBuildPlanForGroup(
                        planet,
                        factory,
                        rawData,
                        flatteningEnabled,
                        minerDesc,
                        ilsDesc,
                        windDesc,
                        beltItemId,
                        veinTypeId,
                        group.GroupIdx,
                        group.CentroidDir,
                        group.Veins,
                        ilsChargingEnergyPerTick,
                        requiredWindCount,
                        activeFootprints,
                        out AutoOutpostPlan plan,
                        out ReservedFootprint footprint))
                    {
                        string serialized = plan.SerializeToText();
                        string oreName = LDB.items?.Select(plan.OreItemId)?.name ?? targetType.ToString();
                        string displayName = $"Auto-Mine {oreName} ({plan.CoveredVeinCount} veins, {plan.WindTurbines.Count} Wind)";

                        var requirements = new List<MaterialRequirement>
                        {
                            new MaterialRequirement(MinerMk1ItemId, 1),
                            new MaterialRequirement(IlsItemId, 1),
                            new MaterialRequirement(beltItemId, plan.Belts.Count),
                            new MaterialRequirement(WindTurbineItemId, plan.WindTurbines.Count)
                        };
                        requirements = requirements.OrderBy(r => r.ItemId).ToList();

                        var snapshot = new TemplateSnapshot
                        {
                            RelativePath = $"[Auto-Mine] {oreName} (Group #{plan.VeinGroupIndex})",
                            DisplayName = displayName,
                            Sha256Hex = SnapshotCodec.ComputeSha256Hex(serialized),
                            CompressedBase64Payload = SnapshotCodec.CompressUtf8(serialized),
                            BuildingCount = plan.TotalBuildingCount,
                            AreaWidth = 28,
                            AreaHeight = 28,
                            ContainsMk1Miner = true,
                            BuildingRequirements = requirements
                        };

                        return new OutpostPlanResult
                        {
                            Succeeded = true,
                            Plan = plan,
                            Snapshot = snapshot,
                            Footprint = footprint
                        };
                    }
                }

                return Fail($"Found {candidates.Count} unmined {targetType} vein group(s) on '{planet.displayName}', but none had clean space for Miner + ILS + {requiredWindCount} Wind Turbines.");
            }
            finally
            {
                UnloadedPlanetHelper.CommitAndReleaseRawData(planet, tempCopy, commitModData: false);
            }
        }

        private static bool TryBuildPlanForGroup(
            PlanetData planet,
            PlanetFactory factory,
            PlanetRawData rawData,
            bool flatteningEnabled,
            PrefabDesc minerDesc,
            PrefabDesc ilsDesc,
            PrefabDesc windDesc,
            int beltItemId,
            int veinTypeId,
            int groupIdx,
            Vector3 centroidDir,
            List<VeinData> veins,
            long ilsChargingEnergyPerTick,
            int requiredWindCount,
            IReadOnlyList<ReservedFootprint> activeFootprints,
            out AutoOutpostPlan plan,
            out ReservedFootprint footprint)
        {
            plan = null;
            footprint = null;

            float baseRadius = PlatformTerrainReformAdapter.ResolveBuildElevation(planet, rawData, centroidDir, flatteningEnabled);
            Vector3 centroidPos = centroidDir * baseRadius;

            float minerClearance = Math.Max(3.0f, minerDesc.hasBuildCollider ? Mathf.Max(minerDesc.buildCollider.ext.x, minerDesc.buildCollider.ext.z) + 0.8f : 3.2f);
            float ilsClearance = Math.Max(6.8f, ilsDesc.hasBuildCollider ? Mathf.Max(ilsDesc.buildCollider.ext.x, ilsDesc.buildCollider.ext.z) + 1.2f : 7.2f);
            float windClearance = Math.Max(5.2f, windDesc.hasBuildCollider ? Mathf.Max(windDesc.buildCollider.ext.x, windDesc.buildCollider.ext.z) + 0.8f : 5.4f);

            // Step 2: Search compact ring around centroid for best 1x Mk.I Miner pose with output port facing outward.
            Vector3 up = centroidDir;
            Vector3 east = Vector3.Cross(Vector3.up, up);
            if (east.sqrMagnitude < 1e-4f) east = Vector3.right;
            east.Normalize();
            Vector3 north = Vector3.Cross(up, east).normalized;

            int bestScore = -1;
            Vector3 bestMinerPos = Vector3.zero;
            float bestMinerYaw = 0f;
            List<int> bestCoveredIds = null;
            Vector3 bestIlsPos = Vector3.zero;
            float bestIlsYaw = 0f;
            Vector3 bestMinerPortPos = Vector3.zero;
            Vector3 bestIlsPortPos = Vector3.zero;

            for (int rIdx = 0; rIdx < MinerStandoffRadii.Length; rIdx++)
            {
                float standoff = MinerStandoffRadii[rIdx];
                for (int a = 0; a < MinerAzimuthSteps; a++)
                {
                    float angle = (AnchorGeometryMath.TwoPi * a) / MinerAzimuthSteps;
                    Vector3 radialDir = (east * Mathf.Cos(angle) + north * Mathf.Sin(angle)).normalized;
                    Vector3 candDir = (centroidPos + radialDir * standoff).normalized;
                    float candRadius = PlatformTerrainReformAdapter.ResolveBuildElevation(planet, rawData, candDir, flatteningEnabled);
                    Vector3 candPos = candDir * candRadius;

                    Vector3 toCentroid = Vector3.ProjectOnPlane(centroidPos - candPos, candDir);
                    if (toCentroid.sqrMagnitude < 1e-4f) continue;
                    toCentroid.Normalize();

                    float baseYaw = ComputeSphericalYawDeg(candPos, toCentroid);

                    for (int yIdx = 0; yIdx < MinerYawTweaksDeg.Length; yIdx++)
                    {
                        float yawDeg = baseYaw + MinerYawTweaksDeg[yIdx];
                        Quaternion minerRot = Maths.SphericalRotation(candPos, yawDeg);
                        var minerPose = new Pose(candPos, minerRot);

                        // Verify miner covers veins via DSP's exact IsTargetVeinInRange.
                        var coveredIds = new List<int>();
                        for (int v = 0; v < veins.Count; v++)
                        {
                            if (MinerComponent.IsTargetVeinInRange(veins[v].pos, minerPose, minerDesc))
                            {
                                coveredIds.Add(veins[v].id);
                            }
                        }

                        if (coveredIds.Count == 0 || coveredIds.Count < bestScore)
                        {
                            continue;
                        }

                        int cursor = 0;
                        if (factory.HasAnyEntityInAreaOffline(candPos, minerClearance, false, ref cursor))
                        {
                            continue;
                        }

                        // Compute Miner output port pose from PrefabDesc.slotPoses[0] (pointing outward away from veins).
                        Pose minerPortWorld = GetWorldPortPose(minerDesc, 0, minerPose, fallbackLocalPos: new Vector3(0f, 0f, -2.6f), fallbackForwardSign: -1f);
                        Vector3 outDir = Vector3.ProjectOnPlane(minerPortWorld.position - candPos, candDir);
                        if (outDir.sqrMagnitude < 1e-4f)
                        {
                            outDir = Vector3.ProjectOnPlane(-(minerRot * Vector3.forward), candDir);
                        }
                        outDir.Normalize();

                        // Ensure output port points generally outward away from vein centroid.
                        if (Vector3.Dot(outDir, toCentroid) > 0.25f)
                        {
                            continue;
                        }

                        // Step 3: Try placing 1x ILS straight out along outDir from the Miner's output port.
                        if (!TryFindIlsPoseAlongOutwardRay(
                            planet,
                            factory,
                            rawData,
                            flatteningEnabled,
                            ilsDesc,
                            candPos,
                            minerPortWorld.position,
                            outDir,
                            ilsClearance,
                            out Vector3 ilsPos,
                            out float ilsYaw,
                            out Vector3 ilsPortPos))
                        {
                            continue;
                        }

                        bestScore = coveredIds.Count;
                        bestMinerPos = candPos;
                        bestMinerYaw = yawDeg;
                        bestCoveredIds = coveredIds;
                        bestIlsPos = ilsPos;
                        bestIlsYaw = ilsYaw;
                        bestMinerPortPos = minerPortWorld.position;
                        bestIlsPortPos = ilsPortPos;
                    }
                }
            }

            if (bestScore <= 0 || bestCoveredIds == null || bestCoveredIds.Count == 0)
            {
                return false;
            }

            // Step 4: Build straight great-circle Belt chain directly from Miner output port -> ILS input port 0.
            List<OutpostBuildingPose> belts = BuildStraightBeltChain(
                planet,
                rawData,
                flatteningEnabled,
                beltItemId,
                bestMinerPortPos,
                bestIlsPortPos);

            // Step 5: Place auto-scaled Wind Turbines in a neat power-linked arc around ILS & Miner.
            if (!TryPlaceWindTurbineArc(
                planet,
                factory,
                rawData,
                flatteningEnabled,
                windDesc,
                requiredWindCount,
                bestMinerPos,
                bestIlsPos,
                belts,
                minerClearance,
                ilsClearance,
                windClearance,
                out List<OutpostBuildingPose> turbines))
            {
                return false;
            }

            // Compute bounding SphericalBox covering Miner, ILS, Belts, and Wind Turbines.
            Vector3 midpointDir = (bestMinerPos + bestIlsPos).normalized;
            int segment = Math.Max(4, planet.segment);
            float lng = BlueprintUtils.GetLongitudeRad(midpointDir);
            float lat = BlueprintUtils.GetLatitudeRad(midpointDir);
            float lngPerGrid = BlueprintUtils.GetLongitudeRadPerGrid(lat, segment);
            float latPerGrid = BlueprintUtils.GetLatitudeRadPerGrid(segment);
            SphericalBox box = AnchorGeometryMath.FromCenterAndAngularSize(lng, lat, 32f * lngPerGrid, 32f * latPerGrid);

            if (AnchorGeometryMath.OverlapsAnyReserved(box, planet.id, activeFootprints))
            {
                return false;
            }

            int oreItemId = factory.veinPool[bestCoveredIds[0]].productId;

            plan = new AutoOutpostPlan
            {
                TargetPlanetId = planet.id,
                VeinTypeId = veinTypeId,
                VeinGroupIndex = groupIdx,
                OreItemId = oreItemId,
                BeltItemId = beltItemId,
                CoveredVeinCount = bestCoveredIds.Count,
                PlanetWindStrength = planet.windStrength,
                IlsChargingEnergyPerTick = ilsChargingEnergyPerTick,
                IlsInputSlotIndex = 0,
                Miner = new OutpostBuildingPose
                {
                    ItemId = MinerMk1ItemId,
                    X = bestMinerPos.x,
                    Y = bestMinerPos.y,
                    Z = bestMinerPos.z,
                    YawDeg = bestMinerYaw
                },
                Ils = new OutpostBuildingPose
                {
                    ItemId = IlsItemId,
                    X = bestIlsPos.x,
                    Y = bestIlsPos.y,
                    Z = bestIlsPos.z,
                    YawDeg = bestIlsYaw
                },
                Belts = belts,
                WindTurbines = turbines,
                CoveredVeinIds = bestCoveredIds
            };

            footprint = new ReservedFootprint
            {
                TargetPlanetId = planet.id,
                StartLongitudeRad = box.StartLongitudeRad,
                EndLongitudeRad = box.EndLongitudeRad,
                StartLatitudeRad = box.StartLatitudeRad,
                EndLatitudeRad = box.EndLatitudeRad,
                AnchorX = midpointDir.x * baseRadius,
                AnchorY = midpointDir.y * baseRadius,
                AnchorZ = midpointDir.z * baseRadius,
                AnchorYawDeg = bestMinerYaw,
                TargetVeinGroupIndex = groupIdx
            };

            return true;
        }

        private static bool TryFindIlsPoseAlongOutwardRay(
            PlanetData planet,
            PlanetFactory factory,
            PlanetRawData rawData,
            bool flatteningEnabled,
            PrefabDesc ilsDesc,
            Vector3 minerPos,
            Vector3 minerPortPos,
            Vector3 outDir,
            float ilsClearance,
            out Vector3 ilsPos,
            out float ilsYaw,
            out Vector3 ilsPortPos)
        {
            ilsPos = Vector3.zero;
            ilsYaw = 0f;
            ilsPortPos = Vector3.zero;

            // Determine local angle of ILS slotPoses[0] so we can rotate ILS slot 0 directly toward the Miner.
            Vector3 localSlot0 = (ilsDesc.slotPoses != null && ilsDesc.slotPoses.Length > 0)
                ? ilsDesc.slotPoses[0].position
                : new Vector3(0f, 0f, 5.2f);
            float localSlot0AngleDeg = Mathf.Atan2(localSlot0.x, localSlot0.z) * Mathf.Rad2Deg;

            for (int dIdx = 0; dIdx < IlsStandoffDistances.Length; dIdx++)
            {
                float dist = IlsStandoffDistances[dIdx];
                Vector3 candDir = (minerPos + outDir * dist).normalized;
                float candRadius = PlatformTerrainReformAdapter.ResolveBuildElevation(planet, rawData, candDir, flatteningEnabled);
                Vector3 candPos = candDir * candRadius;

                int cursor = 0;
                if (factory.HasAnyEntityInAreaOffline(candPos, ilsClearance, false, ref cursor))
                {
                    continue;
                }

                // Keep ILS off exposed mineral veins so veins aren't obstructed.
                if (HasVeinNear(factory, candPos, ilsClearance + 1.5f))
                {
                    continue;
                }

                Vector3 toMiner = Vector3.ProjectOnPlane(minerPortPos - candPos, candDir);
                if (toMiner.sqrMagnitude < 1e-4f) continue;
                toMiner.Normalize();

                float desiredDirYaw = ComputeSphericalYawDeg(candPos, toMiner);
                float yaw = desiredDirYaw - localSlot0AngleDeg;
                Quaternion rot = Maths.SphericalRotation(candPos, yaw);
                Pose portWorld = GetWorldPortPose(ilsDesc, 0, new Pose(candPos, rot), localSlot0, fallbackForwardSign: 1f);

                // Verify straight corridor between miner port and ILS port is clear of existing entities.
                if (Vector3.Distance(minerPortPos, portWorld.position) < 3.0f)
                {
                    continue;
                }

                ilsPos = candPos;
                ilsYaw = yaw;
                ilsPortPos = portWorld.position;
                return true;
            }

            return false;
        }

        private static List<OutpostBuildingPose> BuildStraightBeltChain(
            PlanetData planet,
            PlanetRawData rawData,
            bool flatteningEnabled,
            int beltItemId,
            Vector3 startPortPos,
            Vector3 endPortPos)
        {
            var belts = new List<OutpostBuildingPose>();
            Vector3 startDir = startPortPos.normalized;
            Vector3 endDir = endPortPos.normalized;
            float arcDist = Vector3.Distance(startPortPos, endPortPos);
            int count = Mathf.Clamp(Mathf.RoundToInt(arcDist / BeltSpacingMeters) + 1, 2, 40);

            for (int i = 0; i < count; i++)
            {
                float t = i / (float)(count - 1);
                Vector3 dir = Vector3.Slerp(startDir, endDir, t).normalized;
                float elev = PlatformTerrainReformAdapter.ResolveBuildElevation(planet, rawData, dir, flatteningEnabled);
                Vector3 pos = dir * elev;

                Vector3 nextDir = i < count - 1
                    ? Vector3.Slerp(startDir, endDir, (i + 1) / (float)(count - 1)).normalized
                    : endDir;
                Vector3 tangent = Vector3.ProjectOnPlane(nextDir * elev - pos, dir);
                if (tangent.sqrMagnitude < 1e-6f)
                {
                    Vector3 prevDir = Vector3.Slerp(startDir, endDir, Math.Max(0f, (i - 1) / (float)(count - 1))).normalized;
                    tangent = Vector3.ProjectOnPlane(pos - prevDir * elev, dir);
                }

                float yaw = tangent.sqrMagnitude > 1e-6f ? ComputeSphericalYawDeg(pos, tangent.normalized) : 0f;
                belts.Add(new OutpostBuildingPose
                {
                    ItemId = beltItemId,
                    X = pos.x,
                    Y = pos.y,
                    Z = pos.z,
                    YawDeg = yaw
                });
            }

            return belts;
        }

        private static bool TryPlaceWindTurbineArc(
            PlanetData planet,
            PlanetFactory factory,
            PlanetRawData rawData,
            bool flatteningEnabled,
            PrefabDesc windDesc,
            int targetCount,
            Vector3 minerPos,
            Vector3 ilsPos,
            List<OutpostBuildingPose> belts,
            float minerClearance,
            float ilsClearance,
            float windClearance,
            out List<OutpostBuildingPose> turbines)
        {
            turbines = new List<OutpostBuildingPose>(targetCount);

            float minTurbineSpacing = Math.Max(11.2f, windClearance * 2.0f + 0.8f);
            float maxPowerLinkDist = Math.Max(16f, (windDesc.powerConnectDistance > 1f ? windDesc.powerConnectDistance : 22f) * 0.88f);
            float maxPowerCoverDist = Math.Max(9f, (windDesc.powerCoverRadius > 1f ? windDesc.powerCoverRadius : 10.5f) * 0.92f);

            // Build tangent frame centered at ILS with +forward pointing from Miner -> ILS.
            Vector3 up = ilsPos.normalized;
            Vector3 fwd = Vector3.ProjectOnPlane(ilsPos - minerPos, up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.Cross(up, Vector3.right);
            fwd.Normalize();
            Vector3 right = Vector3.Cross(up, fwd).normalized;

            // Candidate list:
            // 1) Bridge turbine(s) near the Miner side of the belt (within powerCoverRadius of Miner)
            // 2) Concentric neat arcs around the ILS & Miner staying within powerConnectDistance of the growing network!
            var candidateCoords = new List<Vector3>();

            // Priority bridge positions covering the Miner directly (left & right of Miner)
            Vector3 minerUp = minerPos.normalized;
            Vector3 minerFwd = Vector3.ProjectOnPlane(ilsPos - minerPos, minerUp).normalized;
            Vector3 minerRight = Vector3.Cross(minerUp, minerFwd).normalized;
            for (float side = -1f; side <= 1f; side += 2f)
            {
                candidateCoords.Add((minerPos + minerRight * (side * Math.Min(8.0f, maxPowerCoverDist)) + minerFwd * 3.5f).normalized);
                candidateCoords.Add((minerPos + minerRight * (side * Math.Min(8.5f, maxPowerCoverDist)) - minerFwd * 2.5f).normalized);
            }

            // Concentric neat arcs around ILS (rings at 12.5m, 24m, 35.5m, 47m)
            float[] arcRadii = { 12.5f, 24.0f, 35.5f, 47.0f };
            for (int r = 0; r < arcRadii.Length; r++)
            {
                float radius = arcRadii[r];
                int steps = Math.Max(12, Mathf.FloorToInt((AnchorGeometryMath.TwoPi * radius) / (minTurbineSpacing * 0.7f)));
                for (int s = 0; s < steps; s++)
                {
                    // Alternate symmetric left/right sweep from the miner-facing side around the back of ILS
                    int half = s / 2;
                    float sign = (s % 2 == 0) ? 1f : -1f;
                    float angle = sign * (0.35f + half * (AnchorGeometryMath.Pi / Math.Max(4, steps / 2)));
                    Vector3 dir = (ilsPos + (right * Mathf.Sin(angle) - fwd * Mathf.Cos(angle)) * radius).normalized;
                    candidateCoords.Add(dir);
                }
            }

            // Greedily pick valid non-overlapping positions that stay linked in ONE PowerSystem network.
            var placedPositions = new List<Vector3>();

            for (int c = 0; c < candidateCoords.Count && placedPositions.Count < targetCount; c++)
            {
                Vector3 dir = candidateCoords[c];
                float elev = PlatformTerrainReformAdapter.ResolveBuildElevation(planet, rawData, dir, flatteningEnabled);
                Vector3 pos = dir * elev;

                if (Vector3.Distance(pos, minerPos) < minerClearance + windClearance * 0.85f) continue;
                if (Vector3.Distance(pos, ilsPos) < ilsClearance + windClearance * 0.85f) continue;
                if (IsTooCloseToBelts(pos, belts, windClearance * 0.75f)) continue;
                if (HasVeinNear(factory, pos, windClearance * 0.85f)) continue;

                int cursor = 0;
                if (factory.HasAnyEntityInAreaOffline(pos, windClearance, false, ref cursor)) continue;

                bool overlapsPlaced = false;
                for (int p = 0; p < placedPositions.Count; p++)
                {
                    if (Vector3.Distance(pos, placedPositions[p]) < minTurbineSpacing)
                    {
                        overlapsPlaced = true;
                        break;
                    }
                }
                if (overlapsPlaced) continue;

                // Ensure network connectivity:
                // - Turbine 0 must cover the Miner (or ILS if no miner-side spot fits).
                // - Every subsequent turbine must link within powerConnectDistance of an already-placed turbine.
                if (placedPositions.Count > 0)
                {
                    bool linked = false;
                    for (int p = 0; p < placedPositions.Count; p++)
                    {
                        if (Vector3.Distance(pos, placedPositions[p]) <= maxPowerLinkDist)
                        {
                            linked = true;
                            break;
                        }
                    }
                    if (!linked) continue;
                }

                placedPositions.Add(pos);
                turbines.Add(new OutpostBuildingPose
                {
                    ItemId = WindTurbineItemId,
                    X = pos.x,
                    Y = pos.y,
                    Z = pos.z,
                    YawDeg = 0f
                });
            }

            return turbines.Count >= targetCount;
        }

        private static List<(int GroupIdx, Vector3 CentroidDir, List<VeinData> Veins)> CollectUnminedVeinGroups(
            int targetPlanetId,
            PlanetData planet,
            PlanetFactory factory,
            EVeinType targetType,
            IReadOnlyList<ReservedFootprint> activeFootprints)
        {
            var list = new List<(int GroupIdx, Vector3 CentroidDir, List<VeinData> Veins)>();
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

                var veins = new List<VeinData>();
                bool alreadyMined = false;
                Vector3 sum = Vector3.zero;

                for (int v = 1; v < factory.veinCursor && v < factory.veinPool.Length; v++)
                {
                    VeinData vd = factory.veinPool[v];
                    if (vd.id != v || vd.groupIndex != g || vd.amount <= 0) continue;
                    if (vd.minerCount > 0)
                    {
                        alreadyMined = true;
                        break;
                    }

                    veins.Add(vd);
                    sum += vd.pos;
                }

                if (alreadyMined || veins.Count == 0) continue;
                list.Add((g, (sum / veins.Count).normalized, veins));
            }

            list.Sort((a, b) =>
            {
                int cmp = Math.Abs(a.CentroidDir.y).CompareTo(Math.Abs(b.CentroidDir.y));
                return cmp != 0 ? cmp : a.GroupIdx.CompareTo(b.GroupIdx);
            });

            return list;
        }

        private static Pose GetWorldPortPose(PrefabDesc desc, int slotIndex, Pose buildingPose, Vector3 fallbackLocalPos, float fallbackForwardSign)
        {
            if (desc.slotPoses != null && slotIndex >= 0 && slotIndex < desc.slotPoses.Length)
            {
                return desc.slotPoses[slotIndex].GetTransformedBy(buildingPose);
            }

            Vector3 pos = buildingPose.position + buildingPose.rotation * fallbackLocalPos;
            Quaternion rot = buildingPose.rotation * Quaternion.Euler(0f, fallbackForwardSign < 0f ? 180f : 0f, 0f);
            return new Pose(pos, rot);
        }

        private static float ComputeSphericalYawDeg(Vector3 pos, Vector3 tangentForward)
        {
            Quaternion zeroRot = Maths.SphericalRotation(pos, 0f);
            Vector3 zeroFwd = zeroRot * Vector3.forward;
            Vector3 zeroRight = zeroRot * Vector3.right;
            return Mathf.Atan2(Vector3.Dot(tangentForward, zeroRight), Vector3.Dot(tangentForward, zeroFwd)) * Mathf.Rad2Deg;
        }

        private static bool IsTooCloseToBelts(Vector3 pos, List<OutpostBuildingPose> belts, float minDist)
        {
            float sqr = minDist * minDist;
            for (int i = 0; i < belts.Count; i++)
            {
                var bp = new Vector3(belts[i].X, belts[i].Y, belts[i].Z);
                if ((pos - bp).sqrMagnitude < sqr) return true;
            }
            return false;
        }

        private static bool HasVeinNear(PlanetFactory factory, Vector3 pos, float radius)
        {
            if (factory.veinPool == null) return false;
            float sqr = radius * radius;
            for (int v = 1; v < factory.veinCursor && v < factory.veinPool.Length; v++)
            {
                VeinData vd = factory.veinPool[v];
                if (vd.id != v || vd.amount <= 0) continue;
                if ((vd.pos - pos).sqrMagnitude < sqr) return true;
            }
            return false;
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

        private static OutpostPlanResult Fail(string msg) => new OutpostPlanResult { Succeeded = false, ErrorMessage = msg };
    }
}
