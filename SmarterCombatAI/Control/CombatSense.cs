using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace SmarterCombatAI.Control
{
    /// <summary>Reads what the in-combat rule and the debug rule need from the live game.</summary>
    public static class CombatSense
    {
        internal static CombatSignals PersonalSignals(Pawn pawn, bool seatGate, int tick, int engagementMemoryTicks)
        {
            int sinceAttack = tick - pawn.mindState.lastAttackTargetTick;
            // RimWorld remembers hunting shots even after the hunt ends or the prey dies.
            bool peacefulPrey = sinceAttack <= engagementMemoryTicks && pawn.IsColonist
                && pawn.mindState.lastAttackedTarget.Pawn is Pawn target
                && target.AnimalOrWildMan() && !target.HostileTo(pawn);

            return new CombatSignals
            {
                SeatGate = seatGate,
                RequiresActiveThreat = pawn.IsColonist && !BrainControl.IsControlled(pawn),
                NearestThreatDistance = float.PositiveInfinity,
                TicksSinceHarmed = tick - pawn.mindState.lastHarmTick,
                TicksSinceAttacked = sinceAttack,
                AttackedPeacefulPrey = peacefulPrey,
            };
        }

        /// <summary>
        /// The in-combat rule's signals for the pawn: the nearest hostile active threat that is not
        /// downed (GenHostility.IsActiveThreatTo over the map's AttackTargetsCache, which skips
        /// fogged and threat-disabled targets), whether any such threat targets the pawn, and the
        /// ticks since violence harmed it or it attacked.
        /// </summary>
        public static CombatSignals Gather(Pawn pawn, bool seatGate, int tick,
            int engagementMemoryTicks = InCombatRule.DefaultEngagementMemoryTicks)
        {
            CombatSignals signals = PersonalSignals(pawn, seatGate, tick, engagementMemoryTicks);
            Faction faction = pawn.Faction;
            Map map = pawn.Map;
            if (faction == null || map == null)
            {
                return signals;
            }

            float nearestSquared = float.PositiveInfinity;
            foreach (IAttackTarget target in map.attackTargetsCache.TargetsHostileToFaction(faction))
            {
                Thing thing = ActiveThreat(target, faction, tick, engagementMemoryTicks);
                if (thing == null)
                {
                    continue;
                }

                float squared = (thing.Position - pawn.Position).LengthHorizontalSquared;
                if (squared < nearestSquared)
                {
                    nearestSquared = squared;
                }

                if (!signals.TargetedByThreat && Targets(thing, pawn))
                {
                    signals.TargetedByThreat = true;
                }
            }

            signals.NearestThreatDistance = (float)System.Math.Sqrt(nearestSquared);
            return signals;
        }

        /// <summary>
        /// Fast O(1)-early-exit check: whether any hostile, standing, active combat threat exists on
        /// <paramref name="map"/> for <paramref name="faction"/> (matches the NearestThreatDistance &lt; inf
        /// condition of <see cref="Gather"/> without scanning every hostile for every pawn).
        /// </summary>
        public static bool HasActiveThreat(Map map, Faction faction, int tick,
            int engagementMemoryTicks = InCombatRule.DefaultEngagementMemoryTicks)
        {
            if (faction == null || map == null)
            {
                return false;
            }

            foreach (IAttackTarget target in map.attackTargetsCache.TargetsHostileToFaction(faction))
            {
                if (ActiveThreat(target, faction, tick, engagementMemoryTicks) != null)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Collects every hostile, standing, active combat threat on <paramref name="map"/> for
        /// <paramref name="faction"/> into <paramref name="dest"/> using the exact filter of
        /// <see cref="HasActiveThreat"/>.
        /// </summary>
        public static void CollectActiveThreats(Map map, Faction faction, int tick, int engagementMemoryTicks, List<Thing> dest)
        {
            dest.Clear();
            if (faction == null || map == null)
            {
                return;
            }

            foreach (IAttackTarget target in map.attackTargetsCache.TargetsHostileToFaction(faction))
            {
                Thing threat = ActiveThreat(target, faction, tick, engagementMemoryTicks);
                if (threat != null)
                {
                    dest.Add(threat);
                }
            }
        }

        internal static Thing ActiveThreat(IAttackTarget target, Faction faction, int tick, int engagementMemoryTicks)
        {
            Thing thing = target.Thing;
            if (thing == null || !thing.Spawned || !GenHostility.IsActiveThreatTo(target, faction))
            {
                return null;
            }

            if (thing is Pawn pawn && (pawn.Downed || IsPeacefulColonyNonCombatant(pawn, tick, engagementMemoryTicks)))
            {
                return null;
            }

            return thing;
        }

        /// <summary>The nearest hostile pawn that is an active threat and not downed, or null.</summary>
        public static Pawn NearestStandingEnemy(Pawn pawn)
        {
            Faction faction = pawn.Faction;
            Map map = pawn.Map;
            if (faction == null || map == null)
            {
                return null;
            }

            Pawn nearest = null;
            float nearestSquared = float.PositiveInfinity;
            foreach (IAttackTarget target in map.attackTargetsCache.TargetsHostileToFaction(faction))
            {
                if (!(target.Thing is Pawn other) || !other.Spawned || other.Downed || !GenHostility.IsActiveThreatTo(target, faction))
                {
                    continue;
                }

                float squared = (other.Position - pawn.Position).LengthHorizontalSquared;
                if (squared < nearestSquared)
                {
                    nearestSquared = squared;
                    nearest = other;
                }
            }

            return nearest;
        }

        /// <summary>Whether the attacker aims at, attacks or has chosen to fight the victim.</summary>
        public static bool Targets(Thing attacker, Pawn victim)
        {
            if (attacker is Pawn pawn)
            {
                if (pawn.mindState?.enemyTarget == victim)
                {
                    return true;
                }

                if (pawn.stances?.curStance is Stance_Busy busy && busy.focusTarg.Thing == victim)
                {
                    return true;
                }

                Job job = pawn.CurJob;
                return job != null && job.targetA.Thing == victim
                                   && (job.def == JobDefOf.AttackStatic || job.def == JobDefOf.AttackMelee || job.def == JobDefOf.UseVerbOnThing);
            }

            return attacker is Building_Turret turret && turret.CurrentTarget.Thing == victim;
        }

        /// <summary>Whether the attacker aims at, attacks or has chosen to fight any pawn in <paramref name="lord"/>.</summary>
        public static bool TargetsAnyInLord(Thing attacker, Lord lord)
        {
            if (attacker == null || lord == null)
            {
                return false;
            }

            if (attacker is Pawn pawn)
            {
                if (pawn.mindState?.enemyTarget is Pawn enemyTarget && enemyTarget.GetLord() == lord)
                {
                    return true;
                }

                if (pawn.stances?.curStance is Stance_Busy busy && busy.focusTarg.Thing is Pawn stanceTarget && stanceTarget.GetLord() == lord)
                {
                    return true;
                }

                Job job = pawn.CurJob;
                return job != null && job.targetA.Thing is Pawn jobTarget
                                   && (job.def == JobDefOf.AttackStatic || job.def == JobDefOf.AttackMelee || job.def == JobDefOf.UseVerbOnThing)
                                   && jobTarget.GetLord() == lord;
            }

            return attacker is Building_Turret turret && turret.CurrentTarget.Thing is Pawn turretTarget && turretTarget.GetLord() == lord;
        }

        /// <summary>
        /// Whether a pawn is an active hostile combatant to <paramref name="faction"/>: spawned,
        /// standing, an active threat under RimWorld's hostility rules (skipping fogged, dormant,
        /// fleeing, and penned livestock roamers), and not an unengaged peaceful colony pet or
        /// non-combat worker mechanoid.
        /// </summary>
        public static bool IsActiveHostileCombatant(Pawn other, Faction faction, int tick, int engagementMemoryTicks)
        {
            if (other == null || faction == null || !other.Spawned || other.Dead || other.Downed)
            {
                return false;
            }

            if (!GenHostility.IsActiveThreatTo(other, faction))
            {
                return false;
            }

            return !IsPeacefulColonyNonCombatant(other, tick, engagementMemoryTicks);
        }

        /// <summary>
        /// True for player-faction domestic animals and uncovered non-combat worker mechanoids
        /// (such as Lifters or Agrihands) while they are not actively fighting or released.
        /// </summary>
        public static bool IsPeacefulColonyNonCombatant(Pawn pawn, int tick, int engagementMemoryTicks)
        {
            if (pawn == null || pawn.Faction == null || !pawn.Faction.IsPlayer)
            {
                return false;
            }

            bool isNonCombatMech = pawn.RaceProps.IsMechanoid && !Coverage.TrackedRace(pawn.def);
            if (!pawn.RaceProps.Animal && !isNonCombatMech)
            {
                return false;
            }

            if (pawn.InAggroMentalState || pawn.IsFighting())
            {
                return false;
            }

            if (pawn.RaceProps.Animal && pawn.playerSettings?.Master != null
                && pawn.playerSettings.Master.Drafted && pawn.playerSettings.animalsReleased)
            {
                return false;
            }

            return !Engaged(pawn, tick, engagementMemoryTicks);
        }

        /// <summary>
        /// Whether a pawn fights now: drafted, holding an enemy target, running an attack job, or it
        /// attacked within the engagement memory. A grazing or fleeing animal does not.
        /// </summary>
        public static bool Engaged(Pawn pawn, int tick, int engagementMemoryTicks)
        {
            if (pawn.Dead || pawn.Downed)
            {
                return false;
            }

            if (pawn.Drafted || pawn.mindState != null
                && (pawn.mindState.enemyTarget != null || tick - pawn.mindState.lastAttackTargetTick <= engagementMemoryTicks))
            {
                return true;
            }

            Job job = pawn.CurJob;
            return job != null && (job.def == JobDefOf.AttackMelee || job.def == JobDefOf.AttackStatic || job.def == JobDefOf.UseVerbOnThing);
        }

        /// <summary>Every hediff's identity, which changes when one comes or goes (the simulator's effect_signature).</summary>
        public static int EffectSignature(Pawn pawn)
        {
            List<Hediff> hediffs = pawn.health?.hediffSet?.hediffs;
            if (hediffs == null)
            {
                return 0;
            }

            unchecked
            {
                int sum = hediffs.Count * 1000003;
                for (int i = 0; i < hediffs.Count; i++)
                {
                    sum += hediffs[i].loadID;
                }

                return sum;
            }
        }
    }

    /// <summary>
    /// The pawn's verbs in the Attack's verb slots (rwsim env/context.hpp VerbSlot): "primary" is
    /// the primary weapon's primary verb (VerbTracker.PrimaryVerb) when it is not a melee verb;
    /// "melee" stands for the pawn's melee attack, its first melee verb (its own race tools first,
    /// then each equipment's), whose AttackMelee job lets Pawn_MeleeVerbs choose each blow.
    /// </summary>
    public static class BrainVerbs
    {
        public const string PrimarySlot = "primary";
        public const string MeleeSlot = "melee";

        public static Verb Primary(Pawn pawn)
        {
            Verb verb = pawn.equipment?.PrimaryEq?.PrimaryVerb;
            return verb != null && !verb.verbProps.IsMeleeAttack ? verb : null;
        }

        public static Verb Melee(Pawn pawn)
        {
            if (!pawn.kindDef.canMeleeAttack)
            {
                return null;
            }

            Verb own = FirstMelee(pawn.verbTracker?.AllVerbs);
            if (own != null)
            {
                return own;
            }

            if (pawn.equipment == null)
            {
                return null;
            }

            foreach (ThingWithComps equipment in pawn.equipment.AllEquipmentListForReading)
            {
                Verb held = FirstMelee(equipment.GetComp<CompEquippable>()?.AllVerbs);
                if (held != null)
                {
                    return held;
                }
            }

            return null;
        }

        /// <summary>The verb of a slot name, as the schema names the slots; null for an empty or unknown slot.</summary>
        public static Verb OfSlot(Pawn pawn, string slotName)
        {
            switch (slotName)
            {
                case PrimarySlot: return Primary(pawn);
                case MeleeSlot: return Melee(pawn);
                default: return null;
            }
        }

        private static Verb FirstMelee(List<Verb> verbs)
        {
            if (verbs == null)
            {
                return null;
            }

            for (int i = 0; i < verbs.Count; i++)
            {
                if (verbs[i].verbProps.IsMeleeAttack)
                {
                    return verbs[i];
                }
            }

            return null;
        }
    }
}
