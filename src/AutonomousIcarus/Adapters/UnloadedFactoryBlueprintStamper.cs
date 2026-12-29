using System;
using System.Collections.Generic;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Core.Services;
using UnityEngine;

namespace AutonomousIcarus.Adapters
{
    /// <summary>
    /// Time-sliced, main-thread, unloaded PlanetFactory stamping engine supporting both:
    /// 1. Existing Blueprint stamping (StandardFactory / Mk1Mining)
    /// 2. Deterministic Mining Outpost stamping (1x Mk.I Miner + 1x ILS + straight Belt chain + auto-scaled Wind Turbines)
    /// </summary>
    public sealed class UnloadedFactoryBlueprintStamper : IBlueprintStamper
    {
        public static bool IsStampingHeadless { get; private set; }

        private readonly Action<string> _logInfo;
        private readonly Func<bool> _isTerrainFlatteningEnabled;

        public UnloadedFactoryBlueprintStamper(
            Action<string> logInfo = null,
            Func<bool> isTerrainFlatteningEnabled = null)
        {
            _logInfo = logInfo ?? (_ => { });
            _isTerrainFlatteningEnabled = isTerrainFlatteningEnabled ?? (() => true);
        }

        private sealed class StampingContext
        {
            public Guid OrderId;
            public PlanetData Planet;
            public PlanetFactory Factory;
            public BlueprintData Blueprint;
            public AutoOutpostPlan OutpostPlan;
            public int OutpostIlsPrebuildId;
            public int OutpostLastBeltPrebuildId;
            public int OutpostIlsEntityId;
            public int OutpostLastBeltEntityId;
            public bool CreatedTempAux;
            public List<int> OrderedPrebuildIds = new List<int>();
            public int NextIndex;
            public List<int> StampedEntityIds = new List<int>();
            public int ConnectionsWired;
            public float AnchorLatDeg;
            public float AnchorLngDeg;
            public float BaseElevation;
            public float VeinOffsetMeters;
            public long SoilDelta;
            public bool Disposed;
        }

        public StampSession BeginStamp(RemoteBuildOrder order)
        {
            if (order == null || order.Snapshot == null || order.ReservedFootprint == null)
            {
                throw new InvalidOperationException("Order, Snapshot, or ReservedFootprint is missing.");
            }

            if (!SnapshotCodec.VerifySnapshotIntegrity(
                order.Snapshot.CompressedBase64Payload,
                order.Snapshot.Sha256Hex,
                out string payloadText))
            {
                throw new InvalidOperationException("Immutable snapshot failed SHA-256 integrity verification.");
            }

            if (!UnloadedPlanetHelper.TryGetOrCreateTargetFactory(
                order.TargetPlanetId,
                out PlanetData planet,
                out PlanetFactory factory,
                out string factoryErr))
            {
                throw new InvalidOperationException(factoryErr);
            }

            if (order.Kind == OrderKind.DeterministicMiningOutpost)
            {
                return BeginDeterministicOutpostStamp(order, planet, factory, payloadText);
            }

            return BeginBlueprintStamp(order, planet, factory, payloadText);
        }

