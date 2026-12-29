using System;
using System.Collections.Generic;
using System.Linq;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Patches;
using UnityEngine;

namespace AutonomousIcarus.UI
{
    public sealed class RemoteOpsWindow
    {
        private const int WindowId = 0x414901;
        private const string FilterControlName = "AutonomousIcarus_TemplateFilter";

        private static readonly (int VeinTypeId, string Label)[] SolidOreOptions =
        {
            ((int)EVeinType.Iron, "Iron Ore"),
            ((int)EVeinType.Copper, "Copper Ore"),
            ((int)EVeinType.Silicium, "Silicon Ore"),
            ((int)EVeinType.Titanium, "Titanium Ore"),
            ((int)EVeinType.Stone, "Stone"),
            ((int)EVeinType.Coal, "Coal"),
            ((int)EVeinType.Fireice, "Fire Ice"),
            ((int)EVeinType.Diamond, "Kimberlite Ore"),
            ((int)EVeinType.Fractal, "Fractal Silicon"),
            ((int)EVeinType.Crysrub, "Organic Crystal"),
            ((int)EVeinType.Grat, "Optical Grating Crystal"),
            ((int)EVeinType.Bamboo, "Spiniform Stalagmite"),
            ((int)EVeinType.Mag, "Unipolar Magnet")
        };

        private static readonly (int ItemId, string Label)[] BeltTierOptions =
        {
            (2001, "Conveyor Belt Mk.I"),
            (2002, "Conveyor Belt Mk.II"),
            (2003, "Conveyor Belt Mk.III")
        };

        private readonly ImguiWindowState _state = new ImguiWindowState();
        private readonly IRemoteOrderService _orderService;
        private readonly IBlueprintRepository _blueprints;
        private readonly IPlanetDataAdapter _planets;
        private readonly IMaterialSourceAdapter _materials;
        private readonly IGameClockAdapter _clock;
        private readonly IVeinPlacementSolver _veinSolver;
        private readonly IAnchorAllocator _anchorAllocator;
        private readonly ITerrainReformAdapter _terrainReform;
        private readonly IDeterministicOutpostPlanner _outpostPlanner;

        private TemplateScanResult _lastScan = new TemplateScanResult();
        private bool _hasScannedOnce;
        private string _sitePreviewSummary = string.Empty;
        private OutpostPlanResult _lastOutpostPreview;
        private TerrainReformEstimate _lastOutpostReformPreview;

        public bool IsOpen => _state.IsOpen;
        public Rect CurrentWindowRect => ClampToScreen(_state.WindowRect);

        public RemoteOpsWindow(
            IRemoteOrderService orderService,
            IBlueprintRepository blueprints,
            IPlanetDataAdapter planets,
            IMaterialSourceAdapter materials,
            IGameClockAdapter clock,
            IVeinPlacementSolver veinSolver,
            IAnchorAllocator anchorAllocator,
            ITerrainReformAdapter terrainReform,
            IDeterministicOutpostPlanner outpostPlanner)
        {
            _orderService = orderService;
            _blueprints = blueprints;
            _planets = planets;
            _materials = materials;
            _clock = clock;
            _veinSolver = veinSolver;
            _anchorAllocator = anchorAllocator;
            _terrainReform = terrainReform;
            _outpostPlanner = outpostPlanner;
        }

        public void Toggle()
        {
            if (GameMain.data == null || !GameMain.isRunning)
            {
                _state.IsOpen = false;
                ImguiInputBlockPatch.Reset();
                return;
            }

            _state.IsOpen = !_state.IsOpen;
            if (_state.IsOpen && !_hasScannedOnce)
            {
                RefreshTemplates();
            }

            if (!_state.IsOpen)
            {
                ImguiInputBlockPatch.Reset();
            }
        }

