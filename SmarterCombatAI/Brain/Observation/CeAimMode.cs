using System.Collections.Generic;

namespace SmarterCombatAI.Brain.Observation
{
    public enum CeAimMode : byte
    {
        None,
        AimedShot,
        Snapshot,
        SuppressFire,
    }

    [System.Flags]
    internal enum CeAimMask : byte
    {
        None = 0,
        AimedShot = 1,
        Snapshot = 2,
        SuppressFire = 4,
    }

    public static class CeAimModes
    {
        public static IReadOnlyList<string> Slots { get; } =
            new[] { "aimed_shot", "snapshot", "suppress_fire", "melee" };

        internal static CeAimMask Mask(CeAimMode mode) => mode switch
        {
            CeAimMode.AimedShot => CeAimMask.AimedShot,
            CeAimMode.Snapshot => CeAimMask.Snapshot,
            CeAimMode.SuppressFire => CeAimMask.SuppressFire,
            _ => CeAimMask.None,
        };

        public static CeAimMode OfSlot(string slot)
        {
            switch (slot)
            {
                case "aimed_shot": return CeAimMode.AimedShot;
                case "snapshot": return CeAimMode.Snapshot;
                case "suppress_fire": return CeAimMode.SuppressFire;
                default: return CeAimMode.None;
            }
        }
    }
}
