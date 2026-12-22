using System;

namespace SmarterCombatAI.Brain.Control
{
    /// <summary>
    /// How a pawn's Lord toil and duty decide whether local combat has reached its camp or squad
    /// before handing control from RimWorld's vanilla AI to the combat brain.
    /// </summary>
    public enum LocalEngagementMode : byte
    {
        /// <summary>Use the standard map-wide combat rule (colonists, unleashed assaults, demos, replays).</summary>
        None,

        /// <summary>
        /// Non-player camp or escort duties (Siege Defend, Stage, Mech Cluster DefendPoint, Ritual
        /// intermission/DefendInvoker, Sapper/Breacher Escort): stay vanilla until hostiles approach
        /// the camp/escort area or any squadmate in the Lord is targeted, harmed, or actively fighting.
        /// </summary>
        SquadLocal,

        /// <summary>
        /// Siege builders (LordToil_Siege + DutyDefOf.Build): stay vanilla while building and crewing
        /// mortars; only hand over to the brain when hostiles close inside close-defense range or
        /// directly engage this builder within weapon range (ignoring distant counter-battery fire
        /// when no enemies are near the camp).
        /// </summary>
        CloseDefenseOnly,
    }

    /// <summary>
    /// Local threat and squad-engagement signals for a non-player Lord pawn whose duty waits on
    /// RimWorld's AI until combat reaches its camp or escort area.
    /// </summary>
    public struct LocalEngagementSignals
    {
        public LocalEngagementMode Mode;

        /// <summary>Horizontal cells from the duty anchor (camp center or escorted pawn) to the nearest active hostile, or +inf.</summary>
        public float NearestThreatToAnchor;

        /// <summary>Horizontal cells from this pawn to the nearest active hostile, or +inf.</summary>
        public float NearestThreatToPawn;

        /// <summary>Wake-up radius around the anchor for <see cref="LocalEngagementMode.SquadLocal"/>.</summary>
        public float EngageRadius;

        /// <summary>During siege or staging, no enemy in the engagement area is visible to this pawn.</summary>
        public bool ProximityBlocked;

        /// <summary>True when any active hostile aims at, attacks, or moves to attack any living pawn in this Lord.</summary>
        public bool SquadTargeted;

        /// <summary>Smallest ticks-since-harmed across living pawns in this Lord (int.MaxValue when none).</summary>
        public int MinSquadTicksSinceHarmed;

        /// <summary>Smallest ticks-since-attacked across living pawns in this Lord, excluding overhead mortar crew (int.MaxValue when none).</summary>
        public int MinSquadTicksSinceAttacked;

        /// <summary>True when any active hostile directly targets this specific pawn.</summary>
        public bool PawnTargeted;

        /// <summary>Ticks since violence last harmed this specific pawn.</summary>
        public int PawnTicksSinceHarmed;

        /// <summary>Ticks since this specific pawn last attacked (excluding overhead mortar crew).</summary>
        public int PawnTicksSinceAttacked;
    }

    /// <summary>
    /// Pure game-free rules for local raid-camp and escort engagement gating so non-player camp
    /// guards, siege builders, sapper/breacher escorts, staging squads, and awake mech clusters let
    /// RimWorld handle non-combat logistics (building, eating, sleeping, digging, staging, patrolling)
    /// until combat actually reaches them, while handing over immediately once engaged or assaulting.
    /// </summary>
    public static class RaidControlRules
    {
        /// <summary>Extra margin beyond the duty's area radius at which camp guards and escorts wake to the brain.</summary>
        public const float LocalEngagementMarginCells = 48f;

        /// <summary>Cap on the duty area radius added to the margin so huge intermission leashes do not span the whole map.</summary>
        public const float MaxAnchorRadiusForEngagement = 30f;

        /// <summary>Direct pawn-proximity wake-up distance for squad-local duties (matches near weapon/sight range).</summary>
        public const float PawnLocalEngagementCells = 48f;

