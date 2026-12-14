using System;
using SmarterCombatAI.Brain.Control;

namespace SmarterCombatAI.Brain
{
    /// <summary>How the action law picks: greedily, as the trainer's evaluation does, or by sampling.</summary>
    public struct ActionSelection
    {
        private ActionSelection(float temperature, IRandomSource random)
        {
            Temperature = temperature;
            Random = random;
        }

        /// <summary>The most likely legal action of each head (greedy factorized head selection).</summary>
        public static ActionSelection Greedy => default(ActionSelection);

        /// <summary>
        /// Draws each head from its masked softmax of logits / temperature with the given random source:
        /// a <see cref="SeededRandom"/> for a repeatable draw, or the game's for play.
        /// </summary>
        public static ActionSelection Sample(float temperature, IRandomSource random)
        {
            if (random == null)
            {
                throw new ArgumentNullException(nameof(random));
            }

            if (!(temperature > 1e-6f) || float.IsInfinity(temperature))
            {
                throw new ArgumentOutOfRangeException(nameof(temperature), temperature, "a temperature above 1e-6");
            }

            return new ActionSelection(temperature, random);
        }

        public float Temperature { get; }

        public IRandomSource Random { get; }

        public bool IsGreedy => Random == null;
    }

    /// <summary>
    /// One forward pass's result: every head's logits, the action law's masked log-probabilities, and the
    /// chosen action. <see cref="ActorInference"/> reuses one instance, so it holds until the next call.
    /// </summary>
    public sealed class ActorOutput
    {
        internal ActorOutput(ActionLayout layout)
        {
            KindLogits = new float[layout.KindSize];
            MoveLogits = new float[layout.MoveSize];
            AttackLogits = new float[layout.AttackSize];
            AbilityLogits = new float[layout.AbilitySize];
            Target1Logits = new float[layout.AbilitySize * layout.AbilityTarget1Size];
            Target2Logits = new float[layout.AbilityTarget2Size];
            KindLogProbs = new float[layout.KindSize];
            MoveLogProbs = new float[layout.MoveSize];
            AttackLogProbs = new float[layout.AttackSize];
            AbilityLogProbs = new float[layout.AbilitySize];
            Target1LogProbs = new float[layout.AbilityTarget1Size];
            Target2LogProbs = new float[layout.AbilityTarget2Size];
        }

        /// <summary>The kind head, one logit per action kind in the schema's order.</summary>
        public float[] KindLogits { get; }

        /// <summary>Move's pointer over the candidate rows.</summary>
        public float[] MoveLogits { get; }

        /// <summary>Attack's pointer over the attack options (target slot * verb slots + verb slot).</summary>
        public float[] AttackLogits { get; }

        /// <summary>Use ability's choice of ability row.</summary>
        public float[] AbilityLogits { get; }

        /// <summary>Each ability row's first-target logits, row-major [ability row, target slot].</summary>
        public float[] Target1Logits { get; }

        /// <summary>The destination logits for the pair (<see cref="Target2Ability"/>, <see cref="Target2Target"/>).</summary>
        public float[] Target2Logits { get; }

        /// <summary>The ability row of the destination head's pair: the ability branch the action law took.</summary>
        public int Target2Ability { get; internal set; }

        /// <summary>The first target of the destination head's pair.</summary>
        public int Target2Target { get; internal set; }

        /// <summary>The kind head's masked log-softmax (the temperature applied when sampling).</summary>
        public float[] KindLogProbs { get; }

        public float[] MoveLogProbs { get; }

        public float[] AttackLogProbs { get; }

        public float[] AbilityLogProbs { get; }

        /// <summary>The first-target log-probabilities of the row <see cref="Target2Ability"/>.</summary>
        public float[] Target1LogProbs { get; }

        public float[] Target2LogProbs { get; }

        /// <summary>The chosen action.</summary>
        public PolicyAction Action { get; internal set; }
    }

    /// <summary>
    /// The trained actor's forward pass in plain float32 C# (RimWorldActor,
    /// RimWorldActor::forward, and src/nn/action_law.cpp): one observation in, every head's logits and
    /// the chosen action out.
    /// </summary>
    /// <remarks>
    /// The pass follows the trainer's operations in their order. Rows the trainer zeroes or masks before
    /// they can reach a result (absent world tokens and ability cells) are skipped, which changes no
    /// value. Buffers are allocated once; a call allocates nothing. One call runs at a time: concurrent
    /// callers wait for each other.
    /// </remarks>
    public sealed partial class ActorInference
    {
        internal const int CandGenCurrentCol = 7;

        private readonly object sync = new object();
        private readonly ActorParameters p;
        private readonly bool isV5;
        private readonly ActionLayout actions;
        private readonly ActorOutput output;
        private readonly ActionKind[] kindOfHead;

