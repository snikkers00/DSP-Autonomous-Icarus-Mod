using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;

namespace AutonomousIcarus.Adapters
{
    /// <summary>
    /// Temporary Milestone 1D placeholder for IBlueprintStamper until Milestone 1E
    /// wires the unloaded PlanetFactory stamping engine after verifying Section 1.4 1E snippets.
    /// Guarantees 100% lossless refunds to hub ILS / Escrow on arrival.
    /// </summary>
    internal sealed class PendingStamperAdapter : IBlueprintStamper
    {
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
            return new StampStepResult
            {
                Succeeded = false,
                Completed = false,
                ErrorMessage = "Unloaded PlanetFactory stamping engine is scheduled for Milestone 1E (materials refunded safely)."
            };
        }

        public void RollbackStamp(StampSession session)
        {
        }
    }
}
