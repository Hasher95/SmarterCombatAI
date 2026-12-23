using System.Collections.Generic;
using SmarterCombatAI.Brain.Control;
using Xunit;

namespace SmarterCombatAI.Tests.Brain.Control
{
    public class ScheduleTests
    {
        [Fact]
        public void AColonistNeedsAnActualThreatToEnterCombatAfterABrawl()
        {
            var signals = new CombatSignals
            {
                SeatGate = true,
                RequiresActiveThreat = true,
                NearestThreatDistance = float.PositiveInfinity,
                TicksSinceHarmed = 10,
                TicksSinceAttacked = 11,
            };

            Assert.Equal(CombatReason.None, InCombatRule.Evaluate(signals, 600));

            signals.NearestThreatDistance = 50;
            Assert.Equal(CombatReason.ThreatOnMap, InCombatRule.Evaluate(signals, 600));

            signals.NearestThreatDistance = float.PositiveInfinity;
            signals.TargetedByThreat = true;
            Assert.Equal(CombatReason.Targeted, InCombatRule.Evaluate(signals, 600));

            signals.TargetedByThreat = false;
            signals.RequiresActiveThreat = false;
            Assert.Equal(CombatReason.RecentlyHarmed, InCombatRule.Evaluate(signals, 600));
        }

        [Fact]
        public void APawnThatNeverDecidedIsDueAtOnce()
        {
            var clock = new DecisionClock();

            Assert.True(clock.Due(500, DecisionClock.DefaultFloorTicks));
            Assert.Equal(-1, clock.Decided(500));
            Assert.Equal(500, clock.LastDecisionTick);
        }

        [Fact]
        public void TheFloorComesThirtyTicksAfterTheLastDecision()
        {
            var clock = new DecisionClock();
            clock.Decided(100);

            Assert.False(clock.Due(129, 30));
            Assert.True(clock.Due(130, 30));
            Assert.True(clock.Due(160, 60));
            Assert.False(clock.Due(159, 60));
        }

        [Fact]
        public void AnEventArrivesAfterTheReactionTicks()
        {
            var clock = new DecisionClock();
            clock.Decided(100);
            clock.Notify(104, 6);

            Assert.False(clock.Due(109, 30));
            Assert.True(clock.Due(110, 30));
            Assert.Equal(104, clock.Decided(110));
            Assert.Equal(0, clock.PendingEvents);
        }

        [Fact]
        public void EventsArriveInOrderAndOnlyTheReachedOnesAreUsed()
        {
            var clock = new DecisionClock();
            clock.Decided(100);
            clock.Notify(105, 24);
            clock.Notify(101, 6);
            clock.Notify(101, 6);
            clock.Notify(102, 5);

            Assert.Equal(2, clock.PendingEvents);
            Assert.Equal(107, clock.NextArrival);
            Assert.Equal(101, clock.Decided(107));
            Assert.Equal(1, clock.PendingEvents);
            Assert.Equal(129, clock.NextArrival);
        }

        [Fact]
        public void DroppedEventsLeaveTheFloor()
        {
            var clock = new DecisionClock();
            clock.Decided(100);
            clock.Notify(101, 0);
            clock.DropEvents();

            Assert.False(clock.Due(101, 30));
            Assert.True(clock.Due(130, 30));
        }

        [Fact]
        public void ManyEventsGrowTheBuffer()
        {
            var clock = new DecisionClock();
            clock.Decided(0);
            for (int i = 0; i < 40; i++)
            {
                clock.Notify(1 + i, 6);
            }

            Assert.Equal(40, clock.PendingEvents);
            Assert.Equal(1, clock.Decided(20));
            Assert.Equal(26, clock.PendingEvents);
        }

        [Fact]
        public void TurnOrderIsTheSimulatorsFisherYates()
        {
            var order = new List<int> { 10, 11, 12, 13 };
            // i = 3 draws from [0, 4), i = 2 from [0, 3), i = 1 from [0, 2).
            var random = new ScriptedRandom().Ranges(0, 2, 0);

            TurnOrder.Shuffle(order, random);

            // [10 11 12 13] -> swap 3,0 -> [13 11 12 10] -> swap 2,2 -> swap 1,0 -> [11 13 12 10].
            Assert.Equal(new[] { 11, 13, 12, 10 }, order);
            Assert.Equal(new[] { (0, 4), (0, 3), (0, 2) }, random.RangeCalls);
        }

        [Fact]
        public void TierPresetsAreTheSimulators()
        {
            // rwsim env/tier.cpp.
            AssertTier(TierSettings.High, 6, 16, 32, true, true, 0.02f, 20);
            AssertTier(TierSettings.Medium, 24, 6, 12, true, false, 0.1f, 12);
            AssertTier(TierSettings.Low, 60, 3, 3, false, false, 0.25f, 6);
            AssertTier(TierSettings.Unshackled, 0, 16, 32, true, true, 0f, 0);
        }

