using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Core.Serialization;
using AutonomousIcarus.Core.Services;
using Xunit;

namespace AutonomousIcarus.Tests
{
    public sealed class RemoteOrderServiceTests
    {
        private sealed class FakeClock : IGameClockAdapter
        {
            public long CurrentGameTick { get; set; } = 1000;
            public bool IsSimulationRunning { get; set; } = true;
            public long PlayerSandCount { get; set; } = 5000;
            public int VanillaBlueprintLimit { get; set; } = 60;

            public bool TryAdjustPlayerSandCount(long netSandDelta, out string error)
            {
                long next = PlayerSandCount - netSandDelta;
                if (next < 0)
                {
                    error = "Insufficient Soil Pile";
                    return false;
                }

                PlayerSandCount = next;
                error = string.Empty;
                return true;
            }

            public string GetItemDisplayName(int itemId) => $"Item #{itemId}";
        }

        private sealed class FakePlanets : IPlanetDataAdapter
        {
            public Dictionary<int, PlanetSummary> Planets { get; } = new Dictionary<int, PlanetSummary>
            {
                [101] = new PlanetSummary { PlanetId = 101, StarId = 1, DisplayName = "Starter", IsGasGiant = false, HasFactory = true, IlsStationCount = 2 },
                [102] = new PlanetSummary { PlanetId = 102, StarId = 1, DisplayName = "TargetRocky", IsGasGiant = false, HasFactory = false, IlsStationCount = 0 },
                [103] = new PlanetSummary { PlanetId = 103, StarId = 1, DisplayName = "GasGiant", IsGasGiant = true, HasFactory = false, IlsStationCount = 0 }
            };

            public IReadOnlyList<PlanetSummary> GetAllPlanets() => Planets.Values.ToList();
            public PlanetSummary GetPlanet(int planetId) => Planets.TryGetValue(planetId, out var p) ? p : null;
            public bool IsGasGiant(int planetId) => !Planets.TryGetValue(planetId, out var p) || p.IsGasGiant;
            public bool PlanetExists(int planetId) => Planets.ContainsKey(planetId);
        }

        private sealed class FakeBlueprints : IBlueprintRepository
        {
            public Dictionary<string, TemplateSnapshot> Snapshots { get; } = new Dictionary<string, TemplateSnapshot>();

            public string ResolveTemplatesDirectory() => "/fake/IcarusTemplates";
            public TemplateScanResult ScanTemplates() => new TemplateScanResult();

            public bool TryCaptureSnapshot(string relativePath, out TemplateSnapshot snapshot, out string error)
            {
                if (Snapshots.TryGetValue(relativePath, out snapshot))
                {
                    error = string.Empty;
                    return true;
                }

                snapshot = null;
                error = "Not found";
                return false;
            }
        }

        private sealed class FakeMaterials : IMaterialSourceAdapter
        {
            public Dictionary<int, int> HubStock { get; } = new Dictionary<int, int>();
            public int HubRefundCapacityPerItem { get; set; } = int.MaxValue;
            public bool SimulateDeductionFailure { get; set; }
            public int PlayerInventoryCapacity { get; set; } = 1000;
            public Dictionary<int, int> PlayerInventory { get; } = new Dictionary<int, int>();

            public bool IsValidSourceHub(int planetId, out string reason)
            {
                reason = string.Empty;
                return planetId == 101;
            }

            public IReadOnlyDictionary<int, int> GetAvailableIlsItems(int hubPlanetId)
                => new Dictionary<int, int>(HubStock);

            public DeductionResult TryDeductAtomically(int hubPlanetId, IReadOnlyList<MaterialRequirement> requirements)
            {
                if (SimulateDeductionFailure)
                {
                    return new DeductionResult { Succeeded = false, ErrorMessage = "Simulated short read rollback" };
                }

                foreach (var req in requirements)
                {
                    int have = HubStock.TryGetValue(req.ItemId, out int c) ? c : 0;
                    if (have < req.Count)
                    {
                        return new DeductionResult { Succeeded = false, ErrorMessage = "Insufficient" };
                    }
                }

                var deducted = new List<MaterialRequirement>();
                foreach (var req in requirements)
                {
                    HubStock[req.ItemId] -= req.Count;
                    deducted.Add(new MaterialRequirement(req.ItemId, req.Count));
                }

                return new DeductionResult { Succeeded = true, DeductedItems = deducted };
            }

