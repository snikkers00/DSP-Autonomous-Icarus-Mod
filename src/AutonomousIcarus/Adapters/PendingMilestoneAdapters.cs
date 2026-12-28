using System.Collections.Generic;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;

namespace AutonomousIcarus.Adapters
{
    /// <summary>
    /// Temporary Milestone 1A-1C adapter placeholders replaced in Milestones 1D and 1E
    /// after verifying DSP 0.10.35.29659 local decompilation snippets.
    /// Allows end-to-end testing of Milestone 1C ILS deduction, transit countdown,
    /// cancel/refund, Escrow buffer, and DSPModSave persistence with zero item loss.
    /// </summary>
    internal sealed class PendingMilestoneAdapters :
        IVeinPlacementSolver,
        IAnchorAllocator,
        ITerrainReformAdapter,
        IBlueprintStamper
    {
        public PlacementResult TryFindMk1MiningAnchor(
            int targetPlanetId,
            int veinTypeId,
            TemplateSnapshot snapshot,
            IReadOnlyList<ReservedFootprint> activeFootprints)
        {
            return new PlacementResult
            {
                Succeeded = true,
                Footprint = new ReservedFootprint
                {
                    TargetPlanetId = targetPlanetId,
                    TargetVeinGroupIndex = 0
                }
            };
        }

        public PlacementResult TryAllocateOpenGridAnchor(
            int targetPlanetId,
            TemplateSnapshot snapshot,
            IReadOnlyList<ReservedFootprint> activeFootprints)
        {
            return new PlacementResult
            {
                Succeeded = true,
                Footprint = new ReservedFootprint
                {
                    TargetPlanetId = targetPlanetId,
                    TargetVeinGroupIndex = -1
                }
            };
        }

        public TerrainReformEstimate EstimateReform(
            int targetPlanetId,
            ReservedFootprint footprint,
            TemplateSnapshot snapshot)
        {
            return new TerrainReformEstimate
            {
                IsValid = true,
                RequiredFoundations = 0,
                CostSandCount = 0,
                GetSandCount = 0
            };
        }

        public bool TryApplyReform(
            int targetPlanetId,
            ReservedFootprint footprint,
            TemplateSnapshot snapshot,
            long expectedNetSandDelta,
            out string error)
        {
            error = string.Empty;
            return true;
        }

        public StampSession BeginStamp(RemoteBuildOrder order)
        {
            return new StampSession
            {
                OrderId = order.OrderId,
                TargetPlanetId = order.TargetPlanetId,
                TotalBuildings = order.Snapshot?.BuildingCount ?? 0,
                StampedCount = 0,
                IsComplete = false
            };
        }

        public StampStepResult StepStamp(StampSession session, int maxBuildingsThisFrame)
        {
            // Cleanly fail before stamping any entities so RemoteOrderService refunds 100% of items to hub ILS / Escrow.
            return new StampStepResult
            {
                Succeeded = false,
                Completed = false,
                ErrorMessage = "Unloaded PlanetFactory stamping engine is scheduled for Milestone 1E (materials refunded safely)."
            };
        }

        public void RollbackStamp(StampSession session)
        {
            // No entities were placed in Milestone 1C placeholder.
        }
    }
}
