namespace AutonomousIcarus.Core.Models
{
    public enum OrderStatus : byte
    {
        Queued = 0,
        InTransit = 1,
        Stamping = 2,
        Completed = 3,
        Failed = 4,
        Cancelled = 5
    }

    public enum OrderKind : byte
    {
        StandardFactory = 0,
        Mk1Mining = 1,
        DeterministicMiningOutpost = 2
    }
}
