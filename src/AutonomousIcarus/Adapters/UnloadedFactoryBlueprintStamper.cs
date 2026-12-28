using System;
using System.Collections.Generic;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Core.Services;
using UnityEngine;

namespace AutonomousIcarus.Adapters
{
    /// <summary>
    /// Milestone 1E: Time-sliced, main-thread, unloaded PlanetFactory stamping engine grounded in verified
    /// DSP 0.10.35.29659 RefreshBuildPreview / AddEntityDataWithComponents / CreateEntityLogicComponents /
    /// ApplyPrebuildParametersToEntity internals.
    ///
    /// Strategy (confirmed against local ILSpy snippets):
    /// - Never calls BuildFinally directly (touches player.controller.actionBuild on localPlanet).
    /// - Places buildings at the anchor's actual local ground elevation (via PlatformTerrainReformAdapter.GetLocalBaseElevation)
    ///   so highland/snowy planets never get deep trenches carved below surrounding snow.
    /// - Allocates data-only PrebuildData entries (AddPrebuildData) + wires full connection graph (WriteObjectConn)
    ///   using both BuildPreview links and BlueprintBuilding.outputObj/inputObj fallbacks.
    /// - Converts prebuilds to live entities in dependency-ordered chunks per frame via AddEntityDataWithComponents.
    /// - Suppresses EntityAutoReplenishIfNeeded via IsStampingHeadless (Phase 1 Rule #7).
    /// </summary>
    public sealed class UnloadedFactoryBlueprintStamper : IBlueprintStamper
    {
        public static bool IsStampingHeadless { get; private set; }

        private readonly Action<string> _logInfo;

        public UnloadedFactoryBlueprintStamper(Action<string> logInfo = null)
        {
            _logInfo = logInfo ?? (_ => { });
        }

        private sealed class StampingContext
        {
            public Guid OrderId;
            public PlanetData Planet;
            public PlanetFactory Factory;
            public BlueprintData Blueprint;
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
                out string bpString))
            {
                throw new InvalidOperationException("Immutable blueprint snapshot failed SHA-256 integrity verification.");
            }

            if (!UnloadedPlanetHelper.TryGetOrCreateTargetFactory(
                order.TargetPlanetId,
                out PlanetData planet,
                out PlanetFactory factory,
                out string factoryErr))
            {
                throw new InvalidOperationException(factoryErr);
            }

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

                // Resolve anchor's actual local ground elevation so buildings match flattened snow/terrain elevation.
                ReservedFootprint fp = order.ReservedFootprint;
                Vector3 rawAnchor = new Vector3(fp.AnchorX, fp.AnchorY, fp.AnchorZ);
                Vector3 anchorDir = rawAnchor.sqrMagnitude > 1f ? rawAnchor.normalized : Vector3.right;
                PlanetRawData rawData = UnloadedPlanetHelper.CheckoutRawData(planet, out tempCopy);
                float baseElevation = PlatformTerrainReformAdapter.GetLocalBaseElevation(planet, rawData, anchorDir);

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

                    ctx.StampedEntityIds.Add(entityId);
                    ReleaseConsumedPrebuild(ctx.Planet, ctx.Factory, prebuildId);
                    GameMain.history?.MarkItemBuilt(pb.protoId, 1);

