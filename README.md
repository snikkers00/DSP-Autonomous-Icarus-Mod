# DSP Autonomous Icarus Mod (Phase 1 — MVP)

Remote planetary factory construction and `Mining Machine (Mk.I)` vein-snapped mining dispatch for *Dyson Sphere Program* (`0.10.35.29659`), built for **BepInEx `5.4.17`** and **`CommonAPI-DSPModSave` `1.2.2`**.

---

## Phase 1 Features

- **Source Hub Planet (All ILS) Material Verification & Atomic Deduction:**
  - Pick any non-Gas-Giant planet as your active **Source Hub**. Required building items + Foundations (`1131`) are aggregated across **all Interstellar Logistics Stations (ILS)** (`isStellar && !isCollector && !isVeinCollector`; PLS, Storage Boxes, Orbital Collectors, and Mk.II Vein Collectors are ignored).
  - Orders stay `Queued` (unreserved) until **100%** of required items and net Soil Pile exist simultaneously, then deduct atomically on the main thread with full rollback on short read.
  - Cancelled or failed mid-transit orders refund back to hub ILS stations with automatic fallback to a **Claimable Refund Escrow Buffer** (claimable to Icarus inventory or Hub ILS) if stations are full, reconfigured, or demolished.
- **Recursive `IcarusTemplates` Discovery & Immutable Snapshots:**
  - Scans `Dyson Sphere Program\Blueprint\IcarusTemplates\` recursively (via `GameConfig.blueprintFolder` with `MyDocuments` fallback for OneDrive and Proton/Wine), silently ignores non-blueprint `.txt` files, preserves relative subfolder paths in ASCII order, and captures an immutable GZip + SHA-256 compressed snapshot at queue time.
- **`Mining Machine (Mk.I)` Vein-Pool Snapping & Open-Grid Allocator:**
  - For mining orders, pick a solid ore type (excluding Oil) and the solver snaps to the nearest unmined `veinGroup` on the target planet using DSP's native `MinerComponent.IsTargetVeinInRange` geometry (accepting partial/imperfect node coverage for early-game use).
  - Non-mining blueprints automatically allocate a non-overlapping open grid slot accounting for east-west latitude compression away from the equator, avoiding existing entities and mineral veins.
- **Auto-Foundations, Soil Pile (`sandCount`) Check & Exposed Veins:**
  - Computes Foundation (`1131`) count and net Soil Pile (`sandCount`) gain/spend on unloaded or loaded target planets using `0.10.35.29659` terrain heightfield math.
  - Cleanly rejects orders on Soil Pile deficit (never going negative) and always leaves mineral veins **exposed** (`veinBuried = false`).
- **Chunked Main-Thread Unloaded `PlanetFactory` Stamping & Parameter Restore:**
  - Drives transit countdowns strictly via `GameMain.gameTick` (respecting pauses and game speed).
  - Stamps blueprints directly onto unloaded `PlanetFactory` data structures in configurable per-frame chunks (default `16` buildings/frame), wiring belts, splitters, sorters, power grids, `Mk.I` vein bindings, and building parameters (recipes, ILS/PLS filters & supply/demand modes, sorter filters, splitter priorities, belt icons) without auto-pulling Drones, Vessels, Warpers, or starter fuel.
- **Input-Isolated IMGUI Window & Safe Persistence:**
  - Lightweight IMGUI panel (default hotkey **`F8`**) blocking clicks, wheel zoom, camera movement, and typing from leaking into DSP, with clean teardown on scene changes.
  - Persists queued/in-transit orders, immutable snapshots, reserved footprints, and Escrow buffer via **`CommonAPI-DSPModSave` `1.2.2`** (`.moddsv` companion file; vanilla `.dsv` chunks are never modified) plus a pre-save stamp flush on `GameSave.SaveCurrentGame`.

> **Target Save Profile (Phase 1):** Peaceful / Dark-Fog-disabled saves on DSP `0.10.35.29659` (recommended `>= 0.10.35.29131` for `PlatformSystem` stability). Gas Giants are cleanly rejected as Source Hubs and Build Targets.

---

## Installation

### Runtime Dependencies
- *Dyson Sphere Program* `0.10.35.29659` (or compatible `0.10.35.29131+`)
- [`xiaoye97-BepInEx` `5.4.17`](https://thunderstore.io/c/dyson-sphere-program/p/xiaoye97/BepInEx/)
- [`CommonAPI-DSPModSave` `1.2.2`](https://thunderstore.io/c/dyson-sphere-program/p/CommonAPI/DSPModSave/)

### Option A — Thunderstore / r2modman Local Import
1. Build the Thunderstore zip (`./packaging/thunderstore/package.sh` on Linux/WSL, or zip `manifest.json`, `README.md`, `icon.png`, and `plugins/AutonomousIcarus.dll`).
2. In **r2modman** / **Thunderstore Mod Manager**, ensure `xiaoye97-BepInEx 5.4.17` and `CommonAPI-DSPModSave 1.2.2` are installed.
3. Go to **Settings → Import local mod** and select `dist/snikkers00-AutonomousIcarus-0.1.0.zip`.

### Option B — Build & Auto-Deploy Directly on Windows
Requires the [.NET 8+ SDK](https://dotnet.microsoft.com/download):

```powershell
dotnet build src\AutonomousIcarus\AutonomousIcarus.csproj -c Release `
  -p:DspGameDir="C:\Program Files (x86)\Steam\steamapps\common\Dyson Sphere Program"
```

