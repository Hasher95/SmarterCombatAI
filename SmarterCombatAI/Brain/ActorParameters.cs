using System;
using System.Collections.Generic;

namespace SmarterCombatAI.Brain
{
    /// <summary>
    /// The actor's shape: what model.json records because the tensors cannot tell it (the head count
    /// and LayerNorm's epsilon), and the sizes the tensors must match.
    /// </summary>
    public sealed class NetworkConfig
    {
        public NetworkConfig(int dModel, int heads, int ffnDim, int worldLayers, float layerNormEps, int archVersion = 1)
        {
            if (dModel <= 0 || heads <= 0 || ffnDim <= 0 || worldLayers <= 0 || !(layerNormEps > 0f))
            {
                throw new ArgumentException("network sizes and epsilon must be positive");
            }

            if (dModel % heads != 0)
            {
                throw new ArgumentException("d_model " + dModel + " is not divisible by " + heads + " heads");
            }

            if (archVersion < 1 || archVersion > 4)
            {
                throw new ArgumentException("unsupported arch_version " + archVersion + " (expected 1, 2, 3 or 4)");
            }

            DModel = dModel;
            Heads = heads;
            FfnDim = ffnDim;
            WorldLayers = worldLayers;
            LayerNormEps = layerNormEps;
            ArchVersion = archVersion;
        }

        public int DModel { get; }

        public int Heads { get; }

        public int FfnDim { get; }

        /// <summary>Self-attention blocks over the world tokens.</summary>
        public int WorldLayers { get; }

        public float LayerNormEps { get; }

        /// <summary>Architecture version: 1 for v4, 2 for v5, 3 for v5_geo (+ 2D pairwise geometric attention bias), 4 for v6_geo (+ C1 softcap_3 + ability-cell 2D geo bias).</summary>
        public int ArchVersion { get; }

        public bool IsV5 => ArchVersion >= 2;

        public bool HasGeoBias => ArchVersion >= 3;

        public bool HasInputSoftcap => ArchVersion >= 4;

        public bool HasAbilityCellGeoBias => ArchVersion >= 4;

        public int HeadDim => DModel / Heads;
    }

    /// <summary>A linear layer's tensors: y = x W^T + b, with W row-major [Out, In].</summary>
    public sealed class LinearParams
    {
        internal LinearParams(float[] weight, float[] bias, int inDim, int outDim)
        {
            Weight = weight;
            Bias = bias;
            In = inDim;
            Out = outDim;
            PackedWeight = weight != null ? NetworkMath.PackWeight(weight, inDim, outDim) : null;
        }

        public float[] Weight { get; }

        public float[] Bias { get; }

        public int In { get; }

        public int Out { get; }

        /// <summary>16-output-column panels [panel, k, 16] for tiled SIMD GEMM; null when Out &lt; 16.</summary>
        internal float[] PackedWeight { get; }
    }

    public sealed class LayerNormParams
    {
        internal LayerNormParams(float[] weight, float[] bias)
        {
            Weight = weight;
            Bias = bias;
        }

        public float[] Weight { get; }

        public float[] Bias { get; }
    }

    /// <summary>Linear(in, d), LayerNorm, SiLU, Linear(d, d), plus an optional learned type embedding.</summary>
    public sealed class TokenEncoderParams
    {
        internal TokenEncoderParams(LinearParams fc1, LayerNormParams ln1, LinearParams fc2, float[] typeEmbedding)
        {
            Fc1 = fc1;
            Ln1 = ln1;
            Fc2 = fc2;
            TypeEmbedding = typeEmbedding;
        }

        public LinearParams Fc1 { get; }

        public LayerNormParams Ln1 { get; }

        public LinearParams Fc2 { get; }

        /// <summary>Added to every token of the family; null for an encoder without one.</summary>
        public float[] TypeEmbedding { get; }
    }

    /// <summary>A Pre-LN self-attention block with its residual SiLU feed-forward.</summary>
    public sealed class SelfAttentionParams
    {
        internal SelfAttentionParams(LayerNormParams ln1, LinearParams qkv, LinearParams outProj, LayerNormParams ln2,
            LinearParams ffn1, LinearParams ffn2)
        {
            Ln1 = ln1;
            Qkv = qkv;
            OutProj = outProj;
            Ln2 = ln2;
            Ffn1 = ffn1;
            Ffn2 = ffn2;
        }

        public LayerNormParams Ln1 { get; }

        public LinearParams Qkv { get; }

        public LinearParams OutProj { get; }

        public LayerNormParams Ln2 { get; }

        public LinearParams Ffn1 { get; }

        public LinearParams Ffn2 { get; }
    }

