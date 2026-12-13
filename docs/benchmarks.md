# Model benchmarks

[Overview](../README.md) · [Model architecture](model.md) · [Decision loop](README.md) · [Observations](observation.md)

Every bundled release is certified in the standalone [RimWorld Combat Simulator](https://github.com/Pernasua/rimworld-combat-ml) before packaging, with greedy action selection across paired seats (both defender/west and attacker/east on every symmetric or two-sided scenario), held-out evaluation seeds, head-to-head series against prior champions, calibrated win-predictor holdouts, and exact FP32-to-C# inference parity checks.

## Summary of bundled releases

| Benchmark | [Vanilla Gear v6.6](../Models/brain_vanilla_v4/model.json) | [Combat Extended Gear v6.5](../Models/brain_ce_v4/model.json) |
| --- | ---: | ---: |
| Input schema | `v4_gear` (v12) | `v4_ce_gear` (v13) |
| Paired gate vs RimWorld AI | **71.4%** (700 / 980, 25 scenarios, 4 timeouts) | **64.2%** (398 / 620, 16 scenarios, 34 timeouts) |
| Held-out Unseen-1000 vs RimWorld AI | **73.9%** (543 / 735, 15 unseen seeds, 4 timeouts) | **69.0%** (321 / 465, 15 unseen seeds, 19 timeouts) |
| Head-to-head vs previous release | **52.9%** vs v6.5 (296 / 560, 1 timeout) | **53.5%** vs v6.3 (214 / 400) |
| Win predictor holdout AUC | **0.8534** (53,145 frames) | **0.8302** (50,990 frames) |
| Win predictor holdout ECE (10-bin) | **0.0313** | **0.0282** |
| Win predictor holdout accuracy | **76.9%** (Brier skill +36.0%) | **75.0%** (Brier skill +31.8%) |
| C# actor parity (greedy match) | **320 / 320** (8 scenarios) | **280 / 280** (7 scenarios) |

## Vanilla Gear v6.6

Trained with pure reinforcement learning (KL-matched SPO + 51-bin BRC HL-Gauss critic) against a 14-champion Hall of Fame plus RimWorld's native AI, followed by a late-cosine two-checkpoint weight soup (`cos = 0.999998`).

### Paired gate vs RimWorld Vanilla AI (25 scenarios, 20 seeds each)

Each two-sided scenario plays 40 fights (20 as defender/west, 20 as attacker/east); `raid_manhunter_pack` plays 20 fights as colony defender.

| Scenario | Overall | Defender / West | Attacker / East | Timeouts |
| --- | ---: | ---: | ---: | ---: |
| `squad_4v4_full_suite` | **95.0%** (38/40) | 90.0% (18/20) | 100.0% (20/20) | 1 |
| `raid_killbox_8v5` | **92.5%** (37/40) | 95.0% (19/20) | 90.0% (18/20) | 0 |
| `raid_bunker_6v4` | **87.5%** (35/40) | 75.0% (15/20) | 100.0% (20/20) | 0 |
| `raid_armory_suitup` | **85.0%** (34/40) | 95.0% (19/20) | 75.0% (15/20) | 0 |
| `raid_orbital_breach` | **82.5%** (33/40) | 65.0% (13/20) | 100.0% (20/20) | 0 |
| `squad_4v4_rooms` | **82.5%** (33/40) | 90.0% (18/20) | 75.0% (15/20) | 1 |
| `mixed_mechanitor_skirmish` | **82.5%** (33/40) | 90.0% (18/20) | 75.0% (15/20) | 0 |
| `raid_killbox_full_suite` | **80.0%** (32/40) | 100.0% (20/20) | 60.0% (12/20) | 0 |
| `raid_power_grid_killbox_hidden` | **77.5%** (31/40) | 55.0% (11/20) | 100.0% (20/20) | 0 |
| `raid_bunker_imperials` | **75.0%** (30/40) | 95.0% (19/20) | 55.0% (11/20) | 0 |
| `squad_2v2_walls` | **72.5%** (29/40) | 75.0% (15/20) | 70.0% (14/20) | 0 |
| `raid_6_vs_4_colonists` | **72.5%** (29/40) | 80.0% (16/20) | 65.0% (13/20) | 0 |
| `team_8v8_chokepoint` | **70.0%** (28/40) | 70.0% (14/20) | 70.0% (14/20) | 0 |
| `raid_walls_outlanders` | **70.0%** (28/40) | 65.0% (13/20) | 75.0% (15/20) | 0 |
| `raid_power_grid_killbox` | **70.0%** (28/40) | 50.0% (10/20) | 90.0% (18/20) | 0 |
| `cqb_center_drop` | **67.5%** (27/40) | 80.0% (16/20) | 55.0% (11/20) | 0 |
| `raid_orbital_ebon_hawk` | **67.5%** (27/40) | 45.0% (9/20) | 90.0% (18/20) | 0 |
| `raid_firebase_mortars` | **65.0%** (26/40) | 85.0% (17/20) | 45.0% (9/20) | 0 |
| `raid_large_corner_fortress` | **62.5%** (25/40) | 65.0% (13/20) | 60.0% (12/20) | 0 |
| `mech_cluster_skirmish` | **62.5%** (25/40) | 65.0% (13/20) | 60.0% (12/20) | 2 |
| `duel_cover` | **60.0%** (24/40) | 65.0% (13/20) | 55.0% (11/20) | 0 |
| `raid_mortar_battery` | **57.5%** (23/40) | 20.0% (4/20) | 95.0% (19/20) | 0 |
| `duel_pistols` | **50.0%** (20/40) | 55.0% (11/20) | 45.0% (9/20) | 0 |
| `raid_killbox_tribals` | **45.0%** (18/40) | 55.0% (11/20) | 35.0% (7/20) | 0 |
| `raid_manhunter_pack` | **35.0%** (7/20) | 35.0% (7/20) | — | 0 |
| **Total (25 scenarios)** | **71.4%** (700/980) | | | **4** |

### Head-to-head vs Vanilla Gear v6.5 (14 scenarios, 560 fights)

- **All 14 scenarios:** **52.9%** (296 / 560, 1 timeout)
- **Core 12 scenarios:** **54.0%** (259 / 480, 1 timeout)
- Notable gains: `squad_4v4_full_suite` 70.0% (28/40), `squad_4v4_rooms` 67.5% (27/40), `raid_orbital_breach` 67.5% (27/40), `raid_power_grid_killbox` 62.5% (25/40), `team_8v8_chokepoint` 60.0% (24/40).

### Win predictor (`v5_geo`, 4,096 episodes, 53,145 holdout frames)

| Phase | Frames | AUC | ECE (10-bin) | Brier | Accuracy |
| --- | ---: | ---: | ---: | ---: | ---: |
| Early (tick < 600) | 13,745 | 0.7691 | 0.0289 | 0.1918 | 70.8% |
| Mid (600–1,799) | 21,316 | 0.8764 | 0.0273 | 0.1399 | 79.2% |
| Late (tick >= 1,800) | 18,084 | 0.8791 | 0.0389 | 0.1370 | 78.9% |
| **Overall holdout** | **53,145** | **0.8534** | **0.0313** | **0.1523** | **76.9%** |

## Combat Extended Gear v6.5

Trained with pure reinforcement learning (KL-matched SPO + 51-bin BRC HL-Gauss critic) over Combat Extended's ballistics, ammunition, reload, armor penetration, and suppression rules, followed by a late-cosine three-checkpoint weight soup (`min_cos = 0.999991`).

### Paired gate vs Combat Extended AI (16 scenarios, 20 seeds each)

| Scenario | Overall | Defender / West | Attacker / East | Timeouts |
| --- | ---: | ---: | ---: | ---: |
| `ce_raid_full_suite` | **92.5%** (37/40) | 95.0% (19/20) | 90.0% (18/20) | 0 |
| `ce_raid_power_grid_killbox` | **87.5%** (35/40) | 75.0% (15/20) | 100.0% (20/20) | 0 |
| `ce_raid_power_grid_killbox_hidden` | **82.5%** (33/40) | 75.0% (15/20) | 90.0% (18/20) | 0 |
| `ce_duel_cover` | **75.0%** (30/40) | 80.0% (16/20) | 70.0% (14/20) | 0 |
| `ce_raid_lantern_quay` | **75.0%** (30/40) | 85.0% (17/20) | 65.0% (13/20) | 0 |
| `ce_raid_embrasure_bunker` | **70.0%** (28/40) | 50.0% (10/20) | 90.0% (18/20) | 0 |
| `ce_mixed_mechanitor_skirmish` | **67.5%** (27/40) | 70.0% (14/20) | 65.0% (13/20) | 0 |
| `ce_squad_4v4_fireteam` | **65.0%** (26/40) | 75.0% (15/20) | 55.0% (11/20) | 0 |
| `ce_raid_orbital_ebon_hawk` | **62.5%** (25/40) | 95.0% (19/20) | 30.0% (6/20) | 10 |
| `ce_raid_large_corner_fortress` | **60.0%** (24/40) | 100.0% (20/20) | 20.0% (4/20) | 2 |
| `ce_raid_armory_suitup` | **60.0%** (24/40) | 100.0% (20/20) | 20.0% (4/20) | 2 |
| `ce_cqb_center_drop` | **57.5%** (23/40) | 55.0% (11/20) | 60.0% (12/20) | 1 |
| `ce_raid_manned_battery` | **50.0%** (20/40) | 45.0% (9/20) | 55.0% (11/20) | 0 |
| `ce_raid_manhunter_pack` | **50.0%** (10/20) | 50.0% (10/20) | — | 0 |
| `ce_raid_orbital_breach` | **45.0%** (18/40) | 80.0% (16/20) | 10.0% (2/20) | 3 |
| `ce_mech_skirmish` | **20.0%** (8/40) | 25.0% (5/20) | 15.0% (3/20) | 16 |
| **Total (16 scenarios)** | **64.2%** (398/620) | | | **34** |

### Head-to-head vs prior CE releases (10 scenarios, 400 fights each)

- **vs CE Gear v6.3:** **53.5%** (214 / 400; core 9: **53.9%**, 194 / 360)
- **vs CE Gear v6.1:** **52.0%** (208 / 400)
- **vs CE Gear v6.0:** **53.0%** (212 / 400)
- **vs CE Space v5.5:** **55.5%** (222 / 400)

### Win predictor (`v5_geo`, 4,096 episodes, 50,990 holdout frames)

| Phase | Frames | AUC | ECE (10-bin) | Brier | Accuracy |
| --- | ---: | ---: | ---: | ---: | ---: |
| Early (tick < 600) | 20,467 | 0.7783 | 0.0271 | 0.1874 | 71.1% |
| Mid (600–1,799) | 17,466 | 0.8247 | 0.0330 | 0.1660 | 74.4% |
| Late (tick >= 1,800) | 13,057 | 0.9045 | 0.0532 | 0.1277 | 81.7% |
| **Overall holdout** | **50,990** | **0.8302** | **0.0282** | **0.1648** | **75.0%** |

## Live RimWorld 1.7 large-raid performance

Measured on RimWorld 1.7.5028 (.NET 10, Intel Core i7-11700K, 32 GB RAM) with the background thread-pool observation and SIMD inference pipeline over 300 active combat ticks:

| Scenario | Ruleset | Pawns on map (peak controlled) | Brain Off (mean) | Brain On (mean) | Brain On (median) | Brain On (p95) |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 45v60 large raid (250 × 250) | Vanilla | 108 (60) | 2.96 ms/t | **4.71 ms/t** | 4.13 ms/t | 8.80 ms/t |
| Live colony save raid (250 × 250, 447 buildings) | Combat Extended | 195 (117) | 2.16 ms/t | **7.89 ms/t** | 6.96 ms/t | 12.78 ms/t |

Normal speed (60 ticks/second) has a 16.67 ms per-tick frame budget. Both runs stayed well inside normal-speed tick budget; in the Vanilla 45v60 run, Smarter Combat AI allocated 2.3× less managed memory per tick than RimWorld's vanilla AI (66.4 KB/t vs 155.7 KB/t).
