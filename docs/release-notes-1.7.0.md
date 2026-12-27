# Renderforge 1.7.0

Major performance, fast-boot, SDK upgrade, and stability release — 90+ fixes across the native D3D11/D3D12 shim, managed UI/ModSDK lifecycle, frame generation, and Phoenix Point engine hot paths.

**After updating, start the game, quit, and start it again.** The native part of the mod is replaced on the first launch and only loads on the next one (the mod log says `updated staged native shim (takes effect after restart)`).

## Updated vendor SDKs

- **NVIDIA DLSS**: `310.9.16`
- **NVIDIA Streamline**: `2.14.16` (DLSS-G `310.9.16`)
- **AMD FidelityFX**: `2.4.0` (Upscaler `4.1.2`, Frame Generation `4.0.2`)
- **Intel XeSS**: `3.0.2` (SR `2.0.2.68`, FG `1.3.1.78`, XeLL `1.3.2.10`)
- **NVIDIA Image Scaling (NIS)**: `1.0.3`

## New features

- **Engine & UI Performance Fixes** (`Performance fixes` under **Mods → Renderforge**, default **On**, toggles live without restart): 100% lossless visual parity across render, Tactical, Geoscape, loading/serialization, and AI turns, eliminating GC stutters and cutting CPU/frame-time spikes. Tested alongside TFTV and Multiplayer (`MP2`).
- **Fast-Boot & SSD Save Cache** (`Skip intro movies` under **Mods → Renderforge**, default **On**): bypasses vanilla's ~9.5 s unskippable intro lock and ~96 s unskipped startup cinematics (automatically defers to TFTV when TFTV is active), and persists a checksummed SSD metadata cache (`save-meta-v1.bin`) for `ManualSave` `.zsav` files so save-list scans finish in under a frame.
- **Opt-In 4K / Heavy-Scene Quality Knobs** (under **Mods → Renderforge**, default **Vanilla / Off**):
  - **Shadow cascades** (`Vanilla` / `Two`): caps directional shadow cascades to 2 for GPU-heavy 4K scenes.
  - **Fast bloom** (`Off` / `On`): switches Bloom from 13-tap to Unity's faster 4-tap box filter.

## Test bench & verified benchmarks (`Before → After`)

Hardware: **AMD Ryzen 7 9800X3D**, **NVIDIA GeForce RTX 5070 Ti 16 GB (Driver 617.14)**, **64 GB DDR5-6000 CL30**, **2560x1440 @ 239 Hz**, **Windows 11 LTSC 26100**, **Direct3D 12**.

| Benchmark | Before | After (`v1.7.0`) | Delta / Verification |
| --- | ---: | ---: | --- |
| Cold boot → Main Menu (vanilla/light, vs instant Esc spam) | 25.2 s (`modToReady` 11.8 s) | 12.9 s (`modToReady` 2.0 s; 9.56 s quiet) | **-48.9%** (1.96x); unskipped: 106.1 s → 9.56 s (**-91.0%**, 11.1x) |
| Save list scan (32 `.zsav`, 25 manual) | 427.8 ms engine | <1 frame (0.0 ms engine) | **3.88x** wall clock (`save-meta-v1.bin`) |
| Geoscape reload (`Geo → Tac → Geo`, 417 retained roots) | 16.6 s (quiet) / 22.5 s (loaded) | 8.5 s (quiet) / 9.8 s (loaded) | **-49.1%** quiet / **-56.3%** (2.29x) loaded |
| 100-actor AI turn (Nest, Turn 1) | 105.5 s (quiet) / 163.1 s (loaded) | 84.4 s (quiet) / 113.5 s (loaded) | **-20.0%** quiet / **-30.4%** loaded; Gen2 GC **-42%..-46%**, precalc **-54%..-79%** |
| Tactical stationary (1440p Native+Post) | 299.0 FPS (p99 9.04 ms) | 340.6 FPS (p99 3.93 ms) | **+13.9% FPS**, **-57% p99**, **0 GC**, alloc **-92%** (7.1 → 0.59 MB/s) |
| Tactical active pan+cycle (1440p DLSS Q) | 218.7 FPS (p99 18.1 ms, max 38.8 ms) | 252.1 FPS (p99 6.83 ms, max 14.1 ms) | **+15.3% FPS**, **-62% p99**, **-64% max**, **0 GC**, MAE **0.490** (control 0.471) |
| Geoscape (paused / flying + hover) | GC stutters, max 14.3 ms | **0 GC**, max 7.7 ms | **-46% max spike**, alloc **-85%..-95%**, MAE **1.32–1.74** (control 1.10–1.46) |
| Frame Generation (DXGI 239 Hz physical proof) | 60 FPS base | DLSS-G 2x 120 / 3x 180 / 4x 236; FSR-FG 2x 120; XeSS-FG 2x 120 FPS | Verified sub-frame motion interpolation; HUD diff **0.000–0.002** |

## Summary of 90+ fixes & optimizations

- **Native D3D11 / D3D12 & vendor runtimes**: upgraded to FFX 2.4.0, DLSS 310.9.16, and Streamline 2.14.16; fixed D3D12 DLSS HDR + AutoExposure handling, Streamline 2.14 queue cap, FSR 4.0.2 ML auto-selection, SceneStyle/Grade parity across providers, VRAM/watchdog edge cases, and hardened FSR-FG / XeSS-FG generation watchdogs; preserved floating-point precision in `Dlss_Timings` with `InvariantCulture` formatting.
- **Managed UI, overlay & ModSDK lifecycle**: resolved ModSDK compatibility and audit issues, switched startup to lazy initialization, eliminated hot-path and analyzer GC allocations across Renderforge, displayed achieved FG ratio in the benchmark overlay, and fixed Workshop VDF escaping and relative paths.
- **Engine, UI & GC performance overhaul**: zero-GC hot paths for Engine/Input, Tactical, Geoscape/Interception, UI trackers, tooltips, DynamicDecals, ColorGrading, MapObstructions, ObstructFader, Fracture, and I2.Loc; GPU DepthNormals/decals/SMAA/Bloom optimizations; loading/save LRU, bulk `byte[]` serialization fast paths, DefRepository indexing, and Geoscape root retention across `Geo → Tac → Geo` transitions; deterministic AI turn optimizations (visibility/cover caching, precalculation, async move targets, overwatch fast skips).
- **Fast-Boot & SSD save cache**: `Skip intro movies` short-circuits `IntroMovie` and `UIStateHomeScreenCutscene` while deferring cleanly to TFTV; checksummed `save-meta-v1.bin` caches eligible `ManualSave` headers on disk.

## Verification

- **Unit & regression tests**: `116/116` passing (`tests\Renderforge.Tests`).
- **Quality gate**: `qgate` passing.
- **Native D3D12 validation**: `dlss_probe` clean with `0` D3D12 debug layer messages.
- **Live game log audit**: `0` errors, `0` warnings, and `0` NREs across `171,817` `Player.log` lines over full A/B and cold-boot sessions.
