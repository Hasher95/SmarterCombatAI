using SmarterCombatAI.Control;

namespace SmarterCombatAI.Brain.Control
{
    public static class ShelteredWorkRules
    {
        public const int HarmCooldownTicks = 180;

        // The room still has to be secure. A move request alone does not put the pawn in combat.
        public static bool CanWork(IntentKind intent, int ticksSinceHarm)
        {
            if (ticksSinceHarm <= HarmCooldownTicks)
                return false;

            return intent == IntentKind.Native || intent == IntentKind.Idle || intent == IntentKind.Move;
        }
    }
}