                    stampedThisStep++;
                    session.StampedCount++;
                }

                bool completed = ctx.NextIndex >= ctx.OrderedPrebuildIds.Count;
                if (completed)
                {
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
                // Snap yaw to 90-degree increments expected by BlueprintUtils.RefreshBuildPreview.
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

                // Shift projected building elevations from sea level (realRadius + 0.2f) to actual local ground elevation.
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

        /// <summary>
        /// Projects a Mk.I mining blueprint in ONE coherent shared frame anchored at the primary Mining Machine (Mk.I),
        /// accumulating BlueprintArea offsets when a blueprint spans multiple tropic areas and placing every building
        /// at the anchor's actual local ground elevation (baseElevation + localOffset_z * 1.3333333f).
        /// </summary>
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
            if (len == 0)
            {
                return Array.Empty<Vector2>();
            }

            var origins = new Vector2[len];
            var resolved = new bool[len];
            int primary = Mathf.Clamp(bp.primaryAreaIdx, 0, len - 1);
            origins[primary] = Vector2.zero;
            resolved[primary] = true;

            // Iteratively resolve child areas relative to their parent area in grid units.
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

                // Dependency ordering: buildings/splitters/miners/power -> belts -> inserters
                if (preview.desc.isInserter)
                {
                    inserters.Add(prebuildId);
                }
                else if (preview.desc.isBelt)
                {
                    belts.Add(prebuildId);
                }
                else
                {
                    primaryBuildings.Add(prebuildId);
                }
            }

            // Wire full object connection graph between negative prebuild IDs BEFORE converting any prebuild to an entity.
            // Checks BuildPreview links first, falling back to BlueprintBuilding.outputObj/inputObj and temp*ObjIdx.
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
            if (previewTarget != null && previewToIndex.TryGetValue(previewTarget, out targetIdx))
            {
                return true;
            }

            if (bpTarget != null && bpBuildingToIndex.TryGetValue(bpTarget, out targetIdx))
            {
                return true;
            }

            if (tempTargetObjIdx >= 0 && bpIndexToArrayIdx.TryGetValue(tempTargetObjIdx, out targetIdx))
            {
                return true;
            }

            targetIdx = -1;
            return false;
        }

        private static void PopulatePrebuildParameters(
            RemoteBuildOrder order,
            PlanetFactory factory,
            BuildPreview preview,
            ref PrebuildData pb)
        {
            // Mining Machine (Mk.I): bind all in-range veins of the selected ore type into prebuild.parameters[]
            // so CreateEntityLogicComponents automatically populates MinerComponent.veins[] and entitySignPool!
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

            // Inserters: CreateEntityLogicComponents asserts paramCount > 0 and reads parameters[0] as length (1..4).
            if (preview.desc.isInserter)
            {
                int len = (preview.parameters != null && preview.paramCount > 0) ? preview.parameters[0] : 1;
                if (len < 1) len = 1;
                if (len > 4) len = 4;
                pb.InitParametersArray(1);
                pb.parameters[0] = len;
                return;
            }

            // All other buildings (Assemblers, Smelters, ILS/PLS, Splitters, Belts, Storage, Tanks, Labs, etc.):
            // Preserve exact blueprint parameter array for BuildingParameters.ApplyPrebuildParametersToEntity.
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
            if (vg.isNull)
            {
                return 0f;
            }

            return Vector3.Distance(anchorPos, vg.pos);
        }

        private static void ReleaseConsumedPrebuild(PlanetData planet, PlanetFactory factory, int prebuildId)
        {
            if (planet.factoryLoaded)
            {
                factory.RemovePrebuildWithComponents(prebuildId);
                return;
            }

            // Data-only cleanup on unloaded planets (never touches factoryModel or PlanetPhysics).
            factory.ClearObjectConn(-prebuildId);
            factory.prebuildPool[prebuildId].SetNull();
            if (factory.prebuildRecycle != null && factory.prebuildRecycleCursor < factory.prebuildRecycle.Length)
            {
                factory.prebuildRecycle[factory.prebuildRecycleCursor++] = prebuildId;
            }
        }

        private static void CleanupContext(StampingContext ctx, bool rollbackEntities)
        {
            if (ctx == null || ctx.Disposed)
            {
                return;
            }

            ctx.Disposed = true;
            try
            {
                // Release any unconverted prebuilds left in the queue.
                for (int i = ctx.NextIndex; i < ctx.OrderedPrebuildIds.Count; i++)
                {
                    int pbId = ctx.OrderedPrebuildIds[i];
                    if (pbId > 0 && pbId < ctx.Factory.prebuildPool.Length && ctx.Factory.prebuildPool[pbId].id == pbId)
                    {
                        ReleaseConsumedPrebuild(ctx.Planet, ctx.Factory, pbId);
                    }
                }

                // On failure/cancel rollback, remove already-stamped entities cleanly in reverse order without spawning items.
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
