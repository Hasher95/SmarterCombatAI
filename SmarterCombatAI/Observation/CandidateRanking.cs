using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using SmarterCombatAI.Brain.Observation;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Scores the same candidate cells on a worker or on the game thread. A completed
    /// worker result only needs rescoring for inputs that changed while it was running.
    /// </summary>
    internal sealed class CandidateRanking
    {
        // GenAdj.AdjacentCells in map order, copied as offsets so workers need no game state.
        private static readonly int[] AdjDx = { 0, 1, 0, -1, 1, 1, -1, -1 };
        private static readonly int[] AdjDz = { 1, 0, -1, 0, -1, 1, 1, -1 };
        private const float RadToDeg = 180f / MathF.PI;

        private readonly RankedCells ranker = new();
        private readonly CandidateInputs inputs;
        private readonly ICandidateSight sight;
        private CandidatePool pool;
        private byte[] isDoor;
        private List<int> openableDoors;
        private float retreatHere;
        private float objectiveHere;
        private int objectiveHereSq;
        private bool singleObjective;
        private IntVec3 soleObjective;

        public CandidateRanking(CandidateInputs inputs, ICandidateSight sight)
        {
            this.inputs = inputs;
            this.sight = sight;
        }

        public void ScoreCells(CandidatePool cells, byte[] doors, List<int> openable, CandidateInputs previous = null)
        {
            pool = cells;
            isDoor = doors;
            openableDoors = openable;

            bool threatsChanged = previous == null || !inputs.SameThreats(previous);
            if (threatsChanged)
            {
                if (previous != null)
                    pool.RefreshVisibility(inputs, sight);
                bool threatened = inputs.ThreatCount > 0;
                RankIf(CandidateGenerator.Cover, threatened);
                RankIf(CandidateGenerator.FiringLine, threatened && inputs.HasRanged);
                RankIf(CandidateGenerator.Peek, threatened);
                RankIf(CandidateGenerator.Kite, threatened && inputs.HasRanged);
                if (threatened)
                    retreatHere = NearestThreat(inputs.StartPos);
                RankIf(CandidateGenerator.Retreat, threatened);
            }

            if (previous == null || inputs.MyRange != previous.MyRange || !inputs.Fights.SequenceEqual(previous.Fights))
                RankIf(CandidateGenerator.Support, inputs.Fights.Count > 0);
            if (previous == null || !inputs.SameCrossfire(previous))
                RankIf(CandidateGenerator.Crossfire, inputs.HasCrossfire);
            if (threatsChanged || !inputs.Guarded.SequenceEqual(previous.Guarded))
                RankIf(CandidateGenerator.Guard, inputs.Guarded.Count > 0);
            if (previous == null || !inputs.Objectives.SequenceEqual(previous.Objectives))
            {
                if (inputs.Objectives.Count > 0)
                    RunObjective();
                else
                    pool.Ranked[(int)CandidateGenerator.Objective].Clear();
            }

            pool = null;
            isDoor = null;
            openableDoors = null;
        }

        private void RankIf(CandidateGenerator generator, bool enabled)
        {
            if (enabled)
                Rank(generator, nearOnly: true);
            else
                pool.Ranked[(int)generator].Clear();
        }

        private void Rank(CandidateGenerator generator, bool nearOnly)
        {
            ranker.Clear();
            int count = nearOnly ? pool.Nearby.Count : pool.Cells.Count;
            for (int n = 0; n < count; n++)
            {
                int index = nearOnly ? pool.Nearby[n] : n;
                CandidateCell cell = pool.Cells[index];
                if (cell.Cell != inputs.StartPos && Score(generator, index, out float score))
                    ranker.Offer(score, cell.Travel, index);
            }

            ranker.CopyTo(pool.Ranked[(int)generator]);
        }

        private bool Score(CandidateGenerator generator, int i, out float score)
        {
            switch (generator)
            {
                case CandidateGenerator.Cover: return CoverScore(i, out score);
                case CandidateGenerator.FiringLine: return FiringLineScore(i, out score);
                case CandidateGenerator.Peek: return PeekScore(i, out score);
                case CandidateGenerator.Kite: return KiteScore(i, out score);
                case CandidateGenerator.Support: return SupportScore(i, out score);
                case CandidateGenerator.Crossfire: return CrossfireScore(i, out score);
                case CandidateGenerator.Retreat: return RetreatScore(i, out score);
                case CandidateGenerator.Guard: return GuardScore(i, out score);
                case CandidateGenerator.Objective: return ObjectiveScore(i, out score);
                default: throw new ArgumentOutOfRangeException(nameof(generator));
            }
        }

        private bool CoverScore(int i, out float score)
        {
            float total = 0f;
            for (int k = 0; k < inputs.ThreatCount; k++)
            {
                total += pool.Cover(i, k);
            }

            score = total / inputs.ThreatCount + (pool.Cells[i].SeenBy != 0 ? 0.5f : 0f);
            return true;
        }

        private bool FiringLineScore(int i, out float score)
        {
            score = 0f;
            bool any = false;
            IntVec3 cell = pool.Cells[i].Cell;
            byte seenBy = pool.Cells[i].SeenBy;
            for (int k = 0; k < inputs.ThreatCount; k++)
            {
                if ((seenBy & (1 << k)) == 0)
                {
                    continue;
                }

                CandidateThreat threat = inputs.Threats[k];
                float distance = Dist(cell, threat.Pos);
                if (distance > inputs.MyRange || distance < threat.MyMinRange)
                {
                    continue;
                }

                float block = threat.CanBenefitFromCover ? sight.CoverFrom(cell, threat.Pos) : 0f;
                float value = (1f - MathF.Abs(distance - inputs.IdealDistance) / MathF.Max(inputs.WeaponRange, 1f)) * (1f - block);
                if (!any || value > score)
                {
                    score = value;
                    any = true;
                }
            }

            return any;
        }

        private bool PeekScore(int i, out float score)
        {
            score = 0f;
            if (pool.Cells[i].SeenBy != 0)
            {
                return false;
            }

            float best = -1f;
            IntVec3 cell = pool.Cells[i].Cell;
            int w = pool.Width;
            int h = pool.Height;
            for (int a = 0; a < 8; a++)
            {
                int sx = cell.x + AdjDx[a];
                int sz = cell.z + AdjDz[a];
                if ((uint)sx >= (uint)w || (uint)sz >= (uint)h)
                {
                    continue;
                }

                int stepIdx = sz * w + sx;
                int sees = 0;
                bool throughDoor = false;
                if (isDoor[stepIdx] != 0)
                {
                    if (!openableDoors.Contains(stepIdx))
                    {
                        continue;
                    }

                    var step = new IntVec3(sx, 0, sz);
                    for (int k = 0; k < inputs.ThreatCount; k++)
                    {
                        if (sight.DirectLineOfSight(step, inputs.Threats[k].Pos))
                        {
                            sees++;
                        }
                    }

                    throughDoor = true;
                }
                else
                {
                    int stepPool = pool.Index[stepIdx];
                    if (stepPool >= 0 && pool.Cells[stepPool].Near)
                    {
                        sees = BitOperations.PopCount(pool.Cells[stepPool].SeenBy);
                    }
                }

                if (sees > 0)
                {
                    float val = sees + (throughDoor ? 0.5f : 0f);
                    if (val > best)
                    {
                        best = val;
                    }
                }
            }

            if (best < 0f)
            {
                return false;
            }

            score = best;
            return true;
        }

        private bool KiteScore(int i, out float score)
        {
            score = 0f;
            if ((pool.Cells[i].SeenBy & 1) == 0)
            {
                return false;
            }

            CandidateThreat threat = inputs.Threats[0];
            float distance = Dist(pool.Cells[i].Cell, threat.Pos);
            if (inputs.MyRange <= 0f || distance > inputs.MyRange || distance < threat.MyMinRange)
            {
                return false;
            }

            score = (distance > threat.Range ? 1f : 0f) + distance / inputs.MyRange;
            return true;
        }

        private bool SupportScore(int i, out float score)
        {
            score = 0f;
            IntVec3 cell = pool.Cells[i].Cell;
            for (int f = 0; f < inputs.Fights.Count; f++)
            {
                MeleeFight fight = inputs.Fights[f];
                int adx = fight.AllyPos.x - cell.x;
                int adz = fight.AllyPos.z - cell.z;
                // VerbUtility.InterceptChanceFactorFromDistance(cell.ToVector3Shifted(), allyPos) == 0f iff distSq <= 25.
                if (adx * adx + adz * adz > 25)
                {
                    continue;
                }

                if (DistSq(cell, fight.EnemyPos) <= DistSq(fight.AllyPos, fight.EnemyPos))
                {
                    continue;
                }

                if (Dist(cell, fight.EnemyPos) > inputs.MyRange || !sight.SeesFrom(fight.EnemyPos, cell))
                {
                    continue;
                }

                score = 1f;
                return true;
            }

            return false;
        }

        private bool CrossfireScore(int i, out float score)
        {
            score = 0f;
            IntVec3 cell = pool.Cells[i].Cell;
            float distance = Dist(cell, inputs.CrossfireTargetPos);
            if (distance > inputs.CrossfireReach || distance < inputs.CrossfireMinReach || !sight.SeesFrom(inputs.CrossfireTargetPos, cell))
            {
                return false;
            }

            score = CrossfireAngle(cell);
            return true;
        }

        public float CrossfireAngle(IntVec3 cell)
        {
            IntVec3 target = inputs.CrossfireTargetPos;
            float angle = FlatAngle(cell.x - target.x, cell.z - target.z);
            float smallest = 180f;
            foreach (IntVec3 reference in inputs.CrossfireRefs)
            {
                float delta = MathF.Abs(angle - FlatAngle(reference.x - target.x, reference.z - target.z));
                smallest = MathF.Min(smallest, MathF.Min(delta, 360f - delta));
            }

            return smallest;
        }

        private float NearestThreat(IntVec3 cell)
        {
            float nearest = 1e9f;
            for (int k = 0; k < inputs.ThreatCount; k++)
            {
                float d = Dist(cell, inputs.Threats[k].Pos);
                if (d < nearest)
                {
                    nearest = d;
                }
            }

            return nearest;
        }

        private bool RetreatScore(int i, out float score)
        {
            score = 0f;
            CandidateCell cell = pool.Cells[i];
            float away = NearestThreat(cell.Cell);
            if (away <= retreatHere)
            {
                return false;
            }

            score = away + (cell.SeenBy == 0 ? 4f : 0f) - cell.Travel * 0.002f;
            return true;
        }

        private bool GuardScore(int i, out float score)
        {
            score = 0f;
            CandidateCell cell = pool.Cells[i];
            for (int g = 0; g < inputs.Guarded.Count; g++)
            {
                if (DistSq(cell.Cell, inputs.Guarded[g]) > 4)
                {
                    continue;
                }

                float toward = inputs.ThreatCount > 0 ? -Dist(cell.Cell, inputs.Threats[0].Pos) : 0f;
                score = toward - cell.Travel * 0.001f;
                return true;
            }

            return false;
        }

        private void RunObjective()
        {
            singleObjective = inputs.Objectives.Count == 1;
            if (singleObjective)
            {
                soleObjective = inputs.Objectives[0];
                objectiveHereSq = DistSq(inputs.StartPos, soleObjective);
                objectiveHere = MathF.Sqrt(objectiveHereSq);
            }
            else
            {
                objectiveHere = ObjectiveDistanceOf(inputs.StartPos);
            }

            Rank(CandidateGenerator.Objective, nearOnly: false);
            List<int> list = pool.Ranked[(int)CandidateGenerator.Objective];
            if (list.Count == 0)
            {
                return;
            }

            IntVec3 best = pool.Cells[list[0]].Cell;
            var middle = new IntVec3((inputs.StartPos.x + best.x) / 2, 0, (inputs.StartPos.z + best.z) / 2);
            int half = -1;
            int halfDistance = 0;
            IntVec3 mePos = inputs.StartPos;
            for (int i = 0; i < pool.Cells.Count; i++)
            {
                IntVec3 cell = pool.Cells[i].Cell;
                if (cell == mePos || cell == best)
                {
                    continue;
                }

                if (singleObjective)
                {
                    if (DistSq(cell, soleObjective) >= objectiveHereSq)
                    {
                        continue;
                    }
                }
                else if (ObjectiveDistanceOf(cell) >= objectiveHere)
                {
                    continue;
                }

                int distance = DistSq(cell, middle);
                if (half < 0 || distance < halfDistance)
                {
                    half = i;
                    halfDistance = distance;
                }
            }

            if (half >= 0)
            {
                list.Remove(half);
                list.Insert(1, half);
            }
        }

        private float ObjectiveDistanceOf(IntVec3 cell)
        {
            float nearest = 1e9f;
            for (int i = 0; i < inputs.Objectives.Count; i++)
            {
                float d = Dist(cell, inputs.Objectives[i]);
                if (d < nearest)
                {
                    nearest = d;
                }
            }

            return nearest;
        }

        private bool ObjectiveScore(int i, out float score)
        {
            IntVec3 cell = pool.Cells[i].Cell;
            if (singleObjective)
            {
                int distSq = DistSq(cell, soleObjective);
                if (distSq >= objectiveHereSq)
                {
                    score = 0f;
                    return false;
                }

                score = -distSq;
                return true;
            }

            float distance = ObjectiveDistanceOf(cell);
            score = -distance;
            return distance < objectiveHere;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int DistSq(IntVec3 a, IntVec3 b)
        {
            int dx = a.x - b.x;
            int dz = a.z - b.z;
            return dx * dx + dz * dz;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Dist(IntVec3 a, IntVec3 b) => MathF.Sqrt(DistSq(a, b));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float FlatAngle(int dx, int dz)
        {
            if (dx == 0 && dz == 0)
            {
                return 0f;
            }

            float angle = MathF.Atan2(dx, dz) * RadToDeg;
            return angle < 0f ? angle + 360f : angle;
        }
    }
}