        [Fact]
        public void TheDifficultySetsTheTierAndUnshackledIsOptIn()
        {
            Assert.Equal(TierPreset.Low, TierSettings.ForThreatScale(0.1f));
            Assert.Equal(TierPreset.Low, TierSettings.ForThreatScale(0.3f));
            Assert.Equal(TierPreset.Medium, TierSettings.ForThreatScale(0.6f));
            Assert.Equal(TierPreset.High, TierSettings.ForThreatScale(1f));
            Assert.Equal(TierPreset.High, TierSettings.ForThreatScale(2.2f));
            Assert.Equal(TierPreset.High, TierSettings.ForThreatScale(5f));
            Assert.Same(TierSettings.Medium, TierSettings.Resolve(TierChoice.FollowDifficulty, 0.6f));
            Assert.Same(TierSettings.Unshackled, TierSettings.Resolve(TierChoice.Unshackled, 0.1f));
        }

        [Fact]
        public void InCombatNeedsTheSeatGateAndAFight()
        {
            var signals = new CombatSignals
            {
                SeatGate = true,
                NearestThreatDistance = float.PositiveInfinity,
                TicksSinceHarmed = 99999,
                TicksSinceAttacked = 99999,
            };
            Assert.Equal(CombatReason.None, InCombatRule.Evaluate(signals, 600));

            signals.NearestThreatDistance = 56f;
            Assert.Equal(CombatReason.ThreatOnMap, InCombatRule.Evaluate(signals, 600));
            signals.NearestThreatDistance = 240f;
            Assert.Equal(CombatReason.ThreatOnMap, InCombatRule.Evaluate(signals, 600));
            signals.NearestThreatDistance = float.PositiveInfinity;

            signals.TargetedByThreat = true;
            Assert.Equal(CombatReason.Targeted, InCombatRule.Evaluate(signals, 600));
            signals.TargetedByThreat = false;

            signals.TicksSinceHarmed = 600;
            Assert.Equal(CombatReason.RecentlyHarmed, InCombatRule.Evaluate(signals, 600));
            signals.TicksSinceHarmed = 601;
            signals.TicksSinceAttacked = 10;
            Assert.Equal(CombatReason.RecentlyAttacked, InCombatRule.Evaluate(signals, 600));

            signals.SeatGate = false;
            signals.NearestThreatDistance = 1f;
            Assert.Equal(CombatReason.None, InCombatRule.Evaluate(signals, 600));
        }

        [Fact]
        public void AShotAtPeacefulPreyDoesNotStartCombatOrHideDanger()
        {
            var signals = new CombatSignals
            {
                SeatGate = true,
                NearestThreatDistance = float.PositiveInfinity,
                TicksSinceHarmed = 601,
                TicksSinceAttacked = 0,
                AttackedPeacefulPrey = true,
            };

            Assert.Equal(CombatReason.None, InCombatRule.Evaluate(signals, 600));

            signals.TicksSinceHarmed = 1;
            Assert.Equal(CombatReason.RecentlyHarmed, InCombatRule.Evaluate(signals, 600));

            signals.TicksSinceHarmed = 601;
            signals.NearestThreatDistance = 12f;
            Assert.Equal(CombatReason.ThreatOnMap, InCombatRule.Evaluate(signals, 600));
        }

        [Fact]
        public void SwitchDisciplineNeverBlocksRecovery()
        {
            Assert.True(Discipline.ShouldRefuseSwitch(20, 100, 115, needsRecovery: false));
            Assert.False(Discipline.ShouldRefuseSwitch(20, 100, 115, needsRecovery: true));
            Assert.False(Discipline.ShouldRefuseSwitch(20, 100, 120, needsRecovery: false));
        }

        [Fact]
        public void TheBudgetMeterReportsMeansRatesAndTheWorstTick()
        {
            var meter = new BudgetMeter();
            long ms = System.Diagnostics.Stopwatch.Frequency / 1000;
            for (int tick = 1; tick <= 60; tick++)
            {
                meter.BeginTick(tick);
                meter.Add(BudgetPart.Control, ms);
                meter.Add(BudgetPart.Jobs, tick == 30 ? 9 * ms : 0);
                if (tick % 10 == 0)
                {
                    meter.AddDecision();
                }

                meter.EndTick();
            }

            BudgetReport report = meter.Read();
            Assert.Equal(60, report.TicksMeasured);
            Assert.Equal(1.0, report.ControlMsPerTick, 3);
            Assert.Equal(9.0 / 60, report.JobsMsPerTick, 3);
            Assert.Equal(6.0, report.DecisionsPerSecond, 3);
            Assert.Equal(30, report.WorstTick);
            Assert.Equal(10.0, report.WorstTickMs, 3);
            Assert.Equal(30, report.AllTimeWorstTick);
            Assert.Equal(6, report.Decisions);
        }

