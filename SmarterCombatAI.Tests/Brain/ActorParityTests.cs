using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using Xunit;
using Xunit.Abstractions;

namespace SmarterCombatAI.Tests.Brain
{
    /// <summary>
    /// The C# forward pass against the trainer's own (optional external trainer parity fixtures in float32) on every recorded decision of each packaged model.
    /// </summary>
    public sealed class ActorParityTests
    {
        public const string V5Breakthrough = "v5-4v4-breakthrough-train_v2";
        public const string Grandmaster = "v4-grandmaster-20261204-0915-gm_ppo";
        public const string ChampionPolished = "v4-vanilla-polish-v2-20261203-1044-polish_ppo";
        public const string Champion = "v4-vanilla-champion-20261202-2250-full_suite";
        public const string Turbo = "v2-turbo-20261201-2226-full_suite";

        // The largest difference allowed per logit: |c# - trainer| <= Tolerance * (1 + |trainer|). The pass sums
        // its matrix products in another order than MLX's BLAS; the worst seen is 1.8e-5 (the move head).
        private const double Tolerance = 1e-4;

        private readonly ITestOutputHelper log;

        public ActorParityTests(ITestOutputHelper log)
        {
            this.log = log;
        }

        [Theory]
        [InlineData(V5Breakthrough)]
        [InlineData(Grandmaster)]
        [InlineData(ChampionPolished)]
        [InlineData(Champion)]
        [InlineData(Turbo)]
        [InlineData("brain_vanilla_v4")]
        [InlineData("brain_ce_v4")]
        public void MatchesTheTrainerOnEveryRecordedDecision(string name)
        {
            ModelFolder model = ModelFolder.Load(ModelStore.ModelFolder(name));
            if (!ModelStore.TryGetFixture(name, out string fixturePath)) { return; }
            ParityFixture fixture = ParityFixture.Read(fixturePath);
            var inference = new ActorInference(model);
            var heads = new[] { "kind", "move", "attack", "ability", "target1", "target2", "target2 (random pair)" };
            var worst = new double[heads.Length];
            var worstScaled = new double[heads.Length];
            var randomPair = new float[model.Schema.Actions.AbilityTarget2Size];
            var failures = new List<string>();
            int greedySame = 0, kindsUseAbility = 0, destinations = 0, abilityTargetPairs = 0;

            foreach (FixtureDecision d in fixture.Decisions)
            {
                ActorOutput output = inference.Decide(d.Features, d.TokenMask, d.ActionMask);
                Compare(0, output.KindLogits, d.Kind, worst, worstScaled);
                Compare(1, output.MoveLogits, d.Move, worst, worstScaled);
                Compare(2, output.AttackLogits, d.Attack, worst, worstScaled);
                Compare(3, output.AbilityLogits, d.Ability, worst, worstScaled);
                Compare(4, output.Target1Logits, d.Target1, worst, worstScaled);
                if (output.Target2Ability == d.Target2Ability && output.Target2Target == d.Target2Target)
                {
                    Compare(5, output.Target2Logits, d.Target2, worst, worstScaled);
                }

                if (d.RandomAbility >= 0)
                {
                    inference.ScoreTarget2(d.RandomAbility, d.RandomTarget, randomPair);
                    Compare(6, randomPair, d.Target2Random, worst, worstScaled);
                    abilityTargetPairs++;
                }

                int[] action = Of(output.Action);
                if (action.SequenceEqual(d.Greedy))
                {
                    greedySame++;
                }
                else
                {
                    failures.Add(Describe(fixture, d) + ": C# " + output.Action + ", trainer " + string.Join(",", d.Greedy));
                }

                kindsUseAbility += output.Action.Kind == ActionKind.UseAbility ? 1 : 0;
                destinations += output.Action.Destination >= 0 ? 1 : 0;
            }

            log.WriteLine("{0}: {1} decisions from {2}; greedy actions equal {3}/{1} (Use ability {4}, with a destination {5})",
                name, fixture.Decisions.Count, string.Join(", ", fixture.Scenarios), greedySame, kindsUseAbility, destinations);
            for (int h = 0; h < heads.Length; h++)
            {
                log.WriteLine("  {0,-22} largest |c# - trainer| {1:E2}, as a share of 1 + |trainer| {2:E2}", heads[h], worst[h], worstScaled[h]);
            }

            Assert.Empty(failures);
            for (int h = 0; h < heads.Length; h++)
            {
                Assert.True(worstScaled[h] <= Tolerance, heads[h] + " differs by " + worstScaled[h].ToString("E2", CultureInfo.InvariantCulture));
            }

            Assert.Equal(fixture.Decisions.Count, greedySame);
            Assert.True(abilityTargetPairs > 0, "the fixture should exercise destination scoring for a legal ability");
        }

