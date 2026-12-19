# Model architecture

[Decision loop](README.md) · [Observations](observation.md) · [Actions](actions.md) · [Benchmarks](benchmarks.md)

Two networks read the same fight. The **actor** chooses an action for one pawn. The **win predictor** estimates the chance that pawn’s side wins. Its answer never feeds back into the actor. Moving to cover can be the clear favorite even when the fight looks hopeless.

```mermaid
flowchart TD
    accTitle: How the actor and win predictor use one observation
    accDescr: Both networks encode world rows. Only the actor compares movement and ability cells. The predictor produces an independent win estimate.
    world["World rows + mask"] --> actor["Actor · 3 blocks"]
    world --> predictor["Predictor · 2 blocks"]
    cells["Move and ability cells"] --> compare["Compare cells"]
    actor --> compare
    actor --> decision["Decision vector · 160"]
    compare --> decision
    decision --> scores["Action scores"]
    predictor --> win["Win estimate"]
    classDef policy fill:#d9f1e7,stroke:#22735f,color:#103e34,stroke-width:2px
    classDef forecast fill:#ffedcc,stroke:#a56c21,color:#623b0a,stroke-width:2px
    class scores policy
    class win forecast
```

[Model architecture (SVG)](diagrams/architecture.svg)

## Default models

| | Vanilla Gear v6.9 | Combat Extended Gear v6.10 |
| --- | ---: | ---: |
| Input schema | [`v4_gear`, version 12](../Models/brain_vanilla_v4/schema.json) | [`v4_ce_gear`, version 13](../Models/brain_ce_v4/schema.json) |
| Actor parameters | 2,155,917 | 2,164,557 |
| Predictor parameters | 510,406 | 516,806 |
| Win rate vs standard AI | 73.5% (720/980) | 68.5% (425/620) |
| Held-out seeds | 76.2% (560/735) | 69.5% (323/465) |
| Win predictor AUC / ECE | 0.8409 / 0.0310 | 0.8326 / 0.0223 |
| Training and export details | [Vanilla manifest](../Models/brain_vanilla_v4/model.json) | [CE manifest](../Models/brain_ce_v4/model.json) |

The download includes one model per ruleset. Both support outfit stands and loose apparel. CE Gear also handles ammunition, stabilization and extra attack modes. Full scenario-by-scenario certification results live in [benchmarks.md](benchmarks.md).

### Automatic selection

At startup and on **Reload model**, [ModelHost](../SmarterCombatAI/Control/ModelHost.cs) checks which ruleset is active. Saved folder choices are ignored. The mod reads only the [bundled packages](../Models/).

1. [ModelFolder](../SmarterCombatAI/Brain/ModelFolder.cs) ranks manifests by the numeric release in `source.run`. For example, `v5.10` outranks `v5.9`. Newer `packaged.date` values break ties. Unversioned runs come last.
2. Only compatible packages for the active ruleset can load. The loader verifies file sizes, SHA-256 hashes, the schema and actor weights, then runs a warmup.
3. If validation or observation binding fails, the mod logs the error and tries the next compatible package. If none works, RimWorld keeps control.

**Model and diagnostics** shows the loaded version. The folder name, input schema version and network architecture can stay the same across several releases.

## How the actors learned

Earlier policies used **behavior cloning** to learn from examples of changing gear in Vanilla and crewing turrets in CE. That gave them a way to practice orders that require several steps before they pay off.

Both models then trained through **pure reinforcement learning** using KL-matched Simple Policy Optimization (SPO). The reward includes the outcome, allied casualties and role-specific costs such as damage to a defended base. Discounting favors an earlier win without making a delayed loss more attractive.

Vanilla Gear v6.9 combines the weights of two trained policies, 35% from the v6.9 run and 65% from v6.8. CE Gear v6.10 averages three late checkpoints from an elite-league training run. Each blend runs as a single actor in the game.

During training a **critic** estimated future reward across 51 bins from −1 to 3, using the scenario type, team and opponent category as extra context. The game leaves the critic out of the decision loop. The game runs a single C# actor forward pass per decision.

## The actor

### Encode the world

