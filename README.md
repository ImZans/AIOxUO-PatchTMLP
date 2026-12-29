# AIO x UO Performance Suite

**AIO by SunKing, UO by Kindest**

Unified All-in-One `.tmlpatch` performance suite for **tML Pocket Launcher (`v0.2.1` – `v0.2.2+`)**, combining **UltraOptimizer (`v5.1.1.0`)** core engines with tuned optimization modules for major Terraria mods.

- **Latest Package:** [`AIO_x_UO_v2.0.1.tmlpatch`](./AIO_x_UO_v2.0.1.tmlpatch)
- **Patch ID:** `d8300.aio.uo`
- **Version:** `2.0.1`
- **Compatibility:** tML Pocket Launcher `v0.2.1+` / `v0.2.2+` (`.NET 10`, Android)

---

## Included Cards (7)

| Card | ID | Description |
| :--- | :--- | :--- |
| **AIO CORE** | `core_uo` | Master cross-ALC thermal hub (`hub=v2`), Boss Light/Sound guards, deferred priority-950 NPC debuff & worm culling, Filter/Overlay/Sky `OnActivate` guards, 16 glitch-free Background Parallax hooks, Half-Res/75% Screen Shader RT (auto-yields to Launcher v0.2.2 render scaling), 4 Hz Targeted Throttle, Budgeted Boss Preloader (auto-off on `low_end` / `AIO LE`), and `PatchHealth`. |
| **AIO 1: Calamity Mod + UO** | `calamity` | Calamity core & engine optimizations, DoG zero-LINQ, `SeaPrismShaderDrawing` viewport-cached skip, live `CalamityClientConfig` sync (clean restore on menu/exit), afterimage & adaptive boss sky guards. |
| **AIO 2: Calamity Overhaul + InnoVault** | `overhaul` | Particle & RT safety guards, weapon FX throttling, collection caching, and CPU hot-path reductions for Calamity Overhaul + InnoVault. |
| **AIO 3: Wrath of the Gods + Luminance** | `wotg` | Luminance & WOTG optimizations with Launcher v0.2.2 `LuminancePerfPatch` yielding, `GenesisGrassTargetManager` 8x MSAA RT viewport skip, `PetBlackHoleRenderer` O(1) idle skip, and namespace-scoped `CustomSky` guards. |
| **AIO 4: Fargo's Souls + Daybreak** | `fargo` | Direct-draw trail hooks, particle & metaball pool optimizations, and namespace-scoped boss sky guards for Fargo's Souls + Calamity-Fargo DLC. |
| **AIO 5: Catalyst Mod + UO** | `catalyst` | Nebula idle skips, closed-generic sky & intergelactic ring detours (strict MonoMod v25.4 safe), and automatic yield to UltraOptimizer. |
| **AIO LE: Low-End Calamity (3-4GB RAM)** | `calamity_le` | Dedicated low-memory Calamity survival module featuring `LowRamGuard`, locked lean Calamity config, sky/afterimage stripping, and safe stacking with `AIO 1` (zero double-hooks). |

---

## Companion & Conflict Safety

- Automatically detects and cooperates with **tML Pocket Launcher `MobilePerfSuite`** (`CalamityPerfPatch`, `LuminancePerfPatch`, `OffscreenGoreCulling`, `ShaderWarmup`, and render-resolution scaling).
- Automatically yields overlapping hooks when **UltraOptimizer** is installed alongside.
- Zero `Terraria.Main.DoDraw` detours, zero compile-time `MonoMod` references, and full state restoration on `Dispose()`.

---

## Changelog

### v2.0.1
- Fixed `System.FieldAccessException: Cannot set a constant field` in `EnvironmentAndFrameSkipOptimizer.ResolveFields()` by skipping literal and init-only fields (such as `const Terraria.Main.maxRain`).
- Verified across all 7 `.NET 10` Release DLL builds (0 warnings, 0 errors) and all 5 Multi-ALC Strict `MonoMod v25.4` test scenarios.

### v2.0.0
- Updated for tML Pocket Launcher `v0.2.2+` and UltraOptimizer `v5.1.1.0` core engines.
- Renamed main hub to **`AIO CORE`** and organized mod cards as **`AIO 1`** – **`AIO 5`** + new **`AIO LE`**.
- Added **`AIO LE: Low-End Calamity (3-4GB RAM)`** with `LowRamGuard` and zero-double-hook stacking with `AIO 1`.
- Added `HalfResEffectRtOptimizer` (priority `-500`, auto-yields to Launcher scaling & UO), `TargetedThrottleEngine` (4 Hz, 5 buckets), `BossPreloadOptimizer`, and `AioPatchHealth`.
- Added `SeaPrismShaderDrawing` skip, `CalamityClientConfigSync`, `GenesisGrassTargetManager` skip, and `PetBlackHoleRenderer` idle skip.
- Migrated Catalyst detours to closed static generic delegates and namespace-scoped all `CustomSky` scanners.

---

## Reporting Issues

If you encounter a crash, bug, or FPS drop, please open an issue and include:
1. Device model, SoC/CPU, and RAM
2. tML Pocket Launcher version & enabled AIO cards
3. The `.zip` log exported from the launcher
