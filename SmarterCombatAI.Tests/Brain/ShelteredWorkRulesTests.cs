using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Control;
using Xunit;

namespace SmarterCombatAI.Tests.Brain
{
    public sealed class ShelteredWorkRulesTests
    {
        [Theory]
        [InlineData(IntentKind.Native)]
        [InlineData(IntentKind.Idle)]
        [InlineData(IntentKind.Move)]
        public void WorkCanContinueBeforeTheFirstDecisionAndThroughMoveRequests(IntentKind intent)
        {
            Assert.True(ShelteredWorkRules.CanWork(intent, int.MaxValue));
        }

        [Theory]
        [InlineData(IntentKind.Attack)]
        [InlineData(IntentKind.ManTurret)]
        public void ActiveCombatOrdersTakePriority(IntentKind intent)
        {
            Assert.False(ShelteredWorkRules.CanWork(intent, int.MaxValue));
        }

        [Fact]
        public void RecentHarmDelaysReturningToWork()
        {
            int cooldown = ShelteredWorkRules.HarmCooldownTicks;
            Assert.False(ShelteredWorkRules.CanWork(IntentKind.Native, 0));
            Assert.False(ShelteredWorkRules.CanWork(IntentKind.Move, cooldown));
            Assert.True(ShelteredWorkRules.CanWork(IntentKind.Move, cooldown + 1));
        }
    }
}
