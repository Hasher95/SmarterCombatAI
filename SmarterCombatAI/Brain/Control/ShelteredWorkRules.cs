using SmarterCombatAI.Control;

namespace SmarterCombatAI.Brain.Control
{
    public static class ShelteredWorkRules
    {
        public const int HarmCooldownTicks = 180;
        public const int MaxIdleStandTicks = 120;
        public const int BackoffCooldownTicks = 600;

        // The room still has to be secure. A move request alone does not put the pawn in combat.
        public static bool CanWork(IntentKind intent, int ticksSinceHarm)
        {
            if (ticksSinceHarm <= HarmCooldownTicks)
                return false;

            return intent == IntentKind.Native || intent == IntentKind.Idle || intent == IntentKind.Move;
        }

        public static bool AllowShelter(bool settingEnabled, IntentKind intent, int ticksSinceHarm, int tick, int cooldownUntilTick) =>
            settingEnabled && tick >= cooldownUntilTick && CanWork(intent, ticksSinceHarm);

        public static bool IdleStandExceeded(int idleStartTick, int tick) =>
            idleStartTick >= 0 && tick >= idleStartTick && tick - idleStartTick >= MaxIdleStandTicks;
    }
}