            public RefundResult RefundToHub(int hubPlanetId, IReadOnlyList<MaterialRequirement> items)
            {
                var res = new RefundResult();
                foreach (var item in items)
                {
                    int canReturn = Math.Min(item.Count, HubRefundCapacityPerItem);
                    if (canReturn > 0)
                    {
                        HubStock[item.ItemId] = HubStock.TryGetValue(item.ItemId, out int cur) ? cur + canReturn : canReturn;
                        res.ReturnedToHub.Add(new MaterialRequirement(item.ItemId, canReturn));
                    }

                    int overflow = item.Count - canReturn;
                    if (overflow > 0)
                    {
                        res.OverflowToEscrow.Add(new MaterialRequirement(item.ItemId, overflow));
                    }
                }

                return res;
            }

            public int TryGiveToPlayerInventory(int itemId, int count)
            {
                int accepted = Math.Min(count, PlayerInventoryCapacity);
                if (accepted > 0)
                {
                    PlayerInventory[itemId] = PlayerInventory.TryGetValue(itemId, out int cur) ? cur + accepted : accepted;
                    PlayerInventoryCapacity -= accepted;
                }

                return accepted;
            }
        }

        private sealed class FakePlacementAndStamp : IVeinPlacementSolver, IAnchorAllocator, ITerrainReformAdapter, IBlueprintStamper
        {
            public int RequiredFoundations { get; set; } = 10;
            public long CostSand { get; set; } = 300;
            public long GetSand { get; set; } = 100;
            public bool FailOnSecondStep { get; set; }
            public int RollbackCalls { get; private set; }

            public PlacementResult TryFindMk1MiningAnchor(int targetPlanetId, int veinTypeId, TemplateSnapshot snapshot, IReadOnlyList<ReservedFootprint> activeFootprints)
                => new PlacementResult { Succeeded = true, Footprint = new ReservedFootprint { TargetPlanetId = targetPlanetId, TargetVeinGroupIndex = 2 } };

            public PlacementResult TryAllocateOpenGridAnchor(int targetPlanetId, TemplateSnapshot snapshot, IReadOnlyList<ReservedFootprint> activeFootprints)
                => new PlacementResult { Succeeded = true, Footprint = new ReservedFootprint { TargetPlanetId = targetPlanetId, TargetVeinGroupIndex = -1 } };

            public TerrainReformEstimate EstimateReform(int targetPlanetId, ReservedFootprint footprint, TemplateSnapshot snapshot)
                => new TerrainReformEstimate { IsValid = true, RequiredFoundations = RequiredFoundations, CostSandCount = CostSand, GetSandCount = GetSand };

            public bool TryApplyReform(int targetPlanetId, ReservedFootprint footprint, TemplateSnapshot snapshot, long expectedNetSandDelta, out string error)
            {
                error = string.Empty;
                return true;
            }

            public StampSession BeginStamp(RemoteBuildOrder order)
                => new StampSession { OrderId = order.OrderId, TargetPlanetId = order.TargetPlanetId, TotalBuildings = order.Snapshot.BuildingCount };

            public StampStepResult StepStamp(StampSession session, int maxBuildingsThisFrame)
            {
                if (FailOnSecondStep && session.StampedCount > 0)
                {
                    return new StampStepResult { Succeeded = false, ErrorMessage = "Simulated mid-stamp exception" };
                }

                int step = Math.Min(maxBuildingsThisFrame, session.TotalBuildings - session.StampedCount);
                session.StampedCount += step;
                bool done = session.StampedCount >= session.TotalBuildings;
                session.IsComplete = done;
                return new StampStepResult { Succeeded = true, Completed = done, BuildingsStampedThisStep = step };
            }

