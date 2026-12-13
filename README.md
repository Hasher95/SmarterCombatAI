# Smarter Combat AI

Smarter Combat AI uses **machine learning** to guide pawns in **RimWorld 1.7**. A neural network trained in simulated battles decides when to take cover, switch targets, use psycasts or carry downed allies to safety.

The model runs offline on your CPU. Raiders, allies and combat mechs use it by default. You choose which colonists use it.

[Try a fight](#try-a-fight) · [Maps](#explore-the-maps) · [Difficulty](#choosing-a-difficulty) · [Benchmarks](#raid-benchmarks) · [Decisions](#how-a-pawn-decides) · [Architecture](#model-architecture) · [Training](#how-the-models-learned) · [Mod compatibility](#compatibility-with-other-mods)

## Try a fight

1. Install [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077). Use the Workshop copy of Smarter Combat AI or place this repository in `RimWorld/Mods/SmarterCombatAI`. The mod includes the DLL and automatically loads the newest compatible bundled model.
2. Enable one copy after Harmony, then restart. If you use **Combat Extended**, load it before Smarter Combat AI. CE support is experimental.
3. **Main Menu → Options → Mod settings → Smarter Combat AI → Demo Scenes**. Pick **Crossfire**. Choose **Watch** to see the AI fight or **Play** to lead either side.

Select a pawn and open **Tactics** to see its current order, other choices and its side’s estimated chance of winning. **Pin** keeps the panel open.

- **Mechs** applies to all supported combat mechs, including yours. Leave **Combat brain** and **Mechs** on.
- **Colonists** lets you choose who fights automatically. Turn on **Combat brain for this pawn** in each colonist’s Tactics tab. Turn off **Colonist auto equip** in mod settings if you don’t want them swapping weapons or armor.

Draft a colonist or mech to take over. Undraft to resume automatic control.

### Explore the maps

Open **Demo Scenes** and choose **All maps** to browse 43 bundled [simulator maps](https://github.com/Pernasua/rimworld-combat-ml/tree/main/data/maps) alongside your local layouts. **All scenes** also includes skirmishes, manhunter packs and other special encounters. Search by title, category or filename. Click **Enlarge** to see the defenders and possible entry points before choosing a side.

Try **Sunwheel Gardens** for a canal crossing, **Lantern Quay** for a raid across a sandbar or **Halcyon Ring** for an orbital boarding action. Maps that need Odyssey or Combat Extended stay in the list with the requirement shown.

To add a local map on Windows, copy its [`rwsim-map-1` JSON file](https://github.com/Pernasua/rimworld-combat-ml/blob/main/docs/scenario.md#rwsim-map-1) into `%LOCALAPPDATA%\SmarterCombatAI\DemoMaps` and restart RimWorld. The browser scans subfolders too. Give each map a unique filename. A bundled map takes priority if the names match.

You can copy whole collections from the simulator, including [Beeteedubs plans](https://github.com/Pernasua/rimworld-combat-ml/tree/main/data/maps#beeteedubs-corpus) and [prefabs exported from your copy of Odyssey](https://github.com/Pernasua/rimworld-combat-ml/tree/main/data/maps#locally-owned-official-prefabs). Keep the source credits with the files.

## Choosing a difficulty

Start with **Medium** for smarter raids that give you time to respond. In **Mod settings → Smarter Combat AI → General → Tactical tier**, set **Enemies** separately from **Colonists and allies**. Enemies default to **Auto**. Colonists and allies default to **High**.

The same trained model runs at every tier. The settings change what a pawn considers, how quickly it reacts and how often it makes mistakes. Imagine one of your colonists steps out of cover.

| Tier | What to expect |
| --- | --- |
| **Auto** | Follows the storyteller’s threat scale. Peaceful and Community builder use Low, Adventure story uses Medium, and Strive to survive or higher uses High. Auto never picks Unshackled. |
| **Low** | Enemies may miss the opening. They react slowly, focus on a few targets and positions, and can’t see their teammates’ intended actions. |
| **Medium** | Enemies can coordinate and look for a better angle. They still hesitate and make mistakes, giving you time to get back behind cover. |
| **High** | Enemies notice openings faster and consider more targets and positions. They make fewer mistakes and tend to stick with an order once chosen. |
| **Unshackled** | Enemies can switch orders at their next decision without an extra delay. They choose the model’s preferred action without added randomness. They can still misjudge the fight. |

### Why two raiders on Medium fight differently

**Scale humanlike tactics with combat skill** is on by default under **General**. It applies to humanlike enemies, colonists and allies. The brain starts with the higher of **Shooting** and **Melee**, regardless of the equipment a pawn is carrying. A pawn with Melee 16 and Shooting 3 can recognize an opening quickly even if their aim is poor.

Imagine four raiders take a hit just after choosing an order. Here’s how they respond on **Medium** with the default decision interval and no relevant traits. Times are in game seconds at normal speed.

| Best combat skill | How soon the hit can prompt a decision | Routine check interval | Chance to draw a random legal order |
| --- | ---: | ---: | ---: |
| 2 | 0.58 s | 0.73 s | 16% |
| 8 | 0.40 s | 0.50 s | 10% |
| 16 | 0.18 s | 0.50 s | 4.4% |
| 20 | No added delay | 0.50 s | 0% |

A hit or a target going down can prompt an early decision. A routine check can also come first. A pawn may have to wait for its turn in a large raid. A quicker decision doesn’t guarantee a new order.

Skill affects **which order wins** in two ways. When two moves score about the same, a rookie is more likely to pick the runner-up. After the model chooses, the game can also draw a random legal order. The last column shows the chance of that draw. It can pick the same order again.

**Traits can move a pawn up or down.** Tough and Nimble each help, and Wimp lowers the score. When Shooting matches or beats Melee, Careful shooter helps and Trigger-happy hurts. Brawler helps when Melee matches or beats Shooting and hurts otherwise. Suppressed traits have no effect.

**The tier still sets the limits.** A level 20 fighter on Medium can react without extra delay, but still considers at most six enemies and twelve positions and usually has to keep a new order for 12 ticks. **Unshackled** allows 16 enemies and 32 positions, removes the switch delay and ignores skill scaling. Combat mechs always use Unshackled while the brain controls them.

Turn skill scaling off to give humanlike pawns on the same tier identical decision rules. They’ll pick the highest-scoring option, though the tier can still give them a random order. See the [skill and trait calculations](docs/README.md#combat-skill-and-traits) and [tier settings](docs/README.md#tier-presets).

## How a pawn decides

RimWorld sets the raid’s objective. The neural network chooses how each pawn pursues it. Suppose a wall blocks a rifleman’s shot. Moving four cells north would open a clear firing angle but put the rifleman in a turret’s line of fire. The model can weigh that move against staying in cover or switching targets.

For each decision, the mod builds a [snapshot of the fight](docs/observation.md) from the acting pawn’s perspective.

| What the model sees | Examples |
| --- | --- |
| The pawn | Injuries, bleeding, mobility, shield energy, armor from apparel and the current order |
| Weapons | Range, accuracy at different distances, damage, armor penetration, warmup and cooldown |
| Up to 15 teammates and 16 enemies | Positions, health, equipment, who is aiming at the pawn and whether an ally is in the line of fire |
| Up to 16 structures and 8 hazards | Doors, walls, turret coverage, incoming explosions, fire and smoke |
| The current cell and up to 31 alternatives | Travel time, cover, exposure, hit chances and distance to the objective |
| Up to 8 abilities, items or commands | Available targets, charges, cooldowns, effects and up to 32 candidate cells |

The model chooses among five [action types](docs/actions.md). It can **continue** the current order, **idle** in place, **move** to a cell, **attack** a target or **use** an ability, item or command. Commands include changing gear, tending wounds and operating turrets.

An **action mask** rules out unavailable choices, including the blocked shot. If the rifleman chooses to move, RimWorld handles pathfinding. Reaching the destination, losing the target or taking a hit can trigger another decision.

## Model architecture

Each decision model pairs two networks. The [actor](SmarterCombatAI/Brain/ActorInference.cs) chooses orders. The [win predictor](SmarterCombatAI/Brain/WinPredictor.cs) estimates the chance that the selected pawn’s side will win. Its estimate appears in Tactics and never feeds into the actor.

![The actor compares movement and ability cells to score actions. The predictor reads the same battlefield independently to estimate the chance of winning.](docs/diagrams/architecture.svg)

| Transformer architecture | Actor | Win predictor |
| --- | ---: | ---: |
| Battlefield encoder blocks | 3 | 2 |
| Attention heads per block | 4 | 4 |
| Embedding dimensions | 160 | 128 |
| Feed-forward hidden units per block | 384 | 256 |
| Hidden activation | SiLU | SiLU |
| Normalization | LayerNorm | LayerNorm |
| Output | Action scores | Win probability (sigmoid) |

The actor uses **cross-attention** to relate each destination to the battlefield and **self-attention** to compare movement options with one another. It combines four vectors representing the battlefield, current cell, movement options and ability targets into a single 160-dimensional vector. From this it scores the action type and the choices that go with it, such as a target and attack mode.

### Bundled models

| Model specification | [Vanilla Gear v6.6](Models/brain_vanilla_v4/model.json) | [Combat Extended Gear v6.5](Models/brain_ce_v4/model.json) |
| --- | ---: | ---: |
| Input schema | [`v4_gear` v12](Models/brain_vanilla_v4/schema.json) | [`v4_ce_gear` v13](Models/brain_ce_v4/schema.json) |
| Input features per decision | 7,417 | 8,019 |
| Action mask entries | 893 | 973 |
| Actor parameters | 2,155,917 | 2,164,557 |
| Win predictor parameters | 510,406 | 516,806 |
| Paired gate vs RimWorld AI | **71.4%** (700/980) | **64.2%** (398/620) |
| Held-out Unseen-1000 vs RimWorld AI | **73.9%** (543/735) | **69.0%** (321/465) |
| Win predictor holdout AUC / ECE | **0.8534** / **0.0313** | **0.8302** / **0.0282** |

Full per-scenario win rates, head-to-head series against previous releases, win-predictor breakdowns and parity checks are published in [docs/benchmarks.md](docs/benchmarks.md).

Combat Extended adds ammunition, reload and suppression information. Its actor has four attack modes per target (aimed shot, snapshot, suppressive fire and melee) compared with two in vanilla (primary and melee). Across 40 target slots, that accounts for the 80 extra [action mask entries](docs/actions.md#read-the-action-mask).

The mod runs inference in C# on .NET 10 using [vectorized CPU operations](SmarterCombatAI/Brain/NetworkMath.cs) and a non-blocking background worker pipeline. The weights stay fixed while you play.

## [RimWorld Combat Simulator](https://github.com/Pernasua/rimworld-combat-ml)

The combat AI was built from scratch for RimWorld and trained in this standalone simulator. You can replay battles tick by tick, compare tactics on the same map, or train your own AI.

### How the models learned

Earlier models learned multi-step tasks such as changing equipment through **behavior cloning**. Current releases continue training through **pure reinforcement learning** in simulated battles against a Hall of Fame of earlier champions and RimWorld's native AI. Rewards account for the outcome, allied casualties and role-specific goals such as protecting a base.

The C++ trainer uses MLX with KL-matched [Simple Policy Optimization (SPO)](docs/model.md#how-the-actors-learned) and a 51-bin distributional critic (HL-Gauss) during training, followed by late-cosine weight souping. A separate training step fits the calibrated win predictor to 4,096 simulated battle outcomes.

## Raid benchmarks

The AI runs on the **CPU** with a background observation and SIMD inference pipeline. On RimWorld 1.7 (.NET 10, Intel Core i7-11700K, 32 GB RAM), a **45v60 Vanilla raid** (108 pawns, 60 peak controlled) averaged **4.71 ms per simulation tick** (median 4.13 ms, p95 8.80 ms) compared with 2.96 ms with the brain off. A **195-pawn Combat Extended live colony save** (117 peak controlled, 447 buildings) averaged **7.89 ms per tick** (median 6.96 ms, p95 12.78 ms). At normal speed, RimWorld aims for 60 ticks per second (**16.67 ms** per tick).

See [docs/benchmarks.md](docs/benchmarks.md) for the full combat and performance benchmark tables.

| Raid size | Combat brain | Raiders | Average | Median | 95th percentile |
| --- | --- | ---: | ---: | ---: | ---: |
| Small, 600 points | Off | 7 | 0.33 ms | 0.19 ms | 0.62 ms |
| Small, 600 points | On | 7 | 0.76 ms | 0.28 ms | 2.21 ms |
| Large, 2 × 9,000 points | Off | 214 | 3.03 ms | 2.52 ms | 5.55 ms |
| Large, 2 × 9,000 points | On | 210 | 7.67 ms | 7.01 ms | 12.39 ms |

Lower is faster. The 95th percentile shows how long the slower ticks took. For example, 95% of ticks in the large raid with the brain on finished in 12.39 ms or less. Individual ticks can take longer.

**Test setup.** [Release build 1aeb916](https://github.com/Pernasua/SmarterCombatAI/commit/1aeb916eb8ecd0ee0b6daddadc610176fc9a0a6a), RimWorld 1.7, Vanilla Gear v6.0, Intel Core i7-11700K, 32 GB RAM. Each row is one run on a fresh, flat 250 × 250 test map with three colonists. The mod stayed loaded in both modes. The two large runs used the same raid points and spawned slightly different groups.

Each run timed 600 simulation ticks after 120 warmup ticks. These timings exclude raid setup and rendering. Large bases, other mods and faster game speeds can change how smoothly your colony runs.

### Combat Extended

With CE Gear v6.0, two simultaneous 9,000-point raids spawned 214 raiders. Reusing armor measurements brought the average tick time down from **23.91 ms to 10.67 ms**. Both runs processed 1,200 decisions over 600 measured ticks.

| Combat Extended build | Average | Median | 95th percentile |
| --- | ---: | ---: | ---: |
| [Before the change](https://github.com/Pernasua/SmarterCombatAI/commit/1aeb916eb8ecd0ee0b6daddadc610176fc9a0a6a) | 23.91 ms | 23.15 ms | 37.24 ms |
| With [cached armor and pawn stats](docs/observation.md#combat-extended-armor) | 10.67 ms | 9.96 ms | 16.92 ms |

Both runs used [Combat Extended for RimWorld 1.7](https://github.com/CombatExtended-Continued/CombatExtended/tree/6903f44584c671de0e7c82fe2e06ea434471c9cf) on the same PC and flat map setup described above. Each run used the same raid seed and 120 warmup ticks. These raids spawned melee attackers. Raids with ranged attackers can have different costs.

## Compatibility with other mods

Modded gear works through RimWorld’s live stats. The model can compare two coats made of different materials or judge a new weapon by its range, damage and firing speed. Material and quality matter whenever they change those stats.

The model skips abilities it can’t use. New mechanics may need dedicated support, as [Combat Extended](docs/README.md#combat-extended) does.

[Unsupported combatants](SmarterCombatAI/Control/Coverage.cs), such as a new race or a mutant, can still return a pawn or its side to RimWorld’s regular AI. Check **Tactics** for the reason.

[Decision timing](docs/README.md#decision-timing) · [Network internals and evaluation](docs/model.md) · [Build and test](docs/README.md#build-and-test) · [MIT license](LICENSE)
