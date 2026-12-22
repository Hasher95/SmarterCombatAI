using SmarterCombatAI.Brain.Control;
using Xunit;

namespace SmarterCombatAI.Tests.Brain.Control
{
    public sealed class RaidControlRulesTests
    {
        private const int Memory = InCombatRule.DefaultEngagementMemoryTicks;

        private static LocalEngagementSignals QuietSignals(LocalEngagementMode mode, float engageRadius = 62f) =>
            new LocalEngagementSignals
            {
                Mode = mode,
                NearestThreatToAnchor = 140f,
                NearestThreatToPawn = 140f,
                EngageRadius = engageRadius,
                MinSquadTicksSinceHarmed = int.MaxValue,
                MinSquadTicksSinceAttacked = int.MaxValue,
                PawnTicksSinceHarmed = int.MaxValue,
                PawnTicksSinceAttacked = int.MaxValue,
            };

        [Fact]
        public void SquadEngageRadiusCapsHugeIntermissionLeashes()
        {
            Assert.Equal(62f, RaidControlRules.SquadEngageRadius(14f));
            Assert.Equal(76f, RaidControlRules.SquadEngageRadius(28f));
            Assert.Equal(78f, RaidControlRules.SquadEngageRadius(60f));
            Assert.Equal(48f, RaidControlRules.SquadEngageRadius(-1f));
        }

        [Fact]
        public void SiegeToilDisablesBrainManTurretSoVanillaBuildersKeepMortarCrews()
        {
            Assert.False(RaidControlRules.AllowManTurretInToil(isSiegeToil: true));
            Assert.True(RaidControlRules.AllowManTurretInToil(isSiegeToil: false));
        }

        [Fact]
        public void SquadLocalStaysVanillaWhenDistantAndUnengaged()
        {
            LocalEngagementSignals signals = QuietSignals(LocalEngagementMode.SquadLocal, engageRadius: 62f);
            Assert.Equal(CombatReason.None, RaidControlRules.Evaluate(signals, Memory));
        }

        [Fact]
        public void SquadLocalWakesOnAnchorOrPawnProximity()
        {
            LocalEngagementSignals nearAnchor = QuietSignals(LocalEngagementMode.SquadLocal, engageRadius: 62f);
            nearAnchor.NearestThreatToAnchor = 62f;
            Assert.Equal(CombatReason.ThreatOnMap, RaidControlRules.Evaluate(nearAnchor, Memory));

            LocalEngagementSignals nearPawn = QuietSignals(LocalEngagementMode.SquadLocal, engageRadius: 62f);
            nearPawn.NearestThreatToPawn = RaidControlRules.PawnLocalEngagementCells;
            Assert.Equal(CombatReason.ThreatOnMap, RaidControlRules.Evaluate(nearPawn, Memory));
        }

        [Fact]
        public void SquadLocalWakesOnSquadTargetedHarmedOrAttackedEvenAtLongRange()
        {
            LocalEngagementSignals targeted = QuietSignals(LocalEngagementMode.SquadLocal);
            targeted.SquadTargeted = true;
            Assert.Equal(CombatReason.Targeted, RaidControlRules.Evaluate(targeted, Memory));

            LocalEngagementSignals harmed = QuietSignals(LocalEngagementMode.SquadLocal);
            harmed.MinSquadTicksSinceHarmed = Memory;
            Assert.Equal(CombatReason.RecentlyHarmed, RaidControlRules.Evaluate(harmed, Memory));

            harmed.MinSquadTicksSinceHarmed = Memory + 1;
            Assert.Equal(CombatReason.None, RaidControlRules.Evaluate(harmed, Memory));

            LocalEngagementSignals attacked = QuietSignals(LocalEngagementMode.SquadLocal);
            attacked.MinSquadTicksSinceAttacked = 30;
            Assert.Equal(CombatReason.RecentlyAttacked, RaidControlRules.Evaluate(attacked, Memory));
        }

        [Fact]
        public void StagingSquadsIgnoreHiddenEnemiesUntilEngaged()
        {
            var signals = QuietSignals(LocalEngagementMode.SquadLocal);
            signals.NearestThreatToAnchor = 28f;
            signals.ProximityBlocked = true;
            Assert.Equal(CombatReason.None, RaidControlRules.Evaluate(signals, Memory));

            signals.SquadTargeted = true;
            Assert.Equal(CombatReason.Targeted, RaidControlRules.Evaluate(signals, Memory));
        }

