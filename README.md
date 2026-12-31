# AIO x UO Performance Suite

**AIO by SunKing, UO by Kindest**

Unified All-in-One `.tmlpatch` performance suite for **tML Pocket Launcher (`v0.2.1` – `v0.2.2.1+`)**, combining **UltraOptimizer (`v5.1.1.7`)** core engines with tuned optimization modules for major Terraria mods and low-RAM Android survival profiles.

- **Latest Package:** [`AIO_x_UO_v3.1.0.tmlpatch`](./AIO_x_UO_v3.1.0.tmlpatch)
- **Patch ID:** `d8300.aio.uo`
- **Version:** `3.1.0`
- **Compatibility:** tML Pocket Launcher `v0.2.1+` / `v0.2.2.1+` (`.NET 10`, Android)
- **Complete Settings Manuals (11 Cards / 144 Settings):**
  - 🇮🇩 Bahasa Indonesia: [`docs/AIO_x_UO_v3.1.0_Dokumentasi_ID.pdf`](./docs/AIO_x_UO_v3.1.0_Dokumentasi_ID.pdf)
  - 🇬🇧 English: [`docs/AIO_x_UO_v3.1.0_Documentation_EN.pdf`](./docs/AIO_x_UO_v3.1.0_Documentation_EN.pdf)

---

## Included Cards (11)

