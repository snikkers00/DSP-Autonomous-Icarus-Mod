using UnityEngine;

namespace AutonomousIcarus.UI
{
    public enum RemoteOpsTab
    {
        Dispatch = 0,
        Orders = 1,
        Escrow = 2
    }

    public sealed class ImguiWindowState
    {
        public bool IsOpen { get; set; }
        public Rect WindowRect { get; set; } = new Rect(60f, 80f, 680f, 540f);
        public RemoteOpsTab ActiveTab { get; set; } = RemoteOpsTab.Dispatch;

        public int SelectedTargetPlanetId { get; set; }
        public string SelectedTemplateRelativePath { get; set; } = string.Empty;
        public string TemplateFilterText { get; set; } = string.Empty;
        public bool UseMk1MiningMode { get; set; }
        public bool UseDeterministicOutpostMode { get; set; } = true;
        public int SelectedVeinTypeIndex { get; set; }
        public int SelectedBeltTierIndex { get; set; }

        public Vector2 TemplateScroll { get; set; }
        public Vector2 HubScroll { get; set; }
        public Vector2 TargetScroll { get; set; }
        public Vector2 OrdersScroll { get; set; }
        public Vector2 EscrowScroll { get; set; }

        public string StatusBanner { get; set; } = string.Empty;
        public bool ShowHubPicker { get; set; }
        public bool ShowTargetPicker { get; set; }

        public void ResetTransient()
        {
            IsOpen = false;
            ShowHubPicker = false;
            ShowTargetPicker = false;
            StatusBanner = string.Empty;
            SelectedTargetPlanetId = 0;
            TemplateFilterText = string.Empty;
        }
    }
}