            public void RollbackStamp(StampSession session) => RollbackCalls++;
        }

        private static (RemoteOrderService Service, FakeClock Clock, FakeMaterials Materials, FakeBlueprints Blueprints, FakePlacementAndStamp Stamp) CreateHarness(
            bool bypassCap = true,
            int transitTicks = 1800,
            int chunkCap = 16)
        {
            var clock = new FakeClock();
            var planets = new FakePlanets();
            var bps = new FakeBlueprints();
            bps.Snapshots["smelter.txt"] = new TemplateSnapshot
            {
                RelativePath = "smelter.txt",
                DisplayName = "Wind Smelter",
                BuildingCount = 40,
                AreaWidth = 10,
                AreaHeight = 10,
                ContainsMk1Miner = false,
                BuildingRequirements = new List<MaterialRequirement>
                {
                    new MaterialRequirement(2203, 5), // Wind Turbine
                    new MaterialRequirement(2302, 4)  // Arc Smelter
                }
            };
            bps.Snapshots["mine_mk1.txt"] = new TemplateSnapshot
            {
                RelativePath = "mine_mk1.txt",
                DisplayName = "Iron Mk1",
                BuildingCount = 10,
                AreaWidth = 6,
                AreaHeight = 6,
                ContainsMk1Miner = true,
                BuildingRequirements = new List<MaterialRequirement>
                {
                    new MaterialRequirement(2301, 2) // Mining Machine Mk.I
                }
            };

            var mats = new FakeMaterials();
            var stamp = new FakePlacementAndStamp();
            var opts = new RemoteOrderServiceOptions
            {
                BypassMassConstructionCap = () => bypassCap,
                FixedTransitTicks = () => transitTicks,
                BuildingsPerFrame = () => chunkCap,
                MaxBlueprintBuildings = () => 2000,
                QueueEvalIntervalTicks = () => 1
            };

            var svc = new RemoteOrderService(clock, planets, bps, mats, stamp, stamp, stamp, stamp, opts);
            svc.SelectedSourceHubPlanetId = 101;
            return (svc, clock, mats, bps, stamp);
        }

        [Fact]
        public void EnqueueOrder_RejectsGasGiantTarget_AndOilForMk1Mining()
        {
            var (svc, _, _, _, _) = CreateHarness();

            var gasRes = svc.EnqueueOrder(new EnqueueOrderRequest
            {
                SourceHubPlanetId = 101,
                TargetPlanetId = 103,
                TemplateRelativePath = "smelter.txt"
            });
            Assert.False(gasRes.Succeeded);
            Assert.Contains("Gas Giant", gasRes.Message);

            var oilRes = svc.EnqueueOrder(new EnqueueOrderRequest
            {
                SourceHubPlanetId = 101,
                TargetPlanetId = 102,
                TemplateRelativePath = "mine_mk1.txt",
                Kind = OrderKind.Mk1Mining,
                SelectedVeinType = RemoteOrderService.OilVeinTypeId
            });
            Assert.False(oilRes.Succeeded);
            Assert.Contains("Oil", oilRes.Message);
        }

        [Fact]
        public void EnqueueOrder_EnforcesVanillaCapWhenBypassDisabled()
        {
            var (svc, clock, _, bps, _) = CreateHarness(bypassCap: false);
            clock.VanillaBlueprintLimit = 30;
            Assert.Equal(40, bps.Snapshots["smelter.txt"].BuildingCount);

            var res = svc.EnqueueOrder(new EnqueueOrderRequest
            {
                SourceHubPlanetId = 101,
                TargetPlanetId = 102,
                TemplateRelativePath = "smelter.txt"
            });
            Assert.False(res.Succeeded);
            Assert.Contains("Mass Construction", res.Message);
        }