    /// <summary>A Pre-LN cross-attention block (queries attend to the world tokens) with its feed-forward.</summary>
    public sealed class CrossAttentionParams
    {
        internal CrossAttentionParams(LayerNormParams lnQ, LayerNormParams lnKv, LinearParams q, LinearParams kv,
            LinearParams outProj, LayerNormParams lnFfn, LinearParams ffn1, LinearParams ffn2)
        {
            LnQ = lnQ;
            LnKv = lnKv;
            Q = q;
            Kv = kv;
            OutProj = outProj;
            LnFfn = lnFfn;
            Ffn1 = ffn1;
            Ffn2 = ffn2;
        }

        public LayerNormParams LnQ { get; }

        public LayerNormParams LnKv { get; }

        public LinearParams Q { get; }

        public LinearParams Kv { get; }

        public LinearParams OutProj { get; }

        public LayerNormParams LnFfn { get; }

        public LinearParams Ffn1 { get; }

        public LinearParams Ffn2 { get; }
    }

    /// <summary>
    /// The trained actor's tensors (RimWorldActor), bound by name from
    /// a weight file and checked against the network config and the observation schema.
    /// </summary>
    /// <remarks>
    /// Names follow the trainer's ParamStore: <c>actor.world.*</c> for the world encoder,
    /// <c>actor.*</c> for the candidate and ability-cell encoders and the heads. Binding refuses a missing
    /// or extra tensor, a wrong shape, and a schema whose families or action heads differ from what the
    /// network was built around.
    /// </remarks>
    public sealed class ActorParameters
    {
        /// <summary>The world encoder's token families, schema name and the trainer's encoder name.</summary>
        internal static readonly string[,] WorldFamilies =
        {
            { "self", "enc_self" },
            { "context", "enc_ctx" },
            { "verb", "enc_verb" },
            { "teammate", "enc_mate" },
            { "enemy", "enc_enemy" },
            { "structure", "enc_struct" },
            { "cell_target", "enc_cell" },
            { "hazard", "enc_hazard" },
        };

        private ActorParameters() { }

        public NetworkConfig Config { get; private set; }

        public bool HasAbilities { get; private set; }

        internal WorldEncoderParameters World { get; private set; }

        public TokenEncoderParams EncSelf => World.EncSelf;

        public TokenEncoderParams EncContext => World.EncContext;

        public TokenEncoderParams EncVerb => World.EncVerb;

        public TokenEncoderParams EncTeammate => World.EncTeammate;

        public TokenEncoderParams EncEnemy => World.EncEnemy;

        public TokenEncoderParams EncStructure => World.EncStructure;

        public TokenEncoderParams EncCellTarget => World.EncCellTarget;

        public TokenEncoderParams EncHazard => World.EncHazard;

        public TokenEncoderParams EncAbility => World.EncAbility;

        public IReadOnlyList<SelfAttentionParams> WorldBlocks => World.WorldBlocks;

        public LinearParams PoolScore => World.PoolScore;

        public LinearParams ContextProj => World.ContextProj;

        public LayerNormParams ContextNorm => World.ContextNorm;

        public TokenEncoderParams EncCandidate { get; private set; }

        public CrossAttentionParams CandidateCross { get; private set; }

        public LinearParams KindHead { get; private set; }

        public LinearParams MoveQuery { get; private set; }

        public LinearParams MoveBias { get; private set; }

        public LinearParams AttackPair { get; private set; }

        public LinearParams AttackQuery { get; private set; }

        public LinearParams AttackBias { get; private set; }

        public TokenEncoderParams EncAbilityCell { get; private set; }

        public CrossAttentionParams AbilityCellCross { get; private set; }

        public LinearParams AbilityQuery { get; private set; }

        public LinearParams AbilityBias { get; private set; }

        public LinearParams Target1Proj { get; private set; }

        public LinearParams Target1Bias { get; private set; }

        public LinearParams Target2Proj { get; private set; }

        public LinearParams Target2Bias { get; private set; }

        public float[] CurrentTargetEmbedding => World.CurrentTargetEmbedding;

        public float[] CurrentTargetWarmupEmbedding => World.CurrentTargetWarmupEmbedding;

        public float[] CurrentMoveDestinationEmbedding { get; private set; }

        public SelfAttentionParams CandidateSelf { get; private set; }

        public LinearParams CandidatePoolScore { get; private set; }

        public LinearParams AbilityCellPoolScore { get; private set; }

        public LinearParams DecisionProj { get; private set; }

        public LayerNormParams DecisionNorm { get; private set; }

        public LinearParams CandidateGeo1 { get; private set; }

        public LinearParams CandidateGeo2 { get; private set; }

        public LinearParams AbilityCellGeo1 { get; private set; }