        [Theory]
        [InlineData(V5Breakthrough)]
        [InlineData(Grandmaster)]
        [InlineData(ChampionPolished)]
        [InlineData(Champion)]
        [InlineData(Turbo)]
        [InlineData("brain_vanilla_v4")]
        [InlineData("brain_ce_v4")]
        public void ReportsWhereTheTrainersBf16EvaluationActsOtherwise(string name)
        {
            // rw_eval --greedy --bf16 computes the same network in BF16 on the Metal GPU; sca_parity recorded its
            // greedy action next to the float32 one. The C# pass is float32: where they differ, this is the
            // float32 log-probability margin of the float32 choice over the BF16 one in the first head they part.
            ModelFolder model = ModelFolder.Load(ModelStore.ModelFolder(name));
            if (!ModelStore.TryGetFixture(name, out string fixturePath)) { return; }
            ParityFixture fixture = ParityFixture.Read(fixturePath);
            var inference = new ActorInference(model);
            var margins = new List<string>();
            int gpuSame = 0, cpuSame = 0, gpuCpuSame = 0;
            foreach (FixtureDecision d in fixture.Decisions)
            {
                gpuSame += d.Bf16Gpu.SequenceEqual(d.Greedy) ? 1 : 0;
                cpuSame += d.Bf16Cpu.SequenceEqual(d.Greedy) ? 1 : 0;
                gpuCpuSame += d.Bf16Cpu.SequenceEqual(d.Bf16Gpu) ? 1 : 0;
                if (d.Bf16Gpu.SequenceEqual(d.Greedy))
                {
                    continue;
                }

                ActorOutput output = inference.Decide(d.Features, d.TokenMask, d.ActionMask);
                margins.Add(Margin(output, d.Greedy, d.Bf16Gpu) + " at " + Describe(fixture, d));
            }

            int n = fixture.Decisions.Count;
            log.WriteLine("{0}: greedy float32 equals BF16 on the GPU (rw_eval's) {1}/{4} ({5:P1}), BF16 on the CPU {2}/{4}; "
                + "the two BF16 runs agree {3}/{4}", name, gpuSame, cpuSame, gpuCpuSame, n, gpuSame / (double)n);
            foreach (string margin in margins)
            {
                log.WriteLine("  " + margin);
            }

            Assert.True(gpuSame >= n * 0.9, "BF16 and float32 part on more than a tenth of the decisions");
        }

        [Fact]
        public void SamplesOnlyLegalActionsAndRepeatsWithItsSeed()
        {
            ModelFolder model = ModelFolder.Load(ModelStore.ModelFolder(Champion));
            if (!ModelStore.TryGetFixture(Champion, out string fixturePath)) { return; }
            ParityFixture fixture = ParityFixture.Read(fixturePath);
            var inference = new ActorInference(model);
            ActionLayout layout = model.Schema.Actions;
            var first = new List<PolicyAction>();
            var second = new List<PolicyAction>();
            foreach (List<PolicyAction> run in new[] { first, second })
            {
                var random = new SeededRandom(7);
                foreach (FixtureDecision d in fixture.Decisions.Take(120))
                {
                    PolicyAction action = inference.Decide(d.Features, d.TokenMask, d.ActionMask, ActionSelection.Sample(1.5f, random)).Action;
                    Assert.True(IsLegal(layout, d.ActionMask, action), action + " is not legal at " + Describe(fixture, d));
                    run.Add(action);
                }
            }

            Assert.Equal(first, second);
            int greedyDiffers = fixture.Decisions.Take(120).Zip(first, (d, a) => Of(a).SequenceEqual(d.Greedy) ? 0 : 1).Sum();
            Assert.True(greedyDiffers > 0, "sampling at temperature 1.5 should leave the greedy choice somewhere");
        }

        [Theory]
        [InlineData(V5Breakthrough)]
        [InlineData(Grandmaster)]
        [InlineData(ChampionPolished)]
        [InlineData(Champion)]
        [InlineData(Turbo)]
        [InlineData("brain_vanilla_v4")]
        [InlineData("brain_ce_v4")]
        public void DecideForPlayMatchesFullDecideOnGreedyAndSampledActions(string name)
        {
            ModelFolder model = ModelFolder.Load(ModelStore.ModelFolder(name));
            if (!ModelStore.TryGetFixture(name, out string fixturePath)) { return; }
            ParityFixture fixture = ParityFixture.Read(fixturePath);
            var inference = new ActorInference(model);
            var fullRandom = new SeededRandom(17);
            var playRandom = new SeededRandom(17);

            foreach (FixtureDecision d in fixture.Decisions)
            {
                PolicyAction fullGreedy = inference.Decide(d.Features, d.TokenMask, d.ActionMask).Action;
                PolicyAction playGreedy = inference.DecideForPlay(d.Features, d.TokenMask, d.ActionMask);
                Assert.Equal(fullGreedy, playGreedy);

                PolicyAction fullSampled = inference.Decide(d.Features, d.TokenMask, d.ActionMask, ActionSelection.Sample(1.5f, fullRandom)).Action;
                PolicyAction playSampled = inference.DecideForPlay(d.Features, d.TokenMask, d.ActionMask, ActionSelection.Sample(1.5f, playRandom));
                Assert.Equal(fullSampled, playSampled);
            }
        }

