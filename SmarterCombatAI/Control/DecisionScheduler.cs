using System;
using System.Collections.Generic;
using System.Threading;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Interface;
using SmarterCombatAI.Observation;
using SmarterCombatAI.Observation.Families;
using SmarterCombatAI.Replay;
using Verse;

namespace SmarterCombatAI.Control
{
    /// <summary>Each team decides against the same game state before the round's orders are applied.</summary>
    internal sealed class DecisionScheduler
    {
        private readonly DecisionRounds<BrainPawnState> rounds = new DecisionRounds<BrainPawnState>();
        private readonly List<(BrainPawnState Pawn, BrainDecision Decision)> orders = new();
        private readonly DecideContext context = new DecideContext();

        // ModelHost and its workers survive game changes. Never reuse the last game's generation.
        private static int lastGeneration;
        private int generation = Interlocked.Increment(ref lastGeneration);

        internal IDecisionSource Source { get; set; }
        internal BudgetMeter Meter { get; } = new BudgetMeter();

        internal void CancelPending()
        {
            generation = Interlocked.Increment(ref lastGeneration);
        }

        // A player order holds the pawn, except the brain's own gear order: a suiting-up pawn still
        // decides on events (rwsim Env::can_decide).
        private static bool CanDecide(BrainPawnState state)
        {
            return !state.InFlight && CanDecideNow(state);
        }

        private static bool CanDecideNow(BrainPawnState state)
        {
            Pawn pawn = state.Pawn;
            return state.Controlled && !state.ShelteredWorkActive && pawn.Spawned && !pawn.Dead && !pawn.Downed && !pawn.InMentalState
                   && !Actuator.PlayerOrderActive(pawn, state.GearJobId) && ControlTable.ForPawn(pawn).Controlled;
        }

        // While the brain's gear order runs the pawn has no floor and decides on events alone (rwsim collect_due).
        private static int FloorTicks(BrainPawnState state) => state.GearJobId >= 0 ? int.MaxValue : state.Tier.DecisionFloorTicks;

        internal void Run(int tick, List<BrainPawnState> controlled)
        {
            ModelDecisionSource modelSource = Source as ModelDecisionSource;
            modelSource?.DrainCompleted(tick, generation, CanDecideNow, Apply);

            int tickBudget = DecisionRounds<BrainPawnState>.DecisionsPerTick;

            modelSource?.BeginTickBatch(tick);
            try
            {
                modelSource?.DrainPrepared(tick, generation, CanDecideNow, Meter);

                rounds.BeginTick(tick, tickBudget);
                foreach (BrainPawnState state in controlled)
                {
                    rounds.Offer(state.TeamKey, state, state.Clock, FloorTicks(state), CanDecide);
                }

                if (!rounds.HasCandidates)
                {
                    return;
                }

                Rand.PushState(tick);
                try
                {
                    rounds.Shuffle(VerseRandom.Instance);
                }
                finally
                {
                    Rand.PopState();
                }

                while (rounds.TakeRound())
                {
                    orders.Clear();
                    for (int i = 0; i < rounds.Current.Count; i++)
                    {
                        BrainPawnState state = rounds.Current[i];
                        // An earlier round can change which orders are legal.
                        if (!CanDecide(state))
                        {
                            continue;
                        }

                        context.Tick = tick;
                        context.Tier = state.Tier;
                        context.Control = ControlTable.ForPawn(state.Pawn);
                        context.Meter = Meter;
                        context.Random = VerseRandom.Instance;

                        if (modelSource != null && CombatInspection.Watching(state.Pawn) == null)
                        {
                            // Leave the pawn due when all workers are busy.
                            if (!modelSource.TrySubmitPrepAsync(state, context, generation))
                            {
                                break;
                            }
                            continue;
                        }

                        BrainDecision decision = DecideOne(state, tick);
                        if (state.Controlled)
                            orders.Add((state, decision));
                    }

                    if (orders.Count > 0)
                    {
                        modelSource?.EndTickBatch();
                        foreach (var order in orders)
                        {
                            Apply(order.Pawn, order.Decision, tick);
                        }

                        modelSource?.BeginTickBatch(tick);
                    }
                }
            }
            finally
            {
                orders.Clear();
                modelSource?.EndTickBatch();
            }
        }

