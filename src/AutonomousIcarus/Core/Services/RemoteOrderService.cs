using System;
using System.Collections.Generic;
using System.Linq;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;

namespace AutonomousIcarus.Core.Services
{
    public sealed class RemoteOrderServiceOptions
    {
        public Func<bool> BypassMassConstructionCap { get; set; } = () => true;
        public Func<int> FixedTransitTicks { get; set; } = () => 1800;
        public Func<int> BuildingsPerFrame { get; set; } = () => 16;
        public Func<int> MaxBlueprintBuildings { get; set; } = () => 2000;
        public Func<int> QueueEvalIntervalTicks { get; set; } = () => 30;
    }

    public sealed class RemoteOrderService : IRemoteOrderService
    {
        public const int FoundationItemId = 1131;
        public const int OilVeinTypeId = 7;

        private readonly IGameClockAdapter _clock;
        private readonly IPlanetDataAdapter _planets;
        private readonly IBlueprintRepository _blueprints;
        private readonly IMaterialSourceAdapter _materials;
        private readonly IVeinPlacementSolver _veinSolver;
        private readonly IAnchorAllocator _anchorAllocator;
        private readonly ITerrainReformAdapter _terrainReform;
        private readonly IBlueprintStamper _stamper;
        private readonly IDeterministicOutpostPlanner _outpostPlanner;
        private readonly RemoteOrderServiceOptions _options;
        private readonly Action<string> _logInfo;
        private readonly Action<string> _logWarn;

        private readonly List<RemoteBuildOrder> _orders = new List<RemoteBuildOrder>();
        private readonly List<EscrowEntry> _escrow = new List<EscrowEntry>();
        private readonly List<ReservedFootprint> _activeFootprints = new List<ReservedFootprint>();
        private readonly Dictionary<Guid, StampSession> _activeStampSessions = new Dictionary<Guid, StampSession>();

        private long _lastQueueEvalTick = -1;

        public int SelectedSourceHubPlanetId { get; set; }
        public IReadOnlyList<RemoteBuildOrder> Orders => _orders;
        public IReadOnlyList<EscrowEntry> EscrowBuffer => _escrow;
        public IReadOnlyList<ReservedFootprint> ActiveFootprints => _activeFootprints;

        public RemoteOrderService(
            IGameClockAdapter clock,
            IPlanetDataAdapter planets,
            IBlueprintRepository blueprints,
            IMaterialSourceAdapter materials,
            IVeinPlacementSolver veinSolver,
            IAnchorAllocator anchorAllocator,
            ITerrainReformAdapter terrainReform,
            IBlueprintStamper stamper,
            RemoteOrderServiceOptions options = null,
            Action<string> logInfo = null,
            Action<string> logWarn = null,
            IDeterministicOutpostPlanner outpostPlanner = null)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _planets = planets ?? throw new ArgumentNullException(nameof(planets));
            _blueprints = blueprints ?? throw new ArgumentNullException(nameof(blueprints));
            _materials = materials ?? throw new ArgumentNullException(nameof(materials));
            _veinSolver = veinSolver ?? throw new ArgumentNullException(nameof(veinSolver));
            _anchorAllocator = anchorAllocator ?? throw new ArgumentNullException(nameof(anchorAllocator));
            _terrainReform = terrainReform ?? throw new ArgumentNullException(nameof(terrainReform));
            _stamper = stamper ?? throw new ArgumentNullException(nameof(stamper));
            _outpostPlanner = outpostPlanner;
            _options = options ?? new RemoteOrderServiceOptions();
            _logInfo = logInfo ?? (_ => { });
            _logWarn = logWarn ?? (_ => { });
        }

