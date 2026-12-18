using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Observation;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Control
{
    /// <summary>Turns the network's action into game targets through one decision's slot maps.</summary>
    public static class ActionResolver
    {
        public static bool TryResolve(PolicyAction action, IDecisionSlots slots, out BrainDecision decision, out string error)
        {
            ActionLayout layout = slots.Schema.Actions;
            decision = BrainDecision.Continue();
            error = null;
            switch (action.Kind)
            {
                case ActionKind.Continue:
                    break;
                case ActionKind.Idle:
                    decision = BrainDecision.Idle();
                    break;
                case ActionKind.Move:
                {
                    LocalTargetInfo cell = ActionSlots.TryMove(layout, action.Argument, out SlotRef row) ? slots.Target(row.Family, row.Row) : LocalTargetInfo.Invalid;
                    if (!cell.IsValid)
                    {
                        error = "move row " + action.Argument + " is empty";
                        return false;
                    }

                    decision = BrainDecision.Move(cell.Cell);
                    break;
                }

                case ActionKind.Attack:
                {
                    if (!ActionSlots.TryAttack(layout, action.Argument, out SlotRef row, out string verbSlot))
                    {
                        error = "attack option " + action.Argument + " is outside the schema";
                        return false;
                    }

                    LocalTargetInfo target = slots.Target(row.Family, row.Row);
                    Verb verb = slots.VerbOf(verbSlot);
                    if (!target.IsValid || verb == null)
                    {
                        error = "attack option " + action.Argument + " (" + row + ", " + verbSlot + ") is empty";
                        return false;
                    }

                    decision = BrainDecision.Attack(target, verb, CeAimModes.OfSlot(verbSlot));
                    break;
                }

                case ActionKind.UseAbility:
                {
                    if (!slots.TryGetUsable(action.Argument, out BrainUsable usable))
                    {
                        error = "ability row " + action.Argument + " is empty";
                        return false;
                    }

                    LocalTargetInfo target = ActionSlots.TryUseTarget(layout, action.Target, out SlotRef first)
                        ? slots.Target(first.Family, first.Row)
                        : LocalTargetInfo.Invalid;
                    if (!target.IsValid)
                    {
                        error = "ability target " + action.Target + " is empty";
                        return false;
                    }

                    LocalTargetInfo destination = LocalTargetInfo.Invalid;
                    if (action.Destination >= 0)
                    {
                        destination = ActionSlots.TryUseDestination(layout, action.Destination, out SlotRef second)
                            ? slots.Target(second.Family, second.Row)
                            : LocalTargetInfo.Invalid;
                        if (!destination.IsValid)
                        {
                            error = "ability destination " + action.Destination + " is empty";
                            return false;
                        }
                    }

                    decision = BrainDecision.Use(usable, target, destination);
                    break;
                }
            }

            decision.Action = action;
            return true;
        }
    }
}
