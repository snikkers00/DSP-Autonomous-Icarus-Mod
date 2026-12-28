using System;
using System.IO;
using AutonomousIcarus.Adapters;
using AutonomousIcarus.Config;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Core.Serialization;
using AutonomousIcarus.Core.Services;
using AutonomousIcarus.Patches;
using AutonomousIcarus.UI;
using BepInEx;
using crecheng.DSPModSave;
using HarmonyLib;
using UnityEngine;

namespace AutonomousIcarus
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInDependency(DSPModSavePlugin.MODGUID)]
    [ModSaveSettings(LoadOrder = LoadOrder.Postload)]
    public sealed class Plugin : BaseUnityPlugin, IModCanSave
    {
        public const string PluginGuid = "com.snikkers00.autonomousicarus";
        public const string PluginName = "Autonomous Icarus";
        public const string PluginVersion = "0.1.0";
        private const int MinimumRecommendedDspBuild = 29131;

        private Harmony _harmony;
        private ModConfig _config;
        private IRemoteOrderService _orderService;
        private RemoteOpsWindow _window;

        private void Awake()
        {
            _config = new ModConfig(Config);

            var clock = new GameClockAdapter();
            var planets = new PlanetDataAdapter();
            var blueprints = new FileSystemBlueprintRepository(msg => Logger.LogWarning(msg));
            var materials = new IlsMaterialSourceAdapter();
            var veinSolver = new Mk1VeinPlacementSolver();
            var anchorAllocator = new OpenGridAnchorAllocator();
            var terrainReform = new PlatformTerrainReformAdapter();
            var stamper = new UnloadedFactoryBlueprintStamper(msg => Logger.LogInfo(msg));
            blueprints.ScanTemplates();

            var options = new RemoteOrderServiceOptions
            {
                BypassMassConstructionCap = () => _config.BypassMassConstructionCap.Value,
                FixedTransitTicks = () => _config.FixedTransitTicks.Value,
                BuildingsPerFrame = () => _config.BuildingsPerFrame.Value,
                MaxBlueprintBuildings = () => _config.MaxBlueprintBuildings.Value,
                QueueEvalIntervalTicks = () => _config.QueueEvalIntervalTicks.Value
            };

            _orderService = new RemoteOrderService(
                clock,
                planets,
                blueprints,
                materials,
                veinSolver,
                anchorAllocator,
                terrainReform,
                stamper,
                options,
                msg => Logger.LogInfo(msg),
                msg => Logger.LogWarning(msg));

            _window = new RemoteOpsWindow(_orderService, blueprints, planets, materials, clock, veinSolver, anchorAllocator, terrainReform);

            GameLifecyclePatches.OnSimulationTick = tick => _orderService.Tick(tick);
            GameLifecyclePatches.OnBeforeSaveGame = () => _orderService.FlushActiveStampsForSave();
            GameLifecyclePatches.OnGameEnded = () => _window.ResetForSceneChange();

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(GameLifecyclePatches));
            _harmony.PatchAll(typeof(ImguiInputBlockPatch));
            _harmony.PatchAll(typeof(HeadlessStampGuardPatch));

            LogDspBuildCompatibility();
            Logger.LogInfo($"{PluginName} v{PluginVersion} initialized (DSPModSave Postload enabled).");
        }

        private void Update()
        {
            if (GameMain.data == null || !GameMain.isRunning)
            {
                return;
            }

            if (Input.GetKeyDown(_config.ToggleWindowHotkey.Value) && !VFInput.inputing)
            {
                _window.Toggle();
            }
        }

        private void OnGUI()
        {
            _window?.DrawOnGui();
        }

        private void OnDestroy()
        {
            GameLifecyclePatches.OnSimulationTick = null;
            GameLifecyclePatches.OnBeforeSaveGame = null;
            GameLifecyclePatches.OnGameEnded = null;
            ImguiInputBlockPatch.Reset();
            _harmony?.UnpatchSelf();
        }

        public void Export(BinaryWriter w)
        {
            try
            {
                SavePayload payload = _orderService.ExportState();
                SavePayloadSerializer.Write(w, payload);
            }
            catch (Exception ex)
            {
                Logger.LogError($"Failed exporting AutonomousIcarus save state: {ex}");
                throw;
            }
        }

        public void Import(BinaryReader r)
        {
            try
            {
                SavePayload payload = SavePayloadSerializer.Read(r);
                _orderService.ImportState(payload);
                Logger.LogInfo($"Loaded AutonomousIcarus state: {payload.Orders.Count} orders, {payload.EscrowBuffer.Count} escrow entries.");
            }
            catch (Exception ex)
            {
                Logger.LogError($"Failed importing AutonomousIcarus save state (resetting cleanly): {ex}");
                _orderService.ResetState();
            }
        }

        public void IntoOtherSave()
        {
            _orderService?.ResetState();
            _window?.ResetForSceneChange();
        }

        private void LogDspBuildCompatibility()
        {
            try
            {
                int build = GameConfig.build;
                if (build > 0 && build < MinimumRecommendedDspBuild)
                {
                    Logger.LogWarning(
                        $"Detected DSP build {build} (< {MinimumRecommendedDspBuild}). " +
                        "PlatformSystem.EnsureReformData may throw IndexOutOfRangeException on DSP 0.10.35.29057-29104; update to 0.10.35.29131+.");
                }
            }
            catch
            {
                // Ignore if GameConfig has not been initialized yet at Awake time.
            }
        }
    }
}