        private readonly WorldEncoder encoder;
        private readonly int d;
        private readonly float eps;
        private readonly float headScale;
        private readonly int tokVerb;
        private readonly int tokMate;
        private readonly int tokEnemy;
        private readonly int tokStructure;
        private readonly int tokAbility;
        private readonly SchemaFamily self;
        private readonly SchemaFamily candidate;
        private readonly SchemaFamily abilityCell;
        private readonly int verbRows;
        private readonly int attackTargets;

        private readonly float[] world;
        private readonly float[] query;
        private readonly float[] row;
        private readonly float[] candidates;
        private readonly bool[] allCandidates;
        private readonly bool[] candValid;
        private readonly bool[] moveRowValid;
        private readonly bool[] attackTargetUsed;
        private readonly bool[] attackVerbUsed;
        private readonly float[] cells;
        private readonly bool[] cellValid;
        private readonly float[] context2;
        private readonly float[] decInput;
        private readonly float[] hContext;
        private readonly float[] hDecision;
        private readonly float[] pool;
        private readonly float[] targetPart;
        private readonly float[] verbPart;
        private readonly float[] target1Bias;
        private readonly float[] target1Query;
        private readonly float[] target2Bias;
        private readonly float[] concat3;
        private readonly float[] maskedLogits;
        private bool decided;

        public ActorInference(ModelFolder model)
            : this(model.Actor, model.Schema)
        {
        }

        public ActorInference(ActorParameters actor, ObservationSchema schema)
        {
            p = actor ?? throw new ArgumentNullException(nameof(actor));
            Schema = schema ?? throw new ArgumentNullException(nameof(schema));
            actions = schema.Actions;
            if (!actions.HasAbilities || !actor.HasAbilities)
            {
                throw new ArgumentException("the forward pass needs a schema and an actor with Use ability (schema v2 or later)");
            }

            NetworkConfig config = actor.Config;
            isV5 = config.IsV5;
            d = config.DModel;
            eps = config.LayerNormEps;
            headScale = 1f / (float)Math.Sqrt(d);

            kindOfHead = new ActionKind[actions.KindSize];
            for (int i = 0; i < kindOfHead.Length; i++)
            {
                kindOfHead[i] = ActionKinds.FromIndex(actions, i);
            }

            self = schema.Family("self");
            candidate = schema.Family("candidate");
            abilityCell = schema.Family("ability_cell");
            verbRows = schema.Family("verb").Rows;
            attackTargets = actions.AttackTargetCount;
            int cellRows = abilityCell.Rows;
            int candidateRows = candidate.Rows;
            encoder = new WorldEncoder(actor.World, config, schema, Math.Max(candidateRows, cellRows));
            tokVerb = WorldEncoder.VerbToken;
            tokMate = encoder.TeammateToken;
            tokEnemy = encoder.EnemyToken;
            tokStructure = encoder.StructureToken;
            tokAbility = encoder.AbilityToken;
            world = encoder.Tokens;
            hContext = encoder.Context;
            hDecision = isV5 ? new float[d] : hContext;
            query = new float[d];
            row = new float[d];
            candidates = new float[candidateRows * d];
            allCandidates = new bool[candidateRows];
            candValid = new bool[candidateRows];
            moveRowValid = new bool[candidateRows];
            attackTargetUsed = new bool[attackTargets];
            attackVerbUsed = new bool[verbRows];
            for (int i = 0; i < candidateRows; i++)
            {
                allCandidates[i] = true;
            }

            cells = new float[cellRows * d];
            cellValid = new bool[cellRows];
            context2 = new float[2 * d];
            decInput = isV5 ? new float[4 * d] : Array.Empty<float>();
            pool = new float[actions.AbilityTarget1Size * d];
            targetPart = new float[attackTargets * d];
            verbPart = new float[verbRows * d];
            target1Bias = new float[actions.AbilityTarget1Size];
            target1Query = new float[d];
            target2Bias = new float[actions.AbilityTarget2Size];
            concat3 = new float[3 * d];
            maskedLogits = new float[Math.Max(Math.Max(actions.AttackSize, actions.AbilityTarget1Size), Math.Max(actions.MoveSize, actions.AbilityTarget2Size))];
            output = new ActorOutput(actions);
        }

        public ObservationSchema Schema { get; }

        /// <summary>The greedy action and every head's logits for one observation.</summary>
        public ActorOutput Decide(float[] features, byte[] tokenMask, byte[] actionMask)
        {
            return Decide(features, tokenMask, actionMask, ActionSelection.Greedy);
        }