        private StampSession BeginDeterministicOutpostStamp(
            RemoteBuildOrder order,
            PlanetData planet,
            PlanetFactory factory,
            string payloadText)
        {
            if (!AutoOutpostPlan.TryDeserializeFromText(payloadText, out AutoOutpostPlan plan))
            {
                throw new InvalidOperationException("Failed to deserialize AutoOutpostPlan payload.");
            }

            var ctx = new StampingContext
            {
                OrderId = order.OrderId,
                Planet = planet,
                Factory = factory,
                OutpostPlan = plan,
                SoilDelta = order.DeductedNetSandDelta
            };

            PlanetData tempCopy = null;
            try
            {
                bool flatteningEnabled = _isTerrainFlatteningEnabled();
                PlanetRawData rawData = UnloadedPlanetHelper.CheckoutRawData(planet, out tempCopy);

                ReservedFootprint fp = order.ReservedFootprint;
                Vector3 rawAnchor = new Vector3(fp.AnchorX, fp.AnchorY, fp.AnchorZ);
                Vector3 anchorDir = rawAnchor.sqrMagnitude > 1f ? rawAnchor.normalized : Vector3.right;
                float baseElevation = PlatformTerrainReformAdapter.ResolveBuildElevation(planet, rawData, anchorDir, flatteningEnabled);

                ctx.BaseElevation = baseElevation;
                ctx.AnchorLatDeg = BlueprintUtils.GetLatitudeRad(anchorDir) * Mathf.Rad2Deg;
                ctx.AnchorLngDeg = BlueprintUtils.GetLongitudeRad(anchorDir) * Mathf.Rad2Deg;
                ctx.VeinOffsetMeters = ComputeVeinOffsetMeters(factory, fp, new Vector3(plan.Miner.X, plan.Miner.Y, plan.Miner.Z));

                // 1. Add ILS Prebuild
                int ilsPbId = AddSimpleOutpostPrebuild(planet, factory, rawData, flatteningEnabled, plan.Ils, out _);
                ctx.OutpostIlsPrebuildId = ilsPbId;

                // 2. Add Mining Machine (Mk.I) Prebuild with covered vein IDs bound in parameters[]
                int minerPbId = AddMinerOutpostPrebuild(planet, factory, rawData, flatteningEnabled, plan);

                // 3. Add Wind Turbine Prebuilds
                var windPbIds = new List<int>(plan.WindTurbines.Count);
                for (int i = 0; i < plan.WindTurbines.Count; i++)
                {
                    windPbIds.Add(AddSimpleOutpostPrebuild(planet, factory, rawData, flatteningEnabled, plan.WindTurbines[i], out _));
                }

                // 4. Add Belt Chain Prebuilds
                var beltPbIds = new List<int>(plan.Belts.Count);
                for (int i = 0; i < plan.Belts.Count; i++)
                {
                    beltPbIds.Add(AddSimpleOutpostPrebuild(planet, factory, rawData, flatteningEnabled, plan.Belts[i], out _));
                }

                // 5. Wire straight belt path: Miner(0) -> Belt[0](1), Belt[k](0) -> Belt[k+1](1), Belt[last](0) -> ILS(slot)
                if (beltPbIds.Count > 0)
                {
                    factory.WriteObjectConn(-minerPbId, 0, isOutput: true, -beltPbIds[0], 1);
                    ctx.ConnectionsWired++;

                    for (int i = 0; i < beltPbIds.Count - 1; i++)
                    {
                        factory.WriteObjectConn(-beltPbIds[i], 0, isOutput: true, -beltPbIds[i + 1], 1);
                        ctx.ConnectionsWired++;
                    }

                    int lastBeltPb = beltPbIds[beltPbIds.Count - 1];
                    ctx.OutpostLastBeltPrebuildId = lastBeltPb;
                    factory.WriteObjectConn(-lastBeltPb, 0, isOutput: true, -ilsPbId, plan.IlsInputSlotIndex);
                    ctx.ConnectionsWired++;
                }

                // Dependency conversion order: ILS -> Miner -> Wind Turbines -> Belts (in forward order from Miner to ILS)
                ctx.OrderedPrebuildIds.Add(ilsPbId);
                ctx.OrderedPrebuildIds.Add(minerPbId);
                ctx.OrderedPrebuildIds.AddRange(windPbIds);
                ctx.OrderedPrebuildIds.AddRange(beltPbIds);

                return new StampSession
                {
                    OrderId = order.OrderId,
                    TargetPlanetId = order.TargetPlanetId,
                    TotalBuildings = ctx.OrderedPrebuildIds.Count,
                    StampedCount = 0,
                    IsComplete = ctx.OrderedPrebuildIds.Count == 0,
                    InternalState = ctx
                };
            }
            catch
            {
                CleanupContext(ctx, rollbackEntities: true);
                throw;
            }
            finally
            {
                UnloadedPlanetHelper.CommitAndReleaseRawData(planet, tempCopy, commitModData: false);
            }
        }

        private StampSession BeginBlueprintStamp(
            RemoteBuildOrder order,
            PlanetData planet,
            PlanetFactory factory,
            string bpString)
        {
            BlueprintData bp = BlueprintData.CreateNew();
            BlueprintDataIOError err = bp.FromBase64String(bpString);
            if (err != BlueprintDataIOError.OK || !bp.isValid || bp.buildings == null || bp.buildings.Length == 0)
            {
                bp.Free();
                throw new InvalidOperationException($"Failed decoding blueprint snapshot ({err}).");
            }

            bp.DataRepair();

            var ctx = new StampingContext
            {
                OrderId = order.OrderId,
                Planet = planet,
                Factory = factory,
                Blueprint = bp,
                SoilDelta = order.DeductedNetSandDelta
            };

            PlanetData tempCopy = null;
            try
            {
                // RefreshBuildPreview dereferences planet.aux.activeGrid; ensure a pure-data PlanetAuxData exists while unloaded.
                if (planet.aux == null)
                {
                    planet.aux = new PlanetAuxData(planet);
                    ctx.CreatedTempAux = true;
                }

                bool flatteningEnabled = _isTerrainFlatteningEnabled();
                ReservedFootprint fp = order.ReservedFootprint;
                Vector3 rawAnchor = new Vector3(fp.AnchorX, fp.AnchorY, fp.AnchorZ);
                Vector3 anchorDir = rawAnchor.sqrMagnitude > 1f ? rawAnchor.normalized : Vector3.right;
                PlanetRawData rawData = UnloadedPlanetHelper.CheckoutRawData(planet, out tempCopy);
                float baseElevation = PlatformTerrainReformAdapter.ResolveBuildElevation(planet, rawData, anchorDir, flatteningEnabled);

                ctx.BaseElevation = baseElevation;
                ctx.AnchorLatDeg = BlueprintUtils.GetLatitudeRad(anchorDir) * Mathf.Rad2Deg;
                ctx.AnchorLngDeg = BlueprintUtils.GetLongitudeRad(anchorDir) * Mathf.Rad2Deg;
                ctx.VeinOffsetMeters = ComputeVeinOffsetMeters(factory, fp, anchorDir * baseElevation);

                BuildPreview[] previews = ProjectBlueprintPreviews(order, planet, bp, anchorDir, baseElevation);
                CreateAndWirePrebuilds(order, planet, factory, bp, previews, ctx);

                return new StampSession
                {
                    OrderId = order.OrderId,
                    TargetPlanetId = order.TargetPlanetId,
                    TotalBuildings = ctx.OrderedPrebuildIds.Count,
                    StampedCount = 0,
                    IsComplete = ctx.OrderedPrebuildIds.Count == 0,
                    InternalState = ctx
                };
            }
            catch
            {
                CleanupContext(ctx, rollbackEntities: true);
                throw;
            }
            finally
            {
                UnloadedPlanetHelper.CommitAndReleaseRawData(planet, tempCopy, commitModData: false);
            }
        }