        public void ResetForSceneChange()
        {
            _state.ResetTransient();
            _hasScannedOnce = false;
            _lastScan = new TemplateScanResult();
            _sitePreviewSummary = string.Empty;
            _lastOutpostPreview = null;
            _lastOutpostReformPreview = null;
            ImguiInputBlockPatch.Reset();
        }

        public void RefreshTemplates()
        {
            _lastScan = _blueprints.ScanTemplates();
            _hasScannedOnce = true;

            if (!string.IsNullOrEmpty(_state.SelectedTemplateRelativePath) &&
                !_lastScan.Templates.Any(t => string.Equals(t.RelativePath, _state.SelectedTemplateRelativePath, StringComparison.Ordinal)))
            {
                _state.SelectedTemplateRelativePath = string.Empty;
            }
        }

        /// <summary>
        /// Called from Plugin.Update() BEFORE VFInput/camera/build tools poll input each frame.
        /// Computes hover and drag flags from Input.mousePosition so clicks/drags never leak through.
        /// </summary>
        public void UpdateInputGuard()
        {
            if (!_state.IsOpen || GameMain.data == null || !GameMain.isRunning)
            {
                ImguiInputBlockPatch.Reset();
                return;
            }

            _state.WindowRect = ClampToScreen(_state.WindowRect);
            Vector2 mouseGuiPos = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            bool pointerInside = _state.WindowRect.Contains(mouseGuiPos);
            Rect titleBarRect = new Rect(_state.WindowRect.x, _state.WindowRect.y, _state.WindowRect.width, 26f);

            if (!Input.GetMouseButton(0))
            {
                ImguiInputBlockPatch.IsDraggingWindow = false;
            }
            else if (Input.GetMouseButtonDown(0) && titleBarRect.Contains(mouseGuiPos))
            {
                ImguiInputBlockPatch.IsDraggingWindow = true;
            }

            ImguiInputBlockPatch.IsPointerOverWindow = pointerInside;
        }

        public void DrawOnGui()
        {
            if (!_state.IsOpen || GameMain.data == null || !GameMain.isRunning)
            {
                ImguiInputBlockPatch.Reset();
                return;
            }

            Rect clamped = ClampToScreen(_state.WindowRect);
            _state.WindowRect = ClampToScreen(GUI.Window(WindowId, clamped, DrawWindowContents, "Autonomous Icarus — Phase 1 Remote Ops"));

            Vector2 mouseGuiPos = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            bool pointerInside = _state.WindowRect.Contains(mouseGuiPos);
            ImguiInputBlockPatch.IsPointerOverWindow = pointerInside;
            ImguiInputBlockPatch.IsTextInputFocused = string.Equals(GUI.GetNameOfFocusedControl(), FilterControlName, StringComparison.Ordinal);

            if ((pointerInside || ImguiInputBlockPatch.IsDraggingWindow) && Event.current != null)
            {
                EventType evType = Event.current.type;
                if (evType == EventType.MouseDown || evType == EventType.MouseUp || evType == EventType.ScrollWheel)
                {
                    Event.current.Use();
                }
            }
        }

        private void DrawWindowContents(int id)
        {
            GUILayout.BeginHorizontal();
            if (GUILayout.Toggle(_state.ActiveTab == RemoteOpsTab.Dispatch, "Dispatch", GUI.skin.button, GUILayout.Height(26)))
                _state.ActiveTab = RemoteOpsTab.Dispatch;

            int activeOrderCount = _orderService.Orders.Count(o =>
                o.Status == OrderStatus.Queued || o.Status == OrderStatus.InTransit || o.Status == OrderStatus.Stamping);
            if (GUILayout.Toggle(_state.ActiveTab == RemoteOpsTab.Orders, $"Orders ({activeOrderCount})", GUI.skin.button, GUILayout.Height(26)))
                _state.ActiveTab = RemoteOpsTab.Orders;

            int escrowKinds = _orderService.EscrowBuffer.Count;
            if (GUILayout.Toggle(_state.ActiveTab == RemoteOpsTab.Escrow, $"Escrow ({escrowKinds})", GUI.skin.button, GUILayout.Height(26)))
                _state.ActiveTab = RemoteOpsTab.Escrow;

            GUILayout.FlexibleSpace();
            if (GUILayout.Button("X", GUILayout.Width(28), GUILayout.Height(26)))
            {
                _state.IsOpen = false;
                ImguiInputBlockPatch.Reset();
                return;
            }
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(_state.StatusBanner))
            {
                GUILayout.Space(4);
                GUILayout.Label($"Status: {_state.StatusBanner}");
            }