        public LinearParams AbilityCellGeo2 { get; private set; }

        /// <summary>Scalars over every bound tensor (the trainer's actor_params).</summary>
        public long ParameterCount { get; private set; }

        /// <summary>
        /// The tensor names and shapes the actor needs, in the trainer's parameter order, for a schema and
        /// config (the packaging tool and the tests use it to check or build a weight file).
        /// </summary>
        public static List<KeyValuePair<string, int[]>> ExpectedTensors(NetworkConfig config, ObservationSchema schema)
        {
            CheckSchemaFitsNetwork(schema.Format, config, schema);
            var spec = new ParameterSpec(config, null);
            Declare(spec, config, schema);
            return spec.Declared;
        }

        public static ActorParameters Bind(WeightFile weights, NetworkConfig config, ObservationSchema schema)
        {
            CheckSchemaFitsNetwork(weights.File, config, schema);
            CheckFamilyWidths(weights, config, schema);

            var spec = new ParameterSpec(config, weights);
            ActorParameters result = Declare(spec, config, schema);
            spec.Finish();
            result.ParameterCount = spec.ParameterCount;
            return result;
        }

        private static ActorParameters Declare(ParameterSpec spec, NetworkConfig config, ObservationSchema schema)
        {
            int d = config.DModel;
            var p = new ActorParameters { Config = config };
            p.HasAbilities = schema.Actions.HasAbilities;
            p.World = WorldEncoderParameters.Declare(spec, config, schema, "actor.world");
            p.EncCandidate = spec.Encoder("actor.enc_cand", schema.Family("candidate").Width, false);
            p.CandidateCross = spec.Cross("actor.cand_cross");
            p.KindHead = spec.Linear("actor.kind_head", d, schema.Actions.KindSize);
            p.MoveQuery = spec.Linear("actor.move_query", d, d);
            p.MoveBias = spec.Linear("actor.move_bias", d, 1);
            p.AttackPair = spec.Linear("actor.atk_pair", 2 * d, d);
            p.AttackQuery = spec.Linear("actor.atk_query", d, d);
            p.AttackBias = spec.Linear("actor.atk_bias", d, 1);

            if (p.HasAbilities)
            {
                p.EncAbilityCell = spec.Encoder("actor.enc_ab_cell", schema.Family("ability_cell").Width, false);
                p.AbilityCellCross = spec.Cross("actor.ab_cell_cross");
                p.AbilityQuery = spec.Linear("actor.ab_query", d, d);
                p.AbilityBias = spec.Linear("actor.ab_bias", d, 1);
                p.Target1Proj = spec.Linear("actor.ab_t1_proj", 2 * d, d);
                p.Target1Bias = spec.Linear("actor.ab_t1_bias", d, 1);
                p.Target2Proj = spec.Linear("actor.ab_t2_proj", 3 * d, d);
                p.Target2Bias = spec.Linear("actor.ab_t2_bias", d, 1);
            }

            if (config.IsV5)
            {
                p.CurrentMoveDestinationEmbedding = spec.Embedding("actor.cur_move_dest_emb");
                p.CandidateSelf = spec.Self("actor.cand_self");
                p.CandidatePoolScore = spec.Linear("actor.cand_pool.score", d, 1);
                int decInMult = 3;
                if (p.HasAbilities)
                {
                    p.AbilityCellPoolScore = spec.Linear("actor.ab_cell_pool.score", d, 1);
                    decInMult = 4;
                }

                p.DecisionProj = spec.Linear("actor.dec_proj", decInMult * d, d);
                p.DecisionNorm = spec.Norm("actor.dec_ln");
            }

            if (config.HasGeoBias)
            {
                p.CandidateGeo1 = spec.Linear("actor.cand_geo1", 7, 16);
                p.CandidateGeo2 = spec.Linear("actor.cand_geo2", 16, config.Heads);
            }

            if (config.HasAbilityCellGeoBias && p.HasAbilities)
            {
                p.AbilityCellGeo1 = spec.Linear("actor.ab_cell_geo1", 7, 16);
                p.AbilityCellGeo2 = spec.Linear("actor.ab_cell_geo2", 16, config.Heads);
            }

            return p;
        }

