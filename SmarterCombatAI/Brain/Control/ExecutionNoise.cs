namespace SmarterCombatAI.Brain.Control
{
    /// <summary>A source of random draws, so the game can pass its own generator and tests a fixed one.</summary>
    public interface IRandomSource
    {
        /// <summary>True with the given chance, 0 to 1.</summary>
        bool Chance(float chance);

        /// <summary>A uniform integer from min (inclusive) to max (exclusive).</summary>
        int Range(int min, int max);
    }

    /// <summary>
    /// The tier's execution knob (rwsim env/decision.hpp apply_execution_noise): with the tier's
    /// chance, the chosen action is replaced by one drawn uniformly from every legal action of the
    /// mask, in the order Continue, Idle, each Move row, each Attack option. A Use ability is never
    /// drawn, and a chosen use that the noise replaces does not happen. Only a model's decisions
    /// pass it; the debug decision source, like the simulator's scripted bots, takes neither this
    /// knob nor the switch discipline.
    /// </summary>
    public static class ExecutionNoise
    {
        public static PolicyAction Apply(float noise, byte[] actionMask, ActionLayout layout, IRandomSource random,
            PolicyAction chosen)
        {
            if (noise <= 0f || !random.Chance(noise))
            {
                return chosen;
            }

            bool continueLegal = actionMask[ActionKinds.MaskIndex(layout, ActionKind.Continue)] != 0;
            bool idleLegal = actionMask[ActionKinds.MaskIndex(layout, ActionKind.Idle)] != 0;
            bool moveLegal = actionMask[ActionKinds.MaskIndex(layout, ActionKind.Move)] != 0;
            bool attackLegal = actionMask[ActionKinds.MaskIndex(layout, ActionKind.Attack)] != 0;
            int legal = (continueLegal ? 1 : 0) + (idleLegal ? 1 : 0);
            if (moveLegal)
            {
                legal += CountSet(actionMask, layout.MoveOffset, layout.MoveSize);
            }

            if (attackLegal)
            {
                legal += CountSet(actionMask, layout.AttackOffset, layout.AttackSize);
            }

            int pick = random.Range(0, legal);
            if (continueLegal && pick-- == 0)
            {
                return new PolicyAction(ActionKind.Continue);
            }

            if (idleLegal && pick-- == 0)
            {
                return new PolicyAction(ActionKind.Idle);
            }

            if (moveLegal)
            {
                for (int row = 0; row < layout.MoveSize; row++)
                {
                    if (actionMask[layout.MoveOffset + row] != 0 && pick-- == 0)
                    {
                        return new PolicyAction(ActionKind.Move, row);
                    }
                }
            }

            for (int option = 0; option < layout.AttackSize; option++)
            {
                if (actionMask[layout.AttackOffset + option] != 0 && pick-- == 0)
                {
                    return new PolicyAction(ActionKind.Attack, option);
                }
            }

            // Continue is always legal, so the draw cannot pass the legal actions.
            return new PolicyAction(ActionKind.Continue);
        }

        private static int CountSet(byte[] mask, int offset, int count)
        {
            int set = 0;
            for (int i = 0; i < count; i++)
            {
                if (mask[offset + i] != 0)
                {
                    set++;
                }
            }

            return set;
        }
    }

    /// <summary>
    /// The tier's discipline knob (rwsim env/decision.hpp switch_refused): a model's new intent
    /// within min_switch_ticks of its last intent change is refused, and Continue applies.
    /// </summary>
    public static class Discipline
    {
        public static bool SwitchRefused(int minSwitchTicks, int lastIntentChangeTick, int tick)
        {
            return lastIntentChangeTick >= 0 && tick - lastIntentChangeTick < minSwitchTicks;
        }

        /// <summary>
        /// Like <see cref="SwitchRefused(int, int, int)"/>, but never blocks recovery when the current
        /// intent failed or the pawn is stuck in a mismatched stand/wait job.
        /// </summary>
        public static bool ShouldRefuseSwitch(int minSwitchTicks, int lastIntentChangeTick, int tick, bool needsRecovery)
        {
            return !needsRecovery && SwitchRefused(minSwitchTicks, lastIntentChangeTick, tick);
        }
    }
}
