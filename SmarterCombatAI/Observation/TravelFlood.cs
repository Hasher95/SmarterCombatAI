using System;
using System.Collections.Generic;
using SmarterCombatAI.Brain.Observation;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Travel times available to a decision. The observation builder can borrow the completed
    /// worker result until it finishes writing the frame, or compute the same grid directly.
    /// </summary>
    public sealed class TravelFlood : IDisposable
    {
        public const int MaxCost = TravelCosts.MaxCost;
        private readonly TravelInputs inputs = new();
        private TravelCosts live;
        private TravelCosts current;
        private List<int> preparedDoors;

        public IntVec3 Start { get; private set; } = IntVec3.Invalid;
        public int TouchedCount => current?.TouchedCount ?? 0;
        public int TouchedAt(int index) => current.TouchedAt(index);
        internal TravelCosts Current => current;
        internal List<int> OpenableDoors => preparedDoors ?? inputs.OpenableDoors;

        internal void AdoptPrepared(PrepWorkerSlot prep)
        {
            preparedDoors = prep.OpenableDoors;
            current = prep.Travel;
            Start = prep.StartPos;
        }

        internal void ClearPrepared()
        {
            if (preparedDoors != null)
            {
                current = null;
                preparedDoors = null;
                Start = IntVec3.Invalid;
            }
        }

        /// <summary>Returns -1 for cells beyond the map or outside the flood.</summary>
        public int Cost(IntVec3 cell)
        {
            if (current == null || (uint)cell.x >= current.Width || (uint)cell.z >= current.Height)
                return -1;

            return current.Costs[cell.z * current.Width + cell.x];
        }

        public int CostAt(int index) => current == null ? -1 : current.Costs[index];

        public void Clear(Map onMap)
        {
            if (onMap == null)
                live = null;
            current = null;
            preparedDoors = null;
            Start = IntVec3.Invalid;
        }

        public void Build(Pawn pawn)
        {
            if (!pawn.Spawned)
            {
                Clear(null);
                return;
            }

            live ??= new TravelCosts(PathGrid.ImpassableCost);
            inputs.BuildLive(pawn, live);
            current = live;
            preparedDoors = null;
            Start = pawn.Position;
        }

        public void Dispose() => Clear(null);
    }
}
