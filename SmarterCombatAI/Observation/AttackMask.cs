using System;
using System.Collections.Generic;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// The Attack part of the action mask (rwsim env/mask.cpp build_action_mask, attack_legal): for each
    /// target slot (an enemy row, a structure row, a cell target row, as the schema's
    /// attack_target_slots order them) and each verb slot ("primary", "melee"), whether the game would
    /// carry the attack out now. Awareness and legality are separate: an enemy behind a wall has its row,
    /// and its ranged option stays masked.
    /// </summary>
    public static class AttackMask
    {
        private const byte CeModeAimedBit = 1;
        private const byte CeModeSnapshotBit = 2;
        private const byte CeModeSuppressBit = 4;

        public static void Fill(DecisionContext context, Targets targets, ObservationFrame frame)
        {
            Pawn pawn = context.Pawn;
            if (!context.CanAct || pawn.stances.stunner.Stunned || pawn.WorkTagIsDisabled(WorkTags.Violent))
            {
                return;
            }

            ActionLayout layout = frame.Schema.Actions;
            int verbs = layout.VerbSlots.Count;
            byte[] mask = frame.ActionMask;
            IReadOnlyList<TargetSlotRange> ranges = layout.AttackTargetSlots;

            // Hoist per-decision slot lookups and CE aim-mode masks outside the target loop so CE
            // evaluates AimedShot / Snapshot / SuppressFire in a single ballistic pass per target.
            bool hasArea = BrainControl.TryGetAllowedArea(pawn, out IntVec3 areaCenter, out float areaRadius);
            bool ceModes = verbs == CeAimModes.Slots.Count;
            VerbSlot primary = context.Primary;
            VerbSlot melee = context.Melee;
            int aimedCol = -1, snapshotCol = -1, suppressCol = -1, meleeCol = -1;
            byte ceRequestedMask = 0;
            bool ceCanDamageZeroFill = false;
            bool vanillaPrimaryAvail = false;
            bool vanillaPrimaryFast = false;
            bool vanillaPrimaryApparelPrevents = false;
            float vanillaPrimaryRangeSq = 0f;
            MapGeometryMirror mirror = MapGeometryMirror.For(context.Map);

            if (ceModes)
            {
                for (int v = 0; v < verbs; v++)
                {
                    string name = layout.VerbSlots[v];
                    if (name == "melee")
                    {
                        meleeCol = v;
                    }
                    else
                    {
                        CeAimMode mode = CeAimModes.OfSlot(name);
                        if (mode == CeAimMode.AimedShot)
                        {
                            aimedCol = v;
                            if (primary.Present && CeDetector.Api.SupportsMode(primary.Verb, mode)) ceRequestedMask |= CeModeAimedBit;
                        }
                        else if (mode == CeAimMode.Snapshot)
                        {
                            snapshotCol = v;
                            if (primary.Present && CeDetector.Api.SupportsMode(primary.Verb, mode)) ceRequestedMask |= CeModeSnapshotBit;
                        }
                        else if (mode == CeAimMode.SuppressFire)
                        {
                            suppressCol = v;
                            if (primary.Present && CeDetector.Api.SupportsMode(primary.Verb, mode)) ceRequestedMask |= CeModeSuppressBit;
                        }
                    }
                }

                if (ceRequestedMask != 0)
                {
                    if (!CeDetector.Api.CanFire(primary.Verb) || !primary.Verb.Available())
                    {
                        ceRequestedMask = 0;
                    }
                    else
                    {
                        ceCanDamageZeroFill = CeDetector.Api.CanDamageZeroFill(primary.Verb);
                    }
                }
            }
            else if (primary.Present && !primary.Melee)
            {
                vanillaPrimaryAvail = primary.Verb.Available();
                if (vanillaPrimaryAvail && mirror != null)
                {
                    VerbProperties vp = primary.Verb.verbProps;
                    float effRange = primary.Verb.EffectiveRange;
                    if (!vp.IsMeleeAttack && effRange > ShootTuning.MeleeRange && !vp.mustCastOnOpenGround
                        && !MapGeometryMirror.VerbOverridesCanHitTargetFrom(primary.Verb))
                    {
                        vanillaPrimaryFast = true;
                        vanillaPrimaryRangeSq = effRange * effRange;
                        vanillaPrimaryApparelPrevents = primary.Verb.ApparelPreventsShooting();
                    }
                }
            }

            TraverseParms meleeParms = melee.Present
                ? TraverseParms.For(pawn, Danger.Deadly, TraverseMode.ByPawn, canBashDoors: false)
                : default;

            for (int r = 0; r < ranges.Count; r++)
            {
                TargetSlotRange range = ranges[r];
                int rows = RowsOf(range.Family, context, targets);
                for (int row = 0; row < rows && row < range.Rows; row++)
                {
                    LocalTargetInfo target = TargetOf(range.Family, row, context, targets);
                    int rowBase = layout.AttackOffset + (range.FirstSlot + row) * verbs;

                    if (ceModes)
                    {
                        if (ceRequestedMask != 0 && TargetAllowedBase(context, target, melee: false, hasArea, areaCenter, areaRadius)
                            && (target.HasThing || primary.CanTargetLocations))
                        {
                            bool zeroFillBlocked = target.HasThing && !(target.Thing is Pawn)
                                && target.Thing.def.Fillage == FillCategory.None && !ceCanDamageZeroFill;
                            if (!zeroFillBlocked)
                            {
                                byte allowed = CeDetector.Api.CanHitModes(primary.Verb, pawn.Position, target, ceRequestedMask);
                                if (aimedCol >= 0) mask[rowBase + aimedCol] = (allowed & CeModeAimedBit) != 0 ? (byte)1 : (byte)0;
                                if (snapshotCol >= 0) mask[rowBase + snapshotCol] = (allowed & CeModeSnapshotBit) != 0 ? (byte)1 : (byte)0;
                                if (suppressCol >= 0) mask[rowBase + suppressCol] = (allowed & CeModeSuppressBit) != 0 ? (byte)1 : (byte)0;
                            }
                        }

                        if (meleeCol >= 0 && melee.Present && target.HasThing
                            && TargetAllowedBase(context, target, melee: true, hasArea, areaCenter, areaRadius))
                        {
                            bool canMelee = FloodTouches(context, target.Thing)
                                || (mirror != null
                                    ? mirror.FastCanReach(pawn, target, PathEndMode.Touch, meleeParms)
                                    : context.Map.reachability.CanReach(pawn.Position, target, PathEndMode.Touch, meleeParms));
                            mask[rowBase + meleeCol] = canMelee ? (byte)1 : (byte)0;
                        }
                    }
                    else
                    {
                        for (int v = 0; v < verbs; v++)
                        {
                            string name = layout.VerbSlots[v];
                            VerbSlot slot = context.SlotNamed(name);
                            if (!slot.Present || !TargetAllowedBase(context, target, slot.Melee, hasArea, areaCenter, areaRadius)
                                || (!target.HasThing && !slot.CanTargetLocations))
                            {
                                continue;
                            }

                            bool legal;
                            if (slot.Melee)
                            {
                                legal = FloodTouches(context, target.Thing)
                                    || (mirror != null
                                        ? mirror.FastCanReach(pawn, target, PathEndMode.Touch, meleeParms)
                                        : context.Map.reachability.CanReach(pawn.Position, target, PathEndMode.Touch, meleeParms));
                            }
                            else if (slot.Verb == primary.Verb)
                            {
                                legal = vanillaPrimaryAvail
                                    && (vanillaPrimaryFast
                                        ? mirror.CanHitVanillaPawnTarget(pawn, slot.Verb, vanillaPrimaryRangeSq, target, vanillaPrimaryApparelPrevents)
                                        : slot.Verb.CanHitTargetFrom(pawn.Position, target));
                            }
                            else
                            {
                                legal = slot.Verb.Available() && slot.Verb.CanHitTargetFrom(pawn.Position, target);
                            }

                            mask[rowBase + v] = legal ? (byte)1 : (byte)0;
                        }
                    }
                }
            }
        }

        /// <summary>Whether the frame's mask allows an attack on a family's row with a named verb slot.</summary>
        public static bool Allows(ObservationFrame frame, string family, int row, string verbSlot)
        {
            ActionLayout layout = frame.Schema.Actions;
            int verbs = layout.VerbSlots.Count;
            int v = 0;
            while (v < verbs && layout.VerbSlots[v] != verbSlot)
            {
                v++;
            }

            if (v == verbs)
            {
                return false;
            }

            IReadOnlyList<TargetSlotRange> ranges = layout.AttackTargetSlots;
            for (int r = 0; r < ranges.Count; r++)
            {
                TargetSlotRange range = ranges[r];
                if (range.Family == family && row < range.Rows)
                {
                    return frame.ActionMask[layout.AttackOffset + (range.FirstSlot + row) * verbs + v] != 0;
                }
            }

            return false;
        }

        internal static bool AllowsPrimary(ObservationFrame frame, string family, int row) =>
            Allows(frame, family, row, "primary") || Allows(frame, family, row, "aimed_shot")
                || Allows(frame, family, row, "snapshot") || Allows(frame, family, row, "suppress_fire");

        /// <summary>
        /// rwsim attack_legal: the env's target rules (a pawn that may act and is not stunned; a spawned
        /// target other than itself that is a standing threat, or a destroyable structure that is not
        /// friendly; a cell only for a verb that targets cells; for melee a thing inside the allowed
        /// area), a pawn capable of violence (Pawn.TryStartAttack), then the verb's: melee needs a thing
        /// the pawn can reach to touch (the travel flood touches it, else Reachability.CanReach); a ranged
        /// verb Verb.Available and Verb.CanHitTargetFrom the pawn's cell. A busy stance masks nothing.
        /// </summary>
        public static bool Legal(DecisionContext context, LocalTargetInfo target, VerbSlot slot, CeAimMode mode = CeAimMode.None)
        {
            if (!slot.Present || !TargetAllowed(context, target, slot.Melee))
            {
                return false;
            }

            Pawn pawn = context.Pawn;
            if (pawn.WorkTagIsDisabled(WorkTags.Violent) || (!target.HasThing && !slot.CanTargetLocations))
            {
                return false;
            }

            if (slot.Melee)
            {
                if (FloodTouches(context, target.Thing))
                {
                    return true;
                }

                TraverseParms parms = TraverseParms.For(pawn, Danger.Deadly, TraverseMode.ByPawn, canBashDoors: false);
                return context.Map.reachability.CanReach(pawn.Position, target, PathEndMode.Touch, parms);
            }

            if (mode == CeAimMode.None)
            {
                return slot.Verb.Available() && slot.Verb.CanHitTargetFrom(pawn.Position, target);
            }

            if (target.HasThing && !(target.Thing is Pawn) && target.Thing.def.Fillage == FillCategory.None
                && !CeDetector.Api.CanDamageZeroFill(slot.Verb))
            {
                return false;
            }

            return CeDetector.Api.CanHit(slot.Verb, mode, pawn.Position, target);
        }

        private static bool TargetAllowed(DecisionContext context, LocalTargetInfo target, bool melee)
        {
            Pawn pawn = context.Pawn;
            if (!context.CanAct || pawn.stances.stunner.Stunned)
            {
                return false;
            }

            IntVec3 center = default;
            float radius = 0f;
            bool hasArea = melee && BrainControl.TryGetAllowedArea(pawn, out center, out radius);

            return TargetAllowedBase(context, target, melee, hasArea, center, radius);
        }

        private static bool TargetAllowedBase(DecisionContext context, LocalTargetInfo target, bool melee,
            bool hasArea, IntVec3 areaCenter, float areaRadius)
        {
            if (!target.IsValid)
            {
                return false;
            }

            Pawn pawn = context.Pawn;
            Thing thing = target.Thing;
            if (thing != null)
            {
                if (!thing.Spawned || thing.Destroyed || thing == pawn)
                {
                    return false;
                }

                if (thing is Pawn victim)
                {
                    if (victim.Downed || victim.ThreatDisabled(pawn))
                    {
                        return false;
                    }
                }
                else if (!thing.def.destroyable || !thing.def.useHitPoints
                    || (!melee && CoverUtility.ThingCovered(thing, context.Map))
                    || (thing is Building building && PowerTargets.IsUntargetableInfrastructure(building))
                    || Targets.RelationOf(context, thing) == StructureRelation.Friendly)
                {
                    return false;
                }
            }
            else if (melee)
            {
                return false;
            }

            return !melee || !hasArea || target.Cell.InHorDistOf(areaCenter, areaRadius);
        }

        // rwsim flood_touches: a cell the travel flood reached touches the thing (one of its cells or a
        // cardinal neighbour of one).
        internal static bool FloodTouches(DecisionContext context, Thing thing)
        {
            CellRect rect = thing.OccupiedRect();
            for (int x = rect.minX; x <= rect.maxX; x++)
            {
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    var cell = new IntVec3(x, 0, z);
                    if (context.TravelTicks(cell) >= 0 || context.TravelTicks(cell + IntVec3.North) >= 0 || context.TravelTicks(cell + IntVec3.South) >= 0
                        || context.TravelTicks(cell + IntVec3.East) >= 0 || context.TravelTicks(cell + IntVec3.West) >= 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static int RowsOf(string family, DecisionContext context, Targets targets)
        {
            switch (family)
            {
                case "enemy": return context.Enemies.Count;
                case "structure": return targets.StructureRows;
                case "cell_target": return targets.Cells.Count;
                default: throw new NotSupportedException("no attack targets in family " + family);
            }
        }

        private static LocalTargetInfo TargetOf(string family, int row, DecisionContext context, Targets targets)
        {
            switch (family)
            {
                case "enemy": return context.Enemies[row];
                case "structure": return targets.Structures[row].Thing;
                default: return targets.Cells[row].Cell;
            }
        }
    }
}