        /// <summary>Close-defense radius at which siege builders drop vanilla work/mortars and join brain combat (matches vanilla Build AIDefendPoint).</summary>
        public const float SiegeBuilderCloseRadiusCells = 35f;

        /// <summary>Max enemy distance at which direct targeting/harm on a siege builder pulls that builder into brain combat (ignores distant counter-battery shells).</summary>
        public const float SiegeBuilderDirectThreatRadiusCells = 65f;

        public static float SquadEngageRadius(float areaRadius)
        {
            float clamped = areaRadius > 0f ? Math.Min(areaRadius, MaxAnchorRadiusForEngagement) : 0f;
            return clamped + LocalEngagementMarginCells;
        }

        public static bool AllowManTurretInToil(bool isSiegeToil) => !isSiegeToil;

        // Only explicit work orders override combat. Unassigned mechs have no work mode.
        public static bool AllowMechWorkMode(string mode) =>
            mode != "Recharge" && mode != "Escort" && mode != "SelfShutdown";

        public static bool AllowOutfitStandSwap(bool hasOutfitTracker, bool ownOrUnclaimed, bool forbidden) =>
            hasOutfitTracker && ownOrUnclaimed && !forbidden;

        public static CombatReason Evaluate(LocalEngagementSignals signals, int engagementMemoryTicks)
        {
            switch (signals.Mode)
            {
                case LocalEngagementMode.SquadLocal:
                    return EvaluateSquadLocal(signals, engagementMemoryTicks);
                case LocalEngagementMode.CloseDefenseOnly:
                    return EvaluateCloseDefense(signals, engagementMemoryTicks);
                default:
                    return CombatReason.None;
            }
        }

        private static CombatReason EvaluateSquadLocal(LocalEngagementSignals signals, int engagementMemoryTicks)
        {
            if (!signals.ProximityBlocked && (signals.NearestThreatToAnchor <= signals.EngageRadius
                || signals.NearestThreatToPawn <= PawnLocalEngagementCells))
            {
                return CombatReason.ThreatOnMap;
            }

            if (signals.SquadTargeted || signals.PawnTargeted)
            {
                return CombatReason.Targeted;
            }

            if (WithinMemory(signals.MinSquadTicksSinceHarmed, engagementMemoryTicks)
                || WithinMemory(signals.PawnTicksSinceHarmed, engagementMemoryTicks))
            {
                return CombatReason.RecentlyHarmed;
            }

            if (WithinMemory(signals.MinSquadTicksSinceAttacked, engagementMemoryTicks)
                || WithinMemory(signals.PawnTicksSinceAttacked, engagementMemoryTicks))
            {
                return CombatReason.RecentlyAttacked;
            }

            return CombatReason.None;
        }

        private static CombatReason EvaluateCloseDefense(LocalEngagementSignals signals, int engagementMemoryTicks)
        {
            if (!signals.ProximityBlocked && (signals.NearestThreatToAnchor <= SiegeBuilderCloseRadiusCells
                || signals.NearestThreatToPawn <= SiegeBuilderCloseRadiusCells))
            {
                return CombatReason.ThreatOnMap;
            }

            bool withinWeaponRange = signals.NearestThreatToAnchor <= SiegeBuilderDirectThreatRadiusCells
                || signals.NearestThreatToPawn <= SiegeBuilderDirectThreatRadiusCells;
            if (!withinWeaponRange)
            {
                return CombatReason.None;
            }

            if (signals.PawnTargeted)
            {
                return CombatReason.Targeted;
            }

            if (WithinMemory(signals.PawnTicksSinceHarmed, engagementMemoryTicks))
            {
                return CombatReason.RecentlyHarmed;
            }

            if (WithinMemory(signals.PawnTicksSinceAttacked, engagementMemoryTicks))
            {
                return CombatReason.RecentlyAttacked;
            }

            return CombatReason.None;
        }

        private static bool WithinMemory(int ticksSince, int engagementMemoryTicks) =>
            ticksSince >= 0 && ticksSince <= engagementMemoryTicks;
    }
}
