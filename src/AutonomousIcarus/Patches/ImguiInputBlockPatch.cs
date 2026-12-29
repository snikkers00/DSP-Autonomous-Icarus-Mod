using HarmonyLib;
using UnityEngine;

namespace AutonomousIcarus.Patches
{
    internal static class ImguiInputBlockPatch
    {
        public static bool IsPointerOverWindow { get; set; }
        public static bool IsDraggingWindow { get; set; }
        public static bool IsTextInputFocused { get; set; }

        public static void Reset()
        {
            IsPointerOverWindow = false;
            IsDraggingWindow = false;
            IsTextInputFocused = false;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(VFInput), nameof(VFInput.OnUpdate))]
        private static void VFInput_OnUpdate_Postfix()
        {
            if (IsPointerOverWindow || IsDraggingWindow)
            {
                VFInput.onGUI = true;
                VFInput.onGUIOperate = true;
                VFInput.inScrollView = true;
                VFInput.mouseWheel = 0f;
                VFInput.inScrollMouseWheel = 0f;
                VFInput.SetMouseMoveAxisDirect(Vector2.zero);
                VFInput.UseMouseLeft();
                VFInput.UseMouseRight();
            }

            if (IsTextInputFocused)
            {
                VFInput.inputing = true;
            }
        }
    }
}