        public OrderActionResult EnqueueOrder(EnqueueOrderRequest request)
        {
            if (request == null)
            {
                return Fail("Request cannot be null.");
            }

            if (!_planets.PlanetExists(request.SourceHubPlanetId))
            {
                return Fail("Selected Source Hub planet does not exist.");
            }

            if (_planets.IsGasGiant(request.SourceHubPlanetId))
            {
                return Fail("Gas Giants cannot be selected as a Source Hub planet.");
            }

            if (!_materials.IsValidSourceHub(request.SourceHubPlanetId, out string hubError))
            {
                return Fail(hubError);
            }

            if (!_planets.PlanetExists(request.TargetPlanetId))
            {
                return Fail("Selected Target planet does not exist.");
            }

            if (_planets.IsGasGiant(request.TargetPlanetId))
            {
                return Fail("Gas Giants are rejected as build targets in Phase 1.");
            }

            if (request.Kind == OrderKind.Mk1Mining || request.Kind == OrderKind.DeterministicMiningOutpost)
            {
                if (request.SelectedVeinType <= 0 || request.SelectedVeinType == OilVeinTypeId)
                {
                    return Fail("Select a valid solid ore type (Oil is not supported by Mining Machine Mk.I).");
                }
            }

            TemplateSnapshot snapshot;
            ReservedFootprint preplannedFootprint = null;

            if (request.Kind == OrderKind.DeterministicMiningOutpost)
            {
                if (_outpostPlanner == null)
                {
                    return Fail("Deterministic Mining Outpost planner is not configured.");
                }

                OutpostPlanResult planRes = _outpostPlanner.TryPlanMiningOutpost(
                    request.TargetPlanetId,
                    request.SelectedVeinType,
                    request.SelectedBeltItemId,
                    _activeFootprints);

                if (!planRes.Succeeded || planRes.Snapshot == null || planRes.Footprint == null)
                {
                    return Fail($"Outpost planning failed: {planRes.ErrorMessage}");
                }

                snapshot = planRes.Snapshot;
                preplannedFootprint = planRes.Footprint;
            }
            else
            {
                if (!_blueprints.TryCaptureSnapshot(request.TemplateRelativePath, out snapshot, out string snapErr))
                {
                    return Fail($"Blueprint snapshot failed: {snapErr}");
                }
            }

            if (snapshot.BuildingCount <= 0)
            {
                return Fail("Blueprint contains zero buildings.");
            }

            int softCeiling = Math.Max(1, _options.MaxBlueprintBuildings());
            if (snapshot.BuildingCount > softCeiling)
            {
                return Fail($"Blueprint has {snapshot.BuildingCount} buildings, exceeding Phase 1 limit ({softCeiling}).");
            }

            if (!_options.BypassMassConstructionCap())
            {
                int vanillaLimit = _clock.VanillaBlueprintLimit;
                if (vanillaLimit > 0 && snapshot.BuildingCount > vanillaLimit)
                {
                    return Fail($"Blueprint has {snapshot.BuildingCount} buildings, exceeding vanilla Mass Construction cap ({vanillaLimit}).");
                }
            }

            if (request.Kind == OrderKind.Mk1Mining && !snapshot.ContainsMk1Miner)
            {
                return Fail("Selected blueprint does not contain a Mining Machine (Mk.I) (item ID 2301).");
            }

            var order = new RemoteBuildOrder
            {
                OrderId = Guid.NewGuid(),
                CreatedTick = _clock.CurrentGameTick,
                Status = OrderStatus.Queued,
                Kind = request.Kind,
                SourceHubPlanetId = request.SourceHubPlanetId,
                TargetPlanetId = request.TargetPlanetId,
                SelectedVeinType = (request.Kind == OrderKind.Mk1Mining || request.Kind == OrderKind.DeterministicMiningOutpost)
                    ? request.SelectedVeinType
                    : 0,
                Snapshot = snapshot,
                ReservedFootprint = preplannedFootprint
            };

            _orders.Add(order);
            _logInfo($"Queued order {order.OrderId.ToString().Substring(0, 8)} ({order.Kind}) '{snapshot.RelativePath}' -> planet {order.TargetPlanetId}.");
            return new OrderActionResult
            {
                Succeeded = true,
                Message = $"Queued '{snapshot.DisplayName}'.",
                Order = order
            };
        }

