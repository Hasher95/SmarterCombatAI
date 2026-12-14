# Model benchmarks

[Overview](../README.md) · [Model architecture](model.md) · [Decision loop](README.md) · [Observations](observation.md)

Every bundled release is certified in the standalone [RimWorld Combat Simulator](https://github.com/Pernasua/rimworld-combat-ml) before packaging, with greedy action selection across paired seats (both defender/west and attacker/east on every symmetric or two-sided scenario), held-out evaluation seeds, head-to-head series against prior champions, calibrated win-predictor holdouts, and exact FP32-to-C# inference parity checks.

## Summary of bundled releases

| Benchmark | [Vanilla Gear v6.6](../Models/brain_vanilla_v4/model.json) | [Combat Extended Gear v6.5](../Models/brain_ce_v4/model.json) |
| --- | ---: | ---: |
| Input schema | `v4_gear` (v12) | `v4_ce_gear` (v13) |
| Win rate vs the standard AI for each ruleset | **71.4%** (700 / 980, 25 scenarios, 4 timeouts) | **64.2%** (398 / 620, 16 scenarios, 34 timeouts) |
| Held-out Unseen-1000 vs RimWorld AI | **73.9%** (543 / 735, 15 unseen seeds, 4 timeouts) | **69.0%** (321 / 465, 15 unseen seeds, 19 timeouts) |
| Head-to-head vs Workshop v6.2 | **59.6%** (334/560) | **49.0%** (196/400) |
| Head-to-head vs previous GitHub model | **52.9%** vs v6.5 (296 / 560, 1 timeout) | **53.5%** vs v6.3 (214 / 400, 11 timeouts) |
| Win predictor holdout AUC | **0.8534** (53,145 frames) | **0.8302** (50,990 frames) |
| Win predictor holdout ECE (10-bin) | **0.0313** | **0.0282** |
| Win predictor holdout accuracy | **76.9%** (Brier skill +36.0%) | **75.0%** (Brier skill +31.8%) |
| C# actor parity (greedy match) | **320 / 320** (8 scenarios) | **280 / 280** (7 scenarios) |

## Head-to-head against Workshop v6.2

Each bundled champion faced its [v6.2 counterpart](https://github.com/Pernasua/SmarterCombatAI/tree/6b7d75adab1ae436801c16e95042b0abe1c70bbe/Models) on Unshackled. Each scenario used 20 seeds, with both models playing each side. Win rates include all fights, including those that reached the time limit.

- **Vanilla Gear v6.6** won **334 of 560** fights (59.6%). It won more than half in 13 of 14 scenarios and split the remaining scenario evenly.
- **CE Gear v6.5** won **196 of 400** fights (49.0%) across 10 scenarios under Combat Extended rules. Four fights reached the time limit.

### Vanilla Gear v6.6 against v6.2

| Scenario | Wins | Defender or west | Attacker or east | Timeouts |
| --- | ---: | ---: | ---: | ---: |
| duel_cover | 20/40 | 10/20 | 10/20 | 0 |
| squad_4v4_full_suite | 27/40 | 15/20 | 12/20 | 0 |
| squad_4v4_rooms | 23/40 | 16/20 | 7/20 | 0 |
| team_8v8_chokepoint | 25/40 | 13/20 | 12/20 | 0 |
| raid_bunker_imperials | 21/40 | 17/20 | 4/20 | 0 |
| raid_walls_outlanders | 23/40 | 10/20 | 13/20 | 0 |
| raid_killbox_full_suite | 22/40 | 12/20 | 10/20 | 0 |
| raid_power_grid_killbox | 22/40 | 7/20 | 15/20 | 0 |
| raid_power_grid_killbox_hidden | 24/40 | 7/20 | 17/20 | 0 |
| raid_firebase_mortars | 23/40 | 13/20 | 10/20 | 0 |
| raid_orbital_breach | 27/40 | 12/20 | 15/20 | 0 |
| raid_large_corner_fortress | 27/40 | 12/20 | 15/20 | 0 |
| raid_armory_suitup | 21/40 | 16/20 | 5/20 | 0 |
| mech_cluster_skirmish | 29/40 | 16/20 | 13/20 | 1 |
| **All scenarios** | 334/560 | 176/280 | 158/280 | 1 |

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
- **vs CE Gear v6.2:** **49.0%** (196 / 400, 4 timeouts)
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

## Live raid tests with Vanilla Gear v6.6

Average, median and 95th percentile times cover the whole simulation tick. Lower is faster.

| Raid size | Combat brain | Raiders | Average | Median | 95th percentile |
| --- | --- | ---: | ---: | ---: | ---: |
| Small, 600 points | Off | 7 | 0.44 ms | 0.20 ms | 0.56 ms |
| Small, 600 points | On | 7 | 0.59 ms | 0.24 ms | 1.36 ms |
| Large, 2 × 9,000 points | Off | 215 | 3.36 ms | 2.39 ms | 7.00 ms |
| Large, 2 × 9,000 points | On | 210 | 6.06 ms | 5.25 ms | 10.35 ms |

Each row shows one run of the release build in RimWorld 1.7 with Vanilla Gear v6.6 on an Intel Core i7-11700K with 32 GB of RAM. Each run used a fresh, flat 250 × 250 map with three colonists and measured 600 simulation ticks after 120 warmup ticks. Timings exclude setup and rendering. The same raid points can produce different groups.

### How much did the timings vary?

The first pass below ran before the fix for turning off colonist control while paused. Colonist control was off in both passes. The release run above repeated the four cases in reverse order. Background activity and raid composition can vary, so these runs do not isolate the effect of a code change.

| Raid size | Combat brain | Raiders | Average | Median | 95th percentile |
| --- | --- | ---: | ---: | ---: | ---: |
| Small, 600 points | Off | 7 | 0.36 ms | 0.17 ms | 0.51 ms |
| Small, 600 points | On | 7 | 0.97 ms | 0.44 ms | 2.09 ms |
| Large, 2 × 9,000 points | Off | 217 | 3.45 ms | 2.66 ms | 7.52 ms |
| Large, 2 × 9,000 points | On | 211 | 11.86 ms | 10.93 ms | 19.04 ms |

## Live RimWorld 1.7 large-raid performance

These earlier [performance tests](https://github.com/Pernasua/SmarterCombatAI/commit/eb19d7447d92b648ecd1bbfe77238d11cb7a8f1b) measured 300 active combat ticks in RimWorld 1.7.5028 on an Intel Core i7-11700K with 32 GB of RAM.

| Scenario | Ruleset | Pawns on map (peak controlled) | Brain Off (mean) | Brain On (mean) | Brain On (median) | Brain On (p95) |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 45v60 large raid (250 × 250) | Vanilla | 108 (60) | 2.96 ms/t | **4.71 ms/t** | 4.13 ms/t | 8.80 ms/t |
| Live colony save raid (250 × 250, 447 buildings) | Combat Extended | 195 (117) | 2.16 ms/t | **7.89 ms/t** | 6.96 ms/t | 12.78 ms/t |

Normal speed (60 ticks/second) has a 16.67 ms per-tick frame budget. Both runs stayed well inside normal-speed tick budget; in the Vanilla 45v60 run, Smarter Combat AI allocated 2.3× less managed memory per tick than RimWorld's vanilla AI (66.4 KB/t vs 155.7 KB/t).
