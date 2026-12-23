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

        [Fact]
        public void AllowShelterRespectsSettingAndCooldown()
        {
            Assert.False(ShelteredWorkRules.AllowShelter(false, IntentKind.Native, int.MaxValue, 1000, -1));
            Assert.False(ShelteredWorkRules.AllowShelter(true, IntentKind.Native, int.MaxValue, 999, 1000));
            Assert.True(ShelteredWorkRules.AllowShelter(true, IntentKind.Native, int.MaxValue, 1000, 1000));
            Assert.True(ShelteredWorkRules.AllowShelter(true, IntentKind.Move, int.MaxValue, 1500, 1000));
        }

        [Fact]
        public void IdleStandExceededMatchesThreshold()
        {
            int max = ShelteredWorkRules.MaxIdleStandTicks;
            Assert.False(ShelteredWorkRules.IdleStandExceeded(-1, 500));
            Assert.False(ShelteredWorkRules.IdleStandExceeded(100, 100 + max - 1));
            Assert.True(ShelteredWorkRules.IdleStandExceeded(100, 100 + max));
            Assert.True(ShelteredWorkRules.IdleStandExceeded(100, 100 + max + 50));
        }
    }
}