        public StampStepResult StepStamp(StampSession session, int maxBuildingsThisFrame)
        {
            if (session?.InternalState is not StampingContext ctx)
            {
                return new StampStepResult { Succeeded = false, ErrorMessage = "Invalid or missing StampingContext." };
            }

            if (ctx.Disposed || session.IsComplete)
            {
                return new StampStepResult { Succeeded = true, Completed = true, BuildingsStampedThisStep = 0 };
            }

            int budget = Math.Max(1, maxBuildingsThisFrame);
            int stampedThisStep = 0;

            try
            {
                IsStampingHeadless = true;

                while (ctx.NextIndex < ctx.OrderedPrebuildIds.Count && stampedThisStep < budget)
                {
                    int prebuildId = ctx.OrderedPrebuildIds[ctx.NextIndex];
                    ctx.NextIndex++;

                    if (prebuildId <= 0 || prebuildId >= ctx.Factory.prebuildPool.Length)
                    {
                        continue;
                    }

                    PrebuildData pb = ctx.Factory.prebuildPool[prebuildId];
                    if (pb.id != prebuildId)
                    {
                        continue;
                    }

                    var entity = new EntityData
                    {
                        protoId = pb.protoId,
                        modelIndex = pb.modelIndex,
                        pos = pb.pos,
                        rot = pb.rot,
                        alt = pb.pos.magnitude,
                        tilt = pb.tilt,
                        localized = ctx.Planet == GameMain.data?.localPlanet && ctx.Planet.factoryLoaded
                    };

                    int entityId = ctx.Factory.AddEntityDataWithComponents(entity, prebuildId);
                    if (entityId <= 0)
                    {
                        throw new InvalidOperationException($"AddEntityDataWithComponents returned 0 for protoId {pb.protoId}.");
                    }

                    if (prebuildId == ctx.OutpostIlsPrebuildId)
                    {
                        ctx.OutpostIlsEntityId = entityId;
                    }
                    else if (prebuildId == ctx.OutpostLastBeltPrebuildId)
                    {
                        ctx.OutpostLastBeltEntityId = entityId;
                    }

                    ctx.StampedEntityIds.Add(entityId);
                    ReleaseConsumedPrebuild(ctx.Planet, ctx.Factory, prebuildId);
                    GameMain.history?.MarkItemBuilt(pb.protoId, 1);

                    stampedThisStep++;
                    session.StampedCount++;
                }

                bool completed = ctx.NextIndex >= ctx.OrderedPrebuildIds.Count;
                if (completed)
                {
                    if (ctx.OutpostPlan != null)
                    {
                        FinalizeDeterministicOutpostStation(ctx);
                    }

                    session.IsComplete = true;
                    _logInfo(
                        $"[Stamp Complete] order={ctx.OrderId.ToString().Substring(0, 8)} planet={ctx.Planet.displayName} " +
                        $"anchor=({ctx.AnchorLatDeg:F2}°, {ctx.AnchorLngDeg:F2}°) elev={ctx.BaseElevation:F2}m (R={ctx.Planet.realRadius:F1}m) " +
                        $"veinOffset={ctx.VeinOffsetMeters:F2}m buildings={ctx.StampedEntityIds.Count} conns={ctx.ConnectionsWired} soilDelta={ctx.SoilDelta}");
                    CleanupContext(ctx, rollbackEntities: false);
                }

                return new StampStepResult
                {
                    Succeeded = true,
                    Completed = completed,
                    BuildingsStampedThisStep = stampedThisStep
                };
            }
            catch (Exception ex)
            {
                return new StampStepResult
                {
                    Succeeded = false,
                    Completed = false,
                    BuildingsStampedThisStep = stampedThisStep,
                    ErrorMessage = $"Stamping failed on building {session.StampedCount + 1}/{session.TotalBuildings}: {ex.Message}"
                };
            }
            finally
            {
                IsStampingHeadless = false;
            }
        }