        /// <summary>
        /// One observation (the schema's feature buffer, token mask and action mask) in; every head's
        /// logits, the action law's log-probabilities and the chosen action out. The returned object is
        /// reused by the next call.
        /// </summary>
        public ActorOutput Decide(float[] features, byte[] tokenMask, byte[] actionMask, ActionSelection selection)
        {
            CheckLength(features?.Length, Schema.FeatureSize, nameof(features));
            CheckLength(tokenMask?.Length, Schema.TokenMaskSize, nameof(tokenMask));
            CheckLength(actionMask?.Length, Schema.ActionMaskSize, nameof(actionMask));
            lock (sync)
            {
                Forward(features, tokenMask);
                decided = true;
                SelectAction(actionMask, selection);
                return output;
            }
        }

        /// <summary>The greedy action for live play, skipping unused heads and cross-attention.</summary>
        public PolicyAction DecideForPlay(float[] features, byte[] tokenMask, byte[] actionMask)
        {
            return DecideForPlay(features, tokenMask, actionMask, ActionSelection.Greedy);
        }

        /// <summary>
        /// Live-play fast path that produces the exact same action as <see cref="Decide(float[], byte[], byte[], ActionSelection)"/>
        /// while evaluating only the chosen kind's branch and its legal entries.
        /// </summary>
        public PolicyAction DecideForPlay(float[] features, byte[] tokenMask, byte[] actionMask, ActionSelection selection)
        {
            CheckLength(features?.Length, Schema.FeatureSize, nameof(features));
            CheckLength(tokenMask?.Length, Schema.TokenMaskSize, nameof(tokenMask));
            CheckLength(actionMask?.Length, Schema.ActionMaskSize, nameof(actionMask));
            lock (sync)
            {
                decided = false;
                encoder.Run(features, tokenMask);
                if (isV5)
                {
                    EncodeCandidatesAndDecisionContextV5(features, tokenMask);
                }

                float inverseTemperature = selection.IsGreedy ? 1f : 1f / selection.Temperature;
                IRandomSource random = selection.Random;

                NetworkMath.Linear(hDecision, 0, 0, p.KindHead, output.KindLogits, 0, 0, 1);
                int kind = Choose(output.KindLogits, 0, actions.KindSize, actionMask, actions.KindOffset, inverseTemperature, output.KindLogProbs, random);
                ActionKind kindName = kindOfHead[kind];
                switch (kindName)
                {
                    case ActionKind.Move:
                        return SelectMoveForPlay(features, actionMask, inverseTemperature, random);
                    case ActionKind.Attack:
                        return SelectAttackForPlay(actionMask, inverseTemperature, random);
                    case ActionKind.UseAbility:
                        return SelectAbilityForPlay(features, tokenMask, actionMask, inverseTemperature, random);
                    default:
                        return new PolicyAction(kindName);
                }
            }
        }

        private PolicyAction SelectMoveForPlay(float[] features, byte[] actionMask, float inverseTemperature, IRandomSource random)
        {
            bool anyLegal = AnyLegal(actionMask, actions.MoveOffset, actions.MoveSize);
            if (!isV5)
            {
                for (int r = 0; r < candidate.Rows; r++)
                {
                    moveRowValid[r] = anyLegal ? actionMask[actions.MoveOffset + r] != 0 : r == 0;
                }

                encoder.EncodeRows(features, candidate, moveRowValid, p.EncCandidate, candidates);
                encoder.CrossAttention(p.CandidateCross, candidates, moveRowValid, candidate.Rows);
            }
            else
            {
                for (int r = 0; r < candidate.Rows; r++)
                {
                    moveRowValid[r] = anyLegal ? actionMask[actions.MoveOffset + r] != 0 : r == 0;
                }
            }

            NetworkMath.Linear(hDecision, 0, 0, p.MoveQuery, query, 0, 0, 1);
            for (int i = 0; i < candidate.Rows; i++)
            {
                if (moveRowValid[i])
                {
                    output.MoveLogits[i] = NetworkMath.SumOfProducts(query, 0, candidates, i * d, d) * headScale
                        + (NetworkMath.Dot(candidates, i * d, p.MoveBias.Weight, 0, d) + p.MoveBias.Bias[0]);
                }
            }

            int move = Choose(output.MoveLogits, 0, actions.MoveSize, actionMask, actions.MoveOffset, inverseTemperature, output.MoveLogProbs, random);
            return new PolicyAction(ActionKind.Move, move);
        }

