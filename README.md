# NO-Bridge (Nuclear Option 0.35 / Unity 6 Legacy Mod Compatibility Layer)

> **⚠️ AI Disclaimer:** Generative AI was used to assist with reverse-engineering diffs, C# shims, and documentation for this mod.

Universal compatibility layer (**Preloader Patcher + Runtime Harmony Bridge**) that lets **Nuclear Option 0.34 (Unity 2022.3)** C# plugins and **Blueprinter** addons run on **Nuclear Option 0.35 (Unity 6 / `6000.3.28f1`)** alongside new 0.35 mods.

---

## ✨ Features

- **Full `0.34 ↔ 0.35` API Compatibility (`NO035CompatPatcher.dll`)**
  - Restores removed 0.34 types (`RelaxedStabilityController`, `AoALimiter`, `LoadingFade`, `VehicleFormation`, `NetworkMap`, `RewiredSaveDataMigrator`, `ISyncedPart`, `MountedCargo`, `AIHeloTransportState.TransportDestination`, `MapLoader.SceneKey`).
  - Restores legacy fields & method signatures (`Loadout.weapons`, `AircraftParameters.loadouts`, `HardpointSet.weaponMount`, `Hardpoint.SpawnMount`, `Factory.SetFactory`, `Rearmer.Unit`, `UnitPart.id`/`onPartDetached`/`onParentDetached`, `SetInteriorSounds`, `Detach`, `Autopilot.AutoAim` parameter names, `RoadNetwork`, `WeaponChecker`, etc.).
  - Injects `UnityEngine.PhysicMaterial` shim & `Collider.sharedMaterial`/`material` in `UnityEngine.PhysicsModule.dll` for Unity 6 (fixes **KAR** wheels & terrain physics).
- **Unity 6 URP RenderGraph & Visual Fixes (`NO035CompatBridge.dll`)**
  - Auto-fixes legacy cockpit/MFD `RenderTexture`s missing depth buffers or exceeding screen width (prevents RenderGraph black-screen / stretched-sky crashes).
  - Repairs broken Unity 2022.3 shaders (`Hidden/InternalErrorShader`) and converts milky/foggy `_CameraOpaqueTexture` canopy glass shaders to clean transparent `URP/Lit`.
  - Repairs broken missile exhaust/smoke particle shaders (`URP/Particles/Unlit`).
- **Helicopter, Jet & Missile Runtime Fixes**
  - Initializes missing 0.35 `TurbineEngine.powerAltitudeCurve` & `RotorShaft` physics parameters (`torqueLimit`, `nominalPower`, `nominalRPM`, `frameSamples`, etc.) so 0.34 helicopters spool up and fly.
  - Creates missing `turbineSpoolAudio` / `turbineIntakeAudio` / `Afterburner` `AudioSource`s and fills missing jet, turbine, and missile audio clips from vanilla 0.35 assets.
  - Guards `SteamManager.CheckInit`, `Turret.FixedUpdate`, `JetNozzle+Afterburner.Run`, `AeroPart.CheckAttachment`, `FuelTank.FixedUpdate`, `StatusGauges.Refresh`, `UnitPart.AttachInfo.Strength`, and Blueprinter `MemberPathSetter` loadouts.
- **Dedicated Clean Diagnostic Log**
  - Writes `BepInEx\NO035Compat.log` on every launch with applied fixes and a deduplicated exception summary.

---

## 📥 Installation

### Option 1: Full Bundle (`NO-Bridge_v2.2.3_FullBundle.zip`) — Recommended
Includes **BepInEx 5.4.23.6 (Doorstop v4 for Unity 6)**, **Blueprinter 2.2.0**, and **NO-Bridge v2.2.3**.
1. Download `NO-Bridge_v2.2.3_FullBundle.zip` from [Releases](https://github.com/nonze-inz8/NO-Bridge/releases/latest).
2. Extract its contents directly into your `Nuclear Option` game folder (where `NuclearOption.exe` is located), **overwriting when asked** (your existing mods inside `BepInEx/plugins/` will not be touched).
3. Launch the game.

### Option 2: DLLs Only (`NO-Bridge_v2.2.3_DLLsOnly.zip`)
For users who already installed **BepInEx 5.4.23.3+ (Doorstop v4)** and **Blueprinter 2.2.0** themselves.
1. Make sure you have:
   - [BepInEx 5.4.23.6 (`win_x64`)](https://github.com/BepInEx/BepInEx/releases/latest) *(older Doorstop v3 / `18.4.1` packs cannot boot Unity 6)*
   - [Blueprinter 2.2.0+](https://github.com/nikkorap/NOBlueprinter-Releases/releases/tag/2.2.0)
2. Download `NO-Bridge_v2.2.3_DLLsOnly.zip` from [Releases](https://github.com/nonze-inz8/NO-Bridge/releases/latest).
3. Copy `BepInEx\patchers\NO035CompatPatcher.dll` → `Nuclear Option\BepInEx\patchers\`
4. Copy `BepInEx\plugins\NO035CompatBridge.dll` → `Nuclear Option\BepInEx\plugins\`

---

## 🛠️ Building from Source

Requires **.NET 8 SDK** (or Roslyn `csc.dll`) and Nuclear Option 0.35 + BepInEx 5.4.23.x assemblies.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -GameDir "D:\Steam\steamapps\common\Nuclear Option"
```

Outputs `NO035CompatPatcher.dll` and `NO035CompatBridge.dll` in the repository root.

---

## 📄 Credits & Links

- Repository: https://github.com/nonze-inz8/NO-Bridge
- Releases: https://github.com/nonze-inz8/NO-Bridge/releases/latest
- BepInEx 5: https://github.com/BepInEx/BepInEx
- Blueprinter 2.2.0: https://github.com/nikkorap/NOBlueprinter-Releases/releases/tag/2.2.0
- License: [MIT](LICENSE)