        // The heads are built around one schema shape (model.cpp's world token order and pointer pools);
        // a schema laid out otherwise would feed the right numbers to the wrong head.
        private static void CheckSchemaFitsNetwork(string file, NetworkConfig config, ObservationSchema schema)
        {
            var problems = new List<string>();
            foreach (string name in new[] { "self", "context", "verb", "teammate", "enemy", "structure", "cell_target", "hazard", "candidate" })
            {
                if (!schema.TryGetFamily(name, out SchemaFamily family) || family.Rows == 0)
                {
                    problems.Add("it has no " + name + " rows");
                }
            }

            if (problems.Count == 0)
            {
                ActionLayout actions = schema.Actions;
                if (schema.Family("self").Rows != 1 || schema.Family("context").Rows != 1)
                {
                    problems.Add("self and context must have one row each");
                }

                if (actions.MoveFamily != "candidate")
                {
                    problems.Add("Move points into " + actions.MoveFamily + ", not the candidate rows");
                }

                if (!SlotsAre(actions.AttackTargetSlots, "enemy", "structure", "cell_target"))
                {
                    problems.Add("Attack's targets are not the enemy, structure and cell_target rows in that order");
                }

                if (actions.VerbSlots.Count != schema.Family("verb").Rows)
                {
                    problems.Add("Attack has " + actions.VerbSlots.Count + " verb slots but the verb family has "
                        + schema.Family("verb").Rows + " rows");
                }

                if (actions.HasAbilities)
                {
                    if (!schema.TryGetFamily("ability", out _) || !schema.TryGetFamily("ability_cell", out _))
                    {
                        problems.Add("Use ability needs the ability and ability_cell families");
                    }
                    else
                    {
                        if (actions.AbilityFamily != "ability" || actions.AbilityTarget2Family != "ability_cell")
                        {
                            problems.Add("Use ability chooses among " + actions.AbilityFamily + " rows and "
                                + actions.AbilityTarget2Family + " destinations, not ability and ability_cell");
                        }

                        if (!SlotsAre(actions.AbilityTarget1Slots, "self", "teammate", "enemy", "ability_cell"))
                        {
                            problems.Add("Use ability's first targets are not self, teammate, enemy and ability_cell in that order");
                        }
                    }
                }

                if (config.IsV5)
                {
                    if (schema.Family("self").Width <= WorldEncoder.SelfIntentDzCol)
                    {
                        problems.Add("v5 needs self intent columns through index " + WorldEncoder.SelfIntentDzCol);
                    }

                    if (schema.Family("enemy").Width < 2 || schema.Family("structure").Width < 2)
                    {
                        problems.Add("v5 needs relative (dx, dz) coordinates on enemy and structure rows");
                    }

                    if (schema.Family("candidate").Width <= ActorInference.CandGenCurrentCol)
                    {
                        problems.Add("v5 needs candidate Current flag column at index " + ActorInference.CandGenCurrentCol);
                    }
                }
            }

            if (problems.Count > 0)
            {
                throw new ModelFormatException(file, "the schema (" + schema.Format + ") does not fit the actor network: "
                    + string.Join("; ", problems.ToArray()));
            }
        }

        private static bool SlotsAre(IReadOnlyList<TargetSlotRange> ranges, params string[] families)
        {
            if (ranges.Count != families.Length)
            {
                return false;
            }

            for (int i = 0; i < families.Length; i++)
            {
                if (ranges[i].Family != families[i])
                {
                    return false;
                }
            }

            return true;
        }

        // The likeliest mismatch is weights trained on another schema, which shows first in the encoders'
        // input widths; name the family rather than only the tensor.
        private static void CheckFamilyWidths(WeightFile weights, NetworkConfig config, ObservationSchema schema)
        {
            var encoders = new List<KeyValuePair<string, string>>();
            for (int i = 0; i < WorldFamilies.GetLength(0); i++)
            {
                encoders.Add(new KeyValuePair<string, string>(WorldFamilies[i, 0], "actor.world." + WorldFamilies[i, 1]));
            }

            encoders.Add(new KeyValuePair<string, string>("candidate", "actor.enc_cand"));
            if (schema.Actions.HasAbilities)
            {
                encoders.Add(new KeyValuePair<string, string>("ability", "actor.world.enc_ability"));
                encoders.Add(new KeyValuePair<string, string>("ability_cell", "actor.enc_ab_cell"));
            }

            var problems = new List<string>();
            foreach (KeyValuePair<string, string> encoder in encoders)
            {
                if (!weights.TryGet(encoder.Value + ".fc1.w", out WeightTensor fc1) || fc1.Shape.Length != 2)
                {
                    continue;
                }

                int width = schema.Family(encoder.Key).Width;
                if (fc1.Shape[1] != width || fc1.Shape[0] != config.DModel)
                {
                    problems.Add("the " + encoder.Key + " family is " + width + " wide but " + fc1.Name + " is " + fc1.ShapeText);
                }
            }

            if (problems.Count > 0)
            {
                throw new ModelFormatException(weights.File, "the weights were not trained on this schema (" + schema.Format
                    + ", d_model " + config.DModel + "): " + string.Join("; ", problems.ToArray()));
            }
        }
    }
}