        public OrderActionResult CancelOrder(Guid orderId)
        {
            RemoteBuildOrder order = _orders.FirstOrDefault(o => o.OrderId == orderId);
            if (order == null)
            {
                return Fail("Order not found.");
            }

            if (order.Status == OrderStatus.Completed || order.Status == OrderStatus.Failed || order.Status == OrderStatus.Cancelled)
            {
                return Fail($"Order is already {order.Status}.");
            }

            if (order.Status == OrderStatus.Queued)
            {
                order.Status = OrderStatus.Cancelled;
                order.FailureReason = "Cancelled by player before dispatch.";
                return new OrderActionResult { Succeeded = true, Message = "Queued order cancelled.", Order = order };
            }

            if (order.Status == OrderStatus.Stamping)
            {
                if (_activeStampSessions.TryGetValue(order.OrderId, out StampSession session))
                {
                    _stamper.RollbackStamp(session);
                    _activeStampSessions.Remove(order.OrderId);
                }
            }

            // Refund deducted materials back to hub ILS with automatic overflow into Escrow buffer.
            RefundOrderMaterials(order);
            ReleaseFootprint(order.OrderId);
            order.ReservedFootprint = null;
            order.Status = OrderStatus.Cancelled;
            order.FailureReason = "Cancelled by player; materials refunded.";

            return new OrderActionResult
            {
                Succeeded = true,
                Message = "Order cancelled and materials refunded (overflow placed in Escrow).",
                Order = order
            };
        }

        public ClaimResult ClaimEscrow(int itemId, int requestedCount, bool toPlayerInventory)
        {
            if (requestedCount <= 0)
            {
                return new ClaimResult { Succeeded = false, Message = "Claim count must be positive." };
            }

            EscrowEntry entry = _escrow.FirstOrDefault(e => e.ItemId == itemId && e.Count > 0);
            if (entry == null)
            {
                return new ClaimResult { Succeeded = false, Message = "Item not available in Escrow buffer." };
            }

            int toClaim = Math.Min(requestedCount, entry.Count);
            int transferred = 0;

            if (toPlayerInventory)
            {
                transferred = _materials.TryGiveToPlayerInventory(itemId, toClaim);
            }
            else if (SelectedSourceHubPlanetId > 0 && !_planets.IsGasGiant(SelectedSourceHubPlanetId))
            {
                RefundResult refund = _materials.RefundToHub(
                    SelectedSourceHubPlanetId,
                    new[] { new MaterialRequirement(itemId, toClaim) });
                transferred = refund.ReturnedToHub.Where(r => r.ItemId == itemId).Sum(r => r.Count);
            }
            else
            {
                return new ClaimResult
                {
                    Succeeded = false,
                    RemainingCount = entry.Count,
                    Message = "Select a valid Source Hub planet first, or claim to Icarus inventory."
                };
            }

            entry.Count -= transferred;
            entry.LastUpdatedTick = _clock.CurrentGameTick;
            int remaining = entry.Count;
            if (entry.Count <= 0)
            {
                _escrow.Remove(entry);
            }

            return new ClaimResult
            {
                Succeeded = transferred > 0,
                ClaimedCount = transferred,
                RemainingCount = Math.Max(0, remaining),
                Message = transferred > 0
                    ? $"Claimed {transferred}x {_clock.GetItemDisplayName(itemId)}."
                    : "Destination is full or has no matching ILS slot."
            };
        }

