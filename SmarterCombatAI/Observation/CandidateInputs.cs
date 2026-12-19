using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    internal readonly record struct CandidateThreat(IntVec3 Pos, float Range, float MyMinRange, bool CanBenefitFromCover);

    internal readonly record struct MeleeFight(IntVec3 AllyPos, IntVec3 EnemyPos);

    /// <summary>Only the game thread reads pawns and verbs. Ranking uses the values captured here.</summary>
    internal sealed class CandidateInputs
    {
        public int MyId;
        public IntVec3 StartPos;
        public bool HasArea;
        public IntVec3 AreaCenter;
        public float AreaRadius;
        public bool HasRanged;
        public float MyRange;
        public float IdealDistance;
        public float WeaponRange;
        public readonly CandidateThreat[] Threats = new CandidateThreat[CandidateGenerators.Threats];
        public int ThreatCount;
        public readonly List<MeleeFight> Fights = new(8);
        public bool HasCrossfire;
        public IntVec3 CrossfireTargetPos;
        public float CrossfireReach;
        public float CrossfireMinReach;
        public readonly List<IntVec3> CrossfireRefs = new(16);
        public readonly List<IntVec3> Guarded = new(8);
        public readonly List<IntVec3> Objectives = new(2);

        public void Capture(DecisionContext context, ObservationBuilder builder, WeaponSummary weapon)
        {
            Pawn pawn = context.Pawn;
            MyId = pawn.thingIDNumber;
            StartPos = pawn.Position;
            HasArea = BrainControl.TryGetAllowedArea(pawn, out AreaCenter, out AreaRadius);
            Verb ranged = context.Primary.Present ? context.Primary.Verb : null;
            HasRanged = ranged != null;
            bool ce = builder.UsesCombatExtended;
            MyRange = HasRanged ? RangeOf(ranged, ce) : 0f;
            WeaponRange = weapon.Range;
            IdealDistance = HasRanged ? BestDistance(weapon) : 0f;
            ThreatCount = 0;
            Pawn nearest = null;
            foreach (Pawn enemy in context.Enemies)
            {
                if (enemy.Downed)
                    continue;

                nearest ??= enemy;
                Verb verb = RangedVerb(enemy);
                float reach = verb == null ? ShootTuning.MeleeRange : RangeOf(verb, ce);
                float minRange = HasRanged ? ranged.verbProps.EffectiveMinRange(enemy, pawn) : 0f;
                Threats[ThreatCount++] = new CandidateThreat(enemy.Position, reach, minRange, enemy.def.CanBenefitFromCover);
                if (ThreatCount == Threats.Length)
                    break;
            }

            Fights.Clear();
            Guarded.Clear();
            if (!context.CanAct)
            {
                HasCrossfire = false;
                return;
            }

            foreach (Pawn ally in context.Teammates)
            {
                if (ally.Downed)
                {
                    Guarded.Add(ally.Position);
                    continue;
                }

                if (!HasRanged || (PawnReader.MainAttackShoots(ally) && ally.CurJobDef != JobDefOf.AttackMelee))
                    continue;

                Pawn opponent = MeleeOpponent(ally, context.Enemies);
                if (opponent != null && !opponent.Downed)
                    Fights.Add(new MeleeFight(ally.Position, opponent.Position));
            }

            CollectCrossfire(context, ranged, nearest, builder.TeammateAims);
            Objectives.Clear();
            Objectives.AddRange(context.Objectives);
        }

        public static Verb RangedVerb(Pawn pawn)
        {
            Verb verb = pawn.equipment?.PrimaryEq?.PrimaryVerb;
            return verb != null && !verb.verbProps.IsMeleeAttack && verb.verbProps.LaunchesProjectile ? verb : null;
        }

        private static float RangeOf(Verb verb, bool ce) => ce ? CeDetector.Api.EffectiveRange(verb) : verb.EffectiveRange;

        private static float BestDistance(WeaponSummary weapon)
        {
            // The model's accuracy samples are at touch, short, medium and long range.
            float best = -1f;
            float distance = 3f;
            float range = weapon.Range;
            void Consider(float band, float accuracy)
            {
                if (band <= range + 3f && accuracy > best)
                {
                    best = accuracy;
                    distance = Math.Min(band, range);
                }
            }

            Consider(3f, weapon.AccuracyTouch);
            Consider(12f, weapon.AccuracyShort);
            Consider(25f, weapon.AccuracyMedium);
            Consider(40f, weapon.AccuracyLong);
            return distance;
        }

        private static Pawn MeleeOpponent(Pawn ally, List<Pawn> enemies)
        {
            if (PawnReader.AimTarget(ally) is Pawn aimed && enemies.Contains(aimed))
                return aimed;

            foreach (Pawn enemy in enemies)
            {
                if (!enemy.Downed && enemy.Position.AdjacentTo8WayOrInside(ally.Position))
                    return enemy;
            }

            return null;
        }

        private void CollectCrossfire(DecisionContext context, Verb ranged, Pawn nearest, Thing[] aims)
        {
            CrossfireRefs.Clear();
            int count = Math.Min(context.Teammates.Count, aims.Length);
            Pawn target = null;
            int best = 0;
            foreach (Pawn enemy in context.Enemies)
            {
                if (enemy.Downed)
                    continue;

                int aimed = 0;
                for (int i = 0; i < count; i++)
                {
                    if (aims[i] == enemy)
                        aimed++;
                }

                if (aimed > best)
                {
                    best = aimed;
                    target = enemy;
                }
            }

            if (target != null)
            {
                for (int i = 0; i < count; i++)
                {
                    if (aims[i] == target)
                        CrossfireRefs.Add(context.Teammates[i].Position);
                }
            }
            else if (nearest != null)
            {
                target = nearest;
                CrossfireRefs.Add(StartPos);
            }

            HasCrossfire = target != null;
            if (!HasCrossfire)
                return;

            CrossfireTargetPos = target.Position;
            CrossfireReach = HasRanged ? MyRange : CandidateGenerators.Radius;
            CrossfireMinReach = HasRanged ? ranged.verbProps.EffectiveMinRange(target, context.Pawn) : 0f;
        }

        public bool SameArea(CandidateInputs previous) =>
            HasArea == previous.HasArea && (!HasArea || (AreaCenter == previous.AreaCenter && AreaRadius == previous.AreaRadius));

        public bool SameThreats(CandidateInputs previous) =>
            HasRanged == previous.HasRanged && WeaponRange == previous.WeaponRange &&
            MyRange == previous.MyRange && IdealDistance == previous.IdealDistance &&
            Threats.AsSpan(0, ThreatCount).SequenceEqual(previous.Threats.AsSpan(0, previous.ThreatCount));

        public bool SameCrossfire(CandidateInputs previous) =>
            HasCrossfire == previous.HasCrossfire && (!HasCrossfire ||
            (CrossfireTargetPos == previous.CrossfireTargetPos && CrossfireReach == previous.CrossfireReach &&
             CrossfireMinReach == previous.CrossfireMinReach && CrossfireRefs.SequenceEqual(previous.CrossfireRefs)));
    }
}
