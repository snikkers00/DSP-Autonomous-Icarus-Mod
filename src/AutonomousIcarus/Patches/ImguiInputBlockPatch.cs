using HarmonyLib;

namespace AutonomousIcarus.Patches
{
    internal static class ImguiInputBlockPatch
    {
        public static bool IsPointerOverWindow { get; set; }
        public static bool IsTextInputFocused { get; set; }

        public static void Reset()
        {
            IsPointerOverWindow = false;
            IsTextInputFocused = false;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(VFInput), nameof(VFInput.OnUpdate))]
        private static void VFInput_OnUpdate_Postfix()
        {
            if (IsPointerOverWindow)
            {
                VFInput.onGUI = true;
                VFInput.onGUIOperate = true;
                VFInput.inScrollView = true;
                VFInput.mouseWheel = 0f;
                VFInput.inScrollMouseWheel = 0f;
            }

            if (IsTextInputFocused)
            {
                VFInput.inputing = true;
            }
        }
    }
}