        public void Tick(long currentGameTick)
        {
            // 1. Advance active Stamping orders (time-sliced chunked execution on main thread).
            int chunkBudget = Clamp(_options.BuildingsPerFrame(), 4, 64);
            for (int i = 0; i < _orders.Count; i++)
            {
                RemoteBuildOrder order = _orders[i];
                if (order.Status == OrderStatus.Stamping)
                {
                    StepStampingOrder(order, chunkBudget);
                }
            }

            // 2. Advance InTransit countdowns strictly by GameMain.gameTick.
            for (int i = 0; i < _orders.Count; i++)
            {
                RemoteBuildOrder order = _orders[i];
                if (order.Status == OrderStatus.InTransit && currentGameTick >= order.ArrivalTick)
                {
                    BeginStampingOrder(order);
                }
            }

            // 3. Periodically evaluate Queued orders for 100% materials + sand + placement.
            int evalInterval = Math.Max(1, _options.QueueEvalIntervalTicks());
            if (_lastQueueEvalTick < 0 || currentGameTick - _lastQueueEvalTick >= evalInterval || currentGameTick < _lastQueueEvalTick)
            {
                _lastQueueEvalTick = currentGameTick;
                EvaluateQueuedOrders(currentGameTick);
            }
        }

        public void FlushActiveStampsForSave()
        {
            for (int i = 0; i < _orders.Count; i++)
            {
                RemoteBuildOrder order = _orders[i];
                if (order.Status != OrderStatus.Stamping)
                {
                    continue;
                }

                _logInfo($"Flushing active Stamping order {order.OrderId.ToString().Substring(0, 8)} synchronously before save.");
                int safetyGuard = Math.Max(100, order.Snapshot.BuildingCount + 16);
                while (order.Status == OrderStatus.Stamping && safetyGuard-- > 0)
                {
                    StepStampingOrder(order, Math.Max(64, order.Snapshot.BuildingCount));
                }

                if (order.Status == OrderStatus.Stamping)
                {
                    FailAndRollbackStampingOrder(order, "Stamping flush exceeded safety iteration cap before save.");
                }
            }
        }

        public SavePayload ExportState()
        {
            return new SavePayload
            {
                SchemaVersion = SavePayload.CurrentSchemaVersion,
                SelectedSourceHubPlanetId = SelectedSourceHubPlanetId,
                Orders = _orders.Select(CloneOrder).ToList(),
                EscrowBuffer = _escrow.Select(e => new EscrowEntry
                {
                    ItemId = e.ItemId,
                    Count = e.Count,
                    LastUpdatedTick = e.LastUpdatedTick
                }).ToList(),
                ActiveFootprints = _activeFootprints.Select(CloneFootprint).ToList()
            };
        }

        public void ImportState(SavePayload payload)
        {
            ResetState();
            if (payload == null)
            {
                return;
            }

            SelectedSourceHubPlanetId = payload.SelectedSourceHubPlanetId;
            if (payload.Orders != null)
            {
                foreach (RemoteBuildOrder o in payload.Orders)
                {
                    // Defensive recovery: if a legacy/crash save ever had Stamping without session, revert cleanly to InTransit at ArrivalTick.
                    if (o.Status == OrderStatus.Stamping)
                    {
                        o.Status = OrderStatus.InTransit;
                    }

                    _orders.Add(CloneOrder(o));
                }
            }

            if (payload.EscrowBuffer != null)
            {
                foreach (EscrowEntry e in payload.EscrowBuffer)
                {
                    if (e.Count > 0)
                    {
                        _escrow.Add(new EscrowEntry
                        {
                            ItemId = e.ItemId,
                            Count = e.Count,
                            LastUpdatedTick = e.LastUpdatedTick
                        });
                    }
                }
            }

            if (payload.ActiveFootprints != null)
            {
                foreach (ReservedFootprint fp in payload.ActiveFootprints)
                {
                    _activeFootprints.Add(CloneFootprint(fp));
                }
            }
        }

        public void ResetState()
        {
            _activeStampSessions.Clear();
            _orders.Clear();
            _escrow.Clear();
            _activeFootprints.Clear();
            SelectedSourceHubPlanetId = 0;
            _lastQueueEvalTick = -1;
        }

