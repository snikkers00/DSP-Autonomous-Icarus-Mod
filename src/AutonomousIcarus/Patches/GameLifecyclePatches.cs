using System;
using HarmonyLib;

namespace AutonomousIcarus.Patches
{
    internal static class GameLifecyclePatches
    {
        public static Action<long> OnSimulationTick { get; set; }
        public static Action OnBeforeSaveGame { get; set; }
        public static Action OnGameEnded { get; set; }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(GameMain), nameof(GameMain.FixedUpdate))]
        private static void GameMain_FixedUpdate_Postfix()
        {
            if (!GameMain.isRunning || GameMain.isPaused || GameMain.data == null)
            {
                return;
            }

            OnSimulationTick?.Invoke(GameMain.gameTick);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(GameSave), nameof(GameSave.SaveCurrentGame))]
        private static void GameSave_SaveCurrentGame_Prefix()
        {
            // Flush any active chunked stamping synchronously before .dsv writes so .dsv and .moddsv stay coherent.
            OnBeforeSaveGame?.Invoke();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(GameMain), nameof(GameMain.End))]
        private static void GameMain_End_Postfix()
        {
            ImguiInputBlockPatch.Reset();
            OnGameEnded?.Invoke();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(DSPGame), nameof(DSPGame.EndGame))]
        private static void DSPGame_EndGame_Postfix()
        {
            ImguiInputBlockPatch.Reset();
            OnGameEnded?.Invoke();
        }
    }
}