        private PolicyAction SelectAttackForPlay(byte[] actionMask, float inverseTemperature, IRandomSource random)
        {
            bool anyLegal = AnyLegal(actionMask, actions.AttackOffset, actions.AttackSize);
            Array.Clear(attackTargetUsed, 0, attackTargets);
            Array.Clear(attackVerbUsed, 0, verbRows);
            if (anyLegal)
            {
                for (int t = 0; t < attackTargets; t++)
                {
                    int rowBase = actions.AttackOffset + t * verbRows;
                    for (int v = 0; v < verbRows; v++)
                    {
                        if (actionMask[rowBase + v] != 0)
                        {
                            attackTargetUsed[t] = true;
                            attackVerbUsed[v] = true;
                        }
                    }
                }
            }
            else
            {
                attackTargetUsed[0] = true;
                attackVerbUsed[0] = true;
            }

            for (int t = 0; t < attackTargets; t++)
            {
                if (attackTargetUsed[t])
                {
                    NetworkMath.LinearPart(world, (tokEnemy + t) * d, p.AttackPair, 0, targetPart, t * d);
                }
            }

            for (int v = 0; v < verbRows; v++)
            {
                if (attackVerbUsed[v])
                {
                    NetworkMath.LinearPart(world, (tokVerb + v) * d, p.AttackPair, d, verbPart, v * d);
                }
            }

            NetworkMath.Linear(hDecision, 0, 0, p.AttackQuery, query, 0, 0, 1);
            for (int t = 0; t < attackTargets; t++)
            {
                if (!attackTargetUsed[t])
                {
                    continue;
                }

                for (int v = 0; v < verbRows; v++)
                {
                    int flat = t * verbRows + v;
                    bool legal = anyLegal ? actionMask[actions.AttackOffset + flat] != 0 : flat == 0;
                    if (!legal)
                    {
                        continue;
                    }

                    for (int c = 0; c < d; c++)
                    {
                        row[c] = NetworkMath.Silu((targetPart[t * d + c] + verbPart[v * d + c]) + p.AttackPair.Bias[c]);
                    }

                    output.AttackLogits[flat] = NetworkMath.SumOfProducts(query, 0, row, 0, d) * headScale
                        + (NetworkMath.Dot(row, 0, p.AttackBias.Weight, 0, d) + p.AttackBias.Bias[0]);
                }
            }

            int attack = Choose(output.AttackLogits, 0, actions.AttackSize, actionMask, actions.AttackOffset, inverseTemperature, output.AttackLogProbs, random);
            return new PolicyAction(ActionKind.Attack, attack);
        }

        private PolicyAction SelectAbilityForPlay(float[] features, byte[] tokenMask, byte[] actionMask, float inverseTemperature, IRandomSource random)
        {
            int abilityRows = actions.AbilitySize;
            bool anyAbilityLegal = AnyLegal(actionMask, actions.AbilityOffset, abilityRows);
            NetworkMath.Linear(hDecision, 0, 0, p.AbilityQuery, query, 0, 0, 1);
            for (int r = 0; r < abilityRows; r++)
            {
                bool legal = anyAbilityLegal ? actionMask[actions.AbilityOffset + r] != 0 : r == 0;
                if (!legal)
                {
                    continue;
                }

                int at = (tokAbility + r) * d;
                output.AbilityLogits[r] = NetworkMath.SumOfProducts(query, 0, world, at, d) * headScale
                    + (NetworkMath.Dot(world, at, p.AbilityBias.Weight, 0, d) + p.AbilityBias.Bias[0]);
            }

            int abilityRow = Choose(output.AbilityLogits, 0, abilityRows, actionMask, actions.AbilityOffset, inverseTemperature, output.AbilityLogProbs, random);
            int t1Size = actions.AbilityTarget1Size;
            int t1MaskOffset = actions.AbilityTarget1Offset + abilityRow * t1Size;
            bool t1AnyLegal = AnyLegal(actionMask, t1MaskOffset, t1Size);
            int t2Size = actions.AbilityTarget2Size;
            int t2MaskOffset = actions.AbilityTarget2Offset + abilityRow * t2Size;
            bool hasDestination = AnyLegal(actionMask, t2MaskOffset, t2Size);

            int mateCount = tokEnemy - tokMate;
            int enemyCount = tokStructure - tokEnemy;
            int cellPoolStart = 1 + mateCount + enemyCount;

            if (!isV5)
            {
                bool needCells = false;
                bool anyCellSlotLegal = false;
                for (int r = 0; r < abilityCell.Rows; r++)
                {
                    bool usedInT1 = t1AnyLegal && actionMask[t1MaskOffset + cellPoolStart + r] != 0;
                    bool usedInT2 = hasDestination && actionMask[t2MaskOffset + r] != 0;
                    bool slotLegal = usedInT1 || usedInT2;
                    anyCellSlotLegal |= slotLegal;
                    bool valid = slotLegal && tokenMask[abilityCell.MaskOffset + r] != 0;
                    cellValid[r] = valid;
                    needCells |= valid;
                }

                if (needCells)
                {
                    Array.Clear(cells, 0, cells.Length);
                    encoder.EncodeRows(features, abilityCell, cellValid, p.EncAbilityCell, cells);
                    encoder.CrossAttention(p.AbilityCellCross, cells, cellValid, abilityCell.Rows);
                }
                else if (anyCellSlotLegal)
                {
                    Array.Clear(cells, 0, cells.Length);
                }
            }

            Array.Copy(hDecision, 0, context2, 0, d);
            Array.Copy(world, (tokAbility + abilityRow) * d, context2, d, d);
            NetworkMath.Linear(context2, 0, 0, p.Target1Proj, target1Query, 0, 0, 1);
            NetworkMath.SiluInPlace(target1Query, 0, d);

            int t1LogitBase = abilityRow * t1Size;
            for (int s = 0; s < t1Size; s++)
            {
                bool legal = t1AnyLegal ? actionMask[t1MaskOffset + s] != 0 : s == 0;
                if (!legal)
                {
                    continue;
                }

                float[] src;
                int srcOffset;
                if (s == 0)
                {
                    src = world;
                    srcOffset = 0;
                }
                else if (s <= mateCount)
                {
                    src = world;
                    srcOffset = (tokMate + s - 1) * d;
                }
                else if (s < cellPoolStart)
                {
                    src = world;
                    srcOffset = (tokEnemy + s - 1 - mateCount) * d;
                }
                else
                {
                    src = cells;
                    srcOffset = (s - cellPoolStart) * d;
                }

                if (hasDestination)
                {
                    Array.Copy(src, srcOffset, pool, s * d, d);
                }

                float bias = NetworkMath.Dot(src, srcOffset, p.Target1Bias.Weight, 0, d) + p.Target1Bias.Bias[0];
                output.Target1Logits[t1LogitBase + s] = NetworkMath.Dot(target1Query, 0, src, srcOffset, d) * headScale + bias;
            }

            int target = Choose(output.Target1Logits, t1LogitBase, t1Size, actionMask, t1MaskOffset, inverseTemperature, output.Target1LogProbs, random);
            if (!hasDestination)
            {
                return new PolicyAction(ActionKind.UseAbility, abilityRow, target, -1);
            }

            Array.Copy(hDecision, 0, concat3, 0, d);
            Array.Copy(world, (tokAbility + abilityRow) * d, concat3, d, d);
            Array.Copy(pool, target * d, concat3, 2 * d, d);
            NetworkMath.Linear(concat3, 0, 0, p.Target2Proj, query, 0, 0, 1);
            NetworkMath.SiluInPlace(query, 0, d);
            for (int c = 0; c < t2Size; c++)
            {
                if (actionMask[t2MaskOffset + c] == 0)
                {
                    continue;
                }

                float bias = NetworkMath.Dot(cells, c * d, p.Target2Bias.Weight, 0, d) + p.Target2Bias.Bias[0];
                output.Target2Logits[c] = NetworkMath.SumOfProducts(query, 0, cells, c * d, d) * headScale + bias;
            }

            int destination = Choose(output.Target2Logits, 0, t2Size, actionMask, t2MaskOffset, inverseTemperature, output.Target2LogProbs, random);
            return new PolicyAction(ActionKind.UseAbility, abilityRow, target, destination);
        }