        [Fact]
        public void Tick_HoldsOrderQueuedUntil100PercentStockAndSandAvailable_ThenDeductsAtomically()
        {
            var (svc, clock, mats, _, stamp) = CreateHarness();
            stamp.RequiredFoundations = 10;
            stamp.CostSand = 300;
            stamp.GetSand = 100; // Net spend = 200

            var enq = svc.EnqueueOrder(new EnqueueOrderRequest
            {
                SourceHubPlanetId = 101,
                TargetPlanetId = 102,
                TemplateRelativePath = "smelter.txt"
            });
            Assert.True(enq.Succeeded);

            // Partial stock: missing Foundations -> stays Queued with 0 deducted
            mats.HubStock[2203] = 5;
            mats.HubStock[2302] = 4;
            svc.Tick(clock.CurrentGameTick);
            Assert.Equal(OrderStatus.Queued, enq.Order.Status);
            Assert.Equal(5, mats.HubStock[2203]);

            // Add Foundations, but drain Soil Pile below 200 -> stays Queued, never goes negative
            mats.HubStock[1131] = 10;
            clock.PlayerSandCount = 150;
            svc.Tick(++clock.CurrentGameTick);
            Assert.Equal(OrderStatus.Queued, enq.Order.Status);
            Assert.Equal(150, clock.PlayerSandCount);
            Assert.Equal(10, mats.HubStock[1131]);

            // Restore Soil Pile -> dispatches atomically!
            clock.PlayerSandCount = 500;
            svc.Tick(++clock.CurrentGameTick);
            Assert.Equal(OrderStatus.InTransit, enq.Order.Status);
            Assert.Equal(0, mats.HubStock[2203]);
            Assert.Equal(0, mats.HubStock[2302]);
            Assert.Equal(0, mats.HubStock[1131]);
            Assert.Equal(300, clock.PlayerSandCount);
            Assert.Single(svc.ActiveFootprints);
            Assert.Equal(clock.CurrentGameTick + 1800, enq.Order.ArrivalTick);
        }

        [Fact]
        public void CancelOrderMidTransit_RefundsOverflowToEscrow_AndClaimTransfersCleanly()
        {
            var (svc, clock, mats, _, stamp) = CreateHarness();
            stamp.RequiredFoundations = 0;
            stamp.CostSand = 0;
            stamp.GetSand = 0;
            mats.HubStock[2203] = 5;
            mats.HubStock[2302] = 4;

            var enq = svc.EnqueueOrder(new EnqueueOrderRequest
            {
                SourceHubPlanetId = 101,
                TargetPlanetId = 102,
                TemplateRelativePath = "smelter.txt"
            });
            svc.Tick(clock.CurrentGameTick);
            Assert.Equal(OrderStatus.InTransit, enq.Order.Status);

            // Hub ILS can only accept 2 items per kind -> remainder must land in Escrow
            mats.HubRefundCapacityPerItem = 2;
            var cancel = svc.CancelOrder(enq.Order.OrderId);
            Assert.True(cancel.Succeeded);
            Assert.Equal(OrderStatus.Cancelled, enq.Order.Status);
            Assert.Empty(svc.ActiveFootprints);
            Assert.Equal(2, mats.HubStock[2203]);
            Assert.Equal(2, mats.HubStock[2302]);

            Assert.Equal(3, svc.EscrowBuffer.Single(e => e.ItemId == 2203).Count);
            Assert.Equal(2, svc.EscrowBuffer.Single(e => e.ItemId == 2302).Count);

            // Claim Escrow to Icarus inventory
            var claim = svc.ClaimEscrow(2203, 3, toPlayerInventory: true);
            Assert.True(claim.Succeeded);
            Assert.Equal(3, claim.ClaimedCount);
            Assert.Equal(3, mats.PlayerInventory[2203]);
            Assert.DoesNotContain(svc.EscrowBuffer, e => e.ItemId == 2203);
        }

