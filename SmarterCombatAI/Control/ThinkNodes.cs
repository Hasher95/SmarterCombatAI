using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Observation;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Control
{
    /// <summary>
    /// The hook (DESIGN.md "Hook"; rwsim ThinkNode_ConditionalExternallyControlled): the brain's
    /// think tree sits at Humanlike_PostMentalState (Defs/ThinkTreeDefs/SCA_BrainControl.xml),
    /// above queued jobs, drafted orders and Lord duties, and below downed, burning, the mental
    /// states and the close melee reaction, which keep their precedence. It passes only for a pawn
    /// the director drives, whose Lord toil and duty the control table still give to the brain,
    /// and that runs no player order, current or queued: a player order always wins, and the
    /// intent resumes after it.
    /// </summary>
    public sealed class ThinkNode_ConditionalBrainControlled : ThinkNode_Conditional
    {
        protected override bool Satisfied(Pawn pawn) => BrainDirector.DrivesNow(pawn);
    }

    /// <summary>
    /// The duty's combat-drug step (DESIGN.md "Drugs before phase 8"; rwsim
    /// ThinkNode_DutyCombatDrugStep): the first JobGiver_TakeCombatEnhancingDrug of the pawn's
    /// duty's think tree, run with the duty's own settings, for a decision source that does not
    /// take drugs itself (the debug rule, like the simulator's scripted bots). A model times its
    /// carried drugs through its Use ability drug rows, as it trained, and gets no step; a drafted
    /// colonist has no duty and no step.
    /// </summary>
    public sealed class ThinkNode_BrainCombatDrug : ThinkNode
    {
        private static Dictionary<DutyDef, ThinkNode> steps;

        public override ThinkResult TryIssueJobPackage(Pawn pawn, JobIssueParams jobParams)
        {
            if (pawn.RaceProps.IsMechanoid || BrainDirector.SourceTakesDrugsItself
                || BrainControl.Intent(pawn).Kind == IntentKind.ManTurret)
            {
                return ThinkResult.NoJob;
            }

            DutyDef duty = pawn.mindState?.duty?.def;
            if (duty == null)
            {
                return ThinkResult.NoJob;
            }

            ResolveSteps();
            return steps.TryGetValue(duty, out ThinkNode step) ? step.TryIssueJobPackage(pawn, jobParams) : ThinkResult.NoJob;
        }

        private static void ResolveSteps()
        {
            if (steps != null)
            {
                return;
            }

            steps = new Dictionary<DutyDef, ThinkNode>();
            foreach (DutyDef duty in ControlTable.DrivenDuties)
            {
                ThinkNode step = FirstDrugStep(duty.thinkNode);
                if (step != null)
                {
                    steps[duty] = step;
                }
            }
        }

        // Depth first in XML order, as the simulator's find_spec.
        private static ThinkNode FirstDrugStep(ThinkNode node)
        {
            if (node == null)
            {
                return null;
            }

            if (node is JobGiver_TakeCombatEnhancingDrug)
            {
                return node;
            }

            if (node.subNodes == null)
            {
                return null;
            }

            foreach (ThinkNode sub in node.subNodes)
            {
                ThinkNode found = FirstDrugStep(sub);
                if (found != null)
                {
                    return found;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// The intent's job (rwsim JobGiver_ExternalIntent): the job the game itself would use for the
    /// pawn's intent, short so the tree runs again when it expires.
    ///   - Idle, and a pawn without an intent yet: Wait_Combat. For Idle the wait never starts an
    ///     attack (the JobDriver_Wait.CheckForAutoAttack patch); without an intent the pawn fires
    ///     from its wait as a vanilla pawn does.
    ///   - Move: JobGiver_AIFightEnemy's Goto (jog, no pawn collision, no bashing); a pawn already
    ///     on the cell holds there with Wait_Combat.
    ///   - Attack: the job Verb.OrderForceTarget builds, not player-forced (AttackStatic with the
    ///     verb, or AttackMelee for the melee slot).
    /// Every intent job expires after <see cref="Actuator.IntentJobExpiryTicks"/> with
    /// checkOverrideOnExpire, so the expiry runs the tree again: the same job from this node is a
    /// continuation and keeps running, and a duty change or a higher node takes over. An intent
    /// that cannot run is marked failed and holds as a wait until the pawn next decides.
    /// </summary>
    public sealed class JobGiver_BrainIntent : ThinkNode_JobGiver
    {
        protected override Job TryGiveJob(Pawn pawn)
        {
            BrainPawnState state = BrainControl.StateOf(pawn);
            if (state == null || state.IntentFailed)
            {
                return Actuator.HoldJob();
            }

            if (ShelteredWork.ShouldYield(pawn))
            {
                return null;
            }

            BrainIntent intent = state.Intent;
            switch (intent.Kind)
            {
                case IntentKind.Move:
                    return pawn.Position == intent.Target.Cell ? Actuator.HoldJob() : Actuator.MoveJob(intent.Target.Cell);
                case IntentKind.ManTurret:
                    if (!(intent.Target.Thing is Building_Turret turret) || turret.Destroyed || !turret.Spawned)
                    {
                        state.IntentFailed = true;
                        return Actuator.HoldJob();
                    }

                    if (MountOrders.IsTurretCrewJob(pawn.CurJob, turret))
                    {
                        return pawn.CurJob;
                    }

                    JobQueue queue = pawn.jobs?.jobQueue;
                    if (queue != null && queue.Count > 0 && MountOrders.IsTurretCrewJob(queue[0].job, turret))
                    {
                        return null;
                    }

                    if (!MountOrders.CanManTurret(pawn, turret) || !MountOrders.TurretHasSupply(pawn, turret))
                    {
                        state.IntentFailed = true;
                        return Actuator.HoldJob();
                    }

                    return JobMaker.MakeJob(JobDefOf.ManTurret, turret);
                case IntentKind.Attack:
                    Job job = Actuator.AttackRunnable(pawn, intent) ? Actuator.ForceTargetJob(pawn, intent.Verb, intent.Target) : null;
                    if (job == null)
                    {
                        state.IntentFailed = true;
                        return Actuator.HoldJob();
                    }

                    job.playerForced = false;
                    job.expiryInterval = Actuator.IntentJobExpiryTicks;
                    job.checkOverrideOnExpire = true;
                    return job;
                default:
                    return Actuator.HoldJob();
            }
        }
    }
}
