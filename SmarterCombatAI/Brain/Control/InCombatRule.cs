using System.Collections.Generic;

namespace SmarterCombatAI.Brain.Control
{
    /// <summary>Why the in-combat rule holds for a pawn, or <see cref="None"/> when it does not.</summary>
    public enum CombatReason : byte
    {
        None,
        ThreatOnMap,
        Targeted,
        RecentlyHarmed,
        RecentlyAttacked,
    }

    /// <summary>What the game says about one pawn's fight, gathered once per check.</summary>
    public struct CombatSignals
    {
        /// <summary>
        /// The pawn is eligible for automatic control under its current duty and draft status.
        /// </summary>
        public bool SeatGate;

        /// <summary>Recent blows can keep an active fighter engaged, but a brawl cannot enlist an idle colonist.</summary>
        public bool RequiresActiveThreat;

        /// <summary>Cells to the nearest hostile active threat that is not downed; infinity when none.</summary>
        public float NearestThreatDistance;

        /// <summary>A hostile active threat is aiming at, attacking or moving to attack the pawn, from any distance.</summary>
        public bool TargetedByThreat;

        /// <summary>Ticks since violence last harmed the pawn (Pawn_MindState.lastHarmTick).</summary>
        public int TicksSinceHarmed;

        /// <summary>Ticks since the pawn last attacked (Pawn_MindState.lastAttackTargetTick).</summary>
        public int TicksSinceAttacked;

        public bool AttackedPeacefulPrey;
    }

    /// <summary>
    /// "In combat" (the brain overrides only while the pawn is in combat). The brain may take a
    /// pawn only when its seat's gate holds and one of these does:
    ///   - any hostile, non-downed active threat is on the map (at any distance);
    ///   - a hostile active threat targets the pawn;
    ///   - the pawn can rely on recent combat and was harmed or attacked something other than peaceful prey.
    /// Leaving combat hands the pawn back to the vanilla AI.
    /// </summary>
    public static class InCombatRule
    {
        public const int DefaultEngagementMemoryTicks = 600;
        public const int DefaultNoThreatMemoryCapTicks = 120;

        /// <summary>
        /// Effective engagement memory when no active hostile threats remain on the map.
        /// Never lengthens a configured memory that is already shorter than the cap.
        /// </summary>
        public static int EffectiveMemoryWhenNoThreats(int engagementMemoryTicks, bool fastReleaseWhenNoThreats,
            int noThreatCapTicks = DefaultNoThreatMemoryCapTicks)
        {
            if (!fastReleaseWhenNoThreats || noThreatCapTicks < 0)
            {
                return engagementMemoryTicks;
            }

            return engagementMemoryTicks < noThreatCapTicks ? engagementMemoryTicks : noThreatCapTicks;
        }

        public static CombatReason Evaluate(CombatSignals signals, int engagementMemoryTicks)
        {
            if (!signals.SeatGate)
            {
                return CombatReason.None;
            }

            if (!float.IsPositiveInfinity(signals.NearestThreatDistance))
            {
                return CombatReason.ThreatOnMap;
            }

            if (signals.TargetedByThreat)
            {
                return CombatReason.Targeted;
            }

            if (signals.RequiresActiveThreat)
            {
                return CombatReason.None;
            }

            if (signals.TicksSinceHarmed >= 0 && signals.TicksSinceHarmed <= engagementMemoryTicks)
            {
                return CombatReason.RecentlyHarmed;
            }

            if (!signals.AttackedPeacefulPrey && signals.TicksSinceAttacked >= 0
                && signals.TicksSinceAttacked <= engagementMemoryTicks)
            {
                return CombatReason.RecentlyAttacked;
            }

            return CombatReason.None;
        }
    }

    /// <summary>
    /// The simulator's turn order (rwsim env/decision.hpp shuffle_turn_order): teammates due on
    /// the same tick decide in a Fisher-Yates order, so each sees the intents its teammates chose
    /// earlier that tick.
    /// </summary>
    public static class TurnOrder
    {
        public static void Shuffle<T>(IList<T> order, IRandomSource random)
        {
            for (int i = order.Count - 1; i > 0; i--)
            {
                int j = random.Range(0, i + 1);
                T swap = order[i];
                order[i] = order[j];
                order[j] = swap;
            }
        }
    }
}
