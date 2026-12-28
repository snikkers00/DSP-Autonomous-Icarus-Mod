using AutonomousIcarus.Core.Interfaces;

namespace AutonomousIcarus.Adapters
{
    public sealed class GameClockAdapter : IGameClockAdapter
    {
        public long CurrentGameTick => GameMain.gameTick;

        public bool IsSimulationRunning => GameMain.isRunning && !GameMain.isPaused && GameMain.data != null;

        public long PlayerSandCount => GameMain.mainPlayer != null ? GameMain.mainPlayer.sandCount : 0L;

        public int VanillaBlueprintLimit => GameMain.history != null ? GameMain.history.blueprintLimit : 0;

        public bool TryAdjustPlayerSandCount(long netSandDelta, out string error)
        {
            Player player = GameMain.mainPlayer;
            if (player == null)
            {
                error = "Main player is not initialized.";
                return false;
            }

            long next = player.sandCount - netSandDelta;
            if (next < 0)
            {
                error = $"Insufficient Soil Pile (need {netSandDelta}, have {player.sandCount}).";
                return false;
            }

            player.SetSandCount(next, ESandSource.Reform);
            error = string.Empty;
            return true;
        }

        public string GetItemDisplayName(int itemId)
        {
            if (LDB.items == null)
            {
                return $"Item #{itemId}";
            }

            string name = LDB.ItemName(itemId);
            return string.IsNullOrEmpty(name) ? $"Item #{itemId}" : name;
        }
    }
}
