# AGENTS.md — Implementation Guardrails

These rules govern all AI-assisted implementation work for **DSP Autonomous Icarus Mod**. Follow them strictly before writing code, modifying project files, or running builds.

## 1. Role & Ownership Boundary
- **Owned by Antigravity:** Implementation, local *Dyson Sphere Program* (DSP) assembly inspection, tech stack selection/verification, C# coding, Harmony patching, `dotnet build` loops, and technical testing only.
- **Strictly out of scope:** Do **NOT** invent new gameplay features, alter phase boundaries, change the roadmap, or start Phase 2–4 work (`IcarusProbe` proxy 3D meshes, autonomous FSM roles, Dark Fog targeting patches, self-replication, LLM comms logs, or Nebula multiplayer integration).
- **Escalation rule:** If you discover a game-engine limitation that affects a planned feature or UX decision, **STOP** and report the constraint clearly in plain language so it can be tracked and decided externally in the Master Design Doc.

## 2. Target Environment & Toolchain
- **Game:** *Dyson Sphere Program* `0.10.35.x` (verify the exact installed build version on disk before patching).
- **Mod Loader:** BepInEx `5.4.17` (Thunderstore `xiaoye97-BepInEx` ecosystem) + HarmonyX.
- **Target Framework:** `.NET Framework 4.7.2` (`net472`) class library compiled against publicized DSP game DLLs (verify the exact local NuGet / DLL reference setup during `/plan`).
- **Game-internal isolation:** Wrap direct DSP/Unity calls behind a thin adapter layer to reduce breakage across `0.10.35.x` patches.

## 3. Safety & Save-File Rules
- **Save integrity:** Do **NOT** mutate vanilla `Player` binary save chunks or corrupt core DSP save files. Use hard dependency `CommonAPI-DSPModSave` (`1.2.2`, `IModCanSave`) so mod state stays embedded cleanly inside `.dsv` saves (consistent across Save As and autosaves).
- **ILS slots:** Do **NOT** modify vanilla ILS slot counts (hardcoded 5-slot assumptions break UI/blueprints/compatibility) without explicit approval in the Master Design Doc.
- **Licensing & assets:** Do **NOT** ship copyrighted game assets or third-party GPL-3.0 source code (e.g., Nebula) directly inside this repo without explicit approval.
- **Blueprint templates:** Read blueprint templates from DSP's standard `Blueprint\IcarusTemplates\` folder without modifying or deleting the user's saved `.txt` files.

## 4. Build & Verification Discipline
- Every code milestone must end with a clean `dotnet build` (`0` errors) and documented in-game verification steps.
- Keep `max_retries` tight when debugging compiler or patch errors; if a single failure persists after targeted inspection and retry, stop and ask for human review rather than thrashing.
