# Model benchmarks

[Overview](../README.md) · [Model architecture](model.md) · [Decision loop](README.md) · [Observations](observation.md)

## How often does the model win?

The [RimWorld Combat Simulator](https://github.com/Pernasua/rimworld-combat-ml) pits each model against the standard AI under its own ruleset. The model uses Unshackled and always picks its highest-scoring legal action. The results describe these simulated fights. A colony’s layout, equipment and difficulty settings can change the outcome in a save.

| Benchmark | [Vanilla Gear v6.9](../Models/brain_vanilla_v4/model.json) | [Combat Extended Gear v6.5](../Models/brain_ce_v4/model.json) |
| --- | ---: | ---: |
| Standard AI, 20 seeds | **73.5%** (720/980) | **64.2%** (398/620) |
| Held-out seeds, 15 per scenario | **76.2%** (560/735) | **69.0%** (321/465) |
| Timeouts, standard / held-out | 16 / 6 | 34 / 19 |
| C# decisions matching the FP32 trainer | 320/320 across 8 scenarios | 280/280 across 7 scenarios |
| Win predictor holdout AUC | 0.8409 | 0.8302 |
| Calibration error, 10 bins | 0.0310 | 0.0282 |
| Win predictor accuracy | 76.2% on 52,361 frames | 75.0% on 50,990 frames |

Each seed produces two fights with the model playing both sides in turn. Manhunter packs have only a defender run. Timeouts count toward the total. The held-out run repeats the scenarios with seeds starting at 1,000.

The vanilla results use FP32, the precision used by the C# mod. A separate Metal BF16 run won 725/980 fights (74.0%) with 15 timeouts. The CE results use BF16. The mod runs both actors on the CPU.

## Vanilla Gear v6.9

The 25 scenarios below cover small skirmishes, raids, mechanoids and mixed groups. The two side columns show wins out of fights played on that side.

| Scenario | Win rate | Defender / West | Attacker / East | Timeouts |
| --- | ---: | ---: | ---: | ---: |
| `squad_4v4_full_suite` | **97.5%** (39/40) | 20/20 | 19/20 | 0 |
| `raid_bunker_6v4` | **92.5%** (37/40) | 17/20 | 20/20 | 0 |
| `raid_armory_suitup` | **92.5%** (37/40) | 20/20 | 17/20 | 0 |
| `mixed_mechanitor_skirmish` | **90.0%** (36/40) | 18/20 | 18/20 | 0 |
| `raid_killbox_full_suite` | **87.5%** (35/40) | 19/20 | 16/20 | 0 |
| `mech_cluster_skirmish` | **85.0%** (34/40) | 16/20 | 18/20 | 0 |
| `squad_4v4_rooms` | **80.0%** (32/40) | 16/20 | 16/20 | 0 |
| `raid_bunker_imperials` | **80.0%** (32/40) | 19/20 | 13/20 | 1 |
| `raid_power_grid_killbox` | **80.0%** (32/40) | 12/20 | 20/20 | 0 |
| `raid_orbital_breach` | **77.5%** (31/40) | 12/20 | 19/20 | 0 |
| `raid_power_grid_killbox_hidden` | **75.0%** (30/40) | 11/20 | 19/20 | 0 |
| `raid_6_vs_4_colonists` | **72.5%** (29/40) | 17/20 | 12/20 | 0 |
| `raid_killbox_8v5` | **72.5%** (29/40) | 11/20 | 18/20 | 0 |
| `raid_walls_outlanders` | **72.5%** (29/40) | 12/20 | 17/20 | 0 |
| `cqb_center_drop` | **70.0%** (28/40) | 18/20 | 10/20 | 0 |
| `team_8v8_chokepoint` | **67.5%** (27/40) | 15/20 | 12/20 | 0 |
| `raid_orbital_ebon_hawk` | **67.5%** (27/40) | 9/20 | 18/20 | 0 |
| `squad_2v2_walls` | **65.0%** (26/40) | 13/20 | 13/20 | 1 |
| `raid_firebase_mortars` | **65.0%** (26/40) | 19/20 | 7/20 | 1 |
| `raid_large_corner_fortress` | **65.0%** (26/40) | 14/20 | 12/20 | 1 |
| `duel_cover` | **60.0%** (24/40) | 13/20 | 11/20 | 1 |
| `raid_mortar_battery` | **60.0%** (24/40) | 4/20 | 20/20 | 0 |
| `raid_killbox_tribals` | **55.0%** (22/40) | 14/20 | 8/20 | 11 |
| `duel_pistols` | **52.5%** (21/40) | 10/20 | 11/20 | 0 |
| `raid_manhunter_pack` | **35.0%** (7/20) | 7/20 | N/A | 0 |
| **Total** | **73.5%** (720/980) | 356/500 | 364/480 | **16** |

The [win predictor](model.md) estimates each side’s chances independently of the action choice. On the vanilla holdout it scored 0.1566 on the Brier scale, a 32.8% improvement over the constant baseline. Lower Brier scores mean the probabilities were closer to the actual outcomes.

## Combat Extended Gear v6.5

These 16 scenarios use Combat Extended rules for ammunition, reloads, armor and suppression.

| Scenario | Win rate | Defender / West | Attacker / East | Timeouts |
| --- | ---: | ---: | ---: | ---: |
| `ce_raid_full_suite` | **92.5%** (37/40) | 19/20 | 18/20 | 0 |
| `ce_raid_power_grid_killbox` | **87.5%** (35/40) | 15/20 | 20/20 | 0 |
| `ce_raid_power_grid_killbox_hidden` | **82.5%** (33/40) | 15/20 | 18/20 | 0 |
| `ce_duel_cover` | **75.0%** (30/40) | 16/20 | 14/20 | 0 |
| `ce_raid_lantern_quay` | **75.0%** (30/40) | 17/20 | 13/20 | 0 |
| `ce_raid_embrasure_bunker` | **70.0%** (28/40) | 10/20 | 18/20 | 0 |
| `ce_mixed_mechanitor_skirmish` | **67.5%** (27/40) | 14/20 | 13/20 | 0 |
| `ce_squad_4v4_fireteam` | **65.0%** (26/40) | 15/20 | 11/20 | 0 |
| `ce_raid_orbital_ebon_hawk` | **62.5%** (25/40) | 19/20 | 6/20 | 10 |
| `ce_raid_large_corner_fortress` | **60.0%** (24/40) | 20/20 | 4/20 | 2 |
| `ce_raid_armory_suitup` | **60.0%** (24/40) | 20/20 | 4/20 | 2 |
| `ce_cqb_center_drop` | **57.5%** (23/40) | 11/20 | 12/20 | 1 |
| `ce_raid_manned_battery` | **50.0%** (20/40) | 9/20 | 11/20 | 0 |
| `ce_raid_manhunter_pack` | **50.0%** (10/20) | 10/20 | N/A | 0 |
| `ce_raid_orbital_breach` | **45.0%** (18/40) | 16/20 | 2/20 | 3 |
| `ce_mech_skirmish` | **20.0%** (8/40) | 5/20 | 3/20 | 16 |
| **Total** | **64.2%** (398/620) | 231/320 | 167/300 | **34** |

### Win predictor (`v5_geo`, 4,096 episodes, 50,990 holdout frames)

| Phase | Frames | AUC | ECE (10-bin) | Brier | Accuracy |
| --- | ---: | ---: | ---: | ---: | ---: |
| Early (tick < 600) | 20,467 | 0.7783 | 0.0271 | 0.1874 | 71.1% |
| Mid (600–1,799) | 17,466 | 0.8247 | 0.0330 | 0.1660 | 74.4% |
| Late (tick >= 1,800) | 13,057 | 0.9045 | 0.0532 | 0.1277 | 81.7% |
| **Overall holdout** | **50,990** | **0.8302** | **0.0282** | **0.1648** | **75.0%** |

## Live raid tests with Vanilla Gear v6.9

RimWorld 1.7 ran on an Intel Core i7-11700K with 32 GB of RAM. Each test began on a fresh, flat 250 × 250 map with three colonists. The small raid used 600 points. The large test launched two simultaneous 9,000-point raids. Colonist control and replay recording were off.

After 120 warmup ticks, each run measured 600 whole simulation ticks without rendering. Lower times are faster. The second pass ran the cases in reverse order. The [overview](../README.md#raid-benchmarks) pools the 1,200 ticks for each setting.

| Pass | Raid size | Brain | Raiders | Model decisions | Average | Median | 95th percentile | Slowest |
| ---: | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | Small, 600 points | Off | 7 | 0 | 0.30 ms | 0.18 ms | 0.56 ms | 12.25 ms |
| 2 | Small, 600 points | Off | 7 | 0 | 0.30 ms | 0.19 ms | 0.50 ms | 13.58 ms |
| 1 | Small, 600 points | On | 7 | 139 | 0.91 ms | 0.66 ms | 2.08 ms | 24.15 ms |
| 2 | Small, 600 points | On | 7 | 117 | 1.75 ms | 1.14 ms | 4.96 ms | 34.69 ms |
| 1 | Large, 2 × 9,000 points | Off | 215 | 0 | 7.03 ms | 6.22 ms | 12.40 ms | 42.98 ms |
| 2 | Large, 2 × 9,000 points | Off | 217 | 0 | 6.15 ms | 5.57 ms | 11.18 ms | 24.51 ms |
| 1 | Large, 2 × 9,000 points | On | 212 | 1,199 | 9.26 ms | 9.03 ms | 12.89 ms | 46.59 ms |
| 2 | Large, 2 × 9,000 points | On | 214 | 1,200 | 5.49 ms | 4.99 ms | 8.70 ms | 23.90 ms |

The roster and background activity varied between runs. In the first large raid the brain-on run took longer on average. In the second it took less time. Two runs per setting give a sense of the variation, with too little data to pin down a fixed cost per pawn.

## Live raid tests with Combat Extended Gear v6.5

Each test used [Combat Extended for RimWorld 1.7](https://github.com/CombatExtended-Continued/CombatExtended/tree/6903f44584c671de0e7c82fe2e06ea434471c9cf) with the same hardware, map setup and tick counts as the vanilla tests. These are single runs. Peak control counts how many pawns the combat brain directed at once.

| Raid size | Brain | Raiders | Peak control | Model decisions | Average | Median | 95th percentile | Slowest |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Small, 600 points | Off | 7 | 0 | 0 | 0.45 ms | 0.28 ms | 0.83 ms | 16.17 ms |
| Small, 600 points | On | 7 | 7 | 119 | 0.83 ms | 0.41 ms | 1.81 ms | 36.31 ms |
| Large, 2 × 9,000 points | Off | 216 | 0 | 0 | 6.78 ms | 5.42 ms | 15.18 ms | 57.54 ms |
| Large, 2 × 9,000 points | On | 218 | 217 | 1,200 | 11.77 ms | 11.58 ms | 19.56 ms | 42.69 ms |

## Live RimWorld 1.7 large-raid performance

These earlier [performance tests](https://github.com/Pernasua/SmarterCombatAI/commit/eb19d7447d92b648ecd1bbfe77238d11cb7a8f1b) measured 300 active combat ticks in RimWorld 1.7.5028 on an Intel Core i7-11700K with 32 GB of RAM.

| Scenario | Ruleset | Pawns on map (peak controlled) | Brain Off (mean) | Brain On (mean) | Brain On (median) | Brain On (p95) |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 45v60 large raid (250 × 250) | Vanilla | 108 (60) | 2.96 ms/t | **4.71 ms/t** | 4.13 ms/t | 8.80 ms/t |
| Live colony save raid (250 × 250, 447 buildings) | Combat Extended | 195 (117) | 2.16 ms/t | **7.89 ms/t** | 6.96 ms/t | 12.78 ms/t |

Normal speed (60 ticks/second) has a 16.67 ms per-tick frame budget. Both runs stayed well inside normal-speed tick budget; in the Vanilla 45v60 run, Smarter Combat AI allocated 2.3× less managed memory per tick than RimWorld's vanilla AI (66.4 KB/t vs 155.7 KB/t).
