using System.Collections.Generic;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>One pawn's travel and candidate calculations, with reusable buffers.</summary>
    internal sealed class PrepWorkerSlot : DecisionWorker
    {
        private readonly TravelInputs travelInputs = new();
        private readonly SightCache sight = new();
        private readonly CandidateRanking ranking;
        private MapTickSnapshot snapshot;

        public readonly TravelCosts Travel = new(PathGrid.ImpassableCost);
        public readonly CandidateInputs Inputs = new();
        public readonly CandidatePool Candidates = new();
        public List<int> OpenableDoors => travelInputs.OpenableDoors;
        public bool Requeued;
        public IntVec3 StartPos => Inputs.StartPos;
        public bool CanAct { get; private set; }

        public PrepWorkerSlot()
        {
            ranking = new CandidateRanking(Inputs, sight);
        }

        public void PackOnMainThread(DecisionContext context, ObservationBuilder builder)
        {
            Pawn pawn = State.Pawn;
            context.BuildWithoutTravel(pawn, builder.PawnCache);
            CanAct = context.CanAct;
            if (!CanAct)
                return;

            snapshot = MapGeometryMirror.For(Map).AcquireSnapshot(SubmittedTick);
            travelInputs.CaptureForWorker(pawn, snapshot);
            builder.ComputeTeammateAims(context);
            Inputs.Capture(context, builder, builder.PawnCache.GetWeaponSummary(pawn, builder.UsesCombatExtended));
        }

        public bool CanUseTravel(Pawn pawn) =>
            CanAct && Travel.HasReached && Map == pawn.MapHeld && StartPos == pawn.Position
            && snapshot.Matches(MapGeometryMirror.For(Map));

        protected override void Compute()
        {
            if (!CanAct)
                return;

            travelInputs.BuildFromSnapshot(snapshot, Travel);
            sight.SyncSnapshot(snapshot.Geometry);
            Candidates.BuildFromSnapshot(snapshot, Travel, Inputs, sight);
            ranking.ScoreCells(Candidates, snapshot.Geometry.IsDoor, travelInputs.OpenableDoors);
        }

        protected override void ClearInputs()
        {
            snapshot?.Release();
            snapshot = null;
            Requeued = false;
        }
    }
}