        public void RollbackStamp(StampSession session)
        {
            if (session?.InternalState is StampingContext ctx)
            {
                CleanupContext(ctx, rollbackEntities: true);
            }
        }

        private static void FinalizeDeterministicOutpostStation(StampingContext ctx)
        {
            AutoOutpostPlan plan = ctx.OutpostPlan;
            PlanetFactory factory = ctx.Factory;

            if (ctx.OutpostIlsEntityId <= 0 || ctx.OutpostIlsEntityId >= factory.entityPool.Length)
            {
                return;
            }

            int stationId = factory.entityPool[ctx.OutpostIlsEntityId].stationId;
            if (stationId <= 0 || factory.transport?.stationPool == null || stationId >= factory.transport.stationPool.Length)
            {
                return;
            }

            StationComponent station = factory.transport.stationPool[stationId];
            if (station == null)
            {
                return;
            }

            // Configure ILS slot 0 to store & supply the mined ore (local & remote Supply).
            ItemProto ilsProto = LDB.items?.Select(DeterministicMiningOutpostPlanner.IlsItemId);
            int maxStorage = ilsProto?.prefabDesc?.stationMaxItemCount > 0 ? ilsProto.prefabDesc.stationMaxItemCount : 10000;
            if (plan.OreItemId > 0)
            {
                factory.transport.SetStationStorage(
                    stationId,
                    storageIdx: 0,
                    itemId: plan.OreItemId,
                    itemCountMax: maxStorage,
                    localLogic: ELogisticStorage.Supply,
                    remoteLogic: ELogisticStorage.Supply,
                    player: GameMain.mainPlayer);
            }

            // Configure modest charging power suitable for early Wind Turbines.
            if (station.pcId > 0 && factory.powerSystem?.consumerPool != null && station.pcId < factory.powerSystem.consumerPool.Length)
            {
                factory.powerSystem.consumerPool[station.pcId].workEnergyPerTick = plan.IlsChargingEnergyPerTick;
            }

            // Bind ILS input belt slot directly to the last belt in the chain + storage slot 0 (1-based index = 1).
            int slotIdx = plan.IlsInputSlotIndex;
            if (station.slots != null && slotIdx >= 0 && slotIdx < station.slots.Length)
            {
                station.slots[slotIdx].dir = IODir.Input;
                station.slots[slotIdx].storageIdx = 1;
                if (ctx.OutpostLastBeltEntityId > 0 && ctx.OutpostLastBeltEntityId < factory.entityPool.Length)
                {
                    int lastBeltId = factory.entityPool[ctx.OutpostLastBeltEntityId].beltId;
                    if (lastBeltId > 0)
                    {
                        station.slots[slotIdx].beltId = lastBeltId;
                    }
                }
            }

            factory.transport.RefreshStationTraffic(stationId);
            if (station.isStellar && factory.gameData?.galacticTransport != null)
            {
                factory.gameData.galacticTransport.RefreshTraffic(station.gid);
            }
        }

        private static int AddSimpleOutpostPrebuild(
            PlanetData planet,
            PlanetFactory factory,
            PlanetRawData rawData,
            bool flatteningEnabled,
            OutpostBuildingPose pose,
            out PrebuildData created)
        {
            ItemProto proto = LDB.items?.Select(pose.ItemId);
            if (proto == null)
            {
                throw new InvalidOperationException($"Missing ItemProto #{pose.ItemId} in LDB.");
            }

            Vector3 dir = new Vector3(pose.X, pose.Y, pose.Z).normalized;
            float elev = PlatformTerrainReformAdapter.ResolveBuildElevation(planet, rawData, dir, flatteningEnabled);
            Vector3 pos = dir * elev;
            Quaternion rot = Maths.SphericalRotation(pos, pose.YawDeg);

            created = new PrebuildData
            {
                protoId = (short)proto.ID,
                modelIndex = (short)proto.ModelIndex,
                pos = pos,
                rot = rot,
                pos2 = pos,
                rot2 = rot,
                itemRequired = 0
            };

            int pbId = factory.AddPrebuildData(created);
            if (pbId <= 0)
            {
                throw new InvalidOperationException($"AddPrebuildData failed for outpost item #{proto.ID}.");
            }

            return pbId;
        }