        [Fact]
        public void SiegeBuildersKeepWorkingBehindCoverButRespondToDamage()
        {
            var signals = QuietSignals(LocalEngagementMode.CloseDefenseOnly);
            signals.NearestThreatToPawn = 28f;
            signals.ProximityBlocked = true;
            Assert.Equal(CombatReason.None, RaidControlRules.Evaluate(signals, Memory));

            signals.PawnTicksSinceHarmed = 1;
            Assert.Equal(CombatReason.RecentlyHarmed, RaidControlRules.Evaluate(signals, Memory));
        }

        [Fact]
        public void CloseDefenseBuildersIgnoreDistantCounterBatteryShells()
        {
            LocalEngagementSignals distantShell = QuietSignals(LocalEngagementMode.CloseDefenseOnly);
            distantShell.NearestThreatToAnchor = 120f;
            distantShell.NearestThreatToPawn = 120f;
            distantShell.SquadTargeted = true;
            distantShell.MinSquadTicksSinceHarmed = 5;
            distantShell.PawnTicksSinceHarmed = 5;
            distantShell.PawnTargeted = true;

            Assert.Equal(CombatReason.None, RaidControlRules.Evaluate(distantShell, Memory));
        }

        [Fact]
        public void CloseDefenseBuildersWakeWhenEnemiesRushCampOrDirectlyEngageWithinWeaponRange()
        {
            LocalEngagementSignals rushCamp = QuietSignals(LocalEngagementMode.CloseDefenseOnly);
            rushCamp.NearestThreatToAnchor = RaidControlRules.SiegeBuilderCloseRadiusCells;
            Assert.Equal(CombatReason.ThreatOnMap, RaidControlRules.Evaluate(rushCamp, Memory));

            LocalEngagementSignals rushBuilder = QuietSignals(LocalEngagementMode.CloseDefenseOnly);
            rushBuilder.NearestThreatToPawn = RaidControlRules.SiegeBuilderCloseRadiusCells;
            Assert.Equal(CombatReason.ThreatOnMap, RaidControlRules.Evaluate(rushBuilder, Memory));

            LocalEngagementSignals snipedInRange = QuietSignals(LocalEngagementMode.CloseDefenseOnly);
            snipedInRange.NearestThreatToPawn = 55f;
            snipedInRange.PawnTicksSinceHarmed = 20;
            Assert.Equal(CombatReason.RecentlyHarmed, RaidControlRules.Evaluate(snipedInRange, Memory));

            // Another squadmate getting poked at 55 cells keeps builders working until rushed or personally engaged.
            LocalEngagementSignals guardPokedAtMidRange = QuietSignals(LocalEngagementMode.CloseDefenseOnly);
            guardPokedAtMidRange.NearestThreatToAnchor = 55f;
            guardPokedAtMidRange.NearestThreatToPawn = 55f;
            guardPokedAtMidRange.MinSquadTicksSinceHarmed = 10;
            guardPokedAtMidRange.SquadTargeted = true;
            Assert.Equal(CombatReason.None, RaidControlRules.Evaluate(guardPokedAtMidRange, Memory));
        }

        [Fact]
        public void MechWorkModeLeavesRechargeEscortAndShutdownWithRimWorld()
        {
            Assert.True(RaidControlRules.AllowMechWorkMode("Work"));
            Assert.True(RaidControlRules.AllowMechWorkMode(null));
            Assert.True(RaidControlRules.AllowMechWorkMode("CustomWork"));
            Assert.False(RaidControlRules.AllowMechWorkMode("Recharge"));
            Assert.False(RaidControlRules.AllowMechWorkMode("Escort"));
            Assert.False(RaidControlRules.AllowMechWorkMode("SelfShutdown"));
        }

        [Fact]
        public void OutfitStandSwapRequiresATrackerAndPermission()
        {
            Assert.True(RaidControlRules.AllowOutfitStandSwap(hasOutfitTracker: true, ownOrUnclaimed: true, forbidden: false));
            Assert.False(RaidControlRules.AllowOutfitStandSwap(hasOutfitTracker: false, ownOrUnclaimed: true, forbidden: false));
            Assert.False(RaidControlRules.AllowOutfitStandSwap(hasOutfitTracker: true, ownOrUnclaimed: false, forbidden: false));
            Assert.False(RaidControlRules.AllowOutfitStandSwap(hasOutfitTracker: true, ownOrUnclaimed: true, forbidden: true));
        }
    }
}
