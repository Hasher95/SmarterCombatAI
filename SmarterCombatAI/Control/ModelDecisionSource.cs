using System;
using RimWorld;
using SmarterCombatAI.Replay;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Brain.Replay;
using SmarterCombatAI.Observation;
using SmarterCombatAI.Interface;
using SmarterCombatAI.Settings;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Control
{
    /// <summary>
    /// Runs a trained actor over the live observation and resolves its action through the same frame.
    /// </summary>
    public sealed class ModelDecisionSource : IDecisionSource, IDisposable
    {
        private readonly ActorInference actor;
        private ObservationBuilder observations;
        private readonly ScoredAction[] inspected = new ScoredAction[4];
        private readonly AsyncWorkerSlot[] workers;
        private readonly PrepWorkerSlot[] prepWorkers;
        private DecisionContext prepScratchContext = new DecisionContext();

        public ModelDecisionSource(ModelFolder model)
        {
            actor = new ActorInference(model);
            observations = new ObservationBuilder(model.Schema);
            TakesDrugsItself = ListsDrugRows(model.Schema);
            Name = "model " + model.Manifest.Name;
            DecidesStatus = "SCAModelActive".Translate(model.Manifest.Name);
            int workerCount = Math.Clamp(Environment.ProcessorCount - 1, 2, 8);
            workers = new AsyncWorkerSlot[workerCount];
            for (int i = 0; i < workerCount; i++)
            {
                workers[i] = new AsyncWorkerSlot(model);
            }

            int prepCount = Math.Clamp(Environment.ProcessorCount - 1, 2, 6);
            prepWorkers = new PrepWorkerSlot[prepCount];
            for (int i = 0; i < prepCount; i++)
            {
                prepWorkers[i] = new PrepWorkerSlot();
            }
        }

        public string Name { get; }

        /// <summary>The director's status line while the model decides.</summary>
        public string DecidesStatus { get; }

        public bool TakesDrugsItself { get; }

        public bool IsPolicy => true;

        public string Failure => BrainDirector.Instance?.FailureFor(this);

        internal void BeginTickBatch(int tick) => observations.BeginTickBatch(tick);

        internal void EndTickBatch() => observations.EndTickBatch();

        internal bool TrySubmitPrepAsync(BrainPawnState state, DecideContext context, int generation)
        {
            Pawn pawn = state.Pawn;
            if (Failure != null || state.InFlight || !pawn.Spawned || pawn.Dead || pawn.Downed)
                return false;

            foreach (PrepWorkerSlot prep in prepWorkers)
            {
                if (prep.Status != WorkerStatus.Idle)
                    continue;

                StartPreparation(prep, state, context.Tier, context.Tick, generation, context.Meter, requeued: false);
                if (state.InFlight)
                    state.Clock.Decided(context.Tick);
                return true;
            }

            return false;
        }

        private void StartPreparation(PrepWorkerSlot prep, BrainPawnState state, TierSettings tier, int tick,
            int generation, BudgetMeter meter, bool requeued)
        {
            long start = BudgetMeter.Now();
            try
            {
                prep.Initialize(state, tier, tick, generation);
                prep.Requeued = requeued;
                prep.PackOnMainThread(prepScratchContext, observations);
                prep.Queue();
            }
            catch (Exception e)
            {
                prep.Release();
                BrainDirector.Instance.DecisionFailed(state, "prepare", e);
            }
            meter.AddSince(BudgetPart.Inputs, start);
        }

        internal void DrainPrepared(int tick, int generation, Func<BrainPawnState, bool> canDecideNow, BudgetMeter meter)
        {
            foreach (PrepWorkerSlot prep in prepWorkers)
            {
                if (prep.Status != WorkerStatus.Ready)
                    continue;

                BrainPawnState state = prep.State;
                if (!prep.IsCurrent(generation) || Failure != null || !canDecideNow(state))
                {
                    prep.Release();
                    continue;
                }

                if (prep.Error != null)
                {
                    Exception error = prep.Error;
                    prep.Release();
                    BrainDirector.Instance.DecisionFailed(state, "prepare", error);
                    continue;
                }

                // A moving pawn can change cells while the worker is running. Retry once.
                if (prep.CanAct && !prep.Requeued && prep.StartPos != state.Pawn.Position)
                {
                    TierSettings tier = prep.Tier;
                    prep.Release();
                    StartPreparation(prep, state, tier, tick, generation, meter, requeued: true);
                    continue;
                }

                // If all inference slots are busy, keep this preparation until the next tick.
                foreach (AsyncWorkerSlot worker in workers)
                {
                    if (worker.Status != WorkerStatus.Idle)
                        continue;

                    StartInference(prep, worker, tick, generation, meter);
                    break;
                }
            }
        }

        private void StartInference(PrepWorkerSlot prep, AsyncWorkerSlot worker, int tick, int generation, BudgetMeter meter)
        {
            BrainPawnState state = prep.State;
            try
            {
                long start = BudgetMeter.Now();
                ObservationFrame observation = observations.BuildWithPrepared(state.Pawn, prep);
                meter.AddSince(BudgetPart.Inputs, start);

                start = BudgetMeter.Now();
                worker.Initialize(state, prep.Tier, tick, generation);
                worker.Frame.CopyFrom(observation);
                worker.Recording = ReplayHooks.RecordObservation(state, observations.Context, observation);
                worker.Random.Reset((ulong)(uint)Gen.HashCombineInt(tick, state.Pawn.thingIDNumber));
                meter.AddDecision();
                worker.Queue();
                meter.AddSince(BudgetPart.Forward, start);
            }
            catch (Exception e)
            {
                worker.Release();
                BrainDirector.Instance.DecisionFailed(state, "decide", e);
            }
            finally
            {
                prep.Release();
            }
        }

        internal void DrainCompleted(int tick, int generation, Func<BrainPawnState, bool> canDecide,
            Action<BrainPawnState, BrainDecision, int> apply)
        {
            foreach (AsyncWorkerSlot slot in workers)
            {
                if (slot.Status != WorkerStatus.Ready)
                    continue;

                BrainPawnState state = slot.State;
                Exception error = slot.Error;
                try
                {
                    if (!slot.IsCurrent(generation) || Failure != null || !canDecide(state))
                        continue;

                    if (error == null)
                    {
                        PolicyAction action = slot.ApplyNoise();
                        if (ActionResolver.TryResolve(action, slot.Frame, out BrainDecision decision, out _)
                            && TargetsStillValid(decision))
                        {
                            apply(state, decision, tick);
                        }
                    }
                }
                catch (Exception e)
                {
                    error = e;
                }
                finally
                {
                    slot.Release();
                }

                if (error != null)
                    BrainDirector.Instance.DecisionFailed(state, "decide", error);
            }
        }

        private static bool TargetsStillValid(in BrainDecision decision)
        {
            if (decision.Kind == ActionKind.Attack)
            {
                if (decision.Target.HasThing)
                {
                    Thing t = decision.Target.Thing;
                    if (t == null || t.Destroyed || !t.Spawned || (t is Pawn p && (p.Dead || p.Downed)))
                    {
                        return false;
                    }
                }
            }
            else if (decision.Kind == ActionKind.UseAbility)
            {
                if (decision.Target.HasThing)
                {
                    Thing t = decision.Target.Thing;
                    if (t == null || t.Destroyed || !t.Spawned)
                    {
                        return false;
                    }
                }

                if (decision.Destination.HasThing)
                {
                    Thing d = decision.Destination.Thing;
                    if (d == null || d.Destroyed || !d.Spawned)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private sealed class AsyncWorkerSlot : DecisionWorker
        {
            private readonly ActorInference actor;
            public readonly ObservationFrame Frame;
            public readonly SeededRandom Random = new SeededRandom(0);
            public ReplayObservation Recording;
            private PolicyAction result;

            public AsyncWorkerSlot(ModelFolder model)
            {
                actor = new ActorInference(model);
                Frame = new ObservationFrame(model.Schema);
            }

            protected override void Compute()
            {
                try
                {
                    FrameBuffers buffers = Frame.Buffers;
                    ActionSelection selection = Tier.Temperature > 1e-6f
                        ? ActionSelection.Sample(Tier.Temperature, Random)
                        : ActionSelection.Greedy;
                    result = actor.DecideForPlay(buffers.Features, buffers.TokenMask, buffers.ActionMask, selection);
                    Recording?.Complete(result);
                }
                catch
                {
                    Recording?.Cancel();
                    throw;
                }
            }

            // Preserve the game's random stream when applying execution noise.
            public PolicyAction ApplyNoise()
            {
                Rand.PushState(Gen.HashCombineInt(SubmittedTick, State.Pawn.thingIDNumber));
                try
                {
                    return ExecutionNoise.Apply(Tier.ExecutionNoise, Frame.Buffers.ActionMask,
                        Frame.Schema.Actions, VerseRandom.Instance, result);
                }
                finally
                {
                    Rand.PopState();
                }
            }

            protected override void ClearInputs()
            {
                // A failed queue submission never reached Compute.
                Recording?.Cancel();
                Recording = null;
                Frame.ReleaseReferences();
            }
        }

        public BrainDecision Decide(BrainPawnState state, DecideContext context)
        {
            if (Failure != null)
            {
                return BrainDecision.Continue();
            }

            long start = BudgetMeter.Now();
            ObservationFrame observation = observations.Build(state.Pawn);
            context.Meter.AddSince(BudgetPart.Inputs, start);

            FrameBuffers buffers = observation.Buffers;
            start = BudgetMeter.Now();
            ActionSelection selection = context.Tier.Temperature > 1e-6f
                ? ActionSelection.Sample(context.Tier.Temperature, context.Random)
                : ActionSelection.Greedy;
            PolicyAction action;
            CombatInspection watcher = CombatInspection.Watching(state.Pawn);
            if (watcher != null)
            {
                action = actor.DecideForInspection(buffers.Features, buffers.TokenMask, buffers.ActionMask, selection,
                    inspected, out int count);
                watcher.ReadChoices(observation, inspected, count, context.Tick);
            }
            else
            {
                action = actor.DecideForPlay(buffers.Features, buffers.TokenMask, buffers.ActionMask, selection);
            }
            context.Meter.AddSince(BudgetPart.Forward, start);
            ReplayHooks.RecordObservation(state, observations.Context, observation, action);

            PolicyAction noisy = ExecutionNoise.Apply(context.Tier.ExecutionNoise, buffers.ActionMask, observation.Schema.Actions,
                context.Random, action);
            if (!ActionResolver.TryResolve(noisy, observation, out BrainDecision decision, out string error))
            {
                throw new ObservationException(error);
            }

            return decision;
        }

        /// <summary>Runs dummy passes at load time so Mono JIT-compiles inference before the first combat tick.</summary>
        public void WarmUp()
        {
            FrameBuffers buffers = observations.Frame.Buffers;
            ActionLayout layout = observations.Schema.Actions;
            buffers.Clear();
            // Full pass warms NetworkMath and all encoder/attention/head routines, including v5 masked paths.
            buffers.TokenMask[observations.Schema.Family("candidate").MaskOffset] = 1;
            buffers.TokenMask[observations.Schema.Family("ability_cell").MaskOffset] = 1;
            buffers.ActionMask[ActionKinds.MaskIndex(layout, ActionKind.Continue)] = 1;
            actor.Decide(buffers.Features, buffers.TokenMask, buffers.ActionMask);
            // Fast-path passes warm each kind branch of DecideForPlay.
            actor.DecideForPlay(buffers.Features, buffers.TokenMask, buffers.ActionMask);
            buffers.Clear();
            buffers.ActionMask[ActionKinds.MaskIndex(layout, ActionKind.Move)] = 1;
            buffers.ActionMask[layout.MoveOffset] = 1;
            actor.DecideForPlay(buffers.Features, buffers.TokenMask, buffers.ActionMask);
            buffers.Clear();
            buffers.ActionMask[ActionKinds.MaskIndex(layout, ActionKind.Attack)] = 1;
            buffers.ActionMask[layout.AttackOffset] = 1;
            actor.DecideForPlay(buffers.Features, buffers.TokenMask, buffers.ActionMask);
            buffers.Clear();
            buffers.ActionMask[ActionKinds.MaskIndex(layout, ActionKind.UseAbility)] = 1;
            buffers.ActionMask[layout.AbilityOffset] = 1;
            buffers.ActionMask[layout.AbilityTarget1Offset] = 1;
            buffers.ActionMask[layout.AbilityTarget2Offset] = 1;
            actor.DecideForPlay(buffers.Features, buffers.TokenMask, buffers.ActionMask);
            buffers.Clear();
        }

        // ModelHost keeps the trained actor between games. Never keep pawns from a removed
        // map in a ready worker slot, the last observation or the preparation context.
        internal void ResetObservations(Map removed = null)
        {
            ReleaseWorkers(removed);
            ObservationSchema schema = observations.Schema;
            observations.Dispose();
            prepScratchContext.Dispose();
            observations = new ObservationBuilder(schema);
            prepScratchContext = new DecisionContext();
        }

        private void ReleaseWorkers(Map removed)
        {
            foreach (PrepWorkerSlot prep in prepWorkers)
            {
                if (removed == null || prep.Map == removed)
                    prep.WaitAndRelease();
            }
            foreach (AsyncWorkerSlot worker in workers)
            {
                if (removed == null || worker.Map == removed)
                    worker.WaitAndRelease();
            }
        }

        public void Dispose()
        {
            ReleaseWorkers(null);
            prepScratchContext.Dispose();
            observations.Dispose();
        }

        // A schema whose ability rows can be a carried combat drug (v2 onward: the is_drug field).
        private static bool ListsDrugRows(ObservationSchema schema)
        {
            return schema.TryGetFamily("ability", out SchemaFamily ability) && ability.Rows > 0 && ability.TryGetField("is_drug", out _);
        }
    }
}