        private static int AddMinerOutpostPrebuild(
            PlanetData planet,
            PlanetFactory factory,
            PlanetRawData rawData,
            bool flatteningEnabled,
            AutoOutpostPlan plan)
        {
            ItemProto proto = LDB.items?.Select(plan.Miner.ItemId);
            if (proto?.prefabDesc == null)
            {
                throw new InvalidOperationException("Missing Mining Machine (Mk.I) proto in LDB.");
            }

            Vector3 dir = new Vector3(plan.Miner.X, plan.Miner.Y, plan.Miner.Z).normalized;
            float elev = PlatformTerrainReformAdapter.ResolveBuildElevation(planet, rawData, dir, flatteningEnabled);
            Vector3 pos = dir * elev;
            Quaternion rot = Maths.SphericalRotation(pos, plan.Miner.YawDeg);

            var pb = new PrebuildData
            {
                protoId = (short)proto.ID,
                modelIndex = (short)proto.ModelIndex,
                pos = pos,
                rot = rot,
                pos2 = pos,
                rot2 = rot,
                filterId = plan.OreItemId,
                itemRequired = 0
            };

            // Re-verify all in-range veins at final stamped pose so CreateEntityLogicComponents binds them cleanly.
            var matchedVeins = new List<int>();
            var lPose = new Pose(pos, rot);
            if (factory.veinPool != null)
            {
                for (int v = 1; v < factory.veinCursor && v < factory.veinPool.Length; v++)
                {
                    VeinData vd = factory.veinPool[v];
                    if (vd.id != v || vd.amount <= 0) continue;
                    if (plan.VeinTypeId > 0 && (int)vd.type != plan.VeinTypeId) continue;

                    if (MinerComponent.IsTargetVeinInRange(vd.pos, lPose, proto.prefabDesc))
                    {
                        matchedVeins.Add(v);
                        if (pb.filterId == 0 && vd.productId > 0)
                        {
                            pb.filterId = vd.productId;
                        }
                    }
                }
            }

            if (matchedVeins.Count > 0)
            {
                pb.InitParametersArray(matchedVeins.Count);
                for (int i = 0; i < matchedVeins.Count; i++)
                {
                    pb.parameters[i] = matchedVeins[i];
                }
            }

            int pbId = factory.AddPrebuildData(pb);
            if (pbId <= 0)
            {
                throw new InvalidOperationException("AddPrebuildData failed for outpost Mk.I Miner.");
            }

            return pbId;
        }

        private static BuildPreview[] ProjectBlueprintPreviews(
            RemoteBuildOrder order,
            PlanetData planet,
            BlueprintData bp,
            Vector3 anchorDir,
            float baseElevation)
        {
            int count = bp.buildings.Length;
            BuildPreview[] previews = new BuildPreview[count];
            for (int i = 0; i < count; i++)
            {
                previews[i] = new BuildPreview();
            }

            BlueprintUtils.InitBuildPreviewByBPData(bp, ref previews, 1);

            ReservedFootprint fp = order.ReservedFootprint;
            Vector3 anchorPos = anchorDir * baseElevation;
            int segment = Math.Max(4, planet.segment);
            float elevationShift = baseElevation - (planet.realRadius + 0.2f);

            if (order.Kind == OrderKind.Mk1Mining)
            {
                ProjectMk1MiningRigidFrame(bp, previews, planet, anchorPos, fp.AnchorYawDeg, segment, baseElevation);
            }
            else
            {
                float snappedYaw = Mathf.Repeat(Mathf.Round(fp.AnchorYawDeg / 90f) * 90f, 360f);
                Vector3[] dots = new[] { anchorPos };
                int areaCount = Math.Max(1, bp.areas != null ? bp.areas.Length : 1);
                BPGratBox[] areaBoxes = new BPGratBox[areaCount];
                IntVector4[] conditionInfos = new IntVector4[areaCount];
                byte[] unusedReform = null;

                BlueprintUtils.GenerateAreaGratBoxByBPData(bp, areaBoxes, conditionInfos, dots, 1, snappedYaw, segment);
                BlueprintUtils.RefreshBuildPreview(
                    planet,
                    bp,
                    previews,
                    ref unusedReform,
                    useReform: false,
                    dots,
                    1,
                    conditionInfos,
                    snappedYaw,
                    autoBuryBase: false,
                    segment);

                if (Mathf.Abs(elevationShift) > 0.001f)
                {
                    for (int i = 0; i < count; i++)
                    {
                        BuildPreview pv = previews[i];
                        if (pv == null || pv.desc == null) continue;
                        if (pv.lpos.sqrMagnitude > 1f)
                        {
                            pv.lpos = pv.lpos.normalized * (pv.lpos.magnitude + elevationShift);
                        }
                        if (pv.lpos2.sqrMagnitude > 1f)
                        {
                            pv.lpos2 = pv.lpos2.normalized * (pv.lpos2.magnitude + elevationShift);
                        }
                    }
                }
            }

            return previews;
        }

