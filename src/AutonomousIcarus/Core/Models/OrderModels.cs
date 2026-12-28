using System;
using System.Collections.Generic;

namespace AutonomousIcarus.Core.Models
{
    public sealed class ReservedFootprint
    {
        public Guid OrderId { get; set; }
        public int TargetPlanetId { get; set; }
        public float StartLongitudeRad { get; set; }
        public float StartLatitudeRad { get; set; }
        public float EndLongitudeRad { get; set; }
        public float EndLatitudeRad { get; set; }
        public float AnchorX { get; set; }
        public float AnchorY { get; set; }
        public float AnchorZ { get; set; }
        public float AnchorYawDeg { get; set; }
        public int TargetVeinGroupIndex { get; set; } = -1;
    }

    public sealed class TerrainReformEstimate
    {
        public bool IsValid { get; set; }
        public string ErrorMessage { get; set; } = string.Empty;
        public int RequiredFoundations { get; set; }
        public long CostSandCount { get; set; }
        public long GetSandCount { get; set; }
        public long NetSandDelta => CostSandCount - GetSandCount; // >0 spent, <0 gained
    }

    public sealed class RemoteBuildOrder
    {
        public Guid OrderId { get; set; } = Guid.NewGuid();
        public long CreatedTick { get; set; }
        public OrderStatus Status { get; set; } = OrderStatus.Queued;
        public OrderKind Kind { get; set; } = OrderKind.StandardFactory;
        public int SourceHubPlanetId { get; set; }
        public int TargetPlanetId { get; set; }
        public int SelectedVeinType { get; set; }
        public TemplateSnapshot Snapshot { get; set; } = new TemplateSnapshot();
        public ReservedFootprint ReservedFootprint { get; set; }
        public List<MaterialRequirement> DeductedItems { get; set; } = new List<MaterialRequirement>();
        public long DeductedNetSandDelta { get; set; }
        public long DispatchTick { get; set; }
        public long ArrivalTick { get; set; }
        public string FailureReason { get; set; } = string.Empty;
    }

    public sealed class EscrowEntry
    {
        public int ItemId { get; set; }
        public int Count { get; set; }
        public long LastUpdatedTick { get; set; }
    }

    public sealed class SavePayload
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public int SelectedSourceHubPlanetId { get; set; }
        public List<RemoteBuildOrder> Orders { get; set; } = new List<RemoteBuildOrder>();
        public List<EscrowEntry> EscrowBuffer { get; set; } = new List<EscrowEntry>();
        public List<ReservedFootprint> ActiveFootprints { get; set; } = new List<ReservedFootprint>();
    }
}
