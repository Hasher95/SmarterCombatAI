using SmarterCombatAI.Brain.Control;
using Xunit;

namespace SmarterCombatAI.Tests.Brain
{
    public sealed class ShelteredWorkRulesTests
    {
        [Fact]
        public void IdleIntentAlwaysAllowsShelteredYield()
        {
            Assert.True(ShelteredWorkRules.IntentAllowsYield(
                isIdle: true, isMove: false, atMoveTarget: false, alreadyYielding: false,
                ticksSinceIntentChanged: 0, adjacentToEmbrasure: true));
        }

        [Fact]
        public void NonIdleNonMoveIntentsNeverYield()
        {
            // None (before first decision), Attack, ManTurret never yield.
            Assert.False(ShelteredWorkRules.IntentAllowsYield(
                isIdle: false, isMove: false, atMoveTarget: true, alreadyYielding: true,
                ticksSinceIntentChanged: 500, adjacentToEmbrasure: false));
        }

        [Fact]
        public void MoveIntentRequiresArrivalAndSettleWindow()
        {
            Assert.False(ShelteredWorkRules.IntentAllowsYield(
                isIdle: false, isMove: true, atMoveTarget: false, alreadyYielding: false,
                ticksSinceIntentChanged: 200, adjacentToEmbrasure: false));
            Assert.False(ShelteredWorkRules.IntentAllowsYield(
                isIdle: false, isMove: true, atMoveTarget: true, alreadyYielding: false,
                ticksSinceIntentChanged: ShelteredWorkRules.MoveSettleTicks - 1, adjacentToEmbrasure: false));
            Assert.True(ShelteredWorkRules.IntentAllowsYield(
                isIdle: false, isMove: true, atMoveTarget: true, alreadyYielding: false,
                ticksSinceIntentChanged: ShelteredWorkRules.MoveSettleTicks, adjacentToEmbrasure: false));
        }

        [Fact]
        public void SettledIndoorMoveStaysYieldingWhileWalkingToWorkbenches()
        {
            Assert.True(ShelteredWorkRules.IntentAllowsYield(
                isIdle: false, isMove: true, atMoveTarget: false, alreadyYielding: true,
                ticksSinceIntentChanged: 100, adjacentToEmbrasure: false));
        }

        [Fact]
        public void MoveAdjacentToEmbrasureNeverYields()
        {
            Assert.False(ShelteredWorkRules.IntentAllowsYield(
                isIdle: false, isMove: true, atMoveTarget: true, alreadyYielding: false,
                ticksSinceIntentChanged: 500, adjacentToEmbrasure: true));
            Assert.False(ShelteredWorkRules.IntentAllowsYield(
                isIdle: false, isMove: true, atMoveTarget: false, alreadyYielding: true,
                ticksSinceIntentChanged: 500, adjacentToEmbrasure: true));
        }

        [Fact]
        public void HarmCooldownBlocksImmediateYield()
        {
            Assert.True(ShelteredWorkRules.RecentlyHarmed(0));
            Assert.True(ShelteredWorkRules.RecentlyHarmed(ShelteredWorkRules.HarmCooldownTicks));
            Assert.False(ShelteredWorkRules.RecentlyHarmed(ShelteredWorkRules.HarmCooldownTicks + 1));
        }
    }
}
