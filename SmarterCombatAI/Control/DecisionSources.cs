using System;
using RimWorld;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Observation;
using SmarterCombatAI.Settings;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Control
{
    /// <summary>What a decision source reads for one pawn's decision.</summary>
    public sealed class DecideContext
    {
        public int Tick;
        public TierSettings Tier;
        public DutyControl Control;
        public BudgetMeter Meter;
        public IRandomSource Random;
    }

    /// <summary>What decides for the pawns the brain drives: the model, or the debug rule in tests.</summary>
    public interface IDecisionSource
    {
        string Name { get; }

        /// <summary>
        /// Whether the source times the pawns' combat drugs itself (a model whose schema lists drug
        /// rows). Otherwise the duty's combat-drug step keeps running for them.
        /// </summary>
        bool TakesDrugsItself { get; }

        /// <summary>A model's decisions pass the tier's execution noise and switch discipline; a rule's do not.</summary>
        bool IsPolicy { get; }

        /// <summary>Decides for the pawn now, adding its time to the context's meter.</summary>
        BrainDecision Decide(BrainPawnState state, DecideContext context);
    }

    /// <summary>
    /// The debug decision source, a test tool and never a fallback: it issues legal actions by a
    /// simple rule, as the simulator's scripted bots do. A pawn aiming at a target it may still
    /// attack, or attacking one it still can, keeps it (the bots' keeps_aiming: a new intent would
    /// throw the aim away). Otherwise, against the nearest standing enemy it attacks with the
    /// primary weapon when the weapon can hit from where the pawn stands (Verb.Available and
    /// Verb.CanHitTarget), else moves toward that enemy; a pawn without a ranged weapon attacks in
    /// melee when it can reach the enemy. With no enemy it continues. It takes no drugs itself, so
    /// the duty's combat-drug step keeps running for its pawns.
    /// </summary>
    public sealed class DebugRuleSource : IDecisionSource
    {
        public string Name => "debug rule";

        public bool TakesDrugsItself => false;

        public bool IsPolicy => false;

        public BrainDecision Decide(BrainPawnState state, DecideContext context)
        {
            long start = BudgetMeter.Now();
            BrainDecision decision = Rule(state, context.Control);
            context.Meter.AddSince(BudgetPart.Inputs, start);
            return decision;
        }

        private static BrainDecision Rule(BrainPawnState state, DutyControl control)
        {
            Pawn pawn = state.Pawn;
            if (pawn.WorkTagIsDisabled(WorkTags.Violent))
            {
                return BrainDecision.Continue();
            }

            if (pawn.stances.curStance is Stance_Warmup aim && aim.focusTarg.Thing is Pawn aimed && Standing(aimed, pawn))
            {
                return BrainDecision.Continue();
            }

            BrainIntent intent = state.Intent;
            if (intent.Kind == IntentKind.Attack && !state.IntentFailed && intent.Target.Thing is Pawn held && Standing(held, pawn)
                && StillAttackable(pawn, held, intent.Verb, control))
            {
                return BrainDecision.Continue();
            }

            Pawn enemy = CombatSense.NearestStandingEnemy(pawn);
            if (enemy == null)
            {
                return BrainDecision.Continue();
            }

            Verb primary = BrainVerbs.Primary(pawn);
            if (primary != null)
            {
                if (primary.Available() && primary.CanHitTarget(enemy))
                {
                    return BrainDecision.Attack(enemy, primary);
                }

                IntVec3 cell = MoveCellToward(pawn, enemy, control);
                return cell.IsValid && cell != pawn.Position ? BrainDecision.Move(cell) : BrainDecision.Continue();
            }

            Verb melee = BrainVerbs.Melee(pawn);
            if (melee != null && control.AreaContains(enemy.Position) && pawn.CanReach(enemy, PathEndMode.Touch, Danger.Deadly))
            {
                return BrainDecision.Attack(enemy, melee);
            }

            return BrainDecision.Continue();
        }

        private static bool Standing(Pawn target, Pawn pawn) => target.Spawned && !target.Dead && !target.Downed && target.HostileTo(pawn);

        private static bool StillAttackable(Pawn pawn, Pawn target, Verb verb, DutyControl control)
        {
            if (verb == null || !Actuator.HasVerb(pawn, verb))
            {
                return false;
            }

            if (verb.verbProps.IsMeleeAttack)
            {
                return control.AreaContains(target.Position) && pawn.CanReach(target, PathEndMode.Touch, Danger.Deadly);
            }

            return verb.Available() && verb.CanHitTarget(target);
        }

        // A legal Move as the simulator's bots check one (move_target_legal): a standable cell free
        // of standing pawns, not reserved by another pawn, inside the allowed area and reachable;
        // the one nearest the pawn among the cells around the enemy.
        private static IntVec3 MoveCellToward(Pawn pawn, Pawn enemy, DutyControl control)
        {
            Map map = pawn.Map;
            IntVec3 best = IntVec3.Invalid;
            int bestSquared = int.MaxValue;
            int cells = GenRadial.NumCellsInRadius(4.9f);
            for (int i = 0; i < cells; i++)
            {
                IntVec3 cell = enemy.Position + GenRadial.RadialPattern[i];
                if (!cell.InBounds(map) || !cell.Standable(map) || !control.AreaContains(cell))
                {
                    continue;
                }

                int squared = (cell - pawn.Position).LengthHorizontalSquared;
                if (squared >= bestSquared || OccupiedByOther(cell, map, pawn))
                {
                    continue;
                }

                if (!map.pawnDestinationReservationManager.CanReserve(cell, pawn) || !pawn.CanReach(cell, PathEndMode.OnCell, Danger.Deadly))
                {
                    continue;
                }

                best = cell;
                bestSquared = squared;
            }

            return best;
        }

        private static bool OccupiedByOther(IntVec3 cell, Map map, Pawn pawn)
        {
            foreach (Thing thing in cell.GetThingList(map))
            {
                if (thing is Pawn other && other != pawn)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
