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
    /// - Allocates data-only PrebuildData entries (AddPrebuildData) + wires full connection graph (WriteObjectConn).
    /// - Converts prebuilds to live entities in dependency-ordered chunks per frame via AddEntityDataWithComponents
    ///   (which natively remaps connections, initializes Power/Cargo/Miner/Station/Inserter components, restores
    ///   all BuildingParameters, and guards display/GPU creation behind planet.factoryLoaded).
    /// - Suppresses EntityAutoReplenishIfNeeded via IsStampingHeadless (Phase 1 Rule #7).
    /// </summary>
    public sealed class UnloadedFactoryBlueprintStamper : IBlueprintStamper
    {
        public static bool IsStampingHeadless { get; private set; }

        private sealed class StampingContext
        {
            public PlanetData Planet;
            public PlanetFactory Factory;
            public BlueprintData Blueprint;
            public bool CreatedTempAux;
            public List<int> OrderedPrebuildIds = new List<int>();
            public int NextIndex;
            public List<int> StampedEntityIds = new List<int>();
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
                Planet = planet,
                Factory = factory,
                Blueprint = bp
            };

            try
            {
                // RefreshBuildPreview dereferences planet.aux.activeGrid; ensure a pure-data PlanetAuxData exists while unloaded.
                if (planet.aux == null)
                {
                    planet.aux = new PlanetAuxData(planet);
                    ctx.CreatedTempAux = true;
                }

                BuildPreview[] previews = ProjectBlueprintPreviews(order, planet, bp);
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

        private static BuildPreview[] ProjectBlueprintPreviews(RemoteBuildOrder order, PlanetData planet, BlueprintData bp)
        {
            int count = bp.buildings.Length;
            BuildPreview[] previews = new BuildPreview[count];
            for (int i = 0; i < count; i++)
            {
                previews[i] = new BuildPreview();
            }

            BlueprintUtils.InitBuildPreviewByBPData(bp, ref previews, 1);

            ReservedFootprint fp = order.ReservedFootprint;
            float surfaceRadius = planet.realRadius + 0.2f;
            Vector3 anchorPos = new Vector3(fp.AnchorX, fp.AnchorY, fp.AnchorZ);
            anchorPos = anchorPos.sqrMagnitude > 1f
                ? anchorPos.normalized * surfaceRadius
                : Vector3.right * surfaceRadius;

            int segment = Math.Max(4, planet.segment);

            if (order.Kind == OrderKind.Mk1Mining)
            {
                ProjectMk1MiningRigidFrame(bp, previews, planet, anchorPos, fp.AnchorYawDeg, segment);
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
            }

            return previews;
        }

        /// <summary>
        /// Projects a Mk.I mining blueprint rigidly around the primary Mining Machine (Mk.I) so it lands
        /// on the exact free-angle Pose solved by Mk1VeinPlacementSolver while keeping attached belts/power aligned.
        /// </summary>
        private static void ProjectMk1MiningRigidFrame(
            BlueprintData bp,
            BuildPreview[] previews,
            PlanetData planet,
            Vector3 anchorPos,
            float targetMinerYawDeg,
            int segment)
        {
            float refX = 0f;
            float refY = 0f;
            float refYaw = 0f;
            for (int i = 0; i < bp.buildings.Length; i++)
            {
                BlueprintBuilding b = bp.buildings[i];
                if (b != null && b.index >= 0 && b.itemId == ItemProto.kVeinMinerId)
                {
                    refX = b.localOffset_x;
                    refY = b.localOffset_y;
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

                float dx1 = (b.localOffset_x - refX) * gridMeters;
                float dy1 = (b.localOffset_y - refY) * gridMeters;
                Vector3 dir1 = (anchorPos + right * dx1 + forward * dy1).normalized;

                float dx2 = (b.localOffset_x2 - refX) * gridMeters;
                float dy2 = (b.localOffset_y2 - refY) * gridMeters;
                Vector3 dir2 = (anchorPos + right * dx2 + forward * dy2).normalized;

                preview.lpos = dir1 * (b.localOffset_z * 1.3333333f + 0.2f + planet.realRadius);
                preview.lpos2 = dir2 * (b.localOffset_z2 * 1.3333333f + 0.2f + planet.realRadius);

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
            for (int i = 0; i < count; i++)
            {
                int pbId = prebuildIds[i];
                if (pbId <= 0) continue;

                BuildPreview preview = previews[i];
                if (preview.output != null && previewToIndex.TryGetValue(preview.output, out int outIdx))
                {
                    int outPbId = prebuildIds[outIdx];
                    if (outPbId > 0)
                    {
                        factory.WriteObjectConn(-pbId, preview.outputFromSlot, isOutput: true, -outPbId, preview.outputToSlot);
                    }
                }

                if (preview.input != null && previewToIndex.TryGetValue(preview.input, out int inIdx))
                {
                    int inPbId = prebuildIds[inIdx];
                    if (inPbId > 0)
                    {
                        factory.WriteObjectConn(-pbId, preview.inputToSlot, isOutput: false, -inPbId, preview.inputFromSlot);
                    }
                }
            }

            ctx.OrderedPrebuildIds.AddRange(primaryBuildings);
            ctx.OrderedPrebuildIds.AddRange(belts);
            ctx.OrderedPrebuildIds.AddRange(inserters);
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
