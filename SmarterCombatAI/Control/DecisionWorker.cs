using System;
using System.Threading;
using SmarterCombatAI.Brain.Control;
using Verse;

namespace SmarterCombatAI.Control
{
    internal enum WorkerStatus
    {
        Idle,
        Running,
        Ready
    }

    /// <summary>
    /// The game thread owns each slot until it queues the work. Publishing Ready hands the
    /// results back. A slot cannot be reused until the game thread has released its inputs.
    /// </summary>
    internal abstract class DecisionWorker : IThreadPoolWorkItem
    {
        public volatile WorkerStatus Status;
        public BrainPawnState State { get; private set; }
        public Map Map { get; private set; }
        public TierSettings Tier { get; private set; }
        public int SubmittedTick { get; private set; }
        public Exception Error { get; private set; }
        private int generation;

        public void Initialize(BrainPawnState state, TierSettings tier, int tick, int generation)
        {
            State = state;
            Map = state.Pawn.MapHeld;
            Tier = tier;
            SubmittedTick = tick;
            this.generation = generation;
        }

        public void Queue()
        {
            State.PendingDecision = this;
            Status = WorkerStatus.Running;
            if (!ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false))
                throw new InvalidOperationException("Could not queue a combat decision.");
        }

        void IThreadPoolWorkItem.Execute()
        {
            try
            {
                Compute();
            }
            catch (Exception e)
            {
                Error = e;
            }
            finally
            {
                Status = WorkerStatus.Ready;
            }
        }

        public bool IsCurrent(int currentGeneration) =>
            generation == currentGeneration && State?.PendingDecision == this && State.Pawn.MapHeld == Map;

        public void Release()
        {
            // Opting out cancels the request. The pawn may already own a newer one.
            if (State?.PendingDecision == this)
                State.PendingDecision = null;

            ClearInputs();
            State = null;
            Map = null;
            Tier = null;
            Error = null;
            Status = WorkerStatus.Idle;
        }

        public void WaitAndRelease()
        {
            var spin = new SpinWait();
            while (Status == WorkerStatus.Running)
                spin.SpinOnce();

            if (Status == WorkerStatus.Ready)
                Release();
        }

        protected abstract void Compute();
        protected abstract void ClearInputs();
    }
}