        private void EvaluateQueuedOrders(long currentGameTick)
        {
            for (int i = 0; i < _orders.Count; i++)
            {
                RemoteBuildOrder order = _orders[i];
                if (order.Status != OrderStatus.Queued)
                {
                    continue;
                }

                // Re-validate planets (guard against corrupted/deleted planets).
                if (!_planets.PlanetExists(order.TargetPlanetId) || _planets.IsGasGiant(order.TargetPlanetId))
                {
                    order.Status = OrderStatus.Failed;
                    order.FailureReason = "Target planet is invalid or is a Gas Giant.";
                    continue;
                }

                if (!_planets.PlanetExists(order.SourceHubPlanetId) || _planets.IsGasGiant(order.SourceHubPlanetId))
                {
                    order.FailureReason = "Source Hub planet is invalid or is a Gas Giant.";
                    continue;
                }

                if (!_materials.IsValidSourceHub(order.SourceHubPlanetId, out string hubErr))
                {
                    order.FailureReason = $"Waiting on hub: {hubErr}";
                    continue;
                }

                // Step 1: Resolve placement anchor / unmined Mk.I veinGroup (or validate pre-planned Deterministic Outpost).
                PlacementResult placement;
                if (order.Kind == OrderKind.DeterministicMiningOutpost)
                {
                    bool veinConflict = order.ReservedFootprint != null &&
                        _activeFootprints.Any(fp =>
                            fp.OrderId != order.OrderId &&
                            fp.TargetPlanetId == order.TargetPlanetId &&
                            fp.TargetVeinGroupIndex >= 0 &&
                            fp.TargetVeinGroupIndex == order.ReservedFootprint.TargetVeinGroupIndex);

                    if (order.ReservedFootprint != null && !veinConflict)
                    {
                        placement = new PlacementResult { Succeeded = true, Footprint = order.ReservedFootprint };
                    }
                    else if (_outpostPlanner != null)
                    {
                        int beltId = order.Snapshot?.BuildingRequirements?
                            .Select(r => r.ItemId)
                            .FirstOrDefault(id => id == 2001 || id == 2002 || id == 2003) ?? 2001;
                        if (beltId == 0) beltId = 2001;

                        OutpostPlanResult replanned = _outpostPlanner.TryPlanMiningOutpost(
                            order.TargetPlanetId,
                            order.SelectedVeinType,
                            beltId,
                            _activeFootprints);

                        if (replanned.Succeeded && replanned.Snapshot != null && replanned.Footprint != null)
                        {
                            order.Snapshot = replanned.Snapshot;
                            placement = new PlacementResult { Succeeded = true, Footprint = replanned.Footprint };
                        }
                        else
                        {
                            placement = new PlacementResult { Succeeded = false, ErrorMessage = replanned.ErrorMessage };
                        }
                    }
                    else
                    {
                        placement = new PlacementResult { Succeeded = false, ErrorMessage = "Outpost planner missing." };
                    }
                }
                else
                {
                    placement = order.Kind == OrderKind.Mk1Mining
                        ? _veinSolver.TryFindMk1MiningAnchor(order.TargetPlanetId, order.SelectedVeinType, order.Snapshot, _activeFootprints)
                        : _anchorAllocator.TryAllocateOpenGridAnchor(order.TargetPlanetId, order.Snapshot, _activeFootprints);
                }

                if (!placement.Succeeded || placement.Footprint == null)
                {
                    order.FailureReason = $"Waiting for placement: {placement.ErrorMessage}";
                    continue;
                }

                placement.Footprint.OrderId = order.OrderId;

                // Step 2: Estimate auto-foundations & net Soil Pile delta (exposed veins, reject on deficit).
                TerrainReformEstimate reformEst = _terrainReform.EstimateReform(order.TargetPlanetId, placement.Footprint, order.Snapshot);
                if (!reformEst.IsValid)
                {
                    order.FailureReason = $"Terrain check failed: {reformEst.ErrorMessage}";
                    continue;
                }

                long currentSand = _clock.PlayerSandCount;
                long projectedSand = currentSand - reformEst.NetSandDelta; // NetSandDelta = cost - gain
                if (projectedSand < 0)
                {
                    order.FailureReason = $"Insufficient Soil Pile (need {reformEst.NetSandDelta}, have {currentSand}).";
                    continue;
                }

                // Step 3: Aggregate 100% required items (buildings + Foundations) and check hub ILS availability.
                List<MaterialRequirement> totalReqs = BuildCombinedRequirements(order.Snapshot.BuildingRequirements, reformEst.RequiredFoundations);
                IReadOnlyDictionary<int, int> available = _materials.GetAvailableIlsItems(order.SourceHubPlanetId);

                if (!HasAllRequirements(available, totalReqs, out string missingSummary))
                {
                    order.FailureReason = $"Waiting for ILS stock: {missingSummary}";
                    continue;
                }

                // Step 4: Deduct 100% atomically on main thread from Source Hub ILS.
                DeductionResult deduction = _materials.TryDeductAtomically(order.SourceHubPlanetId, totalReqs);
                if (!deduction.Succeeded)
                {
                    order.FailureReason = $"Waiting for ILS atomic deduction: {deduction.ErrorMessage}";
                    continue;
                }

                // Step 5: Adjust Soil Pile (never negative). If this fails, roll back materials cleanly.
                if (reformEst.NetSandDelta != 0 && !_clock.TryAdjustPlayerSandCount(reformEst.NetSandDelta, out string sandErr))
                {
                    order.DeductedItems = deduction.DeductedItems;
                    RefundOrderMaterials(order);
                    order.FailureReason = $"Soil Pile adjustment failed: {sandErr}";
                    continue;
                }

                // Dispatch succeeded! Reserve footprint and start GameMain.gameTick transit countdown.
                order.DeductedItems = deduction.DeductedItems;
                order.DeductedNetSandDelta = reformEst.NetSandDelta;
                order.ReservedFootprint = placement.Footprint;
                _activeFootprints.Add(placement.Footprint);

                order.DispatchTick = currentGameTick;
                order.ArrivalTick = currentGameTick + Math.Max(1, _options.FixedTransitTicks());
                order.Status = OrderStatus.InTransit;
                order.FailureReason = string.Empty;

                _logInfo($"Dispatched order {order.OrderId.ToString().Substring(0, 8)} (arrives tick {order.ArrivalTick}).");
            }
        }

