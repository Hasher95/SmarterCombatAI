using RimWorld;
using SmarterCombatAI.Observation;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Control
{
    /// <summary>
    /// Use ability's entry points (rwsim env/usable.cpp use_usable and the ai orders it calls):
    /// each usable is used through the order the player's UI gives for it, so the use is an order
    /// (player-forced) that the pawn runs outside the hook and does not decide during; the intent
    /// resumes when it ends. The legality is the decision's mask, built from the same checks; each
    /// entry point keeps the guard its own game path runs. The confirmation dialogs some abilities
    /// raise are the human player's UI and are not shown.
    /// </summary>
    public static class UseOrders
    {
        /// <summary>Orders the use; returns null when it was ordered, else why the game's path refused it.</summary>
        public static string Use(BrainPawnState state, BrainUsable usable, LocalTargetInfo target, LocalTargetInfo destination)
        {
            Pawn pawn = state.Pawn;
            if (usable.Kind == UsableKind.ManTurret)
            {
                return ManTurret(state, target);
            }

            if (usable.Kind == UsableKind.TargetTurret)
            {
                return TargetTurret(pawn, target);
            }

            if (state.Intent.Kind == IntentKind.ManTurret)
            {
                Actuator.SetIntent(state, BrainIntent.Idle(), Find.TickManager.TicksGame);
            }

            switch (usable.Kind)
            {
                case UsableKind.Ability: return UseAbility(pawn, usable.Ability, target, destination);
                case UsableKind.Pack: return UsePack(pawn, usable.Verb, target);
                case UsableKind.Drug: return UseDrug(pawn, usable.Drug);
                case UsableKind.FieldTend: return FieldTend(pawn, target.Thing as Pawn);
                case UsableKind.BeatFire: return BeatFire(pawn, target.Thing as Pawn);
                case UsableKind.Carry: return Carry(state, target.Thing as Pawn, destination.Cell);
                case UsableKind.SwitchWeapon:
                    if (!BrainControl.AutoEquipAllowed(pawn)) return "auto equip is off for colonists";
                    return CeDetector.CodeLoaded ? CeDetector.Api.OrderSwitch(pawn, usable.Weapon) : SwitchWeapon(pawn, usable.Weapon);
                case UsableKind.Pickup:
                    if (!BrainControl.AutoEquipAllowed(pawn)) return "auto equip is off for colonists";
                    return Pickup(pawn, target.Cell);
                case UsableKind.PickupToInventory:
                    if (!BrainControl.AutoEquipAllowed(pawn)) return "auto equip is off for colonists";
                    return CeDetector.Api.OrderPickup(pawn, WeaponDescriptions.WeaponAt(pawn.Map, target.Cell));
                case UsableKind.Reload:
                case UsableKind.SwitchAmmo: return CeDetector.Api.OrderAmmo(pawn, usable);
                case UsableKind.WearApparel:
                    if (!BrainControl.AutoEquipAllowed(pawn)) return "auto equip is off for colonists";
                    return Gear(state, GearOrders.OrderWear(pawn, target.Cell, out Job wear), wear);
                case UsableKind.UseOutfitStand:
                    if (!BrainControl.AutoEquipAllowed(pawn)) return "auto equip is off for colonists";
                    return Gear(state, GearOrders.OrderSwap(pawn, target.Cell, out Job swap), swap);
                default: return "no order for " + usable.Kind;
            }
        }

        // A gear order the game took: the director keeps the pawn deciding on events while that job
        // runs or waits and wakes it when the job ends (rwsim Env member.gear).
        private static string Gear(BrainPawnState state, string refusal, Job job)
        {
            if (refusal == null)
            {
                state.GearJobId = job.loadID;
            }

            return refusal;
        }

        // Ability.QueueCastingJob: CanQueueCast and CanApplyOn, then a nonInterruptingSelfCast
        // goes off at once, and any other cast is GetJob taken as an order.
        private static string UseAbility(Pawn pawn, Ability ability, LocalTargetInfo target, LocalTargetInfo destination)
        {
            if (ability == null || ability.pawn != pawn)
            {
                return "the ability is not the pawn's";
            }

            if (ability.verb is Verb_CastAbilityJump jump)
            {
                return OrderVerb(pawn, jump, target);
            }

            if (!ability.CanQueueCast)
            {
                return "the ability cannot be cast now";
            }

            if (!ability.CanApplyOn(target))
            {
                return "the ability cannot apply on " + BrainDecision.DescribeTarget(target);
            }

            if (ability.verb.verbProps.nonInterruptingSelfCast)
            {
                return ability.verb.TryStartCastOn(ability.verb.Caster) ? null : "the self cast did not start";
            }

            BrainDirector.PushBrainOrder();
            try
            {
                return pawn.jobs.TryTakeOrderedJob(ability.GetJob(target, destination), JobTag.Misc) ? null : "the cast job was refused";
            }
            finally
            {
                BrainDirector.PopBrainOrder();
            }
        }

        // Command_VerbTarget and Targeter.BeginTargeting: a verb that takes no target goes off at
        // once when it is a nonInterruptingSelfCast pop (TryStartCastOn the caster), else starts a
        // UseVerbOnThing job on the caster; a targetable verb takes its target through
        // Verb.OrderForceTarget, which orders the jump (JumpUtility.OrderJump) or the static launch.
        private static string UsePack(Pawn pawn, Verb verb, LocalTargetInfo target)
        {
            if (verb == null || !Actuator.HasVerb(pawn, verb))
            {
                return "the pack verb is not the pawn's";
            }

            if (!verb.Available())
            {
                return "the pack cannot be used now";
            }

            if (!verb.Targetable)
            {
                if (verb.verbProps.nonInterruptingSelfCast)
                {
                    return verb.TryStartCastOn(verb.Caster) ? null : "the pack did not go off";
                }

                Job job = JobMaker.MakeJob(JobDefOf.UseVerbOnThing, verb.Caster);
                job.verbToUse = verb;
                pawn.jobs.StartJob(job, JobCondition.InterruptForced);
                return null;
            }

            return OrderVerb(pawn, verb, target);
        }

        private static string OrderVerb(Pawn pawn, Verb verb, LocalTargetInfo target)
        {
            BrainDirector.PushBrainOrder();
            try
            {
                verb.OrderForceTarget(target);
            }
            finally
            {
                BrainDirector.PopBrainOrder();
            }
            if (pawn.CurJob?.verbToUse == verb)
            {
                return null;
            }

            JobQueue queue = pawn.jobs.jobQueue;
            for (int i = 0; i < queue.Count; i++)
            {
                if (queue[i].job.verbToUse == verb)
                {
                    return null;
                }
            }

            return "the verb order was refused";
        }

        // The gear tab's consume order: FoodUtility.IngestFromInventoryNow on the def's first stack.
        private static string UseDrug(Pawn pawn, ThingDef drug)
        {
            ThingOwner<Thing> inventory = pawn.inventory?.innerContainer;
            if (drug == null || inventory == null)
            {
                return "no drug";
            }

            for (int i = 0; i < inventory.Count; i++)
            {
                if (inventory[i].def == drug)
                {
                    FoodUtility.IngestFromInventoryNow(pawn, inventory[i]);
                    return null;
                }
            }

            return "the pawn carries no " + drug.defName;
        }

        // FloatMenuOptionProvider_DraftedTend, or CE's Stabilize when CE applies to a bleeding ally.
        private static string FieldTend(Pawn doctor, Pawn patient)
        {
            if (patient == null)
            {
                return "a field tend needs a patient";
            }

            if (CeDetector.CodeLoaded && CeDetector.Api.TryOrderStabilize(doctor, patient, out string ceRefusal))
            {
                return ceRefusal;
            }

            Thing medicine = HealthAIUtility.FindBestMedicine(doctor, patient, onlyUseInventory: true);
            Job job = JobMaker.MakeJob(JobDefOf.TendPatient, patient, medicine);
            job.count = 1;
            job.draftedTend = true;
            BrainDirector.PushBrainOrder();
            try
            {
                return doctor.jobs.TryTakeOrderedJob(job, JobTag.Misc) ? null : "the tend was refused";
            }
            finally
            {
                BrainDirector.PopBrainOrder();
            }
        }

        // FloatMenuOptionProvider_PutOutFireOnPawn: BeatFire on the fire attached to the teammate.
        private static string BeatFire(Pawn pawn, Pawn burning)
        {
            Thing fire = burning?.GetAttachment(ThingDefOf.Fire);
            if (fire == null)
            {
                return "no fire burns on the target";
            }

            BrainDirector.PushBrainOrder();
            try
            {
                return pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.BeatFire, fire), JobTag.Misc) ? null : "the beat was refused";
            }
            finally
            {
                BrainDirector.PopBrainOrder();
            }
        }

        // FloatMenuOptionProvider_CarryPawn, then the drafted move to the cell shift-queued behind it
        // (FloatMenuOptionProvider_DraftedMove: a standable cell within 2.9 of the click, then
        // RCellFinder.BestOrderedGotoDestNear), and the Drop command once the move ends there,
        // which the director gives.
        private static string Carry(BrainPawnState state, Pawn takee, IntVec3 destination)
        {
            Pawn carrier = state.Pawn;
            if (takee == null || !destination.IsValid)
            {
                return "a carry needs a downed teammate and a cell";
            }

            IntVec3 standable = CellFinder.StandableCellNear(destination, carrier.Map, 2.9f);
            if (!standable.IsValid)
            {
                return "no standable cell near " + destination;
            }

            Job carry = JobMaker.MakeJob(JobDefOf.CarryDownedPawnDrafted, takee);
            carry.count = 1;
            BrainDirector.PushBrainOrder();
            try
            {
                if (!carrier.jobs.TryTakeOrderedJob(carry, JobTag.Misc))
                {
                    return "the carry was refused";
                }

                IntVec3 goal = RCellFinder.BestOrderedGotoDestNear(standable, carrier);
                Job move = JobMaker.MakeJob(JobDefOf.Goto, goal);
                carrier.jobs.TryTakeOrderedJob(move, JobTag.Misc, requestQueueing: true);
                state.CarryTakee = takee;
                state.CarryDestination = goal;
                state.CarryMoveJobId = move.loadID;
                return null;
            }
            finally
            {
                BrainDirector.PopBrainOrder();
            }
        }

        // The vanilla switch to a carried weapon: the gear tab's drop of it (InterfaceDrop: near the
        // pawn, unforbidden) and the Equip order on it.
        private static string SwitchWeapon(Pawn pawn, Thing weapon)
        {
            ThingOwner<Thing> inventory = pawn.inventory?.innerContainer;
            if (weapon == null || inventory == null || !inventory.Contains(weapon))
            {
                return "the pawn does not carry the weapon";
            }

            if (!inventory.TryDrop(weapon, pawn.Position, pawn.Map, ThingPlaceMode.Near, out Thing dropped) || dropped == null)
            {
                return "the weapon could not be dropped";
            }

            return Equip(pawn, dropped);
        }

        // FloatMenuOptionProvider_Equip: the weapon on the cell unforbidden, then the Equip job taken as an order.
        private static string Pickup(Pawn pawn, IntVec3 cell)
        {
            if (!cell.IsValid || pawn.Map == null)
            {
                return "a pick-up needs a cell";
            }

            Thing weapon = WeaponDescriptions.WeaponAt(pawn.Map, cell);
            return weapon == null ? "no weapon lies on " + cell : Equip(pawn, weapon);
        }

        private static string Equip(Pawn pawn, Thing weapon)
        {
            weapon.SetForbidden(false, warnOnFail: false);
            BrainDirector.PushBrainOrder();
            try
            {
                return pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Equip, weapon), JobTag.Misc) ? null : "the Equip order was refused";
            }
            finally
            {
                BrainDirector.PopBrainOrder();
            }
        }

        private static string ManTurret(BrainPawnState state, LocalTargetInfo target)
        {
            Pawn pawn = state.Pawn;
            DutyControl control = ControlTable.ForPawn(pawn);
            if (!control.AllowManTurret)
            {
                return "this duty leaves emplacements to its crew";
            }

            if (!MountOrders.ManTurretLegal(pawn, target))
            {
                return "the emplacement cannot be manned now";
            }

            Building_Turret turret = MountOrders.MannableAt(pawn, target.Cell);
            if (turret == null || !control.AreaContains(turret.InteractionCell))
            {
                return "the emplacement seat is outside the allowed area";
            }

            if (Actuator.SetIntent(state, BrainIntent.ManTurret(turret), Find.TickManager.TicksGame))
            {
                pawn.jobs?.CheckForJobOverride();
            }

            return null;
        }

        private static string TargetTurret(Pawn pawn, LocalTargetInfo target)
        {
            if (!MountOrders.TargetTurretLegal(pawn, target))
            {
                return "the emplacement cannot target " + BrainDecision.DescribeTarget(target);
            }

            Building_Turret turret = MountOrders.ActivelyManning(pawn);
            if (turret == null)
            {
                return "the pawn is not actively manning an emplacement";
            }

            turret.OrderAttack(MountOrders.TurretOrderTarget(pawn, target));
            return null;
        }
    }
}