        private static void ProjectMk1MiningRigidFrame(
            BlueprintData bp,
            BuildPreview[] previews,
            PlanetData planet,
            Vector3 anchorPos,
            float targetMinerYawDeg,
            int segment,
            float baseElevation)
        {
            Vector2[] areaOrigins = ComputeAreaOriginsInGridUnits(bp);

            float refX = 0f;
            float refY = 0f;
            float refYaw = 0f;
            for (int i = 0; i < bp.buildings.Length; i++)
            {
                BlueprintBuilding b = bp.buildings[i];
                if (b != null && b.index >= 0 && b.itemId == ItemProto.kVeinMinerId)
                {
                    Vector2 ao = GetAreaOrigin(areaOrigins, b.areaIndex);
                    refX = ao.x + b.localOffset_x;
                    refY = ao.y + b.localOffset_y;
                    refYaw = b.yaw;
                    break;
                }
            }

            float deltaYaw = targetMinerYawDeg - refYaw;
            float gridMeters = (2f * Mathf.PI * planet.realRadius) / (segment * 5f);
            Quaternion frame = Maths.SphericalRotation(anchorPos, deltaYaw);
            Vector3 right = frame * Vector3.right;
            Vector3 forward = frame * Vector3.forward;

            for (int i = 0; i < bp.buildings.Length; i++)
            {
                BlueprintBuilding b = bp.buildings[i];
                BuildPreview preview = previews[i];
                if (b == null || b.index < 0 || preview == null || preview.desc == null)
                {
                    continue;
                }

                Vector2 ao = GetAreaOrigin(areaOrigins, b.areaIndex);

                float dx1 = (ao.x + b.localOffset_x - refX) * gridMeters;
                float dy1 = (ao.y + b.localOffset_y - refY) * gridMeters;
                Vector3 dir1 = (anchorPos + right * dx1 + forward * dy1).normalized;

                float dx2 = (ao.x + b.localOffset_x2 - refX) * gridMeters;
                float dy2 = (ao.y + b.localOffset_y2 - refY) * gridMeters;
                Vector3 dir2 = (anchorPos + right * dx2 + forward * dy2).normalized;

                preview.lpos = dir1 * (baseElevation + b.localOffset_z * 1.3333333f);
                preview.lpos2 = dir2 * (baseElevation + b.localOffset_z2 * 1.3333333f);

                if (preview.desc.isInserter)
                {
                    preview.lrot = Maths.SphericalRotation(dir1, 0f) * Quaternion.Euler(b.pitch, b.yaw + deltaYaw, b.tilt);
                    preview.lrot2 = Maths.SphericalRotation(dir2, 0f) * Quaternion.Euler(b.pitch2, b.yaw2 + deltaYaw, b.tilt2);
                }
                else
                {
                    preview.lrot = Maths.SphericalRotation(dir1, b.yaw + deltaYaw);
                    preview.lrot2 = Maths.SphericalRotation(dir2, b.yaw2 + deltaYaw);
                }

                preview.tilt = b.tilt;
                preview.condition = EBuildCondition.Ok;
            }
        }

        private static Vector2[] ComputeAreaOriginsInGridUnits(BlueprintData bp)
        {
            int len = bp.areas != null ? bp.areas.Length : 0;
            if (len == 0) return Array.Empty<Vector2>();

            var origins = new Vector2[len];
            var resolved = new bool[len];
            int primary = Mathf.Clamp(bp.primaryAreaIdx, 0, len - 1);
            origins[primary] = Vector2.zero;
            resolved[primary] = true;

            for (int pass = 0; pass < len; pass++)
            {
                bool changed = false;
                for (int i = 0; i < len; i++)
                {
                    if (resolved[i] || bp.areas[i] == null) continue;
                    BlueprintArea area = bp.areas[i];
                    if (area.parentIndex >= 0 && area.parentIndex < len && resolved[area.parentIndex])
                    {
                        origins[i] = origins[area.parentIndex] + new Vector2(
                            area.tropicAnchor - area.anchorLocalOffsetX,
                            area.anchorLocalOffsetY);
                        resolved[i] = true;
                        changed = true;
                    }
                }
                if (!changed) break;
            }

            return origins;
        }

        private static Vector2 GetAreaOrigin(Vector2[] areaOrigins, int areaIndex)
        {
            if (areaOrigins != null && areaIndex >= 0 && areaIndex < areaOrigins.Length)
            {
                return areaOrigins[areaIndex];
            }
            return Vector2.zero;
        }

