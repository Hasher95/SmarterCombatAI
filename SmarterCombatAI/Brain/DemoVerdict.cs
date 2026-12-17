namespace SmarterCombatAI.Brain
{
    /// <summary>How a demo match ended.</summary>
    internal enum DemoOutcome { AttackersWin, DefendersWin, Draw, TimeLimit, Stopped, AttackersRetreated, DefendersRetreated }

    /// <summary>Whether the side the brain ran won, for a match where it ran exactly one side.</summary>
    internal enum BrainResult { None, Won, Lost }

    /// <summary>Reads a finished demo match: who won, and what that says about the brain.</summary>
    internal static class DemoVerdict
    {
        /// <summary>The outcome once a side stops fighting or the clock runs out, or null while the match is live.</summary>
        internal static DemoOutcome? Outcome(int attackersStanding, int defendersStanding, bool timeUp,
            int attackersRetreating = 0, int defendersRetreating = 0)
        {
            bool attackersDone = attackersStanding == attackersRetreating;
            bool defendersDone = defendersStanding == defendersRetreating;
            if (attackersDone && defendersDone)
                return DemoOutcome.Draw;
            if (attackersDone)
                return attackersRetreating > 0 ? DemoOutcome.AttackersRetreated : DemoOutcome.DefendersWin;
            if (defendersDone)
                return defendersRetreating > 0 ? DemoOutcome.DefendersRetreated : DemoOutcome.AttackersWin;
            return timeUp ? DemoOutcome.TimeLimit : (DemoOutcome?)null;
        }

        internal static BrainResult Brain(DemoOutcome outcome, bool brainAttacks, bool brainDefends)
        {
            DemoSide? winner = Winner(outcome);
            if (brainAttacks == brainDefends || !winner.HasValue)
                return BrainResult.None;
            return (winner == DemoSide.Attackers) == brainAttacks ? BrainResult.Won : BrainResult.Lost;
        }

        internal static DemoSide? Winner(DemoOutcome outcome) => outcome switch
        {
            DemoOutcome.AttackersWin or DemoOutcome.DefendersRetreated => DemoSide.Attackers,
            DemoOutcome.DefendersWin or DemoOutcome.AttackersRetreated => DemoSide.Defenders,
            _ => null,
        };
    }
}
