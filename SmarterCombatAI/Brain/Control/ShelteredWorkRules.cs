namespace SmarterCombatAI.Brain.Control
{
    /// <summary>
    /// Pure game-free eligibility rules for emergent sheltered peacetime work so undrafted colonists
    /// that choose to hunker inside a sealed base can keep working indoors without hardcoding any
    /// threat type or disrupting active combat positioning.
    /// </summary>
    public static class ShelteredWorkRules
    {
        /// <summary>Ticks an arrived indoor Move intent must hold steady before yielding to sheltered work.</summary>
        public const int MoveSettleTicks = 60;

        /// <summary>Ticks after taking harm before a pawn may yield back to sheltered peacetime work.</summary>
        public const int HarmCooldownTicks = 180;

        public static bool IntentAllowsYield(bool isIdle, bool isMove, bool atMoveTarget, bool alreadyYielding,
            int ticksSinceIntentChanged, bool adjacentToEmbrasure)
        {
            if (isIdle)
            {
                return true;
            }

            if (isMove)
            {
                if (adjacentToEmbrasure)
                {
                    return false;
                }

                if (alreadyYielding)
                {
                    return true;
                }

                return atMoveTarget && ticksSinceIntentChanged >= MoveSettleTicks;
            }

            return false;
        }

        public static bool RecentlyHarmed(int ticksSinceHarm) => ticksSinceHarm <= HarmCooldownTicks;
    }
}
