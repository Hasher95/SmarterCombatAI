using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Settings;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace SmarterCombatAI.Control
{
    /// <summary>The setting that controls a pawn. Combat mechs share one setting across factions.</summary>
    public enum Seat : byte
    {
        None,
        Raider,
        Ally,
        Colonist,
        Mechanoid,
    }

    /// <summary>The control table's answer for a pawn now: whether the brain may drive it, and where it may go.</summary>
    public struct DutyControl
    {
        public bool Controlled;
        public bool HasArea;
        public IntVec3 AreaCenter;
        public float AreaRadius;
        public LocalEngagementMode EngagementMode;
        public float LocalEngageRadius;
        public bool DisallowManTurret;

        public bool AllowManTurret => !DisallowManTurret;

        public bool AreaContains(IntVec3 cell) => !HasArea || cell.InHorDistOf(AreaCenter, AreaRadius);
    }

    /// <summary>
    /// The Lord control table (DESIGN.md "Teams and squads"): the game's Lords keep the strategy and
    /// the brain fights inside each Lord's current toil. The brain may drive a pawn only where both
    /// hold:
    ///   - its Lord's toil is not one the game keeps: fleeing (LordToil_PanicFlee), leaving (every
    ///     LordToil_ExitMap toil, LordToil_EnterShuttleOrLeave, LordToil_PrepareCaravan_Leave),
    ///     kidnapping (LordToil_KidnapCover), stealing (LordToil_StealCover), and carrying off the
    ///     wounded (LordToil_TakeWoundedGuest);
    ///   - its duty is one the simulator's control table drives (rwsim env/control_table.hpp):
    ///     AssaultColony, HuntEnemiesIndividual and HuntDownColonists anywhere; Defend, DefendBase,
    ///     Escort and DefendInvoker inside duty.radius of duty.focus; and siege Build pawns only
    ///     under close camp defense. Non-player camp and escort duties stay with RimWorld's AI until
    ///     local engagement reaches their camp or squad so logistics (building, eating, sleeping,
    ///     digging, breaching, staging, patrolling) run uninterrupted.
    /// A lordless pawn of the player's faction may be driven anywhere (the simulator's leash radius 0);
    /// a lordless pawn of any other faction stays with the game.
    /// </summary>
    public static class ControlTable
    {
        private static readonly Type[] GameKeptToils =
        {
            typeof(LordToil_PanicFlee),
            typeof(LordToil_ExitMap),
            typeof(LordToil_ExitMapAndDefendSelf),
            typeof(LordToil_ExitMapAndEscortCarriers),
            typeof(LordToil_ExitMapNear),
            typeof(LordToil_ExitMapRandom),
            typeof(LordToil_ExitMapTraderFighting),
            typeof(LordToil_EnterShuttleOrLeave),
            typeof(LordToil_PrepareCaravan_Leave),
            typeof(LordToil_KidnapCover),
            typeof(LordToil_StealCover),
            typeof(LordToil_TakeWoundedGuest),
        };

        private static readonly string[] DrivenAnywhereDuties = { "AssaultColony", "HuntEnemiesIndividual", "HuntDownColonists" };
        private static readonly string[] DrivenInAreaDuties = { "Defend", "DefendBase", "Escort", "DefendInvoker" };

        private static readonly Dictionary<Type, bool> gameKeptToilCache = new Dictionary<Type, bool>();
        private static HashSet<DutyDef> drivenAnywhere;
        private static HashSet<DutyDef> drivenInArea;
        private static DutyDef manClosestTurret;
        private static DutyDef buildDuty;

        /// <summary>The duties whose combat-drug step the insert keeps (the simulator's kControlledDuties).</summary>
        public static IEnumerable<DutyDef> DrivenDuties
        {
            get
            {
                ResolveDuties();
                foreach (DutyDef duty in drivenAnywhere)
                {
                    yield return duty;
                }

                foreach (DutyDef duty in drivenInArea)
                {
                    yield return duty;
                }

                if (manClosestTurret != null)
                {
                    yield return manClosestTurret;
                }
            }
        }

        public static Seat SeatOf(Pawn pawn)
        {
            Faction faction = pawn.Faction;
            if (faction == null || pawn.IsPrisoner)
            {
                return Seat.None;
            }

            if (pawn.RaceProps.IsMechanoid)
            {
                return Seat.Mechanoid;
            }

            if (faction.IsPlayer)
            {
                return Seat.Colonist;
            }

            Faction player = Faction.OfPlayerSilentFail;
            if (player == null)
            {
                return Seat.None;
            }

            return faction.HostileTo(player) ? Seat.Raider : Seat.Ally;
        }

        /// <summary>Whether the settings give the brain this seat (a colonist also needs its own opt-in).</summary>
        public static bool SeatEnabled(Seat seat, BrainSettings settings)
        {
            switch (seat)
            {
                case Seat.Raider: return settings.SeatRaiders;
                case Seat.Ally: return settings.SeatAllies;
                case Seat.Colonist: return settings.SeatColonists;
                case Seat.Mechanoid: return settings.SeatMechanoids;
                default: return false;
            }
        }

        internal static MechWorkModeDef BlockingMechMode(Pawn pawn)
        {
            if (pawn.Faction?.IsPlayer != true || !pawn.RaceProps.IsMechanoid)
                return null;

            MechWorkModeDef mode = pawn.GetMechWorkMode();
            return RaidControlRules.AllowMechWorkMode(mode?.defName) ? null : mode;
        }

        /// <summary>The table's row for the pawn's Lord toil and duty now. Reads only.</summary>
        public static DutyControl ForPawn(Pawn pawn)
        {
            if (BlockingMechMode(pawn) != null)
                return default;

            var control = new DutyControl();
            bool isPlayer = pawn.Faction?.IsPlayer == true;
            Lord lord = pawn.GetLord();
            if (lord == null)
            {
                control.Controlled = isPlayer;
                return control;
            }

            if (GameKeepsToil(lord.CurLordToil))
            {
                return control;
            }

            PawnDuty duty = pawn.mindState?.duty;
            if (duty?.def == null)
            {
                return control;
            }

            ResolveDuties();
            bool isSiegeToil = lord.CurLordToil is LordToil_Siege;
            control.DisallowManTurret = !RaidControlRules.AllowManTurretInToil(isSiegeToil);

            bool supportsManning = (ModelHost.Model?.Schema?.Version ?? 0) >= 10;
            if (drivenAnywhere.Contains(duty.def) || (supportsManning && manClosestTurret != null && duty.def == manClosestTurret))
            {
                control.Controlled = true;
            }
            else if (drivenInArea.Contains(duty.def))
            {
                control.Controlled = true;
                if (duty.focus.IsValid && duty.radius >= 0f)
                {
                    control.HasArea = true;
                    control.AreaCenter = duty.focus.Cell;
                    control.AreaRadius = duty.radius;
                }

                if (!isPlayer)
                {
                    control.EngagementMode = LocalEngagementMode.SquadLocal;
                    control.LocalEngageRadius = RaidControlRules.SquadEngageRadius(control.HasArea ? control.AreaRadius : 0f);
                }
            }
            else if (isSiegeToil && !isPlayer && buildDuty != null && duty.def == buildDuty)
            {
                control.Controlled = true;
                if (duty.focus.IsValid && duty.radius >= 0f)
                {
                    control.HasArea = true;
                    control.AreaCenter = duty.focus.Cell;
                    control.AreaRadius = duty.radius;
                }

                control.EngagementMode = LocalEngagementMode.CloseDefenseOnly;
                control.LocalEngageRadius = RaidControlRules.SiegeBuilderCloseRadiusCells;
            }

            return control;
        }

        /// <summary>Whether the game keeps the toil (fleeing, leaving, kidnapping, stealing, carrying off the wounded).</summary>
        public static bool GameKeepsToil(LordToil toil)
        {
            if (toil == null)
            {
                return true;
            }

            Type type = toil.GetType();
            if (!gameKeptToilCache.TryGetValue(type, out bool kept))
            {
                kept = false;
                foreach (Type keptType in GameKeptToils)
                {
                    if (keptType.IsAssignableFrom(type))
                    {
                        kept = true;
                        break;
                    }
                }

                gameKeptToilCache[type] = kept;
            }

            return kept;
        }

        private static void ResolveDuties()
        {
            if (drivenAnywhere != null)
            {
                return;
            }

            drivenAnywhere = Resolve(DrivenAnywhereDuties);
            drivenInArea = Resolve(DrivenInAreaDuties);
            manClosestTurret = DefDatabase<DutyDef>.GetNamedSilentFail("ManClosestTurret");
            buildDuty = DefDatabase<DutyDef>.GetNamedSilentFail("Build");
        }

        private static HashSet<DutyDef> Resolve(string[] names)
        {
            var set = new HashSet<DutyDef>();
            foreach (string name in names)
            {
                DutyDef def = DefDatabase<DutyDef>.GetNamedSilentFail(name);
                if (def != null)
                {
                    set.Add(def);
                }
            }

            return set;
        }
    }
}