        private void BeginStampingOrder(RemoteBuildOrder order)
        {
            try
            {
                // Apply terrain reform (exposed veins) before stamping entities.
                if (order.ReservedFootprint != null &&
                    !_terrainReform.TryApplyReform(order.TargetPlanetId, order.ReservedFootprint, order.Snapshot, order.DeductedNetSandDelta, out string reformErr))
                {
                    FailAndRefundBeforeStamp(order, $"Terrain reform failed: {reformErr}");
                    return;
                }

                StampSession session = _stamper.BeginStamp(order);
                if (session == null)
                {
                    FailAndRefundBeforeStamp(order, "Stamper returned null session.");
                    return;
                }

                _activeStampSessions[order.OrderId] = session;
                order.Status = OrderStatus.Stamping;
                order.FailureReason = string.Empty;
            }
            catch (Exception ex)
            {
                _logWarn($"BeginStamp threw for order {order.OrderId}: {ex.Message}");
                FailAndRefundBeforeStamp(order, $"Stamping initialization failed: {ex.Message}");
            }
        }

        private void StepStampingOrder(RemoteBuildOrder order, int maxBuildingsThisFrame)
        {
            if (!_activeStampSessions.TryGetValue(order.OrderId, out StampSession session))
            {
                FailAndRefundBeforeStamp(order, "Missing active StampSession.");
                return;
            }

            try
            {
                StampStepResult step = _stamper.StepStamp(session, maxBuildingsThisFrame);
                if (!step.Succeeded)
                {
                    FailAndRollbackStampingOrder(order, step.ErrorMessage);
                    return;
                }

                if (step.Completed || session.IsComplete)
                {
                    _activeStampSessions.Remove(order.OrderId);
                    ReleaseFootprint(order.OrderId);
                    order.Status = OrderStatus.Completed;
                    order.FailureReason = string.Empty;
                    _logInfo($"Completed stamping order {order.OrderId.ToString().Substring(0, 8)} on planet {order.TargetPlanetId}.");
                }
            }
            catch (Exception ex)
            {
                _logWarn($"StepStamp threw for order {order.OrderId}: {ex.Message}");
                FailAndRollbackStampingOrder(order, $"Stamping exception: {ex.Message}");
            }
        }