When `-p:DspGameDir` is provided and exists, MSBuild automatically copies `AutonomousIcarus.dll` into:
`$(DspGameDir)\BepInEx\plugins\AutonomousIcarus\AutonomousIcarus.dll`

*(When `$(DspGameDir)` is omitted — such as on Linux CI/VMs — the deploy step is skipped cleanly.)*

### Blueprint Templates Folder
Place your DSP blueprint `.txt` files (nested subfolders supported) into:
```text
%USERPROFILE%\Documents\Dyson Sphere Program\Blueprint\IcarusTemplates\
```
Recommended Phase 1 starter templates use renewable power (Wind Turbines / Solar Panels) so stamped factories start operating immediately without fuel.

---

## Configuration

Generated after first launch at `BepInEx\config\com.snikkers00.autonomousicarus.cfg`:

| Key | Default | Description |
| --- | --- | --- |
| `UI.ToggleWindowHotkey` | `F8` | Hotkey to toggle the Remote Ops IMGUI panel. |
| `Gameplay.BypassMassConstructionCap` | `true` | Bypass vanilla Mass Construction facility limits for remote orders only (never mutates vanilla save limits). |
| `Timing.FixedTransitTicks` | `1800` | Fixed Phase 1 transit countdown in `GameMain.gameTick` units (`60` ticks = `1s`; default `30s`). |
| `Performance.BuildingsPerFrame` | `16` | Chunk budget (`4–64`) stamped per frame during unloaded stamping. |
| `Performance.MaxBlueprintBuildings` | `2000` | Soft Phase 1 building count ceiling per order. |
| `Performance.QueueEvalIntervalTicks` | `30` | Tick interval between `Queued` order ILS stock checks. |

---

## Building & Testing (Linux / Windows)

```bash
# Compile net472 mod DLL (0 warnings, 0 errors)
dotnet build src/AutonomousIcarus/AutonomousIcarus.csproj -c Release

# Run pure-C# Core xUnit test suite (20 tests)
dotnet test tests/AutonomousIcarus.Tests/AutonomousIcarus.Tests.csproj -c Release

# Build Thunderstore zip -> dist/snikkers00-AutonomousIcarus-0.1.0.zip
./packaging/thunderstore/package.sh
```

---

## In-Game Verification Checklist (Peaceful Save)

1. **Install & Load:** Launch DSP `0.10.35.29659` with BepInEx `5.4.17` + `CommonAPI-DSPModSave 1.2.2`; confirm `0` Harmony/load errors in `BepInEx/LogOutput.log`.
2. **UI & Input Isolation:** Press **`F8`**; verify clicks, wheel scroll, window dragging, and typing in the template filter do not zoom/pan the camera or trigger build hotkeys. Verify Return to Title closes the window cleanly.
3. **Recursive Scanner & Snapshot:** Add nested templates (smelting + `Mk.I` mining) plus a plain `notes.txt` and truncated `.txt` to `IcarusTemplates\`. Confirm ASCII relative-path listing, `notes.txt` ignored, corrupt file skipped cleanly, and deleting a `.txt` mid-transit does not break an active order.
4. **Hub ILS Aggregation & Soil Pile Check:** Split required items + Foundations (`1131`) across 2 ILS stations on Planet 1 (confirm PLS/Storage Boxes are ignored and Gas Giants are excluded). Use **Preview Site / Soil** targeting unloaded Planet 2; confirm Soil Pile deficit keeps the order queued without going negative, and supplying 100% stock deducts atomically.
5. **Tick Clock & Save/Reload:** Pause the game and confirm the `InTransit` tick countdown freezes. Save, Save As to a second slot, quit to menu, and reload — confirm exact remaining ticks, snapshots, reserved footprints, and Escrow buffer survive identically.
6. **Arrival & Planet 2 Inspection:** Let both orders reach `Completed` (smooth frame times, `0` console exceptions), then fly to Planet 2 and verify buildings, Foundations, **exposed veins**, power grids, belts/splitters/sorters, recipes/filters, and `Mk.I` mining output are all operating.
7. **Cancel & Escrow Claim:** Queue another order, wait for `InTransit`, demolish or fill hub ILS stations, then click **Cancel** — verify 100% overflow appears in the **Escrow** tab and transfers cleanly via **To Icarus** or **To Hub ILS**.