        private static void CreateAndWirePrebuilds(
            RemoteBuildOrder order,
            PlanetData planet,
            PlanetFactory factory,
            BlueprintData bp,
            BuildPreview[] previews,
            StampingContext ctx)
        {
            int count = bp.buildings.Length;
            int[] prebuildIds = new int[count];
            var previewToIndex = new Dictionary<BuildPreview, int>(count);
            var bpBuildingToIndex = new Dictionary<BlueprintBuilding, int>(count);
            var bpIndexToArrayIdx = new Dictionary<int, int>(count);

            var primaryBuildings = new List<int>();
            var belts = new List<int>();
            var inserters = new List<int>();

            for (int i = 0; i < count; i++)
            {
                BlueprintBuilding b = bp.buildings[i];
                BuildPreview preview = previews[i];
                if (b == null || b.index < 0 || preview == null || preview.item == null || preview.desc == null)
                {
                    continue;
                }

                previewToIndex[preview] = i;
                bpBuildingToIndex[b] = i;
                bpIndexToArrayIdx[b.index] = i;

                var pb = new PrebuildData
                {
                    protoId = (short)preview.item.ID,
                    modelIndex = b.modelIndex > 0 ? b.modelIndex : (short)preview.item.ModelIndex,
                    pos = preview.lpos,
                    rot = preview.lrot,
                    pos2 = preview.lpos2,
                    rot2 = preview.lrot2,
                    tilt = preview.tilt,
                    pickOffset = (short)preview.inputOffset,
                    insertOffset = (short)preview.outputOffset,
                    recipeId = preview.recipeId,
                    filterId = preview.filterId,
                    content = preview.content,
                    itemRequired = 0
                };

                PopulatePrebuildParameters(order, factory, preview, ref pb);

                int prebuildId = factory.AddPrebuildData(pb);
                if (prebuildId <= 0)
                {
                    throw new InvalidOperationException($"AddPrebuildData failed for item #{preview.item.ID}.");
                }

                prebuildIds[i] = prebuildId;

                if (preview.desc.isInserter) inserters.Add(prebuildId);
                else if (preview.desc.isBelt) belts.Add(prebuildId);
                else primaryBuildings.Add(prebuildId);
            }

            var wiredEdges = new HashSet<long>();
            for (int i = 0; i < count; i++)
            {
                int pbId = prebuildIds[i];
                if (pbId <= 0) continue;

                BlueprintBuilding b = bp.buildings[i];
                BuildPreview preview = previews[i];

                if (TryResolveTargetIndex(preview.output, b.outputObj, b.tempOutputObjIdx, previewToIndex, bpBuildingToIndex, bpIndexToArrayIdx, out int outIdx))
                {
                    int outPbId = prebuildIds[outIdx];
                    if (outPbId > 0)
                    {
                        int fromSlot = preview.output != null ? preview.outputFromSlot : b.outputFromSlot;
                        int toSlot = preview.output != null ? preview.outputToSlot : b.outputToSlot;
                        long edgeKey = ((long)pbId << 32) | (uint)outPbId;
                        if (wiredEdges.Add(edgeKey))
                        {
                            factory.WriteObjectConn(-pbId, fromSlot, isOutput: true, -outPbId, toSlot);
                            ctx.ConnectionsWired++;
                        }
                    }
                }

                if (TryResolveTargetIndex(preview.input, b.inputObj, b.tempInputObjIdx, previewToIndex, bpBuildingToIndex, bpIndexToArrayIdx, out int inIdx))
                {
                    int inPbId = prebuildIds[inIdx];
                    if (inPbId > 0)
                    {
                        int toSlot = preview.input != null ? preview.inputToSlot : b.inputToSlot;
                        int fromSlot = preview.input != null ? preview.inputFromSlot : b.inputFromSlot;
                        long edgeKey = ((long)inPbId << 32) | (uint)pbId;
                        if (wiredEdges.Add(edgeKey))
                        {
                            factory.WriteObjectConn(-pbId, toSlot, isOutput: false, -inPbId, fromSlot);
                            ctx.ConnectionsWired++;
                        }
                    }
                }
            }

            ctx.OrderedPrebuildIds.AddRange(primaryBuildings);
            ctx.OrderedPrebuildIds.AddRange(belts);
            ctx.OrderedPrebuildIds.AddRange(inserters);
        }

        private static bool TryResolveTargetIndex(
            BuildPreview previewTarget,
            BlueprintBuilding bpTarget,
            int tempTargetObjIdx,
            Dictionary<BuildPreview, int> previewToIndex,
            Dictionary<BlueprintBuilding, int> bpBuildingToIndex,
            Dictionary<int, int> bpIndexToArrayIdx,
            out int targetIdx)
        {
            if (previewTarget != null && previewToIndex.TryGetValue(previewTarget, out targetIdx)) return true;
            if (bpTarget != null && bpBuildingToIndex.TryGetValue(bpTarget, out targetIdx)) return true;
            if (tempTargetObjIdx >= 0 && bpIndexToArrayIdx.TryGetValue(tempTargetObjIdx, out targetIdx)) return true;

            targetIdx = -1;
            return false;
        }

