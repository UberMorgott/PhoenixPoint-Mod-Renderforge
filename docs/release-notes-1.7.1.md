# Renderforge 1.7.1

Compatibility patch release for **Terror from the Void (TFTV)** and other Harmony mods.

## Fixes

- **Preserve `TacticalMap.IgnoreNonVisibleActors` postfixes** (`PerfGcTactical`): `ViewerIgnoreFilter.Evaluate` now calls `TacticalMap.IgnoreNonVisibleActors(_viewer, r)` instead of inlining the vanilla check, keeping zero-GC delegate caching while letting mod postfixes run (fixes LOF, damage preview, and free-aim part picking through Synedrion open stair ramps and wire-fence cutout holes in TFTV).
- **Lower Harmony prefix priority on replacement patches** (`PerfGcTactical`, `PerfAiBoost`): added `[HarmonyPriority(Priority.Low)]` to the replacement `Prefix` methods on `TacticalMap.IgnoreMeAndNonVisibleActors`, `AIFaction.EvaluateTargets`, `AIUtil.GetShootTargetsWithScores`, and `DamagePayload.CalculateDamageResultForAiTarget` so other mods' prefixes (such as TFTV AI scouting, shot memoization, and armour-based AI hit-chance scoring) always run first regardless of mod load order.

## Verification

- **Unit & regression tests**: `116/116` passing (`tests\Renderforge.Tests`).
- **Quality gate**: `qgate` passing.