        private static bool AnyLegal(byte[] mask, int offset, int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (mask[offset + i] != 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static void CheckLength(int? length, int needed, string name)
        {
            if (length == null)
            {
                throw new ArgumentNullException(name);
            }

            if (length.Value < needed)
            {
                throw new ArgumentException(name + " holds " + length.Value + " values; the schema needs " + needed, name);
            }
        }

        private void EncodeCandidatesAndDecisionContextV5(float[] features, byte[] tokenMask)
        {
            // Stage 3a (v5): present candidate rows with move-destination match embedding, cross-attention
            // to the world and masked candidate self-attention. Absent rows stay zeroed.
            Array.Clear(candidates, 0, candidates.Length);
            int selfBase = self.FeatureOffset;
            bool intentMove = features[selfBase + WorldEncoder.SelfIntentMoveCol] > 0.5f
                && features[selfBase + WorldEncoder.SelfIntentHasTargetCol] > 0.5f;
            float intentDx = features[selfBase + WorldEncoder.SelfIntentDxCol];
            float intentDz = features[selfBase + WorldEncoder.SelfIntentDzCol];
            float[] moveDestEmb = p.CurrentMoveDestinationEmbedding;
            bool anyCandValid = false;
            for (int r = 0; r < candidate.Rows; r++)
            {
                bool valid = tokenMask[candidate.MaskOffset + r] != 0;
                candValid[r] = valid;
                anyCandValid |= valid;
            }

            if (anyCandValid)
            {
                encoder.EncodeRows(features, candidate, candValid, p.EncCandidate, candidates);
                if (intentMove)
                {
                    for (int r = 0; r < candidate.Rows; r++)
                    {
                        if (!candValid[r])
                        {
                            continue;
                        }

                        int rowOffset = candidate.RowFeatureOffset(r);
                        if (MathF.Abs(features[rowOffset] - intentDx) < WorldEncoder.IntentPosTolerance
                            && MathF.Abs(features[rowOffset + 1] - intentDz) < WorldEncoder.IntentPosTolerance)
                        {
                            NetworkMath.AddInPlace(candidates, r * d, moveDestEmb, 0, d);
                        }
                    }
                }

                encoder.CrossAttention(p.CandidateCross, candidates, candValid, candidate.Rows,
                    features, candidate, p.CandidateGeo1, p.CandidateGeo2);
                encoder.SelfAttention(p.CandidateSelf, candidates, candValid, candidate.Rows);
            }

            // Stage 3b: present ability cells cross-attending to the world (absent rows stay zeroed).
            Array.Clear(cells, 0, cells.Length);
            bool anyCellValid = false;
            for (int r = 0; r < abilityCell.Rows; r++)
            {
                bool valid = tokenMask[abilityCell.MaskOffset + r] != 0;
                cellValid[r] = valid;
                anyCellValid |= valid;
            }

            if (anyCellValid)
            {
                encoder.EncodeRows(features, abilityCell, cellValid, p.EncAbilityCell, cells);
                encoder.CrossAttention(p.AbilityCellCross, cells, cellValid, abilityCell.Rows,
                    features, abilityCell, p.AbilityCellGeo1, p.AbilityCellGeo2);
            }

            // Fused decision context: {h_ctx, h_cand_cur, h_cand_pool, h_ab_pool}.
            Array.Copy(hContext, 0, decInput, 0, d);
            Array.Clear(decInput, d, d);
            int curCount = 0;
            if (anyCandValid)
            {
                for (int r = 0; r < candidate.Rows; r++)
                {
                    if (candValid[r] && features[candidate.RowFeatureOffset(r) + CandGenCurrentCol] > 0.5f)
                    {
                        curCount++;
                        int at = r * d;
                        for (int c = 0; c < d; c++)
                        {
                            decInput[d + c] += candidates[at + c];
                        }
                    }
                }

                if (curCount > 1)
                {
                    float inv = 1f / curCount;
                    for (int c = 0; c < d; c++)
                    {
                        decInput[d + c] *= inv;
                    }
                }

                encoder.MaskedPool(p.CandidatePoolScore, candidates, candValid, candidate.Rows, decInput, 2 * d);
            }
            else
            {
                Array.Clear(decInput, 2 * d, d);
            }

            if (anyCellValid)
            {
                encoder.MaskedPool(p.AbilityCellPoolScore, cells, cellValid, abilityCell.Rows, decInput, 3 * d);
            }
            else
            {
                Array.Clear(decInput, 3 * d, d);
            }

            NetworkMath.Linear(decInput, 0, 0, p.DecisionProj, row, 0, 0, 1);
            NetworkMath.SiluInPlace(row, 0, d);
            NetworkMath.LayerNorm(row, 0, p.DecisionNorm, eps, hDecision, 0, d);
        }

        private void Forward(float[] features, byte[] tokenMask)
        {
            encoder.Run(features, tokenMask);
            if (isV5)
            {
                EncodeCandidatesAndDecisionContextV5(features, tokenMask);
                Heads();
                return;
            }

            // Stage 3a (v4): every candidate row, cross-attending to the world.
            encoder.EncodeRows(features, candidate, allCandidates, p.EncCandidate, candidates);
            encoder.CrossAttention(p.CandidateCross, candidates, allCandidates, candidate.Rows);

            // Stage 3b (v4): the present ability cells (the trainer zeroes the others afterwards).
            Array.Clear(cells, 0, cells.Length);
            bool anyV4Cell = false;
            for (int r = 0; r < abilityCell.Rows; r++)
            {
                bool valid = tokenMask[abilityCell.MaskOffset + r] != 0;
                cellValid[r] = valid;
                anyV4Cell |= valid;
            }

            if (anyV4Cell)
            {
                encoder.EncodeRows(features, abilityCell, cellValid, p.EncAbilityCell, cells);
                encoder.CrossAttention(p.AbilityCellCross, cells, cellValid, abilityCell.Rows);
            }

            Heads();
        }

        // Stage 4: the kind head and the pointer heads (model.cpp 4.1 to 4.4b).
        private void Heads()
        {
            NetworkMath.Linear(hDecision, 0, 0, p.KindHead, output.KindLogits, 0, 0, 1);

            // Move: sum(q * candidate) / sqrt(d) plus the candidate's bias.
            NetworkMath.Linear(hDecision, 0, 0, p.MoveQuery, query, 0, 0, 1);
            for (int i = 0; i < candidate.Rows; i++)
            {
                output.MoveLogits[i] = NetworkMath.SumOfProducts(query, 0, candidates, i * d, d) * headScale
                    + (NetworkMath.Dot(candidates, i * d, p.MoveBias.Weight, 0, d) + p.MoveBias.Bias[0]);
            }

            // Attack: every target with every verb through one Linear(2d, d) whose halves see the target
            // and the verb; target-major, verb-minor, as the attack option counts them.
            for (int t = 0; t < attackTargets; t++)
            {
                NetworkMath.LinearPart(world, (tokEnemy + t) * d, p.AttackPair, 0, targetPart, t * d);
            }

            for (int v = 0; v < verbRows; v++)
            {
                NetworkMath.LinearPart(world, (tokVerb + v) * d, p.AttackPair, d, verbPart, v * d);
            }

            NetworkMath.Linear(hDecision, 0, 0, p.AttackQuery, query, 0, 0, 1);
            for (int t = 0; t < attackTargets; t++)
            {
                for (int v = 0; v < verbRows; v++)
                {
                    for (int c = 0; c < d; c++)
                    {
                        row[c] = NetworkMath.Silu((targetPart[t * d + c] + verbPart[v * d + c]) + p.AttackPair.Bias[c]);
                    }

                    output.AttackLogits[t * verbRows + v] = NetworkMath.SumOfProducts(query, 0, row, 0, d) * headScale
                        + (NetworkMath.Dot(row, 0, p.AttackBias.Weight, 0, d) + p.AttackBias.Bias[0]);
                }
            }

            // Use ability: the row choice over the ability tokens.
            NetworkMath.Linear(hDecision, 0, 0, p.AbilityQuery, query, 0, 0, 1);
            int abilityRows = actions.AbilitySize;
            for (int r = 0; r < abilityRows; r++)
            {
                int at = (tokAbility + r) * d;
                output.AbilityLogits[r] = NetworkMath.SumOfProducts(query, 0, world, at, d) * headScale
                    + (NetworkMath.Dot(world, at, p.AbilityBias.Weight, 0, d) + p.AbilityBias.Bias[0]);
            }

            // The first-target pool: self, the teammates, the enemies, the ability cells.
            int poolSize = actions.AbilityTarget1Size;
            Array.Copy(world, 0, pool, 0, d);
            Array.Copy(world, tokMate * d, pool, d, (tokEnemy - tokMate) * d);
            Array.Copy(world, tokEnemy * d, pool, (1 + tokEnemy - tokMate) * d, (tokStructure - tokEnemy) * d);
            Array.Copy(cells, 0, pool, (1 + tokStructure - tokMate) * d, abilityCell.Rows * d);
            for (int s = 0; s < poolSize; s++)
            {
                target1Bias[s] = NetworkMath.Dot(pool, s * d, p.Target1Bias.Weight, 0, d) + p.Target1Bias.Bias[0];
            }

            Array.Copy(hDecision, 0, context2, 0, d);
            for (int r = 0; r < abilityRows; r++)
            {
                Array.Copy(world, (tokAbility + r) * d, context2, d, d);
                NetworkMath.Linear(context2, 0, 0, p.Target1Proj, target1Query, 0, 0, 1);
                NetworkMath.SiluInPlace(target1Query, 0, d);
                for (int s = 0; s < poolSize; s++)
                {
                    output.Target1Logits[r * poolSize + s] = NetworkMath.Dot(target1Query, 0, pool, s * d, d) * headScale + target1Bias[s];
                }
            }

            for (int c = 0; c < abilityCell.Rows; c++)
            {
                target2Bias[c] = NetworkMath.Dot(cells, c * d, p.Target2Bias.Weight, 0, d) + p.Target2Bias.Bias[0];
            }
        }

        /// <summary>
        /// Use ability's destination logits for any ability row and first-target slot (model.cpp 4.4c,
        /// the scorer the action law calls with the pair it chose), on the observation of the last
        /// <see cref="Decide(float[], byte[], byte[], ActionSelection)"/>.
        /// </summary>
        public void ScoreTarget2(int abilityRow, int target1Slot, float[] logits)
        {
            if (abilityRow < 0 || abilityRow >= actions.AbilitySize)
            {
                throw new ArgumentOutOfRangeException(nameof(abilityRow), abilityRow, null);
            }

            if (target1Slot < 0 || target1Slot >= actions.AbilityTarget1Size)
            {
                throw new ArgumentOutOfRangeException(nameof(target1Slot), target1Slot, null);
            }

            CheckLength(logits?.Length, actions.AbilityTarget2Size, nameof(logits));
            lock (sync)
            {
                if (!decided)
                {
                    throw new InvalidOperationException("no observation yet: call Decide first");
                }

                Target2(abilityRow, target1Slot, logits);
            }
        }

        private void Target2(int abilityRow, int target1Slot, float[] logits)
        {
            Array.Copy(hDecision, 0, concat3, 0, d);
            Array.Copy(world, (tokAbility + abilityRow) * d, concat3, d, d);
            Array.Copy(pool, target1Slot * d, concat3, 2 * d, d);
            NetworkMath.Linear(concat3, 0, 0, p.Target2Proj, query, 0, 0, 1);
            NetworkMath.SiluInPlace(query, 0, d);
            for (int c = 0; c < abilityCell.Rows; c++)
            {
                logits[c] = NetworkMath.SumOfProducts(query, 0, cells, c * d, d) * headScale + target2Bias[c];
            }
        }

        // The action law (factorized action heads): each head's masked log-softmax of logits times
        // 1 / temperature; the kind, then its argument; Use ability's row, first target and, for a row
        // with any legal destination, the destination. Greedy takes each head's first maximum.
        private void SelectAction(byte[] mask, ActionSelection selection)
        {
            float inverseTemperature = selection.IsGreedy ? 1f : 1f / selection.Temperature;
            IRandomSource random = selection.Random;

            int kind = Choose(output.KindLogits, 0, actions.KindSize, mask, actions.KindOffset, inverseTemperature, output.KindLogProbs, random);
            ActionKind kindName = kindOfHead[kind];
            int move = Choose(output.MoveLogits, 0, actions.MoveSize, mask, actions.MoveOffset, inverseTemperature, output.MoveLogProbs,
                kindName == ActionKind.Move ? random : null);
            int attack = Choose(output.AttackLogits, 0, actions.AttackSize, mask, actions.AttackOffset, inverseTemperature,
                output.AttackLogProbs, kindName == ActionKind.Attack ? random : null);

            IRandomSource abilityRandom = kindName == ActionKind.UseAbility ? random : null;
            int abilityRow = Choose(output.AbilityLogits, 0, actions.AbilitySize, mask, actions.AbilityOffset, inverseTemperature,
                output.AbilityLogProbs, abilityRandom);
            int t1Size = actions.AbilityTarget1Size;
            int target = Choose(output.Target1Logits, abilityRow * t1Size, t1Size, mask, actions.AbilityTarget1Offset + abilityRow * t1Size,
                inverseTemperature, output.Target1LogProbs, abilityRandom);
            output.Target2Ability = abilityRow;
            output.Target2Target = target;
            Target2(abilityRow, target, output.Target2Logits);
            int t2Size = actions.AbilityTarget2Size;
            int t2MaskOffset = actions.AbilityTarget2Offset + abilityRow * t2Size;
            bool hasDestination = false;
            for (int i = 0; i < t2Size; i++)
            {
                hasDestination |= mask[t2MaskOffset + i] != 0;
            }

            int destination = Choose(output.Target2Logits, 0, t2Size, mask, t2MaskOffset, inverseTemperature, output.Target2LogProbs,
                hasDestination ? abilityRandom : null);

            switch (kindName)
            {
                case ActionKind.Move:
                    output.Action = new PolicyAction(kindName, move);
                    break;
                case ActionKind.Attack:
                    output.Action = new PolicyAction(kindName, attack);
                    break;
                case ActionKind.UseAbility:
                    output.Action = new PolicyAction(kindName, abilityRow, target, hasDestination ? destination : -1);
                    break;
                default:
                    output.Action = new PolicyAction(kindName);
                    break;
            }
        }

        // One head: the masked log-softmax (no legal entry: the first entry stands in, as
        // safe_masked_logits has it), then the first maximum, or a draw when a random source is given.
        private int Choose(float[] logits, int offset, int count, byte[] mask, int maskOffset, float inverseTemperature,
            float[] logProbs, IRandomSource random)
        {
            bool anyLegal = false;
            for (int i = 0; i < count; i++)
            {
                anyLegal |= mask[maskOffset + i] != 0;
            }

            for (int i = 0; i < count; i++)
            {
                bool legal = anyLegal ? mask[maskOffset + i] != 0 : i == 0;
                maskedLogits[i] = legal ? logits[offset + i] * inverseTemperature : NetworkMath.MaskedLogit;
            }

            float logSum = NetworkMath.LogSumExp(maskedLogits, 0, count);
            int best = 0;
            float bestValue = float.NegativeInfinity;
            for (int i = 0; i < count; i++)
            {
                float lp = maskedLogits[i] - logSum;
                logProbs[i] = lp;
                bool legal = anyLegal ? mask[maskOffset + i] != 0 : i == 0;
                float value = legal ? lp : NetworkMath.MaskedLogit;
                if (value > bestValue)
                {
                    bestValue = value;
                    best = i;
                }
            }

            if (random == null)
            {
                return best;
            }

            // Inverse CDF over the legal entries with a uniform draw in [0, 1) at 24 bits.
            double u = random.Range(0, 1 << 24) / (double)(1 << 24);
            double cumulative = 0;
            int last = best;
            for (int i = 0; i < count; i++)
            {
                bool legal = anyLegal ? mask[maskOffset + i] != 0 : i == 0;
                if (!legal)
                {
                    continue;
                }

                last = i;
                cumulative += Math.Exp(logProbs[i]);
                if (u < cumulative)
                {
                    return i;
                }
            }

            return last;
        }
    }
}