            GUILayout.Space(6);

            switch (_state.ActiveTab)
            {
                case RemoteOpsTab.Dispatch:
                    DrawDispatchTab();
                    break;
                case RemoteOpsTab.Orders:
                    DrawOrdersTab();
                    break;
                case RemoteOpsTab.Escrow:
                    DrawEscrowTab();
                    break;
            }

            GUI.DragWindow(new Rect(0f, 0f, _state.WindowRect.width, 24f));
        }

        private void DrawDispatchTab()
        {
            List<PlanetSummary> nonGasPlanets = _planets.GetAllPlanets()
                .Where(p => !p.IsGasGiant)
                .OrderBy(p => p.StarId)
                .ThenBy(p => p.PlanetId)
                .ToList();

            // Source Hub Planet selector
            PlanetSummary hubPlanet = nonGasPlanets.FirstOrDefault(p => p.PlanetId == _orderService.SelectedSourceHubPlanetId);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Source Hub (All ILS):", GUILayout.Width(145));
            string hubLabel = hubPlanet != null
                ? $"{hubPlanet.DisplayName} ({hubPlanet.IlsStationCount} ILS)"
                : "<Select Hub Planet>";
            if (GUILayout.Button(hubLabel))
            {
                _state.ShowHubPicker = !_state.ShowHubPicker;
                _state.ShowTargetPicker = false;
            }
            GUILayout.EndHorizontal();

            if (_state.ShowHubPicker)
            {
                _state.HubScroll = GUILayout.BeginScrollView(_state.HubScroll, GUILayout.Height(95));
                foreach (PlanetSummary p in nonGasPlanets.Where(x => x.IlsStationCount > 0))
                {
                    if (GUILayout.Button($"{p.DisplayName} — {p.IlsStationCount} ILS"))
                    {
                        _orderService.SelectedSourceHubPlanetId = p.PlanetId;
                        _state.ShowHubPicker = false;
                    }
                }
                if (!nonGasPlanets.Any(x => x.IlsStationCount > 0))
                {
                    GUILayout.Label("No planets with Interstellar Logistics Stations (ILS) found.");
                }
                GUILayout.EndScrollView();
            }

            // Target Planet selector (Gas Giants strictly filtered out)
            PlanetSummary targetPlanet = nonGasPlanets.FirstOrDefault(p => p.PlanetId == _state.SelectedTargetPlanetId);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Target Planet:", GUILayout.Width(145));
            string targetLabel = targetPlanet != null ? targetPlanet.DisplayName : "<Select Non-Gas Target>";
            if (GUILayout.Button(targetLabel))
            {
                _state.ShowTargetPicker = !_state.ShowTargetPicker;
                _state.ShowHubPicker = false;
            }
            GUILayout.EndHorizontal();

            if (_state.ShowTargetPicker)
            {
                _state.TargetScroll = GUILayout.BeginScrollView(_state.TargetScroll, GUILayout.Height(105));
                foreach (PlanetSummary p in nonGasPlanets)
                {
                    if (GUILayout.Button(p.DisplayName))
                    {
                        _state.SelectedTargetPlanetId = p.PlanetId;
                        _state.ShowTargetPicker = false;
                        _lastOutpostPreview = null;
                        _sitePreviewSummary = string.Empty;
                    }
                }
                GUILayout.EndScrollView();
            }

            GUILayout.Space(6);

            // Dispatch Mode Switcher: Deterministic Auto-Mine Outpost vs Blueprint Mode
            GUILayout.BeginHorizontal();
            if (GUILayout.Toggle(_state.UseDeterministicOutpostMode, "Auto-Mine Outpost (Deterministic)", GUI.skin.button, GUILayout.Height(24)))
            {
                _state.UseDeterministicOutpostMode = true;
            }
            if (GUILayout.Toggle(!_state.UseDeterministicOutpostMode, "Blueprint Mode (IcarusTemplates)", GUI.skin.button, GUILayout.Height(24)))
            {
                _state.UseDeterministicOutpostMode = false;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);

            if (_state.UseDeterministicOutpostMode)
            {
                DrawDeterministicOutpostSection();
            }
            else
            {
                DrawBlueprintSection();
            }
        }