        [Fact]
        public void ChunkedStamping_MidStampFailureRollsBackAndRefunds_AndPreSaveFlushCompletesCleanly()
        {
            var (svc, clock, mats, _, stamp) = CreateHarness(transitTicks: 10, chunkCap: 16);
            stamp.RequiredFoundations = 0;
            stamp.CostSand = 0;
            stamp.GetSand = 0;
            mats.HubStock[2203] = 5;
            mats.HubStock[2302] = 4;

            var enq = svc.EnqueueOrder(new EnqueueOrderRequest
            {
                SourceHubPlanetId = 101,
                TargetPlanetId = 102,
                TemplateRelativePath = "smelter.txt"
            });

            svc.Tick(1000); // Dispatch -> arrival 1010
            Assert.Equal(OrderStatus.InTransit, enq.Order.Status);

            // Arrive at tick 1010 -> BeginStamp (Stamping)
            svc.Tick(1010);
            Assert.Equal(OrderStatus.Stamping, enq.Order.Status);

            // Step 1 stamps 16/40 buildings
            svc.Tick(1011);
            Assert.Equal(OrderStatus.Stamping, enq.Order.Status);

            // Flush before save completes remaining 24/40 cleanly!
            svc.FlushActiveStampsForSave();
            Assert.Equal(OrderStatus.Completed, enq.Order.Status);
            Assert.Empty(svc.ActiveFootprints);

            // Now verify mid-stamp failure rolls back and refunds to hub/escrow
            mats.HubStock[2203] = 5;
            mats.HubStock[2302] = 4;
            stamp.FailOnSecondStep = true;

            var enq2 = svc.EnqueueOrder(new EnqueueOrderRequest
            {
                SourceHubPlanetId = 101,
                TargetPlanetId = 102,
                TemplateRelativePath = "smelter.txt"
            });
            svc.Tick(1020); // Dispatch -> arrival 1030
            svc.Tick(1030); // BeginStamp
            svc.Tick(1031); // Chunk 1 (16/40)
            svc.Tick(1032); // Chunk 2 fails -> rollback + refund
            Assert.Equal(OrderStatus.Failed, enq2.Order.Status);
            Assert.Equal(1, stamp.RollbackCalls);
            Assert.Equal(5, mats.HubStock[2203]);
            Assert.Equal(4, mats.HubStock[2302]);
        }

        [Fact]
        public void MidTransit_SaveReloadRoundTrip_PreservesCountdownAndCompletesOnArrival()
        {
            var (svc1, clock1, mats1, _, stamp1) = CreateHarness(transitTicks: 1800, chunkCap: 64);
            stamp1.RequiredFoundations = 0;
            stamp1.CostSand = 0;
            stamp1.GetSand = 0;
            mats1.HubStock[2203] = 5;
            mats1.HubStock[2302] = 4;

            var enq = svc1.EnqueueOrder(new EnqueueOrderRequest
            {
                SourceHubPlanetId = 101,
                TargetPlanetId = 102,
                TemplateRelativePath = "smelter.txt"
            });

            svc1.Tick(1000); // Dispatch -> arrival 2800
            Assert.Equal(OrderStatus.InTransit, enq.Order.Status);
            Assert.Equal(2800, enq.Order.ArrivalTick);

            // Simulate pause (repeated ticks at 1500 do NOT advance arrival)
            svc1.Tick(1500);
            svc1.Tick(1500);
            Assert.Equal(OrderStatus.InTransit, enq.Order.Status);

            // Serialize mid-transit via SavePayloadSerializer (simulating DSPModSave Export -> Import)
            byte[] blob;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                SavePayloadSerializer.Write(bw, svc1.ExportState());
                bw.Flush();
                blob = ms.ToArray();
            }

            // Load into a brand-new RemoteOrderService instance (simulating quit + reload / Save As)
            var (svc2, _, _, _, stamp2) = CreateHarness(transitTicks: 1800, chunkCap: 64);
            stamp2.RequiredFoundations = 0;
            stamp2.CostSand = 0;
            stamp2.GetSand = 0;

            using (var ms = new MemoryStream(blob))
            using (var br = new BinaryReader(ms))
            {
                svc2.ImportState(SavePayloadSerializer.Read(br));
            }