| Card | ID | Role | Description |
| :--- | :--- | :--- | :--- |
| **AIO CORE** | `core_uo` | Recommended Base | Cross-ALC thermal hub (`hub=v3`, `16` coordination flags, PR #34 custom FPS cap aware), Boss Light/Sound guards, deferred priority-950 NPC debuff & worm culling, Filter/Overlay/Sky `OnActivate` guards + **active Sandstorm/Blizzard weather overlay suppression during boss fights**, 16 glitch-free Background Parallax hooks, Environment caps, 4 Hz Targeted Hotspot Throttling, and `PatchHealth`. |
| **AIO SUB-CORE (Optional)** | `sub_core` | Optional Extra | Offloaded optional global performance engines: **circuit-breaker hardened Half-Res/75% Screen Shader RT** (UO `v5.1.1.3` parity, priority `-500`), **BossPreload v2** (worm-segment + boss-projectile indexing & budgeted idle Combat JIT Warmup, auto-off on `low_end`/LEC/LEF/LEW), PR #34-safe FrameSkip Anti-Spiral, Vanilla 1.4.4 `ParticleRenderer` `RestInPool()` cap, 24-ID essential-whitelist Dust Hide, CombatText suppress, Fast Plain-Text `ChatManager` bypass, O(1) `NPC.AnyNPCs`/`FindFirstNPC` cache, 60 Hz UI Layer-List cache, and friendly-only weapon/minion opacity. |
| **AIO 1: Calamity Mod + Infernum + UO** | `calamity` | Mod Module | Calamity core & engine optimizations, DoG zero-LINQ, `SeaPrismShaderDrawing` viewport-cached skip, live `CalamityClientConfig` sync, afterimage & adaptive boss sky guards, **full Infernum Mode (`InfernumMode`) optimizer** (SCal Phase-4 `FluidSimulator` leak fix, `HellLavaBackgroundSystem` bug fix, `ScreenEffectSystem` blur/flash guards, `Pixelation`/`DrawerManager`/`WaterScene`/`ShadowIllusion`/`ScreenOverlays` idle skips, `DrawBloomLineTelegraph` off-screen cull, `PrimitiveTrailCopy` reusable buffer, live `InfernumConfig` sync), and zero-double-hook stacking with `AIO LEC`. |
| **AIO 2: Calamity Overhaul + InnoVault** | `overhaul` | Mod Module | Full Overhaul + InnoVault (`v1.9.101` – `v1.9.107+`) rework: 6-arg `DrawBatch` stage pre-filter & zero-actor skip, `TileRebuildLoader` empty-flush guard, `RenderQualitySafety` zero-RT guard, `Onikiri` bloom/petal control, scoped melee sword-swing PRT throttle (keeps boss PRTs 100%), Brutal Boss fullscreen render & sky guards, live `CWRClientConfig` sync, and 4-tick RT leak fence. |
| **AIO 3: Wrath of the Gods + WoTM + Luminance** | `wotg` | Mod Module | Luminance & WOTG optimizations with Launcher `v0.2.2+` `LuminancePerfPatch` yielding, `GenesisGrassTargetManager` 8x MSAA RT viewport skip, `PetBlackHoleRenderer` O(1) idle skip, **UO `v5.1.1.5` `AvatarOtherworldyThornRenderManager` O(1) idle skip**, namespace-scoped `CustomSky` guards, **full Wrath of the Machines (`WoTM`) optimizer** (`HeatDistortion`, `CustomExoMechsSky`, Hades/Ares/ExoTwins RT cadence, Ares 12-tap `MotionBlurShader` strip preserving `DrawProjectiles`), and zero-double-hook stacking with `AIO LEW`. |
| **AIO 4: Fargo's Souls + Daybreak + DLC** | `fargo` | Mod Module | Direct-draw trail hooks, **Fargo `v2.0.0.17+` 4-arg `ParticleCore.GlobalParticleSystem` + legacy fallback**, metaball pool optimizations, bounded `CutTiles` guard (`adaptive`/`full`), live `FargowiltasSouls.Core.ClientConfig` sync, namespace-scoped Fargo + Fargo-Calamity DLC (`FargowiltasCrossmod`) sky guards, and zero-double-hook stacking with `AIO LEF`. |
| **AIO 5: Catalyst + Hunt + UO** | `catalyst` | Mod Module | Catalyst Nebula idle skips, closed-generic sky & intergelactic ring detours (strict MonoMod v25.4 safe), plus ported UO `v5.1.1.1`–`v5.1.1.5` **CalamityHunt (`v1.2.4+`)** `DefaultParticleRenderer` empty skip, `RestInPool()` cap, and **lossless `DarkSludge` (`DrawShapes`/`DrawSludge`) idle skip**. |
| **AIO LEC: Low-End Calamity (3-4GB RAM)** | `calamity_le` | Low-RAM Survival | Dedicated low-memory Calamity + lean Infernum survival with atomic-owner `LowRamGuard`, locked lean Calamity & Infernum configs, sky/afterimage stripping, and zero-double-hook stacking with `AIO 1`, `AIO LEF`, and `AIO LEW`. |
| **AIO LEF: Low-End Fargo's (3-4GB RAM)** | `fargo_lef` | Low-RAM Survival | Dedicated 3–4 GB RAM Fargo's Souls + Calamity-Fargo DLC survival module: atomic `LowRamGuard` (yields to `AIO LEC` if both enabled), locked lean Fargo `ClientConfig`, Daybreak direct-draw `RenderTrail`, bounded `BaseDeathray` `CutTiles` storm guard, Fargo `v2.0.0.17+` 4-arg `RestInPool()` particle cap preserving `HallowEnchantBarrierParticle`/`ScreamParticle`, metaball cap, and Fargo/DLC sky & RT stripping. |
| **AIO LEW: Low-End WOTG + WoTM (4-6GB RAM)** | `wotg_lew` | Low-RAM Survival | **NEW in v3.1.0.** Dedicated low-RAM/low-GPU survival card for Wrath of the Gods (`NoxusBoss`), Wrath of the Machines (`WoTM`), and `Luminance`: atomic `LowRamGuard` (default `1150 MiB`, `900 MiB` on `extreme_4gb`, yields to `AIO LEC`/`AIO LEF`), locked lean `WoTGConfig`, aggressive `Luminance`/`NoxusBoss`/`WoTM` RT & shader stripping (`TileTargetManagers`, `MistRenderingSystem`, `ArbitraryScreenDistortionSystem` queue-drain, `GenesisGrass`, `AvatarThorn`, `CosmicBackground` fractal downscale, `NamelessDeity` `0.25x` downscale, `WoTM` 20 Hz RT + Ares blur strip), Launcher `v0.2.2+` `LuminancePerfPatch` yielding, and bidirectional zero-double-hook stacking with `AIO 3`. |
| **AIO OC DEBUG (EXPERIMENTAL)** | `oc_debug` | Optional Tester/Push | Non-root Android performance push & benchmark profiler: overrides Hub + Launcher `AdpfPatch._ignoreHeadroomGovernor`, sends `GameplayUninterruptible` & bounded ADPF PowerHAL work-duration hints, pins main thread (`ThreadPriority.Highest` + Linux `sched_setaffinity`) to Big/Prime CPU cluster, sets `SustainedLowLatency` GC mode, and emits zero-alloc Avg / 1% / 0.1% Low FPS, P95/P99/Max ms, `Alloc MB/s`, and GC Gen0/1/2 diagnostics (now auditing `lew` status too). Cleanly restores all system states on unload. |

---

## Companion & Conflict Safety

- Automatically detects and cooperates with **tML Pocket Launcher `v0.2.2.1` `MobilePerfSuite`** (`CalamityPerfPatch`, `LuminancePerfPatch`, `OffscreenGoreCulling`, `ShaderWarmup`, `FramePacer` RTSS pacer, `TML_GAME_FRAME_RATE_CAP` PR #34 custom FPS cap, `MobilePerfTileBatching`, `MobilePerfInterfaceListPerTick`, `MobilePerfHideOtherPlayersAttacks`, and render-resolution scaling).
- Automatically yields overlapping hooks when **UltraOptimizer** is installed alongside across all 11 cards.
- Atomic cross-ALC ownership (`D8300AIO.Flags.v3`, `16` slots) ensures **zero duplicate hooks**, **single-owner `LowRamGuard`**, and **ref-counted `FlagDisablePreload`** across any stacking combination (`AIO CORE + AIO SUB-CORE + AIO 1 + AIO 3 + AIO 4 + AIO LEC + AIO LEF + AIO LEW`, in any load order).
- Zero `Terraria.Main.DoDraw` detours, zero compile-time `MonoMod` references, closed generic delegates (strict MonoMod v25.4 safe), zero boss projectile hiding, and full config/ADPF/affinity/GC restoration on `Dispose()`.

---

## Changelog

### v3.1.0
- **Expanded Suite (`10 → 11` Cards)** and upgraded shared cross-ALC flags (`D8300AIO.Flags.v3`: `12 → 16` slots) for `AIO LEW` (`FlagWotgBaseActive`, `FlagLowEndWotgActive`, `FlagWotgLewOwnsSharedHooks`, `RamOwnerLew = 3`).
- **NEW `AIO LEW: Low-End WOTG + WoTM (4-6GB RAM)` (`wotg_lew`):** Dedicated low-RAM/low-GPU survival card for `NoxusBoss` + `WoTM` + `Luminance` with atomic `LowRamGuard` (`900`/`1150`/`1300 MiB` profiles), locked lean `WoTGConfig` (cleanly restored on unload), aggressive WOTG/Luminance/WoTM shader & RT stripping, `0.25x` Nameless Deity sky downscale, `CosmicBackground` fractal downscale, and bidirectional zero-double-hook stacking with `AIO 3`.
- **Full `InfernumMode` Optimizer (`AIO 1` + lean strip in `AIO LEC`):** Fixes SCal Phase-4 `FluidSimulator` leak (`FireDrawer.ShouldUpdate = false`) and `HellLavaBackgroundSystem` `>= 0f` bug, guards `ScreenEffectSystem` blur/flashbang, adds empty/idle skips for `PixelationRenderTargetManager`, `WaterScene`, `DrawerManager`, `ShadowIllusionDrawSystem`, and `ScreenOverlaysSystem`, culls off-screen `DrawBloomLineTelegraph`, reuses `PrimitiveTrailCopy` trail buffer, and live-syncs `InfernumConfig`.
- **Full `WoTM` (Wrath of the Machines) Optimizer (`AIO 3` + strip in `AIO LEW`):** Optimizes `HeatDistortionSystem`, `CustomExoMechsSky`, Hades/Ares/ExoTwins RT update cadence (with guaranteed first-frame warmup), and strips Ares's 12-tap `MotionBlurShader` while preserving `DrawProjectiles`.
- **Ported UltraOptimizer `v5.1.1.2` – `v5.1.1.7` Updates:**
  - **Fargo `v2.0.0.17+` 4-arg Particle Hook** (`ParticleCore.GlobalParticleSystem.AddParticleToSystem(IParticle, DrawLayer, bool, bool)`) with important-flag respect, `RestInPool()` leak prevention, and legacy fallback (`AIO 4` & `AIO LEF`).
  - **`HalfResEffectRt` Circuit-Breaker** (`AIO SUB-CORE`):UO `v5.1.1.3` parity with `SpriteBatch` state tracking, fault latch, half-target disposal, and clean fallback.
  - **Lossless Idle Skips (`UO v5.1.1.5`):** `AvatarOtherworldyThornRenderManager.PrepareTarget` (`AIO 3` & `AIO LEW`) and `CalamityHunt` `DarkSludge.DrawShapes`/`DrawSludge` (`AIO 5`).
- **`AIO CORE` Active Weather Overlay Suppression:** Actively deactivates lingering `Sandstorm`, `Blizzard`, and `Slime` overlays during boss fights (instead of only intercepting future `OnActivate` calls) and stops immediately when combat ends.
- **`AIO SUB-CORE` `BossPreload v2`:** Indexes modded boss & worm-segment NPCs + boss projectiles and adds idle-only `<= 1.0 ms/tick` budgeted Combat JIT Warmup (capped at 64 methods, auto-off on `low_end`/LEC/LEF/LEW).
- Verified with **11/11 `.NET 10` Release DLL builds (0 warnings, 0 errors)**, **strict `CodePatchStore.kt` + `PatchOptions.kt` schema audit**, and **10/10 Multi-ALC Strict `MonoMod v25.4` integration scenarios** (including forward & reverse `AIO 3` + `AIO LEW` stacking and Triple-LE Mega-Stacking).

### v3.0.0
- **Expanded Suite (`7 → 10` Cards)** and upgraded shared cross-ALC hub to `D8300AIO.Hub.v3` (`24` int slots, `12` coordination flags) with full **tML Pocket Launcher `v0.2.2.1` (PR #34)** custom FPS cap & RTSS pacer awareness.
- Added `AIO SUB-CORE`, `AIO LEF`, `AIO OC DEBUG`, renamed `AIO LE` → `AIO LEC`, full `AIO 2` (Overhaul + InnoVault) rework, and UO `v5.1.1.1` updates.

### v2.0.1
- Fixed `System.FieldAccessException: Cannot set a constant field` in `EnvironmentAndFrameSkipOptimizer.ResolveFields()`.

### v2.0.0
- Updated for tML Pocket Launcher `v0.2.2+` and UltraOptimizer `v5.1.1.0` core engines.

---

## Reporting Issues

If you encounter a crash, bug, or FPS drop, please open an issue and include:
1. Device model, SoC/CPU, and RAM
2. tML Pocket Launcher version & enabled AIO cards
3. The `.zip` log exported from the launcher
