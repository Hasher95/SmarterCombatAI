using System.Collections.Generic;
using System.Threading.Tasks;
using SmarterCombatAI.Brain.Control;

namespace SmarterCombatAI.Brain.Replay
{
    /// <summary>The inputs belong to the tick they were observed, even when inference finishes later.</summary>
    internal sealed class ReplayObservation
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Tick { get; init; }
        public int Sequence { get; init; }
        public int PawnId { get; init; }
        public string Source => "brain";
        public string Kind => "observation";
        public string Phase => "decision";
        public string Timing => "after_pawns";
        public string ObservationChecksum { get; init; }
        public Dictionary<string, string> FamilyChecksums { get; init; }
        public string SparseFeaturesB64 { get; init; }
        public object[] RandomCandidates { get; init; }
        public object Action { get; private set; }
        public object Tier { get; init; }
        public object Intent { get; init; }
        public object Context { get; init; }

        internal Task Ready => ready.Task;

        internal void Complete(PolicyAction action)
        {
            Action = new
            {
                Kind = ActionKinds.Name(action.Kind),
                action.Argument,
                action.Target,
                action.Destination,
            };
            ready.SetResult();
        }

        // An inference failure must not block the writer or invent an action.
        internal void Cancel() => ready.TrySetResult();
    }
}
