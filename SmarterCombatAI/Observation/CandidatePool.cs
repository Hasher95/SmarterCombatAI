using System;
using System.Collections.Generic;
using SmarterCombatAI.Brain.Observation;
using Unity.Collections.LowLevel.Unsafe;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    internal interface ICandidateSight
    {
        bool DirectLineOfSight(IntVec3 from, IntVec3 to);
        bool SeesFrom(IntVec3 source, IntVec3 target);
        float CoverFrom(IntVec3 source, IntVec3 target);
    }

    internal struct CandidateCell
    {
        public IntVec3 Cell;
        public int Travel;
        public bool Near;
        public byte SeenBy;
    }

    /// <summary>
    /// Reachable, unoccupied cells in map order. Stable ordering matters when scores tie.
    /// Only nearby cells need the full visibility and cover calculation.
    /// </summary>
    internal sealed class CandidatePool
    {
        public readonly List<CandidateCell> Cells = new(4096);
        public readonly List<int> Nearby = new(1024);
        public readonly List<int>[] Ranked = new List<int>[CandidateGenerators.Count];
        public int[] Index { get; private set; } = Array.Empty<int>();
        public int Width { get; private set; }
        public int Height { get; private set; }
        private float[] cover = new float[CandidateGenerators.Threats * 256];

        public CandidatePool()
        {
            for (int i = 0; i < Ranked.Length; i++)
                Ranked[i] = new List<int>(CandidateGenerators.RankedPerGenerator);
        }

        public int IndexOf(IntVec3 cell) => (uint)cell.x < Width && (uint)cell.z < Height
            ? Index[cell.z * Width + cell.x] : -1;

        public float Cover(int cell, int threat) => cover[cell * CandidateGenerators.Threats + threat];

        public unsafe void BuildLive(Map map, TravelCosts travel, CandidateInputs inputs, SightCache sight)
        {
            MapGeometryMirror mirror = sight.Mirror;
            var normal = map.pathing.Normal.pathGrid.Grid_Unsafe;
            var fence = map.pathing.FenceBlocked.pathGrid.Grid_Unsafe;
            Collect(travel, inputs, sight, mirror.NonStandableStatic, mirror.StandingPawnCount, mirror.StandingPawnId,
                new ReadOnlySpan<int>(NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(normal), normal.Length),
                new ReadOnlySpan<int>(NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(fence), fence.Length));
        }

        public void BuildFromSnapshot(MapTickSnapshot snapshot, TravelCosts travel, CandidateInputs inputs, WorkerSightCache sight)
        {
            Collect(travel, inputs, sight, snapshot.Geometry.NonStandableStatic, snapshot.StandingPawnCount,
                snapshot.StandingPawnId, snapshot.NormalPathGrid, snapshot.FencePathGrid);
        }

        private void Collect(TravelCosts travel, CandidateInputs inputs, ICandidateSight sight,
            byte[] nonStandable, byte[] occupancy, int[] occupant, ReadOnlySpan<int> normal, ReadOnlySpan<int> fence)
        {
            if (Index.Length != travel.Costs.Length)
            {
                Index = new int[travel.Costs.Length];
                Array.Fill(Index, -1);
            }
            else
            {
                foreach (CandidateCell previous in Cells)
                    Index[previous.Cell.z * Width + previous.Cell.x] = -1;
            }

            Width = travel.Width;
            Height = travel.Height;
            Cells.Clear();
            Nearby.Clear();
            foreach (var list in Ranked)
                list.Clear();

            float radiusSq = CandidateGenerators.Radius * CandidateGenerators.Radius;
            float areaSq = inputs.AreaRadius * inputs.AreaRadius;
            for (int z = travel.ReachedMinZ; z <= travel.ReachedMaxZ; z++)
            {
                int row = z * Width;
                for (int x = travel.ReachedMinX; x <= travel.ReachedMaxX; x++)
                {
                    int cell = row + x;
                    int cost = travel.Costs[cell];
                    if (cost < 0 || normal[cell] >= PathGrid.ImpassableCost ||
                        fence[cell] >= PathGrid.ImpassableCost || nonStandable[cell] != 0)
                        continue;

                    if (occupancy[cell] > 1 || (occupancy[cell] == 1 && occupant[cell] != inputs.MyId))
                        continue;

                    var position = new IntVec3(x, 0, z);
                    if (inputs.HasArea && position.DistanceToSquared(inputs.AreaCenter) > areaSq)
                        continue;

                    int index = Cells.Count;
                    Index[cell] = index;
                    var candidate = new CandidateCell { Cell = position, Travel = cost };
                    if (position.DistanceToSquared(inputs.StartPos) <= radiusSq)
                    {
                        candidate.Near = true;
                        candidate.SeenBy = ViewOf(position, index, inputs, sight);
                        Nearby.Add(index);
                    }

                    Cells.Add(candidate);
                }
            }
        }

        public void RefreshVisibility(CandidateInputs inputs, ICandidateSight sight)
        {
            foreach (int index in Nearby)
            {
                CandidateCell cell = Cells[index];
                cell.SeenBy = ViewOf(cell.Cell, index, inputs, sight);
                Cells[index] = cell;
            }
        }

        private byte ViewOf(IntVec3 cell, int index, CandidateInputs inputs, ICandidateSight sight)
        {
            int first = index * CandidateGenerators.Threats;
            if (first + CandidateGenerators.Threats > cover.Length)
                Array.Resize(ref cover, Math.Max(cover.Length * 2, first + CandidateGenerators.Threats));

            byte visible = 0;
            for (int k = 0; k < inputs.ThreatCount; k++)
            {
                IntVec3 source = inputs.Threats[k].Pos;
                if (sight.SeesFrom(source, cell))
                {
                    visible |= (byte)(1 << k);
                    cover[first + k] = sight.CoverFrom(source, cell);
                }
                else
                {
                    cover[first + k] = 1f;
                }
            }

            return visible;
        }
    }
}