        [Fact]
        public void MatchesExtraModelFromEnvironmentIfConfigured()
        {
            string extra = Environment.GetEnvironmentVariable("SCA_PARITY_EXTRA_MODEL");
            if (string.IsNullOrEmpty(extra))
            {
                return;
            }

            MatchesTheTrainerOnEveryRecordedDecision(extra);
            DecideForPlayMatchesFullDecideOnGreedyAndSampledActions(extra);
        }

        private static bool IsLegal(ActionLayout layout, byte[] mask, PolicyAction action)
        {
            if (mask[ActionKinds.MaskIndex(layout, action.Kind)] == 0)
            {
                return false;
            }

            switch (action.Kind)
            {
                case ActionKind.Move:
                    return mask[layout.MoveOffset + action.Argument] != 0;
                case ActionKind.Attack:
                    return mask[layout.AttackOffset + action.Argument] != 0;
                case ActionKind.UseAbility:
                    bool rowLegal = mask[layout.AbilityOffset + action.Argument] != 0;
                    bool targetLegal = mask[layout.AbilityTarget1Offset + action.Argument * layout.AbilityTarget1Size + action.Target] != 0;
                    bool anyDestination = false;
                    for (int i = 0; i < layout.AbilityTarget2Size; i++)
                    {
                        anyDestination |= mask[layout.AbilityTarget2Offset + action.Argument * layout.AbilityTarget2Size + i] != 0;
                    }

                    bool destinationLegal = anyDestination
                        ? action.Destination >= 0 && mask[layout.AbilityTarget2Offset + action.Argument * layout.AbilityTarget2Size + action.Destination] != 0
                        : action.Destination == -1;
                    return rowLegal && targetLegal && destinationLegal;
                default:
                    return action.Argument == -1 && action.Target == -1 && action.Destination == -1;
            }
        }

        private static void Compare(int head, float[] actual, float[] expected, double[] worst, double[] worstScaled)
        {
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < expected.Length; i++)
            {
                double difference = Math.Abs((double)actual[i] - expected[i]);
                worst[head] = Math.Max(worst[head], difference);
                worstScaled[head] = Math.Max(worstScaled[head], difference / (1.0 + Math.Abs(expected[i])));
            }
        }

        private static int[] Of(PolicyAction action)
        {
            return new[] { (int)action.Kind, action.Argument, action.Target, action.Destination };
        }

        private static string Describe(ParityFixture fixture, FixtureDecision d)
        {
            return fixture.Scenarios[d.Scenario] + " seed " + d.Seed + " tick " + d.Tick + " pawn " + d.Pawn;
        }

        private static string Margin(ActorOutput output, int[] float32, int[] bf16)
        {
            if (float32[0] != bf16[0])
            {
                return "kind " + float32[0] + " over " + bf16[0] + " by " + Nats(output.KindLogProbs, float32[0], bf16[0]);
            }

            switch ((ActionKind)float32[0])
            {
                case ActionKind.Move:
                    return "move " + float32[1] + " over " + bf16[1] + " by " + Nats(output.MoveLogProbs, float32[1], bf16[1]);
                case ActionKind.Attack:
                    return "attack " + float32[1] + " over " + bf16[1] + " by " + Nats(output.AttackLogProbs, float32[1], bf16[1]);
                default:
                    if (float32[1] != bf16[1])
                    {
                        return "ability " + float32[1] + " over " + bf16[1] + " by " + Nats(output.AbilityLogProbs, float32[1], bf16[1]);
                    }

                    if (float32[2] != bf16[2])
                    {
                        return "first target " + float32[2] + " over " + bf16[2] + " by " + Nats(output.Target1LogProbs, float32[2], bf16[2]);
                    }

                    return "destination " + float32[3] + " over " + bf16[3] + " by " + Nats(output.Target2LogProbs, float32[3], bf16[3]);
            }
        }

        private static string Nats(float[] logProbs, int chosen, int other)
        {
            double margin = logProbs[chosen] - logProbs[other];
            return margin.ToString("F4", CultureInfo.InvariantCulture) + " nats (p " + Math.Exp(logProbs[chosen]).ToString("F3", CultureInfo.InvariantCulture)
                + " vs " + Math.Exp(logProbs[other]).ToString("F3", CultureInfo.InvariantCulture) + ")";
        }
    }
}