        private void DrawDeterministicOutpostSection()
        {
            GUILayout.Label($"Deterministic Outpost: 1x Mk.I Miner + 1x ILS + Straight Belt + Auto Wind Grid | Soil Pile: {_clock.PlayerSandCount:N0}");

            // Ore selector
            GUILayout.BeginHorizontal();
            GUILayout.Label("Target Ore:", GUILayout.Width(95));
            if (GUILayout.Button("<", GUILayout.Width(28)))
            {
                _state.SelectedVeinTypeIndex = (_state.SelectedVeinTypeIndex - 1 + SolidOreOptions.Length) % SolidOreOptions.Length;
                _lastOutpostPreview = null;
            }
            GUILayout.Label(SolidOreOptions[_state.SelectedVeinTypeIndex].Label, GUI.skin.box);
            if (GUILayout.Button(">", GUILayout.Width(28)))
            {
                _state.SelectedVeinTypeIndex = (_state.SelectedVeinTypeIndex + 1) % SolidOreOptions.Length;
                _lastOutpostPreview = null;
            }
            GUILayout.EndHorizontal();

            // Belt tier selector
            GUILayout.BeginHorizontal();
            GUILayout.Label("Belt Tier:", GUILayout.Width(95));
            if (GUILayout.Button("<", GUILayout.Width(28)))
            {
                _state.SelectedBeltTierIndex = (_state.SelectedBeltTierIndex - 1 + BeltTierOptions.Length) % BeltTierOptions.Length;
                _lastOutpostPreview = null;
            }
            GUILayout.Label(BeltTierOptions[_state.SelectedBeltTierIndex].Label, GUI.skin.box);
            if (GUILayout.Button(">", GUILayout.Width(28)))
            {
                _state.SelectedBeltTierIndex = (_state.SelectedBeltTierIndex + 1) % BeltTierOptions.Length;
                _lastOutpostPreview = null;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4);

            if (_lastOutpostPreview != null && _lastOutpostPreview.Succeeded && _lastOutpostPreview.Plan != null)
            {
                AutoOutpostPlan p = _lastOutpostPreview.Plan;
                GUILayout.Label($"Plan: VeinGroup #{p.VeinGroupIndex} ({p.CoveredVeinCount} veins) | Planet Wind: {p.PlanetWindStrength * 100f:F0}% | ILS Charge: {(p.IlsChargingEnergyPerTick * 60.0 / 1_000_000.0):F1} MW");

                IReadOnlyDictionary<int, int> hubStock = _orderService.SelectedSourceHubPlanetId > 0
                    ? _materials.GetAvailableIlsItems(_orderService.SelectedSourceHubPlanetId)
                    : new Dictionary<int, int>();

                GUILayout.Label("Required Items (Hub ILS Stock):");
                foreach (MaterialRequirement req in _lastOutpostPreview.Snapshot.BuildingRequirements)
                {
                    int have = hubStock.TryGetValue(req.ItemId, out int c) ? c : 0;
                    string itemName = _clock.GetItemDisplayName(req.ItemId);
                    GUILayout.Label($"  - {itemName}: {have}/{req.Count}");
                }

                if (_lastOutpostReformPreview != null && _lastOutpostReformPreview.IsValid)
                {
                    int foundations = _lastOutpostReformPreview.RequiredFoundations;
                    if (foundations > 0)
                    {
                        int haveF = hubStock.TryGetValue(1131, out int fc) ? fc : 0;
                        GUILayout.Label($"  - {_clock.GetItemDisplayName(1131)}: {haveF}/{foundations}");
                    }

                    string sandSign = _lastOutpostReformPreview.NetSandDelta > 0
                        ? $"-{_lastOutpostReformPreview.NetSandDelta:N0} spend"
                        : $"+{Math.Abs(_lastOutpostReformPreview.NetSandDelta):N0} gain";
                    string deficitTag = (_clock.PlayerSandCount - _lastOutpostReformPreview.NetSandDelta) < 0 ? " [INSUFFICIENT SOIL]" : string.Empty;
                    GUILayout.Label($"Terrain: Foundations={foundations} | Net Soil={sandSign}{deficitTag} (veins exposed)");
                }
            }
            else if (!string.IsNullOrEmpty(_sitePreviewSummary))
            {
                GUILayout.Label($"Outpost Preview: {_sitePreviewSummary}");
            }

            GUILayout.FlexibleSpace();

            GUILayout.BeginHorizontal();
            GUI.enabled = _state.SelectedTargetPlanetId > 0;
            if (GUILayout.Button("Preview Outpost / Stock", GUILayout.Height(30), GUILayout.Width(185)))
            {
                ComputeOutpostPreview();
            }

            GUI.enabled = _orderService.SelectedSourceHubPlanetId > 0 && _state.SelectedTargetPlanetId > 0;
            if (GUILayout.Button("Queue Auto-Mine Outpost", GUILayout.Height(30)))
            {
                var req = new EnqueueOrderRequest
                {
                    SourceHubPlanetId = _orderService.SelectedSourceHubPlanetId,
                    TargetPlanetId = _state.SelectedTargetPlanetId,
                    Kind = OrderKind.DeterministicMiningOutpost,
                    SelectedVeinType = SolidOreOptions[_state.SelectedVeinTypeIndex].VeinTypeId,
                    SelectedBeltItemId = BeltTierOptions[_state.SelectedBeltTierIndex].ItemId
                };

                OrderActionResult res = _orderService.EnqueueOrder(req);
                _state.StatusBanner = res.Message;
                if (res.Succeeded)
                {
                    _lastOutpostPreview = null;
                    _state.ActiveTab = RemoteOpsTab.Orders;
                }
            }
            GUI.enabled = true;
            GUILayout.EndHorizontal();
        }