[WorldEncoder](../SmarterCombatAI/Brain/WorldEncoder.cs) gives each [row family](observation.md#row-layout) its own projection. A column can mean health in one family and distance in another. Separate projections let the network interpret those fields independently, then compare all rows as vectors of the same width.

| Network | Width | Attention heads | World blocks | Feed-forward width |
| --- | ---: | ---: | ---: | ---: |
| Actor, architecture 2 | 160 | 4 × 40 | 3 | 384 |
| Win predictor, architecture 3 | 128 | 4 × 32 | 2 | 256 |

Each present row passes through a linear layer, layer normalization, SiLU activation and a second linear layer. A learned type embedding identifies the family. The encoder adds the self and context vectors to make token zero. It sets aside movement and ability cells for a separate comparison.

```text
              rows      moves     ability cells     merge     world tokens
Vanilla Gear   139   −    32    −       32        −   1     =      74
CE Gear        141   −    32    −       32        −   1     =      76
```

Each block applies pre-normalized multi-head self-attention and a SiLU feed-forward network, with residual connections around both. Attention lets an enemy’s representation depend on nearby cover and teammates. Padding is masked. Learned markers identify the current attack target and whether the pawn is warming up a shot against it.

The encoder combines token zero with a learned, attention-weighted average of valid tokens. A linear projection, SiLU and layer normalization produce the world vector. Token zero gives the deciding pawn a direct path to that vector even when the average emphasizes another pawn.

### Compare destinations

In the [rifleman example](observation.md#an-enemy-behind-a-wall), cell A matters because of its angle on E. [ActorInference](../SmarterCombatAI/Brain/ActorInference.cs) lets movement candidates attend to the world tokens and then to one another. A learned marker identifies an existing move destination. Ability cells attend to the world through their own encoder.

Four vectors feed the decision layer.

| Vector | Information retained |
| --- | --- |
| World | The pawn and its surroundings |
| Current cell | A direct reference for staying put |
| Pooled movement candidates | The available alternatives, including A |
| Pooled ability cells | Locations that commands can affect |

Keeping the current cell separate gives the actor a stable comparison even when 31 other cells compete for attention. The layer concatenates the four 160-value vectors, projects 640 values back to 160, then applies SiLU and layer normalization. The actor can weigh its options before deciding whether to move.

### Score the options

One linear layer scores five action kinds. Other output layers point into the current observation. For movement, a query derived from the decision vector scores each candidate vector `c`.

```text
score(c) = dot(query, c) / sqrt(160) + learned_bias(c)
```

The actor can use the same scoring rule for a doorway on one map and a field on another. The row supplies the cell’s properties and the game maps the index back to a location.

For attacks, the actor combines the target and verb vectors and scores the pair. For abilities, the chosen ability changes the query for the first target. That target in turn changes the query for an optional destination. [Action selection](actions.md) applies the legality masks and turns the scores into an order.

## The win predictor

The [predictor](../SmarterCombatAI/Brain/WinPredictor.cs) has its own encoder weights and skips the actor’s cell comparisons and action heads. Its attention layers also receive a geometric bias. Two enemies can be equally distant from the rifleman yet stand together or on opposite flanks.

For each pair of spatial tokens, a small network maps seven inputs to 16 hidden values and then to one bias per head. Its inputs are the two coordinate differences, distance, proximity, and three flags for same side, opposing sides and environment. Each head adds its bias before attention weights are normalized.

A linear layer maps the predictor’s world vector to one score. The exported weights include the fitted calibration scale and bias, so the runtime applies a single sigmoid to get a probability.

The trainer assigns each fight to one dataset split. This keeps earlier decisions from a holdout fight out of training, model selection and calibration.

| Simulator holdout | Decisions | ROC AUC | Calibration error, 10 bins |
| --- | ---: | ---: | ---: |
| Vanilla Gear v6.9 | 52,361 | 0.8409 | 3.10% |
| CE Gear v6.10 | 51,662 | 0.8326 | 2.23% |

AUC measures how well the predictor ranks wins above losses. Calibration error measures how closely predicted probabilities match observed win rates across bins. These results come from the simulator. Accuracy in a particular modded colony is unknown.

[Tactics](../SmarterCombatAI/Interface/CombatInspection.cs) keeps attackers on the left in demos. If a selected defender’s side has an 84% estimate, the panel shows 16% for attackers. Selecting an attacker can yield a different estimate because its observation differs.
