using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Schema v4's drafted orders as Use ability rows (rwsim env/usable.cpp drafted_order_usables and
    /// ai's tend, beat_fire and carry queries): the field tend, beating out a burning teammate's fire,
    /// and carrying a downed teammate to a cell. Each query is the float menu provider's own checks
    /// (FloatMenuOptionProvider_DraftedTend, _PutOutFireOnPawn, _CarryPawn and _DraftedMove) through
    /// the game's functions. As in the simulator, the player-control rules of the float menu (drafted,
    /// Pawn.CanTakeOrder's colonist test) are the human player's UI: a pawn the brain drives counts as
    /// the player's own, and "of the colony" means of its own side.
    /// </summary>
    public static class DraftedOrders
    {
        /// <summary>
        /// Appends the orders that have a subject among the pawn and its teammate rows: the field tend
        /// when one of them needs tending, beating a fire when a teammate burns, carrying when a
        /// teammate is downed (the float menu offers each on a pawn that qualifies).
        /// </summary>
        public static void Append(Pawn pawn, List<Pawn> teammates, List<BrainUsable> output)
        {
            bool needsTending = pawn.health.HasHediffsNeedingTend();
            bool burning = false;
            bool downed = false;
            for (int i = 0; i < teammates.Count; i++)
            {
                Pawn mate = teammates[i];
                needsTending = needsTending || mate.health.HasHediffsNeedingTend();
                burning = burning || mate.IsBurning();
                downed = downed || mate.Downed;
            }

            if (needsTending)
            {
                output.Add(BrainUsable.OfOrder(UsableKind.FieldTend));
            }

            if (burning)
            {
                output.Add(BrainUsable.OfOrder(UsableKind.BeatFire));
            }

            if (downed)
            {
                output.Add(BrainUsable.OfOrder(UsableKind.Carry));
            }
        }

        // ---- the selected pawn's checks ------------------------------------------------------------

        // FloatMenuMakerMap.ShouldGenerateFloatMenuForPawn (downed, deathresting), Pawn.CanTakeOrder's
        // spawned and mental state rules, and the provider's SelectedPawnValid (MechanoidCanDo,
        // RequiresManipulation).
        private static bool OrderTaker(Pawn pawn, bool mechanoidCanDo, bool requiresManipulation)
        {
            if (pawn.Dead || !pawn.Spawned || pawn.Downed || pawn.Deathresting || pawn.InMentalState)
            {
                return false;
            }

            if (!mechanoidCanDo && pawn.RaceProps.IsMechanoid)
            {
                return false;
            }

            return !requiresManipulation || pawn.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation);
        }

        // ---- the field tend ------------------------------------------------------------------------

        /// <summary>The doctor's own checks (rwsim field_tend_doctor_refusal): able to take the order, and the Doctor work type enabled.</summary>
        public static bool FieldTendReady(Pawn doctor) =>
            OrderTaker(doctor, mechanoidCanDo: true, requiresManipulation: true) && !doctor.WorkTypeIsDisabled(WorkTypeDefOf.Doctor);

        /// <summary>
        /// FloatMenuOptionProvider_DraftedTend's option for the doctor and the patient (rwsim
        /// field_tend_refusal): a spawned patient that is downed, or of the doctor's side and not
        /// hostile to it, with a hediff needing tending; the doctor's Doctor work, a path to touch
        /// it, the self tend setting for a pawn tending itself, and a patient not in an aggro mental
        /// state without Scaria.
        /// </summary>
        public static bool FieldTendLegal(Pawn doctor, Pawn patient) => FieldTendLegal(doctor, patient, null);

        internal static bool FieldTendLegal(Pawn doctor, Pawn patient, DecisionContext ctx)
        {
            if (!FieldTendReady(doctor) || patient == null || !patient.Spawned || !ValidTendTarget(doctor, patient))
            {
                return false;
            }

            if (CeDetector.CodeLoaded && CeDetector.Api.CanStabilize(doctor, patient))
            {
                return true;
            }

            if (!patient.health.HasHediffsNeedingTend())
            {
                return false;
            }

            bool reachable = (patient == doctor)
                || (ctx != null && AttackMask.FloodTouches(ctx, patient))
                || (MapGeometryMirror.For(doctor.Map)?.FastCanReach(doctor, patient, PathEndMode.ClosestTouch,
                    TraverseParms.For(doctor, Danger.Deadly, TraverseMode.ByPawn, canBashDoors: false))
                    ?? doctor.CanReach(patient, PathEndMode.ClosestTouch, Danger.Deadly));
            if (!reachable)
            {
                return false;
            }

            if (patient == doctor && doctor.playerSettings != null && !doctor.playerSettings.selfTend)
            {
                return false;
            }

            return !(patient.InAggroMentalState && !patient.health.hediffSet.HasHediff(HediffDefOf.Scaria));
        }

        /// <summary>One treatment's wait (JobDriver_TendPatient: (int)(600 / MedicalTendSpeed)), the row's warmup.</summary>
        public static int TendTicks(Pawn doctor) => (int)(1f / doctor.GetStatValue(StatDefOf.MedicalTendSpeed) * 600f);

        // FloatMenuOptionProvider_DraftedTend.IsValidTendTarget, the colony read as the doctor's side
        // (rwsim is_valid_tend_target and of_colony); its drafted test is the player's UI.
        internal static bool ValidTendTarget(Pawn doctor, Pawn patient)
        {
            if (patient.Downed)
            {
                return true;
            }

            Faction side = doctor.Faction;
            if (side == null || patient.HostileTo(side))
            {
                return false;
            }

            if (patient.Faction == side && patient.RaceProps.Humanlike && (!patient.IsSlave || patient.guest.SlaveIsSecure))
            {
                return true;
            }

            if (patient.IsPrisoner && patient.HostFaction == side)
            {
                return true;
            }

            if (patient.IsSlave && patient.Faction == side)
            {
                return true;
            }

            return patient.Faction == side && patient.RaceProps.Animal;
        }

        // ---- beating a fire ------------------------------------------------------------------------

        /// <summary>The pawn's own checks of the order (rwsim beat_fire_refusal up to its self target).</summary>
        public static bool BeatFireReady(Pawn pawn) => OrderTaker(pawn, mechanoidCanDo: false, requiresManipulation: false);

        /// <summary>
        /// FloatMenuOptionProvider_PutOutFireOnPawn's option (rwsim beat_fire_refusal): another spawned,
        /// living, burning pawn of the pawn's faction or hosted by it (or by its own host), that it can
        /// reach to touch.
        /// </summary>
        public static bool BeatFireLegal(Pawn pawn, Pawn target) => BeatFireLegal(pawn, target, null);

        internal static bool BeatFireLegal(Pawn pawn, Pawn target, DecisionContext ctx)
        {
            if (!BeatFireReady(pawn) || target == null || target == pawn || !target.Spawned || target.Dead || !target.IsBurning())
            {
                return false;
            }

            bool sameFaction = target.Faction != null && target.Faction == pawn.Faction;
            bool hosted = target.HostFaction != null && (target.HostFaction == pawn.Faction || target.HostFaction == pawn.HostFaction);
            if (!sameFaction && !hosted)
            {
                return false;
            }

            bool reachable = (ctx != null && AttackMask.FloodTouches(ctx, target))
                || (MapGeometryMirror.For(pawn.Map)?.FastCanReach(pawn, target, PathEndMode.Touch,
                    TraverseParms.For(pawn, Danger.Deadly, TraverseMode.ByPawn, canBashDoors: false))
                    ?? pawn.CanReach(target, PathEndMode.Touch, Danger.Deadly));
            return reachable && target.GetAttachment(ThingDefOf.Fire) != null;
        }

        // ---- carrying a downed teammate --------------------------------------------------------------

        /// <summary>The carrier's own checks (rwsim carry_refusal up to its self target).</summary>
        public static bool CarryReady(Pawn carrier) => OrderTaker(carrier, mechanoidCanDo: false, requiresManipulation: true);

        /// <summary>
        /// FloatMenuOptionProvider_CarryPawn's option (rwsim carry_refusal): another spawned, living,
        /// downed pawn the carrier can reach and has room to carry; a takee the carry would make the
        /// player's guest (JobDriver_CarryDownedPawn.CheckMakeTakeeGuest) is refused, as the simulator
        /// refuses it.
        /// </summary>
        public static bool CarryTakeeLegal(Pawn carrier, Pawn takee) => CarryTakeeLegal(carrier, takee, null);

        internal static bool CarryTakeeLegal(Pawn carrier, Pawn takee, DecisionContext ctx)
        {
            if (!CarryReady(carrier) || takee == null || takee == carrier || !takee.Spawned || takee.Dead || !takee.Downed)
            {
                return false;
            }

            bool reachable = (ctx != null && AttackMask.FloodTouches(ctx, takee))
                || (MapGeometryMirror.For(carrier.Map)?.FastCanReach(carrier, takee, PathEndMode.ClosestTouch,
                    TraverseParms.For(carrier, Danger.Deadly, TraverseMode.ByPawn, canBashDoors: false))
                    ?? carrier.CanReach(takee, PathEndMode.ClosestTouch, Danger.Deadly));
            if (!reachable || carrier.carryTracker.MaxStackSpaceEver(takee.def) <= 0)
            {
                return false;
            }

            return !WouldBecomeGuest(takee);
        }

        /// <summary>
        /// The drafted move's checks for the cell the carry walks to (rwsim move_refusal,
        /// FloatMenuOptionProvider_DraftedMove): a standable cell within 2.9 of it, not the carrier's
        /// own, that the carrier can walk to, whose ordered goto cell is not the carrier's own. They
        /// read no takee.
        /// </summary>
        public static bool CarryDestinationLegal(Pawn carrier, IntVec3 cell)
        {
            Map map = carrier.Map;
            if (!cell.InBounds(map))
            {
                return false;
            }

            IntVec3 standable = CellFinder.StandableCellNear(cell, map, 2.9f);
            if (!standable.IsValid || standable == carrier.Position || !CanGoto(carrier, standable))
            {
                return false;
            }

            return RCellFinder.BestOrderedGotoDestNear(standable, carrier) != carrier.Position;
        }

        // FloatMenuOptionProvider_DraftedMove.PawnCanGoto without its message text.
        private static bool CanGoto(Pawn pawn, IntVec3 cell)
        {
            if (ModsConfig.BiotechActive && pawn.IsColonyMech && !MechanitorUtility.InMechanitorCommandRange(pawn, cell))
            {
                return false;
            }

            return pawn.CanReach(cell, PathEndMode.OnCell, Danger.Deadly);
        }

        private static bool WouldBecomeGuest(Pawn takee)
        {
            Faction player = Faction.OfPlayer;
            if (JobDefOf.CarryDownedPawnDrafted.makeTargetPrisoner || takee.HostileTo(player))
            {
                return false;
            }

            return takee.Faction != player && takee.HostFaction != player && takee.guest != null && !takee.IsWildMan();
        }

        // ---- the rows --------------------------------------------------------------------------------

        /// <summary>
        /// The order's row (rwsim usable_mechanics): the field tend's charges are the medicine the
        /// doctor carries (1 while it carries any), its warmup one treatment's wait; beating a fire
        /// and carrying have no warmup, range or charges.
        /// </summary>
        public static AbilityRowValues Row(Pawn pawn, UsableKind kind)
        {
            var values = new AbilityRowValues();
            switch (kind)
            {
                case UsableKind.FieldTend:
                    values.Ready = FieldTendReady(pawn);
                    values.UsesCharges = true;
                    values.Charges = PawnReader.CarriedMedicine(pawn, out _);
                    values.MaxCharges = values.Charges;
                    values.WarmupTicks = values.Ready ? TendTicks(pawn) : 0;
                    values.TargetMode = TargetMode.PawnAlly;
                    values.Effects = EffectFamilies.Bit(EffectFamily.HealOrTend);
                    break;
                case UsableKind.BeatFire:
                    values.Ready = BeatFireReady(pawn);
                    values.TargetMode = TargetMode.PawnAlly;
                    values.Effects = EffectFamilies.Bit(EffectFamily.ExtinguishFire);
                    break;
                case UsableKind.Carry:
                    values.Ready = CarryReady(pawn);
                    values.TargetMode = TargetMode.DualPawnToCell;
                    values.Effects = EffectFamilies.Bit(EffectFamily.CarryDowned);
                    break;
            }

            return values;
        }
    }
}
