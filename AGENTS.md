# AGENTS.md — Implementation Guardrails

These rules govern all AI-assisted implementation work for **DSP Autonomous Icarus Mod**. Follow them strictly before writing code, modifying project files, or running builds.

## 1. Role & Ownership Boundary
- **Owned by Antigravity:** Implementation, local *Dyson Sphere Program* (DSP) assembly inspection, tech stack selection/verification, C# coding, Harmony patching, `dotnet build` loops, and technical testing only.
- **Strictly out of scope:** Do **NOT** invent new gameplay features, alter phase boundaries, change the roadmap, or start Phase 2–4 work (`IcarusProbe` proxy 3D meshes, autonomous FSM roles, Dark Fog targeting patches, self-replication, LLM comms logs, or Nebula multiplayer integration).
- **Escalation rule:** If you discover a game-engine limitation that affects a planned feature or UX decision, **STOP** and report the constraint clearly in plain language so it can be tracked and decided externally in the Master Design Doc.

## 2. Target Environment & Toolchain
- **Game:** *Dyson Sphere Program* `0.10.35.x` (verify exact installed build version on disk before patching).
- **Mod Loader:** BepInEx `5.4.17` (Thunderstore `xiaoye97-BepInEx` ecosystem) + HarmonyX.
- **Target Framework:** `.NET Framework 4.7.2` (`net472`) class library compiled against publicized DSP game DLLs (exact package versions verified during `/plan`).
- **NuGet feeds:** Configure `NuGet.Config` with both `nuget.org` and `https://nuget.bepinex.dev/v3/index.json`.
- **Game libs:** Use `DysonSphereProgram.GameLibs` from `nuget.bepinex.dev` (e.g., `0.10.35.29659-r.0` or whichever `0.10.35.x` build matches the local Steam install — confirm the exact Steam build before coding). Note that `GameLibs` is stripped/publicized (signatures intact, method bodies stripped); if a milestone requires inspecting vanilla method *bodies* (e.g., `PlanetFactory` or `PlatformSystem` internals), ask the user to paste the decompiled snippet locally rather than guessing behavior or uploading full DLLs.
- **Exact package IDs & pins:**
  - `BepInEx.Core` pinned to `5.4.17` (do **NOT** pull BepInEx `6.x` prereleases).
  - `DysonSphereProgram.Modding.DSPModSave` (`1.2.x` NuGet package; Thunderstore runtime dependency remains `CommonAPI-DSPModSave` `1.2.2`).
  - `Microsoft.NETFramework.ReferenceAssemblies` (`1.0.3`, `PrivateAssets="all"`) so `net472` builds cleanly on Linux without a Windows targeting pack.
- **Optional Windows deploy hook (Option 3 hybrid):** Keep any copy-to-`BepInEx\plugins\` MSBuild step strictly conditional on an environment variable / property (e.g., `$(DspGameDir)`) so Linux VM builds skip deployment cleanly.
- **Game-internal isolation:** Wrap direct DSP/Unity calls behind a thin adapter layer to reduce breakage across `0.10.35.x` patches.

## 3. Safety & Save-File Rules
- **Save integrity:** Do **NOT** mutate vanilla `Player` binary save chunks or corrupt core DSP save files. Use hard dependency `CommonAPI-DSPModSave` (`1.2.2`, `IModCanSave`) so mod state stays embedded cleanly inside `.dsv` saves (consistent across Save As and autosaves).
- **ILS slots:** Do **NOT** modify vanilla ILS slot counts (hardcoded 5-slot assumptions break UI/blueprints/compatibility) without explicit approval in the Master Design Doc.
- **Licensing & assets:** Do **NOT** ship copyrighted game assets or third-party GPL-3.0 source code (e.g., Nebula) directly inside this repo without explicit approval.
- **Blueprint templates:** Read blueprint templates from DSP's standard `Blueprint\IcarusTemplates\` folder without modifying or deleting the user's saved `.txt` files.

## 4. Build & Verification Discipline
- Every code milestone must end with a clean `dotnet build` (`0` errors) and documented in-game verification steps.
- Keep `max_retries` tight when debugging compiler or patch errors; if a single failure persists after targeted inspection and retry, stop and ask for human review rather than thrashing.
