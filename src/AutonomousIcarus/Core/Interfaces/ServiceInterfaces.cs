using System;
using System.Collections.Generic;
using AutonomousIcarus.Core.Models;

namespace AutonomousIcarus.Core.Interfaces
{
    public sealed class PlanetSummary
    {
        public int PlanetId { get; set; }
        public int StarId { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public bool IsGasGiant { get; set; }
        public bool HasFactory { get; set; }
        public int IlsStationCount { get; set; }
    }

    public interface IGameClockAdapter
    {
        long CurrentGameTick { get; }
        bool IsSimulationRunning { get; }
        long PlayerSandCount { get; }
        int VanillaBlueprintLimit { get; }
        bool TryAdjustPlayerSandCount(long netSandDelta, out string error);
        string GetItemDisplayName(int itemId);
    }

    public interface IPlanetDataAdapter
    {
        IReadOnlyList<PlanetSummary> GetAllPlanets();
        PlanetSummary GetPlanet(int planetId);
        bool IsGasGiant(int planetId);
        bool PlanetExists(int planetId);
    }

    public sealed class TemplateScanResult
    {
        public string RootDirectory { get; set; } = string.Empty;
        public List<TemplateDescriptor> Templates { get; set; } = new List<TemplateDescriptor>();
        public List<string> SkippedFiles { get; set; } = new List<string>();
    }

    public interface IBlueprintRepository
    {
        string ResolveTemplatesDirectory();
        TemplateScanResult ScanTemplates();
        bool TryCaptureSnapshot(string relativePath, out TemplateSnapshot snapshot, out string error);
    }

    public sealed class DeductionResult
    {
        public bool Succeeded { get; set; }
        public string ErrorMessage { get; set; } = string.Empty;
        public List<MaterialRequirement> DeductedItems { get; set; } = new List<MaterialRequirement>();
    }

    public sealed class RefundResult
    {
        public List<MaterialRequirement> ReturnedToHub { get; set; } = new List<MaterialRequirement>();
        public List<MaterialRequirement> OverflowToEscrow { get; set; } = new List<MaterialRequirement>();
    }

    public sealed class ClaimResult
    {
        public bool Succeeded { get; set; }
        public int ClaimedCount { get; set; }
        public int RemainingCount { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public interface IMaterialSourceAdapter
    {
        bool IsValidSourceHub(int planetId, out string reason);
        IReadOnlyDictionary<int, int> GetAvailableIlsItems(int hubPlanetId);
        DeductionResult TryDeductAtomically(int hubPlanetId, IReadOnlyList<MaterialRequirement> requirements);
        RefundResult RefundToHub(int hubPlanetId, IReadOnlyList<MaterialRequirement> items);
        int TryGiveToPlayerInventory(int itemId, int count);
    }

    public sealed class PlacementResult
    {
        public bool Succeeded { get; set; }
        public string ErrorMessage { get; set; } = string.Empty;
        public ReservedFootprint Footprint { get; set; }
    }

    public interface IVeinPlacementSolver
    {
        PlacementResult TryFindMk1MiningAnchor(
            int targetPlanetId,
            int veinTypeId,
            TemplateSnapshot snapshot,
            IReadOnlyList<ReservedFootprint> activeFootprints);
    }

    public interface IAnchorAllocator
    {
        PlacementResult TryAllocateOpenGridAnchor(
            int targetPlanetId,
            TemplateSnapshot snapshot,
            IReadOnlyList<ReservedFootprint> activeFootprints);
    }

    public interface ITerrainReformAdapter
    {
        TerrainReformEstimate EstimateReform(int targetPlanetId, ReservedFootprint footprint, TemplateSnapshot snapshot);
        bool TryApplyReform(int targetPlanetId, ReservedFootprint footprint, TemplateSnapshot snapshot, long expectedNetSandDelta, out string error);
    }

    public sealed class StampSession
    {
        public Guid OrderId { get; set; }
        public int TargetPlanetId { get; set; }
        public int TotalBuildings { get; set; }
        public int StampedCount { get; set; }
        public bool IsComplete { get; set; }
        public object InternalState { get; set; }
    }

    public sealed class StampStepResult
    {
        public bool Succeeded { get; set; }
        public bool Completed { get; set; }
        public int BuildingsStampedThisStep { get; set; }
        public string ErrorMessage { get; set; } = string.Empty;
    }

    public interface IBlueprintStamper
    {
        StampSession BeginStamp(RemoteBuildOrder order);
        StampStepResult StepStamp(StampSession session, int maxBuildingsThisFrame);
        void RollbackStamp(StampSession session);
    }

    public sealed class OutpostPlanResult
    {
        public bool Succeeded { get; set; }
        public string ErrorMessage { get; set; } = string.Empty;
        public AutoOutpostPlan Plan { get; set; }
        public TemplateSnapshot Snapshot { get; set; }
        public ReservedFootprint Footprint { get; set; }
    }

    public interface IDeterministicOutpostPlanner
    {
        OutpostPlanResult TryPlanMiningOutpost(
            int targetPlanetId,
            int veinTypeId,
            int beltItemId,
            IReadOnlyList<ReservedFootprint> activeFootprints);
    }

    public sealed class EnqueueOrderRequest
    {
        public int SourceHubPlanetId { get; set; }
        public int TargetPlanetId { get; set; }
        public string TemplateRelativePath { get; set; } = string.Empty;
        public OrderKind Kind { get; set; } = OrderKind.StandardFactory;
        public int SelectedVeinType { get; set; }
        public int SelectedBeltItemId { get; set; } = 2001;
    }

    public sealed class OrderActionResult
    {
        public bool Succeeded { get; set; }
        public string Message { get; set; } = string.Empty;
        public RemoteBuildOrder Order { get; set; }
    }

    public interface IRemoteOrderService
    {
        int SelectedSourceHubPlanetId { get; set; }
        IReadOnlyList<RemoteBuildOrder> Orders { get; }
        IReadOnlyList<EscrowEntry> EscrowBuffer { get; }
        IReadOnlyList<ReservedFootprint> ActiveFootprints { get; }

        OrderActionResult EnqueueOrder(EnqueueOrderRequest request);
        OrderActionResult CancelOrder(Guid orderId);
        ClaimResult ClaimEscrow(int itemId, int requestedCount, bool toPlayerInventory);
        void Tick(long currentGameTick);
        void FlushActiveStampsForSave();
        SavePayload ExportState();
        void ImportState(SavePayload payload);
        void ResetState();
    }
}
