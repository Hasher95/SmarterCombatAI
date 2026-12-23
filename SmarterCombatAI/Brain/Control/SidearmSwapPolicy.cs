namespace SmarterCombatAI.Brain.Control
{
    public enum SidearmSwapAction : byte
    {
        None,
        DrawMelee,
        RestoreRanged,
    }

    public static class SidearmSwapPolicy
    {
        public const int MinSwapBackDelayTicks = 60;

        public static SidearmSwapAction Evaluate(
            bool autoSwapped,
            bool primaryIsMelee,
            bool primaryIsRanged,
            bool sidearmIsMelee,
            bool sidearmIsRanged,
            bool closeMeleeThreat,
            bool hysteresisMeleeThreat,
            int tick,
            int lastThreatTick,
            int swapBackDelayTicks)
        {
            if (!autoSwapped)
            {
                if (closeMeleeThreat && !primaryIsMelee && sidearmIsMelee)
                {
                    return SidearmSwapAction.DrawMelee;
                }

                return SidearmSwapAction.None;
            }

            if (!sidearmIsRanged || primaryIsRanged)
            {
                return SidearmSwapAction.None;
            }

            if (hysteresisMeleeThreat)
            {
                return SidearmSwapAction.None;
            }

            int delay = swapBackDelayTicks < MinSwapBackDelayTicks ? MinSwapBackDelayTicks : swapBackDelayTicks;
            if (lastThreatTick < 0 || tick - lastThreatTick >= delay)
            {
                return SidearmSwapAction.RestoreRanged;
            }

            return SidearmSwapAction.None;
        }
    }
}
