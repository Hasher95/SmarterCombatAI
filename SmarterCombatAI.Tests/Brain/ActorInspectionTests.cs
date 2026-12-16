using System.Linq;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using Xunit;

namespace SmarterCombatAI.Tests.Brain
{
    public sealed class ActorInspectionTests
    {
        [Theory]
        [InlineData(ModelStore.Vanilla, 0)]
        [InlineData(ModelStore.CombatExtended, 0.2)]
        public void InspectionRanksLegalJointOptionsWithoutChangingTheAction(string name, float temperature)
        {
            ModelFolder model = ModelStore.Load(name);
            var inference = new ActorInference(model);
            var d = ParityFixture.Load(model).Decisions[0];
            ActionLayout layout = model.Schema.Actions;
            var mask = new byte[model.Schema.ActionMaskSize];
            mask[ActionKinds.MaskIndex(layout, ActionKind.Continue)] = 1;
            mask[ActionKinds.MaskIndex(layout, ActionKind.UseAbility)] = 1;
            mask[layout.AbilityOffset] = 1;
            mask[layout.AbilityTarget1Offset] = 1;
            mask[layout.AbilityTarget1Offset + 1] = 1;
            mask[layout.AbilityTarget2Offset] = 1;
            mask[layout.AbilityTarget2Offset + 1] = 1;

            ActionSelection Selection() => temperature == 0f ? ActionSelection.Greedy
                : ActionSelection.Sample(temperature, new SeededRandom(42));

            PolicyAction expected = inference.DecideForPlay(d.Features, d.TokenMask, mask, Selection());
            var ranked = new ScoredAction[5];
            PolicyAction actual = inference.DecideForInspection(d.Features, d.TokenMask, mask, Selection(), ranked, out int count);

            Assert.Equal(expected, actual);
            Assert.Equal(5, count);
            Assert.Equal(1f, ranked.Sum(x => x.Probability), 5);
            Assert.Equal(ranked.OrderByDescending(x => x.Probability).Select(x => x.Action), ranked.Select(x => x.Action));
            Assert.Contains(ranked, x => x.Action.Kind == ActionKind.Continue);
            foreach (int target in new[] { 0, 1 })
            foreach (int destination in new[] { 0, 1 })
                Assert.Contains(ranked, x => x.Action.Equals(new PolicyAction(ActionKind.UseAbility, 0, target, destination)));

            var truncated = new ScoredAction[4];
            inference.DecideForInspection(d.Features, d.TokenMask, mask, Selection(), truncated, out count);
            Assert.Equal(4, count);
            Assert.Equal(ranked.Take(4).Select(x => x.Action), truncated.Select(x => x.Action));
        }
    }
}