        private void FailAndRefundBeforeStamp(RemoteBuildOrder order, string reason)
        {
            RefundOrderMaterials(order);
            ReleaseFootprint(order.OrderId);
            order.ReservedFootprint = null;
            order.Status = OrderStatus.Failed;
            order.FailureReason = reason;
        }

        private void FailAndRollbackStampingOrder(RemoteBuildOrder order, string reason)
        {
            if (_activeStampSessions.TryGetValue(order.OrderId, out StampSession session))
            {
                try
                {
                    _stamper.RollbackStamp(session);
                }
                catch (Exception ex)
                {
                    _logWarn($"RollbackStamp threw for order {order.OrderId}: {ex.Message}");
                }

                _activeStampSessions.Remove(order.OrderId);
            }

            RefundOrderMaterials(order);
            ReleaseFootprint(order.OrderId);
            order.ReservedFootprint = null;
            order.Status = OrderStatus.Failed;
            order.FailureReason = reason;
        }

        private void RefundOrderMaterials(RemoteBuildOrder order)
        {
            if (order.DeductedItems == null || order.DeductedItems.Count == 0)
            {
                return;
            }

            RefundResult refund = _materials.RefundToHub(order.SourceHubPlanetId, order.DeductedItems);
            if (refund != null && refund.OverflowToEscrow != null)
            {
                for (int i = 0; i < refund.OverflowToEscrow.Count; i++)
                {
                    MaterialRequirement ov = refund.OverflowToEscrow[i];
                    if (ov.Count > 0)
                    {
                        DepositToEscrow(ov.ItemId, ov.Count);
                    }
                }
            }

            // Reverse net Soil Pile delta if terrain was not permanently completed (best-effort; never goes negative).
            if (order.DeductedNetSandDelta != 0 && order.Status != OrderStatus.Completed)
            {
                _clock.TryAdjustPlayerSandCount(-order.DeductedNetSandDelta, out _);
                order.DeductedNetSandDelta = 0;
            }

            order.DeductedItems.Clear();
        }

        private void DepositToEscrow(int itemId, int count)
        {
            EscrowEntry existing = _escrow.FirstOrDefault(e => e.ItemId == itemId);
            if (existing != null)
            {
                existing.Count += count;
                existing.LastUpdatedTick = _clock.CurrentGameTick;
            }
            else
            {
                _escrow.Add(new EscrowEntry
                {
                    ItemId = itemId,
                    Count = count,
                    LastUpdatedTick = _clock.CurrentGameTick
                });
            }
        }

        private void ReleaseFootprint(Guid orderId)
        {
            _activeFootprints.RemoveAll(fp => fp.OrderId == orderId);
        }

        private static List<MaterialRequirement> BuildCombinedRequirements(List<MaterialRequirement> buildingReqs, int foundationCount)
        {
            var map = new Dictionary<int, int>();
            if (buildingReqs != null)
            {
                for (int i = 0; i < buildingReqs.Count; i++)
                {
                    MaterialRequirement req = buildingReqs[i];
                    if (req.Count <= 0) continue;
                    map[req.ItemId] = map.TryGetValue(req.ItemId, out int cur) ? cur + req.Count : req.Count;
                }
            }

            if (foundationCount > 0)
            {
                map[FoundationItemId] = map.TryGetValue(FoundationItemId, out int cur) ? cur + foundationCount : foundationCount;
            }

            return map.OrderBy(kv => kv.Key).Select(kv => new MaterialRequirement(kv.Key, kv.Value)).ToList();
        }