            Assert.Equal(101, svc2.SelectedSourceHubPlanetId);
            Assert.Single(svc2.Orders);
            Assert.Single(svc2.ActiveFootprints);
            Assert.Equal(OrderStatus.InTransit, svc2.Orders[0].Status);
            Assert.Equal(2800, svc2.Orders[0].ArrivalTick);

            // Tick before arrival stays InTransit
            svc2.Tick(2799);
            Assert.Equal(OrderStatus.InTransit, svc2.Orders[0].Status);

            // Arrive at 2800 -> BeginStamp, next tick completes all 40 buildings
            svc2.Tick(2800);
            Assert.Equal(OrderStatus.Stamping, svc2.Orders[0].Status);
            svc2.Tick(2801);
            Assert.Equal(OrderStatus.Completed, svc2.Orders[0].Status);
            Assert.Empty(svc2.ActiveFootprints);
        }

        [Fact]
        public void IntoOtherSave_ResetState_ClearsAllOrdersFootprintsAndEscrow()
        {
            var (svc, clock, mats, _, stamp) = CreateHarness(transitTicks: 100);
            stamp.RequiredFoundations = 0;
            stamp.CostSand = 0;
            stamp.GetSand = 0;
            mats.HubStock[2203] = 5;
            mats.HubStock[2302] = 4;
            mats.HubRefundCapacityPerItem = 0;

            var enq = svc.EnqueueOrder(new EnqueueOrderRequest
            {
                SourceHubPlanetId = 101,
                TargetPlanetId = 102,
                TemplateRelativePath = "smelter.txt"
            });
            svc.Tick(clock.CurrentGameTick);
            svc.CancelOrder(enq.Order.OrderId);
            Assert.NotEmpty(svc.EscrowBuffer);

            svc.ResetState();
            Assert.Equal(0, svc.SelectedSourceHubPlanetId);
            Assert.Empty(svc.Orders);
            Assert.Empty(svc.EscrowBuffer);
            Assert.Empty(svc.ActiveFootprints);
        }

        [Fact]
        public void CancelOrder_WhileActivelyStamping_RollsBackAndRefundsToHub()
        {
            var (svc, _, mats, _, stamp) = CreateHarness(transitTicks: 10, chunkCap: 16);
            stamp.RequiredFoundations = 0;
            stamp.CostSand = 0;
            stamp.GetSand = 0;
            mats.HubStock[2203] = 5;
            mats.HubStock[2302] = 4;

            var enq = svc.EnqueueOrder(new EnqueueOrderRequest
            {
                SourceHubPlanetId = 101,
                TargetPlanetId = 102,
                TemplateRelativePath = "smelter.txt"
            });

            svc.Tick(1000);
            svc.Tick(1010); // Stamping
            svc.Tick(1011); // 16/40 stamped
            Assert.Equal(OrderStatus.Stamping, enq.Order.Status);

            var cancel = svc.CancelOrder(enq.Order.OrderId);
            Assert.True(cancel.Succeeded);
            Assert.Equal(OrderStatus.Cancelled, enq.Order.Status);
            Assert.Equal(1, stamp.RollbackCalls);
            Assert.Equal(5, mats.HubStock[2203]);
            Assert.Equal(4, mats.HubStock[2302]);
            Assert.Empty(svc.ActiveFootprints);
        }

        [Fact]
        public void ImportState_LegacyStampingOrder_RecoversCleanlyToInTransit()
        {
            var (svc, _, _, _, _) = CreateHarness();
            var payload = new SavePayload
            {
                SelectedSourceHubPlanetId = 101,
                Orders = new List<RemoteBuildOrder>
                {
                    new RemoteBuildOrder
                    {
                        OrderId = Guid.NewGuid(),
                        Status = OrderStatus.Stamping,
                        ArrivalTick = 5000,
                        SourceHubPlanetId = 101,
                        TargetPlanetId = 102
                    }
                }
            };

            svc.ImportState(payload);
            Assert.Single(svc.Orders);
            Assert.Equal(OrderStatus.InTransit, svc.Orders[0].Status);
        }
    }
}