        private void DrawBlueprintSection()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"IcarusTemplates ({_lastScan.Templates.Count}):", GUILayout.Width(145));
            GUI.SetNextControlName(FilterControlName);
            _state.TemplateFilterText = GUILayout.TextField(_state.TemplateFilterText ?? string.Empty);
            if (GUILayout.Button("Rescan", GUILayout.Width(76)))
            {
                RefreshTemplates();
                _state.StatusBanner = $"Scanned {_lastScan.Templates.Count} templates ({_lastScan.SkippedFiles.Count} skipped).";
            }
            GUILayout.EndHorizontal();

            _state.TemplateScroll = GUILayout.BeginScrollView(_state.TemplateScroll, GUILayout.Height(115));
            string filter = (_state.TemplateFilterText ?? string.Empty).Trim();
            foreach (TemplateDescriptor tmpl in _lastScan.Templates)
            {
                if (!string.IsNullOrEmpty(filter) &&
                    tmpl.RelativePath.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    tmpl.DisplayName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                bool selected = string.Equals(tmpl.RelativePath, _state.SelectedTemplateRelativePath, StringComparison.Ordinal);
                string tag = tmpl.ContainsMk1Miner ? "[Mk.I Miner] " : string.Empty;
                string rowLabel = $"{(selected ? "> " : "  ")}{tag}{tmpl.RelativePath} ({tmpl.BuildingCount} bldgs)";
                if (GUILayout.Button(rowLabel, GUI.skin.box))
                {
                    _state.SelectedTemplateRelativePath = tmpl.RelativePath;
                    _state.UseMk1MiningMode = tmpl.ContainsMk1Miner;
                }
            }

            if (_lastScan.Templates.Count == 0)
            {
                GUILayout.Label($"No valid blueprint .txt files found in:\n{_lastScan.RootDirectory}");
            }
            GUILayout.EndScrollView();

            TemplateDescriptor selectedTemplate = _lastScan.Templates.FirstOrDefault(
                t => string.Equals(t.RelativePath, _state.SelectedTemplateRelativePath, StringComparison.Ordinal));

            if (selectedTemplate != null)
            {
                GUILayout.Space(4);
                GUILayout.BeginHorizontal();
                _state.UseMk1MiningMode = GUILayout.Toggle(_state.UseMk1MiningMode, "Mk.I Vein-Snapped Blueprint");
                GUILayout.FlexibleSpace();
                GUILayout.Label($"Footprint: {selectedTemplate.AreaWidth}x{selectedTemplate.AreaHeight} | Soil Pile: {_clock.PlayerSandCount:N0}");
                GUILayout.EndHorizontal();

                if (_state.UseMk1MiningMode)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Target Ore:", GUILayout.Width(85));
                    if (GUILayout.Button("<", GUILayout.Width(28)))
                    {
                        _state.SelectedVeinTypeIndex = (_state.SelectedVeinTypeIndex - 1 + SolidOreOptions.Length) % SolidOreOptions.Length;
                    }
                    GUILayout.Label(SolidOreOptions[_state.SelectedVeinTypeIndex].Label, GUI.skin.box);
                    if (GUILayout.Button(">", GUILayout.Width(28)))
                    {
                        _state.SelectedVeinTypeIndex = (_state.SelectedVeinTypeIndex + 1) % SolidOreOptions.Length;
                    }
                    GUILayout.EndHorizontal();
                }

                IReadOnlyDictionary<int, int> hubStock = _orderService.SelectedSourceHubPlanetId > 0
                    ? _materials.GetAvailableIlsItems(_orderService.SelectedSourceHubPlanetId)
                    : new Dictionary<int, int>();

                GUILayout.Label("Required Buildings (Hub ILS Stock):");
                int shown = 0;
                foreach (MaterialRequirement req in selectedTemplate.BuildingRequirements)
                {
                    if (shown++ >= 5)
                    {
                        GUILayout.Label($"  ... (+{selectedTemplate.BuildingRequirements.Count - 5} more item types)");
                        break;
                    }

                    int have = hubStock.TryGetValue(req.ItemId, out int c) ? c : 0;
                    string itemName = _clock.GetItemDisplayName(req.ItemId);
                    GUILayout.Label($"  - {itemName}: {have}/{req.Count}");
                }
                if (!string.IsNullOrEmpty(_sitePreviewSummary))
                {
                    GUILayout.Label($"Site Estimate: {_sitePreviewSummary}");
                }
            }

            GUILayout.FlexibleSpace();

            GUILayout.BeginHorizontal();
            GUI.enabled = selectedTemplate != null && _state.SelectedTargetPlanetId > 0;
            if (GUILayout.Button("Preview Site / Soil", GUILayout.Height(30), GUILayout.Width(165)))
            {
                ComputeSitePreview(selectedTemplate);
            }

            GUI.enabled = selectedTemplate != null && _orderService.SelectedSourceHubPlanetId > 0 && _state.SelectedTargetPlanetId > 0;
            if (GUILayout.Button("Queue Blueprint Order", GUILayout.Height(30)))
            {
                var req = new EnqueueOrderRequest
                {
                    SourceHubPlanetId = _orderService.SelectedSourceHubPlanetId,
                    TargetPlanetId = _state.SelectedTargetPlanetId,
                    TemplateRelativePath = _state.SelectedTemplateRelativePath,
                    Kind = _state.UseMk1MiningMode ? OrderKind.Mk1Mining : OrderKind.StandardFactory,
                    SelectedVeinType = _state.UseMk1MiningMode ? SolidOreOptions[_state.SelectedVeinTypeIndex].VeinTypeId : 0
                };

                OrderActionResult res = _orderService.EnqueueOrder(req);
                _state.StatusBanner = res.Message;
                if (res.Succeeded)
                {
                    _state.ActiveTab = RemoteOpsTab.Orders;
                }
            }
            GUI.enabled = true;
            GUILayout.EndHorizontal();
        }

        private void ComputeOutpostPreview()
        {
            _lastOutpostPreview = _outpostPlanner.TryPlanMiningOutpost(
                _state.SelectedTargetPlanetId,
                SolidOreOptions[_state.SelectedVeinTypeIndex].VeinTypeId,
                BeltTierOptions[_state.SelectedBeltTierIndex].ItemId,
                _orderService.ActiveFootprints);

            if (!_lastOutpostPreview.Succeeded || _lastOutpostPreview.Footprint == null || _lastOutpostPreview.Snapshot == null)
            {
                _lastOutpostReformPreview = null;
                _sitePreviewSummary = _lastOutpostPreview.ErrorMessage;
                return;
            }

            _lastOutpostReformPreview = _terrainReform.EstimateReform(
                _state.SelectedTargetPlanetId,
                _lastOutpostPreview.Footprint,
                _lastOutpostPreview.Snapshot);
            _sitePreviewSummary = string.Empty;
        }

        private void ComputeSitePreview(TemplateDescriptor tmpl)
        {
            var previewSnapshot = new TemplateSnapshot
            {
                RelativePath = tmpl.RelativePath,
                DisplayName = tmpl.DisplayName,
                BuildingCount = tmpl.BuildingCount,
                AreaWidth = tmpl.AreaWidth,
                AreaHeight = tmpl.AreaHeight,
                ContainsMk1Miner = tmpl.ContainsMk1Miner
            };

            PlacementResult placement = _state.UseMk1MiningMode
                ? _veinSolver.TryFindMk1MiningAnchor(
                    _state.SelectedTargetPlanetId,
                    SolidOreOptions[_state.SelectedVeinTypeIndex].VeinTypeId,
                    previewSnapshot,
                    _orderService.ActiveFootprints)
                : _anchorAllocator.TryAllocateOpenGridAnchor(
                    _state.SelectedTargetPlanetId,
                    previewSnapshot,
                    _orderService.ActiveFootprints);

            if (!placement.Succeeded || placement.Footprint == null)
            {
                _sitePreviewSummary = $"No valid site ({placement.ErrorMessage})";
                return;
            }

            TerrainReformEstimate est = _terrainReform.EstimateReform(
                _state.SelectedTargetPlanetId,
                placement.Footprint,
                previewSnapshot);

            if (!est.IsValid)
            {
                _sitePreviewSummary = $"Terrain error ({est.ErrorMessage})";
                return;
            }

            string sandSign = est.NetSandDelta > 0
                ? $"-{est.NetSandDelta:N0} spend"
                : $"+{Math.Abs(est.NetSandDelta):N0} gain";
            string deficitTag = (_clock.PlayerSandCount - est.NetSandDelta) < 0 ? " [INSUFFICIENT SOIL]" : string.Empty;
            string veinTag = placement.Footprint.TargetVeinGroupIndex >= 0
                ? $" | VeinGroup #{placement.Footprint.TargetVeinGroupIndex}"
                : string.Empty;

            _sitePreviewSummary = $"Foundations: {est.RequiredFoundations} | Net Soil: {sandSign}{deficitTag}{veinTag} (veins exposed)";
        }

        private void DrawOrdersTab()
        {
            long nowTick = _clock.CurrentGameTick;
            _state.OrdersScroll = GUILayout.BeginScrollView(_state.OrdersScroll);

            if (_orderService.Orders.Count == 0)
            {
                GUILayout.Label("No remote build orders queued yet.");
            }

            for (int i = _orderService.Orders.Count - 1; i >= 0; i--)
            {
                RemoteBuildOrder order = _orderService.Orders[i];
                GUILayout.BeginVertical(GUI.skin.box);
                GUILayout.BeginHorizontal();
                PlanetSummary target = _planets.GetPlanet(order.TargetPlanetId);
                string targetName = target != null ? target.DisplayName : $"Planet #{order.TargetPlanetId}";
                GUILayout.Label($"[{order.Status}] {order.Snapshot?.RelativePath ?? "(unknown)"} -> {targetName}");
                GUILayout.FlexibleSpace();

                if (order.Status == OrderStatus.Queued || order.Status == OrderStatus.InTransit || order.Status == OrderStatus.Stamping)
                {
                    if (GUILayout.Button("Cancel", GUILayout.Width(68)))
                    {
                        OrderActionResult res = _orderService.CancelOrder(order.OrderId);
                        _state.StatusBanner = res.Message;
                    }
                }
                GUILayout.EndHorizontal();

                if (order.Status == OrderStatus.InTransit)
                {
                    long remTicks = Math.Max(0, order.ArrivalTick - nowTick);
                    double remSecs = remTicks / 60.0;
                    GUILayout.Label($"  Transit countdown: {remTicks} ticks ({remSecs:F1}s at 60 tps)");
                }
                else if (!string.IsNullOrEmpty(order.FailureReason))
                {
                    GUILayout.Label($"  Detail: {order.FailureReason}");
                }

                GUILayout.EndVertical();
            }

            GUILayout.EndScrollView();
        }

        private void DrawEscrowTab()
        {
            GUILayout.Label("Refund Escrow Buffer (overflow from full, reconfigured, or demolished hub ILS):");
            _state.EscrowScroll = GUILayout.BeginScrollView(_state.EscrowScroll);

            if (_orderService.EscrowBuffer.Count == 0)
            {
                GUILayout.Label("Escrow buffer is empty.");
            }

            foreach (EscrowEntry entry in _orderService.EscrowBuffer.ToList())
            {
                GUILayout.BeginHorizontal(GUI.skin.box);
                string itemName = _clock.GetItemDisplayName(entry.ItemId);
                GUILayout.Label($"{itemName} (ID: {entry.ItemId}) x {entry.Count}");
                GUILayout.FlexibleSpace();

                if (GUILayout.Button("To Icarus", GUILayout.Width(90)))
                {
                    ClaimResult res = _orderService.ClaimEscrow(entry.ItemId, entry.Count, toPlayerInventory: true);
                    _state.StatusBanner = res.Message;
                }

                if (GUILayout.Button("To Hub ILS", GUILayout.Width(90)))
                {
                    ClaimResult res = _orderService.ClaimEscrow(entry.ItemId, entry.Count, toPlayerInventory: false);
                    _state.StatusBanner = res.Message;
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.EndScrollView();
        }

        private static Rect ClampToScreen(Rect r)
        {
            float maxX = Math.Max(0f, Screen.width - r.width);
            float maxY = Math.Max(0f, Screen.height - r.height);
            r.x = Mathf.Clamp(r.x, 0f, maxX);
            r.y = Mathf.Clamp(r.y, 0f, maxY);
            return r;
        }
    }
}