        private bool HasAllRequirements(IReadOnlyDictionary<int, int> available, List<MaterialRequirement> required, out string missingSummary)
        {
            var missing = new List<string>();
            for (int i = 0; i < required.Count; i++)
            {
                MaterialRequirement req = required[i];
                int have = available != null && available.TryGetValue(req.ItemId, out int c) ? c : 0;
                if (have < req.Count)
                {
                    missing.Add($"{_clock.GetItemDisplayName(req.ItemId)} ({have}/{req.Count})");
                }
            }

            if (missing.Count > 0)
            {
                missingSummary = string.Join(", ", missing.Take(4)) + (missing.Count > 4 ? $" (+{missing.Count - 4} more)" : string.Empty);
                return false;
            }

            missingSummary = string.Empty;
            return true;
        }

        private static OrderActionResult Fail(string message)
        {
            return new OrderActionResult { Succeeded = false, Message = message };
        }

        private static int Clamp(int val, int min, int max)
        {
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }

        private static RemoteBuildOrder CloneOrder(RemoteBuildOrder o)
        {
            return new RemoteBuildOrder
            {
                OrderId = o.OrderId,
                CreatedTick = o.CreatedTick,
                Status = o.Status,
                Kind = o.Kind,
                SourceHubPlanetId = o.SourceHubPlanetId,
                TargetPlanetId = o.TargetPlanetId,
                SelectedVeinType = o.SelectedVeinType,
                Snapshot = o.Snapshot == null ? null : new TemplateSnapshot
                {
                    RelativePath = o.Snapshot.RelativePath,
                    DisplayName = o.Snapshot.DisplayName,
                    Sha256Hex = o.Snapshot.Sha256Hex,
                    CompressedBase64Payload = o.Snapshot.CompressedBase64Payload?.ToArray() ?? Array.Empty<byte>(),
                    BuildingCount = o.Snapshot.BuildingCount,
                    AreaWidth = o.Snapshot.AreaWidth,
                    AreaHeight = o.Snapshot.AreaHeight,
                    ContainsMk1Miner = o.Snapshot.ContainsMk1Miner,
                    BuildingRequirements = o.Snapshot.BuildingRequirements?.Select(m => new MaterialRequirement(m.ItemId, m.Count)).ToList() ?? new List<MaterialRequirement>()
                },
                ReservedFootprint = o.ReservedFootprint == null ? null : CloneFootprint(o.ReservedFootprint),
                DeductedItems = o.DeductedItems?.Select(m => new MaterialRequirement(m.ItemId, m.Count)).ToList() ?? new List<MaterialRequirement>(),
                DeductedNetSandDelta = o.DeductedNetSandDelta,
                DispatchTick = o.DispatchTick,
                ArrivalTick = o.ArrivalTick,
                FailureReason = o.FailureReason ?? string.Empty
            };
        }

        private static ReservedFootprint CloneFootprint(ReservedFootprint fp)
        {
            return new ReservedFootprint
            {
                OrderId = fp.OrderId,
                TargetPlanetId = fp.TargetPlanetId,
                StartLongitudeRad = fp.StartLongitudeRad,
                StartLatitudeRad = fp.StartLatitudeRad,
                EndLongitudeRad = fp.EndLongitudeRad,
                EndLatitudeRad = fp.EndLatitudeRad,
                AnchorX = fp.AnchorX,
                AnchorY = fp.AnchorY,
                AnchorZ = fp.AnchorZ,
                AnchorYawDeg = fp.AnchorYawDeg,
                TargetVeinGroupIndex = fp.TargetVeinGroupIndex
            };
        }
    }
}