        [Fact]
        public void FastReleaseCapsMemoryOnlyWhenEnabledAndNoThreatsRemain()
        {
            Assert.Equal(120, InCombatRule.EffectiveMemoryWhenNoThreats(600, true));
            Assert.Equal(60, InCombatRule.EffectiveMemoryWhenNoThreats(60, true));
            Assert.Equal(600, InCombatRule.EffectiveMemoryWhenNoThreats(600, false));

            int noThreatMemory = InCombatRule.EffectiveMemoryWhenNoThreats(600, true);
            var signals = new CombatSignals
            {
                SeatGate = true,
                NearestThreatDistance = float.PositiveInfinity,
                TicksSinceHarmed = 100,
                TicksSinceAttacked = 99999,
            };
            Assert.Equal(CombatReason.RecentlyHarmed, InCombatRule.Evaluate(signals, noThreatMemory));

            signals.TicksSinceHarmed = 121;
            Assert.Equal(CombatReason.None, InCombatRule.Evaluate(signals, noThreatMemory));
        }

        [Fact]
        public void SidearmSwapPolicyDrawsOnMeleeAndRestoresAfterDelay()
        {
            Assert.Equal(SidearmSwapAction.DrawMelee, SidearmSwapPolicy.Evaluate(
                autoSwapped: false, primaryIsMelee: false, primaryIsRanged: true,
                sidearmIsMelee: true, sidearmIsRanged: false,
                closeMeleeThreat: true, hysteresisMeleeThreat: true,
                tick: 100, lastThreatTick: -1, swapBackDelayTicks: 120));

            Assert.Equal(SidearmSwapAction.None, SidearmSwapPolicy.Evaluate(
                autoSwapped: false, primaryIsMelee: true, primaryIsRanged: false,
                sidearmIsMelee: true, sidearmIsRanged: false,
                closeMeleeThreat: true, hysteresisMeleeThreat: true,
                tick: 100, lastThreatTick: -1, swapBackDelayTicks: 120));

            Assert.Equal(SidearmSwapAction.None, SidearmSwapPolicy.Evaluate(
                autoSwapped: false, primaryIsMelee: false, primaryIsRanged: true,
                sidearmIsMelee: false, sidearmIsRanged: false,
                closeMeleeThreat: true, hysteresisMeleeThreat: true,
                tick: 100, lastThreatTick: -1, swapBackDelayTicks: 120));

            Assert.Equal(SidearmSwapAction.None, SidearmSwapPolicy.Evaluate(
                autoSwapped: true, primaryIsMelee: true, primaryIsRanged: false,
                sidearmIsMelee: false, sidearmIsRanged: true,
                closeMeleeThreat: false, hysteresisMeleeThreat: true,
                tick: 500, lastThreatTick: 100, swapBackDelayTicks: 120));

            Assert.Equal(SidearmSwapAction.None, SidearmSwapPolicy.Evaluate(
                autoSwapped: true, primaryIsMelee: true, primaryIsRanged: false,
                sidearmIsMelee: false, sidearmIsRanged: true,
                closeMeleeThreat: false, hysteresisMeleeThreat: false,
                tick: 219, lastThreatTick: 100, swapBackDelayTicks: 120));

            Assert.Equal(SidearmSwapAction.RestoreRanged, SidearmSwapPolicy.Evaluate(
                autoSwapped: true, primaryIsMelee: true, primaryIsRanged: false,
                sidearmIsMelee: false, sidearmIsRanged: true,
                closeMeleeThreat: false, hysteresisMeleeThreat: false,
                tick: 220, lastThreatTick: 100, swapBackDelayTicks: 120));

            Assert.Equal(SidearmSwapAction.None, SidearmSwapPolicy.Evaluate(
                autoSwapped: true, primaryIsMelee: true, primaryIsRanged: false,
                sidearmIsMelee: false, sidearmIsRanged: true,
                closeMeleeThreat: false, hysteresisMeleeThreat: false,
                tick: 159, lastThreatTick: 100, swapBackDelayTicks: 0));

            Assert.Equal(SidearmSwapAction.RestoreRanged, SidearmSwapPolicy.Evaluate(
                autoSwapped: true, primaryIsMelee: true, primaryIsRanged: false,
                sidearmIsMelee: false, sidearmIsRanged: true,
                closeMeleeThreat: false, hysteresisMeleeThreat: false,
                tick: 160, lastThreatTick: 100, swapBackDelayTicks: 0));

            Assert.Equal(SidearmSwapAction.None, SidearmSwapPolicy.Evaluate(
                autoSwapped: true, primaryIsMelee: true, primaryIsRanged: false,
                sidearmIsMelee: false, sidearmIsRanged: false,
                closeMeleeThreat: false, hysteresisMeleeThreat: false,
                tick: 500, lastThreatTick: 100, swapBackDelayTicks: 120));
        }

        private static void AssertTier(TierSettings tier, int reaction, int enemies, int candidates, bool intents,
            bool plans, float noise, int minSwitch)
        {
            Assert.Equal(reaction, tier.ReactionTicks);
            Assert.Equal(enemies, tier.MaxEnemies);
            Assert.Equal(candidates, tier.MaxCandidates);
            Assert.Equal(intents, tier.SeeIntents);
            Assert.Equal(plans, tier.SeePlans);
            Assert.Equal(noise, tier.ExecutionNoise);
            Assert.Equal(minSwitch, tier.MinSwitchTicks);
        }
    }
}
