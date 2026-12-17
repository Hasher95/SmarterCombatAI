using SmarterCombatAI.Brain;
using Xunit;

namespace SmarterCombatAI.Tests.Brain
{
    public sealed class TacticalSummaryTests
    {
        [Theory]
        [InlineData(0f, "0%")]
        [InlineData(0.009f, "<1%")]
        [InlineData(0.01f, "1%")]
        [InlineData(0.932f, "93%")]
        [InlineData(0.99f, "99%")]
        [InlineData(0.9997016f, ">99%")]
        [InlineData(1f, "100%")]
        public void PercentReservesEndpointsForCertainty(float probability, string expected) =>
            Assert.Equal(expected, TacticalSummary.Percent(probability));

        [Fact]
        public void SwitchingSidesKeepsAttackersOnLeftAndReversesDefenderChanges()
        {
            float left = TacticalSummary.LeftChance(0.93f, DemoSide.Attackers);
            Assert.Equal(left, TacticalSummary.LeftChance(0.07f, DemoSide.Defenders), 5);
            Assert.True(TacticalSummary.LeftChance(0.10f, DemoSide.Defenders) < left);
            Assert.Equal(0.07f, TacticalSummary.LeftChance(0.07f, null));
        }

        [Fact]
        public void OnlyMovesWithTheSameDescriptionShareAProbability()
        {
            var summary = new TacticalSummary();
            summary.Add("Wall", 0.4f, move: true);
            summary.Add("Shoot", 0.3f, move: false);
            summary.Add("Wall", 0.2f, move: true);
            summary.Add("Shoot", 0.1f, move: false);
            Assert.Equal(3, summary.Count);
            Assert.Equal("Wall", summary[0].Description);
            Assert.Equal(2, summary[0].Options);
            Assert.Equal(1, summary[1].Options);
            Assert.Equal(1, summary[2].Options);
            Assert.Equal("60%", summary[0].Percent);
            Assert.Equal("30%", summary[1].Percent);
            Assert.Equal("10%", summary[2].Percent);
            summary.Clear();
            summary.Add("Wall", 0.5f, move: true);
            Assert.Equal(1, summary.Count);
            Assert.Equal("Wall", summary[0].Description);
            Assert.Equal(1, summary[0].Options);
        }
    }
}
