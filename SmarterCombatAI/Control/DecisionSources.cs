using System;
using System.Threading;
using RimWorld;
using SmarterCombatAI.Replay;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Observation;
using SmarterCombatAI.Interface;
using SmarterCombatAI.Settings;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Control
{
    /// <summary>What a decision source reads for one pawn's decision.</summary>
    public sealed class DecideContext
    {
        public int Tick;
        public TierSettings Tier;
        public DutyControl Control;
        public BudgetMeter Meter;
        public IRandomSource Random;
    }

    /// <summary>What decides for the pawns the brain drives: the model, or the debug rule in tests.</summary>
    public interface IDecisionSource
    {
        string Name { get; }

        /// <summary>
        /// Whether the source times the pawns' combat drugs itself (a model whose schema lists drug
        /// rows). Otherwise the duty's combat-drug step keeps running for them.
        /// </summary>
        bool TakesDrugsItself { get; }

        /// <summary>A model's decisions pass the tier's execution noise and switch discipline; a rule's do not.</summary>
        bool IsPolicy { get; }

        /// <summary>Decides for the pawn now, adding its time to the context's meter.</summary>
        BrainDecision Decide(BrainPawnState state, DecideContext context);
    }

    /// <summary>
    /// The debug decision source, a test tool and never a fallback: it issues legal actions by a
    /// simple rule, as the simulator's scripted bots do. A pawn aiming at a target it may still
    /// attack, or attacking one it still can, keeps it (the bots' keeps_aiming: a new intent would
    /// throw the aim away). Otherwise, against the nearest standing enemy it attacks with the
    /// primary weapon when the weapon can hit from where the pawn stands (Verb.Available and
    /// Verb.CanHitTarget), else moves toward that enemy; a pawn without a ranged weapon attacks in
    /// melee when it can reach the enemy. With no enemy it continues. It takes no drugs itself, so
    /// the duty's combat-drug step keeps running for its pawns.
    /// </summary>
    public sealed class DebugRuleSource : IDecisionSource
    {
        public string Name => "debug rule";

        public bool TakesDrugsItself => false;

        public bool IsPolicy => false;

        public BrainDecision Decide(BrainPawnState state, DecideContext context)
        {
            long start = BudgetMeter.Now();
            BrainDecision decision = Rule(state, context.Control);
            context.Meter.AddSince(BudgetPart.Inputs, start);
            return decision;
        }

        private static BrainDecision Rule(BrainPawnState state, DutyControl control)
        {
            Pawn pawn = state.Pawn;
            if (pawn.WorkTagIsDisabled(WorkTags.Violent))
            {
                return BrainDecision.Continue();
            }

            if (pawn.stances.curStance is Stance_Warmup aim && aim.focusTarg.Thing is Pawn aimed && Standing(aimed, pawn))
            {
                return BrainDecision.Continue();
            }

            BrainIntent intent = state.Intent;
            if (intent.Kind == IntentKind.Attack && !state.IntentFailed && intent.Target.Thing is Pawn held && Standing(held, pawn)
                && StillAttackable(pawn, held, intent.Verb, control))
            {
                return BrainDecision.Continue();
            }

            Pawn enemy = CombatSense.NearestStandingEnemy(pawn);
            if (enemy == null)
            {
                return BrainDecision.Continue();
            }

            Verb primary = BrainVerbs.Primary(pawn);
            if (primary != null)
            {
                if (primary.Available() && primary.CanHitTarget(enemy))
                {
                    return BrainDecision.Attack(enemy, primary);
                }

                IntVec3 cell = MoveCellToward(pawn, enemy, control);
                return cell.IsValid && cell != pawn.Position ? BrainDecision.Move(cell) : BrainDecision.Continue();
            }

            Verb melee = BrainVerbs.Melee(pawn);
            if (melee != null && control.AreaContains(enemy.Position) && pawn.CanReach(enemy, PathEndMode.Touch, Danger.Deadly))
            {
                return BrainDecision.Attack(enemy, melee);
            }

            return BrainDecision.Continue();
        }

        private static bool Standing(Pawn target, Pawn pawn) => target.Spawned && !target.Dead && !target.Downed && target.HostileTo(pawn);

        private static bool StillAttackable(Pawn pawn, Pawn target, Verb verb, DutyControl control)
        {
            if (verb == null || !Actuator.HasVerb(pawn, verb))
            {
                return false;
            }

            if (verb.verbProps.IsMeleeAttack)
            {
                return control.AreaContains(target.Position) && pawn.CanReach(target, PathEndMode.Touch, Danger.Deadly);
            }

            return verb.Available() && verb.CanHitTarget(target);
        }

        // A legal Move as the simulator's bots check one (move_target_legal): a standable cell free
        // of standing pawns, not reserved by another pawn, inside the allowed area and reachable;
        // the one nearest the pawn among the cells around the enemy.
        private static IntVec3 MoveCellToward(Pawn pawn, Pawn enemy, DutyControl control)
        {
            Map map = pawn.Map;
            IntVec3 best = IntVec3.Invalid;
            int bestSquared = int.MaxValue;
            int cells = GenRadial.NumCellsInRadius(4.9f);
            for (int i = 0; i < cells; i++)
            {
                IntVec3 cell = enemy.Position + GenRadial.RadialPattern[i];
                if (!cell.InBounds(map) || !cell.Standable(map) || !control.AreaContains(cell))
                {
                    continue;
                }

                int squared = (cell - pawn.Position).LengthHorizontalSquared;
                if (squared >= bestSquared || OccupiedByOther(cell, map, pawn))
                {
                    continue;
                }

                if (!map.pawnDestinationReservationManager.CanReserve(cell, pawn) || !pawn.CanReach(cell, PathEndMode.OnCell, Danger.Deadly))
                {
                    continue;
                }

                best = cell;
                bestSquared = squared;
            }

            return best;
        }

        private static bool OccupiedByOther(IntVec3 cell, Map map, Pawn pawn)
        {
            foreach (Thing thing in cell.GetThingList(map))
            {
                if (thing is Pawn other && other != pawn)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Runs a trained actor over the live observation and resolves its action through the same frame.
    /// </summary>
    public sealed class ModelDecisionSource : IDecisionSource, IDisposable
    {
        private readonly ActorInference actor;
        private readonly ObservationBuilder observations;
        private readonly ScoredAction[] inspected = new ScoredAction[4];
        private readonly AsyncWorkerSlot[] workers;
        private readonly PrepWorkerSlot[] prepWorkers;
        private readonly MapTickSnapshotPool snapshotPool = new MapTickSnapshotPool();
        private readonly DecisionContext prepScratchContext = new DecisionContext();
        private int inFlightCount;
        private int inFlightPrepCount;

        public ModelDecisionSource(ModelFolder model)
        {
            actor = new ActorInference(model);
            observations = new ObservationBuilder(model.Schema);
            TakesDrugsItself = ListsDrugRows(model.Schema);
            Name = "model " + model.Manifest.Name;
            DecidesStatus = Name + " decides.";
            int workerCount = Math.Clamp(Environment.ProcessorCount - 1, 2, 8);
            workers = new AsyncWorkerSlot[workerCount];
            for (int i = 0; i < workerCount; i++)
            {
                workers[i] = new AsyncWorkerSlot(this, model);
            }

            int prepCount = Math.Clamp(Environment.ProcessorCount - 1, 2, 6);
            prepWorkers = new PrepWorkerSlot[prepCount];
            for (int i = 0; i < prepCount; i++)
            {
                prepWorkers[i] = new PrepWorkerSlot(() => Interlocked.Decrement(ref inFlightPrepCount));
            }
        }

        public string Name { get; }

        /// <summary>The director's status line while the model decides.</summary>
        public string DecidesStatus { get; }

        public bool TakesDrugsItself { get; }

        public bool IsPolicy => true;

        public string Failure { get; private set; }

        internal int WorkerCount => workers.Length;

        internal void BeginTickBatch(int tick) => observations.BeginTickBatch(tick);

        internal void EndTickBatch() => observations.EndTickBatch();

        internal int FreeWorkerCount
        {
            get
            {
                int free = 0;
                for (int i = 0; i < workers.Length; i++)
                {
                    if (Volatile.Read(ref workers[i].Status) == 0)
                    {
                        free++;
                    }
                }

                return free;
            }
        }

        internal bool TrySubmitPrepAsync(BrainPawnState state, DecideContext context, int generation)
        {
            if (Failure != null)
            {
                return false;
            }

            PrepWorkerSlot prep = null;
            for (int i = 0; i < prepWorkers.Length; i++)
            {
                if (Volatile.Read(ref prepWorkers[i].Status) == 0)
                {
                    prep = prepWorkers[i];
                    break;
                }
            }

            if (prep == null)
            {
                return false;
            }

            Pawn pawn = state.Pawn;
            Map map = pawn?.MapHeld;
            if (map == null || !pawn.Spawned || pawn.Dead || pawn.Downed)
            {
                return false;
            }

            try
            {
                long start = BudgetMeter.Now();
                MapTickSnapshot snap = snapshotPool.GetOrCapture(map, context.Tick);
                prep.RequeueCount = 0;
                prep.PackOnMainThread(state, context.Tier, context.Tick, generation, snap, prepScratchContext, observations);
                state.InFlight = true;
                state.Clock.Decided(context.Tick);
                Volatile.Write(ref prep.Status, 1);
                Interlocked.Increment(ref inFlightPrepCount);
                ThreadPool.UnsafeQueueUserWorkItem(prep, preferLocal: false);
                context.Meter.AddSince(BudgetPart.Inputs, start);
                return true;
            }
            catch (Exception e)
            {
                state.InFlight = false;
                prep.State = null;
                prep.Pawn = null;
                prep.Map = null;
                prep.Snapshot = null;
                Volatile.Write(ref prep.Status, 0);
                Failure = "The brain stopped after a model decision failed: " + e.Message;
                Log.ErrorOnce("[SmarterCombatAI] " + Name + " failed to prepare for " + state.Pawn + ": " + e,
                    state.Pawn.thingIDNumber ^ 0x5CA0003);
                BrainTrace.Simple(TraceKind.Error, state.Pawn, "prep", note: e.Message);
                return true;
            }
        }

        internal void DrainPrepared(int tick, int generation, Func<BrainPawnState, bool> canDecideNow, BudgetMeter meter)
        {
            for (int i = 0; i < prepWorkers.Length; i++)
            {
                PrepWorkerSlot prep = prepWorkers[i];
                if (Volatile.Read(ref prep.Status) != 2)
                {
                    continue;
                }

                BrainPawnState state = prep.State;
                Exception error = prep.Error;
                if (prep.Generation != generation || Failure != null || state == null || !canDecideNow(state))
                {
                    if (state != null)
                    {
                        state.InFlight = false;
                    }

                    prep.State = null;
                    prep.Pawn = null;
                    prep.Map = null;
                    prep.Snapshot = null;
                    prep.Error = null;
                    prep.RequeueCount = 0;
                    Volatile.Write(ref prep.Status, 0);
                    continue;
                }

                if (error != null)
                {
                    state.InFlight = false;
                    Failure = "The brain stopped after a model decision failed: " + error.Message;
                    Log.ErrorOnce("[SmarterCombatAI] " + Name + " failed to prepare for " + state.Pawn + ": " + error,
                        state.Pawn.thingIDNumber ^ 0x5CA0003);
                    BrainTrace.Simple(TraceKind.Error, state.Pawn, "prep", note: error.Message);
                    prep.State = null;
                    prep.Pawn = null;
                    prep.Map = null;
                    prep.Snapshot = null;
                    prep.Error = null;
                    prep.RequeueCount = 0;
                    Volatile.Write(ref prep.Status, 0);
                    continue;
                }

                // If a moving pawn stepped onto an adjacent cell during the 1-tick worker turnaround,
                // re-prep on the worker once instead of stalling the main thread with a sync TravelFlood + BuildPool.
                if (prep.CanAct && prep.RequeueCount == 0
                    && state.Pawn.MapHeld == prep.Map
                    && prep.StartPos != state.Pawn.Position)
                {
                    try
                    {
                        long repStart = BudgetMeter.Now();
                        MapTickSnapshot snap = snapshotPool.GetOrCapture(prep.Map, tick);
                        prep.RequeueCount = 1;
                        prep.PackOnMainThread(state, prep.Tier, tick, generation, snap, prepScratchContext, observations);
                        Volatile.Write(ref prep.Status, 1);
                        Interlocked.Increment(ref inFlightPrepCount);
                        ThreadPool.UnsafeQueueUserWorkItem(prep, preferLocal: false);
                        meter.AddSince(BudgetPart.Inputs, repStart);
                        continue;
                    }
                    catch (Exception e)
                    {
                        state.InFlight = false;
                        prep.State = null;
                        prep.Pawn = null;
                        prep.Map = null;
                        prep.Snapshot = null;
                        prep.Error = null;
                        prep.RequeueCount = 0;
                        Volatile.Write(ref prep.Status, 0);
                        Failure = "The brain stopped after a model decision failed: " + e.Message;
                        Log.ErrorOnce("[SmarterCombatAI] " + Name + " failed to re-prepare for " + state.Pawn + ": " + e,
                            state.Pawn.thingIDNumber ^ 0x5CA0003);
                        BrainTrace.Simple(TraceKind.Error, state.Pawn, "prep", note: e.Message);
                        continue;
                    }
                }

                AsyncWorkerSlot inferSlot = null;
                for (int w = 0; w < workers.Length; w++)
                {
                    if (Volatile.Read(ref workers[w].Status) == 0)
                    {
                        inferSlot = workers[w];
                        break;
                    }
                }

                if (inferSlot == null)
                {
                    continue; // All inference workers busy: keep prep ready for next tick.
                }

                try
                {
                    long start = BudgetMeter.Now();
                    ObservationFrame observation = observations.BuildWithPrepared(state.Pawn, prep);
                    meter.AddSince(BudgetPart.Inputs, start);

                    start = BudgetMeter.Now();
                    inferSlot.Frame.CopyFrom(observation);
                    inferSlot.State = state;
                    inferSlot.Tier = prep.Tier;
                    inferSlot.SubmittedTick = tick;
                    inferSlot.Generation = generation;
                    inferSlot.Temperature = prep.Tier.Temperature;
                    inferSlot.Error = null;
                    inferSlot.Random.Reset((ulong)(uint)Gen.HashCombineInt(tick, state.Pawn.thingIDNumber));
                    meter.AddDecision();
                    Volatile.Write(ref inferSlot.Status, 1);
                    Interlocked.Increment(ref inFlightCount);
                    ThreadPool.UnsafeQueueUserWorkItem(inferSlot, preferLocal: false);
                    meter.AddSince(BudgetPart.Forward, start);
                }
                catch (Exception e)
                {
                    state.InFlight = false;
                    inferSlot.State = null;
                    inferSlot.Frame.ReleaseReferences();
                    Volatile.Write(ref inferSlot.Status, 0);
                    Failure = "The brain stopped after a model decision failed: " + e.Message;
                    Log.ErrorOnce("[SmarterCombatAI] " + Name + " failed to decide for " + state.Pawn + ": " + e,
                        state.Pawn.thingIDNumber ^ 0x5CA0003);
                    BrainTrace.Simple(TraceKind.Error, state.Pawn, "decide", note: e.Message);
                }
                finally
                {
                    prep.State = null;
                    prep.Pawn = null;
                    prep.Map = null;
                    prep.Snapshot = null;
                    prep.Error = null;
                    prep.RequeueCount = 0;
                    Volatile.Write(ref prep.Status, 0);
                }
            }
        }

        internal bool TrySubmitAsync(BrainPawnState state, DecideContext context, int generation)
        {
            if (Failure != null)
            {
                return false;
            }

            AsyncWorkerSlot slot = null;
            for (int i = 0; i < workers.Length; i++)
            {
                if (Volatile.Read(ref workers[i].Status) == 0)
                {
                    slot = workers[i];
                    break;
                }
            }

            if (slot == null)
            {
                return false;
            }

            try
            {
                long start = BudgetMeter.Now();
                ObservationFrame observation = observations.Build(state.Pawn);
                context.Meter.AddSince(BudgetPart.Inputs, start);

                start = BudgetMeter.Now();
                slot.Frame.CopyFrom(observation);
                slot.State = state;
                slot.Tier = context.Tier;
                slot.SubmittedTick = context.Tick;
                slot.Generation = generation;
                slot.Temperature = context.Tier.Temperature;
                slot.Error = null;
                slot.Random.Reset((ulong)(uint)Gen.HashCombineInt(context.Tick, state.Pawn.thingIDNumber));
                state.InFlight = true;
                state.Clock.Decided(context.Tick);
                context.Meter.AddDecision();
                Volatile.Write(ref slot.Status, 1);
                Interlocked.Increment(ref inFlightCount);
                ThreadPool.UnsafeQueueUserWorkItem(slot, preferLocal: false);
                context.Meter.AddSince(BudgetPart.Forward, start);
                return true;
            }
            catch (Exception e)
            {
                state.InFlight = false;
                slot.State = null;
                slot.Frame.ReleaseReferences();
                Volatile.Write(ref slot.Status, 0);
                Failure = "The brain stopped after a model decision failed: " + e.Message;
                Log.ErrorOnce("[SmarterCombatAI] " + Name + " failed to decide for " + state.Pawn + ": " + e,
                    state.Pawn.thingIDNumber ^ 0x5CA0003);
                BrainTrace.Simple(TraceKind.Error, state.Pawn, "decide", note: e.Message);
                return true;
            }
        }

        internal void DrainCompleted(int tick, int generation, Func<BrainPawnState, bool> canDecide,
            Action<BrainPawnState, BrainDecision, int> apply)
        {
            for (int i = 0; i < workers.Length; i++)
            {
                AsyncWorkerSlot slot = workers[i];
                if (Volatile.Read(ref slot.Status) != 2)
                {
                    continue;
                }

                BrainPawnState state = slot.State;
                Exception error = slot.Error;
                slot.State = null;
                slot.Error = null;
                if (state != null)
                {
                    state.InFlight = false;
                }

                try
                {
                    if (slot.Generation != generation)
                        continue;

                    if (error != null)
                    {
                        Failure = "The brain stopped after a model decision failed: " + error.Message;
                        if (state != null)
                        {
                            Log.ErrorOnce("[SmarterCombatAI] " + Name + " failed to decide for " + state.Pawn + ": " + error,
                                state.Pawn.thingIDNumber ^ 0x5CA0003);
                            BrainTrace.Simple(TraceKind.Error, state.Pawn, "decide", note: error.Message);
                        }
                    }
                    else if (Failure == null && state != null && canDecide(state))
                    {
                        Rand.PushState(Gen.HashCombineInt(slot.SubmittedTick, state.Pawn.thingIDNumber));
                        PolicyAction noisy;
                        try
                        {
                            noisy = ExecutionNoise.Apply(slot.Tier.ExecutionNoise, slot.Frame.Buffers.ActionMask,
                                slot.Frame.Schema.Actions, VerseRandom.Instance, slot.Result);
                        }
                        finally
                        {
                            Rand.PopState();
                        }

                        if (ActionResolver.TryResolve(noisy, slot.Frame, out BrainDecision decision, out _)
                            && TargetsStillValid(decision))
                        {
                            apply(state, decision, tick);
                        }
                    }
                }
                finally
                {
                    slot.Frame.ReleaseReferences();
                    Volatile.Write(ref slot.Status, 0);
                }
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

        private sealed class AsyncWorkerSlot : IThreadPoolWorkItem
        {
            private readonly ModelDecisionSource owner;

            public readonly ActorInference Actor;
            public readonly ObservationFrame Frame;
            public readonly SeededRandom Random = new SeededRandom(0);

            public BrainPawnState State;
            public TierSettings Tier;
            public int SubmittedTick;
            public int Generation;
            public float Temperature;
            public PolicyAction Result;
            public Exception Error;
            public int Status; // 0 = Free, 1 = Running, 2 = Completed

            public AsyncWorkerSlot(ModelDecisionSource owner, ModelFolder model)
            {
                this.owner = owner;
                Actor = new ActorInference(model);
                Frame = new ObservationFrame(model.Schema);
            }

            public void Execute()
            {
                try
                {
                    FrameBuffers buf = Frame.Buffers;
                    ActionSelection selection = Temperature > 1e-6f
                        ? ActionSelection.Sample(Temperature, Random)
                        : ActionSelection.Greedy;
                    Result = Actor.DecideForPlay(buf.Features, buf.TokenMask, buf.ActionMask, selection);
                }
                catch (Exception e)
                {
                    Error = e;
                }
                finally
                {
                    Volatile.Write(ref Status, 2);
                    Interlocked.Decrement(ref owner.inFlightCount);
                }
            }
        }

        public BrainDecision Decide(BrainPawnState state, DecideContext context)
        {
            if (Failure != null)
            {
                return BrainDecision.Continue();
            }

            try
            {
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
            catch (Exception e)
            {
                Failure = "The brain stopped after a model decision failed: " + e.Message;
                throw;
            }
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

        public void Dispose()
        {
            var spin = new SpinWait();
            while (Volatile.Read(ref inFlightPrepCount) > 0 || Volatile.Read(ref inFlightCount) > 0)
            {
                spin.SpinOnce();
            }

            for (int i = 0; i < prepWorkers.Length; i++)
            {
                prepWorkers[i].State = null;
                prepWorkers[i].Pawn = null;
                prepWorkers[i].Map = null;
                prepWorkers[i].Snapshot = null;
            }

            for (int i = 0; i < workers.Length; i++)
            {
                workers[i].State = null;
                workers[i].Frame.ReleaseReferences();
            }

            prepScratchContext.Dispose();
            observations.Dispose();
        }

        // A schema whose ability rows can be a carried combat drug (v2 onward: the is_drug field).
        private static bool ListsDrugRows(ObservationSchema schema)
        {
            return schema.TryGetFamily("ability", out SchemaFamily ability) && ability.Rows > 0 && ability.TryGetField("is_drug", out _);
        }
    }

    /// <summary>Turns the network's action into game targets through one decision's slot maps.</summary>
    public static class ActionResolver
    {
        public static bool TryResolve(PolicyAction action, IDecisionSlots slots, out BrainDecision decision, out string error)
        {
            ActionLayout layout = slots.Schema.Actions;
            decision = BrainDecision.Continue();
            error = null;
            switch (action.Kind)
            {
                case ActionKind.Continue:
                    break;
                case ActionKind.Idle:
                    decision = BrainDecision.Idle();
                    break;
                case ActionKind.Move:
                {
                    LocalTargetInfo cell = ActionSlots.TryMove(layout, action.Argument, out SlotRef row) ? slots.Target(row.Family, row.Row) : LocalTargetInfo.Invalid;
                    if (!cell.IsValid)
                    {
                        error = "move row " + action.Argument + " is empty";
                        return false;
                    }

                    decision = BrainDecision.Move(cell.Cell);
                    break;
                }

                case ActionKind.Attack:
                {
                    if (!ActionSlots.TryAttack(layout, action.Argument, out SlotRef row, out string verbSlot))
                    {
                        error = "attack option " + action.Argument + " is outside the schema";
                        return false;
                    }

                    LocalTargetInfo target = slots.Target(row.Family, row.Row);
                    Verb verb = slots.VerbOf(verbSlot);
                    if (!target.IsValid || verb == null)
                    {
                        error = "attack option " + action.Argument + " (" + row + ", " + verbSlot + ") is empty";
                        return false;
                    }

                    decision = BrainDecision.Attack(target, verb, CeAimModes.OfSlot(verbSlot));
                    break;
                }

                case ActionKind.UseAbility:
                {
                    if (!slots.TryGetUsable(action.Argument, out BrainUsable usable))
                    {
                        error = "ability row " + action.Argument + " is empty";
                        return false;
                    }

                    LocalTargetInfo target = ActionSlots.TryUseTarget(layout, action.Target, out SlotRef first)
                        ? slots.Target(first.Family, first.Row)
                        : LocalTargetInfo.Invalid;
                    if (!target.IsValid)
                    {
                        error = "ability target " + action.Target + " is empty";
                        return false;
                    }

                    LocalTargetInfo destination = LocalTargetInfo.Invalid;
                    if (action.Destination >= 0)
                    {
                        destination = ActionSlots.TryUseDestination(layout, action.Destination, out SlotRef second)
                            ? slots.Target(second.Family, second.Row)
                            : LocalTargetInfo.Invalid;
                        if (!destination.IsValid)
                        {
                            error = "ability destination " + action.Destination + " is empty";
                            return false;
                        }
                    }

                    decision = BrainDecision.Use(usable, target, destination);
                    break;
                }
            }

            decision.Action = action;
            return true;
        }
    }
}