        private static void PopulatePrebuildParameters(
            RemoteBuildOrder order,
            PlanetFactory factory,
            BuildPreview preview,
            ref PrebuildData pb)
        {
            if (preview.item.ID == ItemProto.kVeinMinerId && factory.veinPool != null)
            {
                var matchedVeinIds = new List<int>();
                var pose = new Pose(pb.pos, pb.rot);
                int preferredType = order.SelectedVeinType;
                int matchedProductId = 0;

                for (int v = 1; v < factory.veinCursor && v < factory.veinPool.Length; v++)
                {
                    VeinData vd = factory.veinPool[v];
                    if (vd.id != v || vd.amount <= 0) continue;
                    if (preferredType > 0 && (int)vd.type != preferredType) continue;

                    if (MinerComponent.IsTargetVeinInRange(vd.pos, pose, preview.desc))
                    {
                        matchedVeinIds.Add(v);
                        if (matchedProductId == 0 && vd.productId > 0)
                        {
                            matchedProductId = vd.productId;
                        }
                    }
                }

                pb.filterId = matchedProductId;
                if (matchedVeinIds.Count > 0)
                {
                    pb.InitParametersArray(matchedVeinIds.Count);
                    for (int i = 0; i < matchedVeinIds.Count; i++)
                    {
                        pb.parameters[i] = matchedVeinIds[i];
                    }
                }

                return;
            }

            if (preview.desc.isInserter)
            {
                int len = (preview.parameters != null && preview.paramCount > 0) ? preview.parameters[0] : 1;
                if (len < 1) len = 1;
                if (len > 4) len = 4;
                pb.InitParametersArray(1);
                pb.parameters[0] = len;
                return;
            }

            if (preview.parameters != null && preview.paramCount > 0)
            {
                int copyLen = Math.Min(preview.paramCount, preview.parameters.Length);
                pb.InitParametersArray(copyLen);
                Array.Copy(preview.parameters, pb.parameters, copyLen);
            }
        }

        private static float ComputeVeinOffsetMeters(PlanetFactory factory, ReservedFootprint fp, Vector3 anchorPos)
        {
            if (fp.TargetVeinGroupIndex < 0 || factory.veinGroups == null || fp.TargetVeinGroupIndex >= factory.veinGroups.Length)
            {
                return 0f;
            }

            VeinGroup vg = factory.veinGroups[fp.TargetVeinGroupIndex];
            return vg.isNull ? 0f : Vector3.Distance(anchorPos, vg.pos);
        }

        private static void ReleaseConsumedPrebuild(PlanetData planet, PlanetFactory factory, int prebuildId)
        {
            if (planet.factoryLoaded)
            {
                factory.RemovePrebuildWithComponents(prebuildId);
                return;
            }

            factory.ClearObjectConn(-prebuildId);
            factory.prebuildPool[prebuildId].SetNull();
            if (factory.prebuildRecycle != null && factory.prebuildRecycleCursor < factory.prebuildRecycle.Length)
            {
                factory.prebuildRecycle[factory.prebuildRecycleCursor++] = prebuildId;
            }
        }

        private static void CleanupContext(StampingContext ctx, bool rollbackEntities)
        {
            if (ctx == null || ctx.Disposed) return;

            ctx.Disposed = true;
            try
            {
                for (int i = ctx.NextIndex; i < ctx.OrderedPrebuildIds.Count; i++)
                {
                    int pbId = ctx.OrderedPrebuildIds[i];
                    if (pbId > 0 && pbId < ctx.Factory.prebuildPool.Length && ctx.Factory.prebuildPool[pbId].id == pbId)
                    {
                        ReleaseConsumedPrebuild(ctx.Planet, ctx.Factory, pbId);
                    }
                }

                if (rollbackEntities)
                {
                    for (int i = ctx.StampedEntityIds.Count - 1; i >= 0; i--)
                    {
                        int entityId = ctx.StampedEntityIds[i];
                        if (entityId > 0 && entityId < ctx.Factory.entityPool.Length && ctx.Factory.entityPool[entityId].id == entityId)
                        {
                            ctx.Factory.RemoveEntityWithComponents(entityId, returnItems: false);
                        }
                    }

                    ctx.StampedEntityIds.Clear();
                }
            }
            finally
            {
                if (ctx.CreatedTempAux && ctx.Planet != null && !ctx.Planet.loaded && ctx.Planet.aux != null)
                {
                    ctx.Planet.aux.Free();
                    ctx.Planet.aux = null;
                }

                ctx.Blueprint?.Free();
                ctx.Blueprint = null;
            }
        }
    }
}