        private BrainDecision DecideOne(BrainPawnState state, int tick)
        {
            state.Clock.Decided(tick);
            Meter.AddDecision();
            Rand.PushState(Gen.HashCombineInt(tick, state.Pawn.thingIDNumber));
            try
            {
                return Source.Decide(state, context);
            }
            catch (Exception e)
            {
                BrainDirector.Instance.DecisionFailed(state, "decide", e);
                return BrainDecision.Continue();
            }
            finally
            {
                Rand.PopState();
            }
        }

        private void Apply(BrainPawnState state, BrainDecision decision, int tick)
        {
            long start = BudgetMeter.Now();
            string note = null;
            LiveCombatReplay.Session replay = ReplayHooks.BeginBrainDecision(state.Pawn, decision);
            try
            {
                switch (decision.Kind)
                {
                    case ActionKind.Continue:
                        if (state.IntentFailed)
                        {
                            note = "intent failed; waiting to recover";
                        }
                        else if (state.Intent.Kind != IntentKind.Native && state.Intent.Kind != IntentKind.Idle
                            && !Actuator.RunsInsertJob(state.Pawn)
                            && !SelfFamily.JobMatchesIntent(state.Pawn, state.Intent)
                            && Actuator.KickJobIfStuck(state))
                        {
                            note = "restarted stuck job";
                        }
                        break;
                    case ActionKind.Idle:
                        note = Intend(state, BrainIntent.Idle(), tick);
                        GearOrders.EndOrderedJob(state);
                        break;
                    case ActionKind.Move:
                        note = Intend(state, BrainIntent.Move(decision.Cell), tick);
                        GearOrders.EndOrderedJob(state);
                        break;
                    case ActionKind.Attack:
                        note = Intend(state, BrainIntent.Attack(decision.Target, decision.Verb, decision.AimMode), tick);
                        GearOrders.EndOrderedJob(state);
                        break;
                    case ActionKind.UseAbility:
                        ShelteredWork.Exit(state, interruptJob: false);
                        note = UseOrders.Use(state, decision.Usable, decision.Target, decision.Destination);
                        if (note != null)
                        {
                            BrainTrace.Simple(TraceKind.Refused, state.Pawn, decision.Usable.Label, decision.Target.Thing, note);
                        }
                        else
                        {
                            state.RecentUse = decision;
                            state.RecentUseTick = tick;
                        }

                        break;
                }
            }
            catch (Exception e)
            {
                // A command whose game code throws is what the game's UI logs when an exception
                // escapes a player's command: it is logged and the game goes on (rwsim run_command).
                note = "error: " + e.Message;
                Log.ErrorOnce("[SmarterCombatAI] Carrying out " + decision + " for " + state.Pawn + " failed: " + e, state.Pawn.thingIDNumber ^ 0x5CA0004);
            }

            ReplayHooks.EndBrainDecision(replay, state.Pawn, note);
            state.LastDecision = decision;
            state.LastDecisionTick = tick;
            Meter.AddSince(BudgetPart.Jobs, start);
            BrainTrace.Decision(state.Pawn, decision, note);
        }

        // A model's new intent within the tier's min_switch_ticks of its last change is refused,
        // and Continue applies; the debug rule, like a scripted bot, has no such discipline. Leaving
        // a manned turret is never blocked by switch discipline (rwsim env.cpp apply_intent).
        private string Intend(BrainPawnState state, BrainIntent intent, int tick)
        {
            if (state.Intent.Kind == IntentKind.ManTurret && intent.Kind == IntentKind.Idle)
            {
                return "kept";
            }

            bool needsRecovery = state.IntentFailed
                || (state.Intent.Kind != IntentKind.Native && state.Intent.Kind != IntentKind.Idle
                    && !SelfFamily.JobMatchesIntent(state.Pawn, state.Intent)
                    && Actuator.IsStandOrWaitJob(state.Pawn.CurJob?.def));
            bool changes = needsRecovery || !intent.SameAs(state.Intent);
            if (changes && Source.IsPolicy && state.Intent.Kind != IntentKind.ManTurret
                && Discipline.ShouldRefuseSwitch(state.Tier.MinSwitchTicks, state.Intent.ChangedTick, tick, needsRecovery))
            {
                return "switch refused by the tier's discipline";
            }

            return Actuator.SetIntent(state, intent, tick) ? null : "kept";
        }
    }

    /// <summary>The game's random generator as the game-free code draws from it.</summary>
    internal sealed class VerseRandom : IRandomSource
    {
        public static readonly VerseRandom Instance = new VerseRandom();

        public bool Chance(float chance) => Rand.Chance(chance);

        public int Range(int min, int max) => Rand.Range(min, max);
    }
}
