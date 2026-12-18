using System;
using System.Collections.Generic;
using System.Threading;
using RimWorld;
using SmarterCombatAI.Replay;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Interface;
using SmarterCombatAI.Demos;
using SmarterCombatAI.Observation;
using SmarterCombatAI.Settings;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace SmarterCombatAI.Control
{
    /// <summary>
    /// Runs the brain once per tick, after every thing has ticked (rwsim Env's after_tick,
    /// collect_due and rounds):
    ///   1. Who the brain drives: each eligible humanlike or combat mech with its setting on,
    ///      that is not downed, whose Lord toil and duty the control table give to the brain, that
    ///      is in combat and covered. A pawn that starts to qualify is taken: it is due immediately, so
    ///      its job comes from the brain's think tree. One that stops is handed back: its intent is
    ///      forgotten and its intent job ends, so the vanilla AI starts its own job at once.
    ///   2. The decision events: a failed path or a target gone down fails the intent, and those,
    ///      hediffs coming or going, an ability coming off cooldown, a new melee threat and a
    ///      hazard close by reach the pawn after the tier's reaction ticks.
    ///   3. The decisions: due pawns share a fixed number of turns each tick. One pawn per team
    ///      decides from the same game state before the director applies that round's orders.
    /// </summary>
    public sealed class BrainDirector : GameComponent
    {
        /// <summary>How often a pawn's coverage is checked again (ticks).</summary>
        public const int CoverageRecheckTicks = 60;

        private const int UncoveredScanIntervalTicks = 15;
        private const int TierRecheckTicks = 60;
        private const int MaxFailedTicks = 3;
        private const int DecisionRetryDelay = 5 * GenTicks.TicksPerRealSecond;

        /// <summary>Pawns in a jump's flight: still driven, not on the map, and their take-off and landing are no enemy leaving or entering.</summary>
        internal static readonly HashSet<Pawn> Flying = new HashSet<Pawn>();

        private static BrainDirector instance;
        private static int uncoveredScanVersion;
        private static int tierVersion;

        /// <summary>The driven pawns, for the hot paths' early exits.</summary>
        internal static int ControlledCount;

        private sealed class UncoveredMapCache
        {
            public readonly List<Pawn> Pawns = new List<Pawn>(16);
            public int Tick = -1;
            public int Version = -1;
        }

        private struct LordEngagementSummary
        {
            public int MinTicksSinceHarmed;
            public int MinTicksSinceAttacked;
            public bool AnyTargeted;
        }

        private readonly List<Pawn> scan = new List<Pawn>();
        private readonly Dictionary<int, UncoveredMapCache> uncoveredCacheByMap = new Dictionary<int, UncoveredMapCache>(4);
        private readonly Dictionary<Faction, Pawn> fightGapBySide = new Dictionary<Faction, Pawn>();
        private readonly Dictionary<Faction, bool> activeThreatBySide = new Dictionary<Faction, bool>();
        private readonly Dictionary<Faction, List<Thing>> activeThreatsBySide = new Dictionary<Faction, List<Thing>>();
        private readonly HashSet<Faction> activeThreatsPopulated = new HashSet<Faction>();
        private readonly Dictionary<int, LordEngagementSummary> lordSummaryById = new Dictionary<int, LordEngagementSummary>();
        private readonly Dictionary<FightKey, int> loggedFightGaps = new Dictionary<FightKey, int>();
        private Map fightGapMap;
        private int fightGapTick = -1;
        private Map threatMap;
        private int threatTick = -1;
        private TierChoice lastEnemyTier;
        private TierChoice lastPlayerTier;
        private int lastFloorTicks = -1;
        private bool lastScaleHuman;
        private float lastThreatScale = float.NaN;
        private readonly List<BrainPawnState> controlled = new List<BrainPawnState>();
        private readonly List<BrainPawnState> pathFailures = new List<BrainPawnState>();
        private readonly List<Hazard> hazards = new List<Hazard>();
        private readonly DecisionRounds<BrainPawnState> rounds = new DecisionRounds<BrainPawnState>();
        private readonly List<BrainPawnState> roundPawns = new List<BrainPawnState>();
        private readonly List<BrainDecision> roundDecisions = new List<BrainDecision>();
        private readonly DecideContext context = new DecideContext();
        private readonly DebugRuleSource debugRule = new DebugRuleSource();
        private readonly BudgetMeter meter = new BudgetMeter();
        private IDecisionSource source;
        private string sourceStatus = "";
        private int failedTicks;
        private IDecisionSource pausedSource;
        private string pauseReason;
        // ModelHost and its worker slots survive a game change. Never reuse the last game's generation.
        private static int lastAsyncGeneration;
        private int asyncGeneration = Interlocked.Increment(ref lastAsyncGeneration);

        public BrainDirector(Game game)
        {
            instance = this;
            ControlledCount = 0;
            Flying.Clear();
            MapGeometryMirror.ResetStaticCache();
            MapBuildingCache.InvalidateAll();
            ShelteredWork.ResetStaticCache();
            uncoveredScanVersion++;
            tierVersion++;
        }

        internal static void InvalidateFightGapCache() => uncoveredScanVersion++;

        internal static void NotifyAbilityCooldownStarted(Pawn pawn)
        {
            if (ControlledCount == 0 || pawn == null)
            {
                return;
            }

            BrainPawnState state = BrainControl.StateOf(pawn);
            if (state != null)
            {
                state.AbilityCooldownDirty = true;
            }
        }

        public static BrainDirector Instance => instance;

        /// <summary>A decision source that replaces the configured one, for the in-game tests; null lets the settings choose.</summary>
        public static IDecisionSource SourceOverride { get; set; }

        public static bool SourceTakesDrugsItself => instance?.source == null || instance.source.TakesDrugsItself;

        public BudgetMeter Meter => meter;

        public IReadOnlyList<BrainPawnState> ControlledPawns => controlled;

        /// <summary>What decides now, or why nothing does.</summary>
        public string SourceStatus => sourceStatus;

        public IDecisionSource Source => source;

        /// <summary>The hook's condition: the director drives the pawn, the control table still gives it to the brain, and no player order runs.</summary>
        public static bool DrivesNow(Pawn pawn)
        {
            if (ControlledCount == 0 || instance?.source == null)
            {
                return false;
            }

            BrainPawnState state = BrainControl.StateOf(pawn);
            return state != null && state.Controlled && ControlTable.ForPawn(pawn).Controlled && !Actuator.PlayerOrderActive(pawn);
        }

        /// <summary>Whether the pawn waits under an Idle intent, which starts no attack.</summary>
        public static bool HoldsIdle(Pawn pawn)
        {
            if (ControlledCount == 0)
            {
                return false;
            }

            BrainPawnState state = BrainControl.StateOf(pawn);
            return state != null && state.Controlled && state.Intent.Kind == IntentKind.Idle;
        }

        /// <summary>
        /// Whether a brain-driven crew owns forced targeting on this turret (so non-player factions
        /// driven by SCA retain their forcedTarget through Building_TurretGun / Building_TurretGunCE Tick).
        /// </summary>
        public static bool ControlsTurretCrew(Building_Turret turret)
        {
            if (ControlledCount == 0 || turret == null)
            {
                return false;
            }

            Pawn crew = MountOrders.ManningPawn(turret);
            if (crew == null || !DrivesNow(crew))
            {
                return false;
            }

            BrainIntent intent = BrainControl.Intent(crew);
            return intent.Kind == IntentKind.ManTurret && intent.Target.Thing == turret;
        }

        /// <summary>An event reaches a driven pawn after its tier's reaction ticks.</summary>
        public static void NotifyEvent(Pawn pawn, DecisionEvent decisionEvent)
        {
            if (ControlledCount == 0 || pawn == null)
            {
                return;
            }

            BrainPawnState state = BrainControl.StateOf(pawn);
            if (state != null && state.Controlled)
            {
                Notify(state, decisionEvent, Find.TickManager.TicksGame);
            }
        }

        /// <summary>A driven pawn's path failed: the event, and the intent fails after the tick if it walks.</summary>
        public static void NotifyPathFailed(Pawn pawn)
        {
            if (ControlledCount == 0 || instance == null)
            {
                return;
            }

            BrainPawnState state = BrainControl.StateOf(pawn);
            if (state != null && state.Controlled)
            {
                Notify(state, DecisionEvent.PathFailed, Find.TickManager.TicksGame);
                instance.pathFailures.Add(state);
            }
        }

        /// <summary>A pawn entered or is leaving a map: an event for every driven pawn there hostile to it.</summary>
        public static void NotifyEnemiesOf(Pawn pawn, Map map, DecisionEvent decisionEvent)
        {
            if (ControlledCount == 0 || instance == null || map == null || Flying.Contains(pawn))
            {
                return;
            }

            int tick = Find.TickManager.TicksGame;
            List<BrainPawnState> driven = instance.controlled;
            for (int i = 0; i < driven.Count; i++)
            {
                Pawn other = driven[i].Pawn;
                if (other != pawn && other.Map == map && other.HostileTo(pawn))
                {
                    Notify(driven[i], decisionEvent, tick);
                }
            }
        }

        /// <summary>A Lord moved to another toil: its squad's plan changed.</summary>
        public static void NotifyPlanChanged(Lord lord)
        {
            if (ControlledCount == 0)
            {
                return;
            }

            List<Pawn> owned = lord.ownedPawns;
            for (int i = 0; i < owned.Count; i++)
            {
                NotifyEvent(owned[i], DecisionEvent.PlanChanged);
            }
        }

        /// <summary>
        /// The game warned the pawn of a dangerous exploder (GenExplosion.NotifyNearbyPawnsOfDangerousExplosive):
        /// a hazard event, and the exploder is watched so driven pawns coming within its blast radius
        /// plus 3 cells get one too (rwsim kHazardNearCells).
        /// </summary>
        public static void NotifyExploder(Pawn pawn, Thing exploder)
        {
            if (instance == null || exploder == null || ControlledCount == 0)
            {
                return;
            }

            Hazard hazard = instance.HazardOf(exploder);
            BrainPawnState state = BrainControl.StateOf(pawn);
            if (state != null && state.Controlled && !hazard.Notified.Contains(state))
            {
                hazard.Notified.Add(state);
                Notify(state, DecisionEvent.Hazard, Find.TickManager.TicksGame);
            }
        }

        /// <summary>A fire started: a hazard event for driven pawns within 3 cells.</summary>
        public static void NotifyFire(Thing fire)
        {
            if (ControlledCount == 0 || instance == null)
            {
                return;
            }

            int tick = Find.TickManager.TicksGame;
            List<BrainPawnState> driven = instance.controlled;
            for (int i = 0; i < driven.Count; i++)
            {
                Pawn pawn = driven[i].Pawn;
                if (pawn.Map == fire.Map && pawn.Position.InHorDistOf(fire.Position, HazardNearCells))
                {
                    Notify(driven[i], DecisionEvent.Hazard, tick);
                }
            }
        }

        /// <summary>Applies a settings change at once: turning the brain off hands every pawn back now.</summary>
        public static void ApplySettingsNow()
        {
            if (instance == null || Current.ProgramState != ProgramState.Playing)
            {
                return;
            }

            BrainSettings settings = BrainControl.Settings;
            IDecisionSource next = instance.ResolveSource(settings, out instance.sourceStatus);
            if (next == null || next != instance.source)
            {
                instance.ReleaseAll(next == null ? "the brain stopped: " + instance.sourceStatus : "the decision source changed");
            }

            instance.source = next;
            tierVersion++;
            if (next != null)
            {
                instance.ApplyColonistSettings(settings);
            }
        }

        private void ApplyColonistSettings(BrainSettings settings)
        {
            for (int i = controlled.Count - 1; i >= 0; i--)
            {
                BrainPawnState state = controlled[i];
                if (ControlTable.SeatOf(state.Pawn) != Seat.Colonist)
                {
                    continue;
                }

                if (!settings.SeatColonists && DemoMatch.Active == null)
                {
                    Release(state, "colonist control disabled");
                }
                else if (!settings.ColonistsAutoEquip && state.GearJobId >= 0)
                {
                    EndGearOrder(state);
                    state.GearJobId = -1;
                    Notify(state, DecisionEvent.GearDone, Find.TickManager.TicksGame);
                }
            }
        }

        // Player controls can change while paused, before the next control refresh.
        internal void ReleaseColonist(Pawn pawn, string reason)
        {
            BrainPawnState state = BrainControl.StateOf(pawn);
            if (state?.Controlled == true && ControlTable.SeatOf(pawn) == Seat.Colonist)
            {
                Release(state, reason);
            }
        }

        public override void GameComponentTick()
        {
            BrainSettings settings = BrainControl.Settings;
            IDecisionSource next = ResolveSource(settings, out sourceStatus);
            if (next != source && controlled.Count > 0)
            {
                ReleaseAll(next == null ? "the brain stopped: " + sourceStatus : "the decision source changed");
            }

            source = next;
            if (source == null)
            {
                return;
            }

            int tick = Find.TickManager.TicksGame;
            meter.BeginTick(tick);
            long start = BudgetMeter.Now();
            bool deciding = false;
            ReplayHooks.BeginAfterPawns();
            try
            {
                RefreshControl(settings, tick);
                AfterTick(tick);
                meter.AddSince(BudgetPart.Control, start);

                deciding = true;
                DecideRounds(tick);
                failedTicks = 0;
            }
            catch (Exception e)
            {
                string stage = deciding ? "decisions" : "control";
                Log.ErrorOnce($"[SmarterCombatAI] The {stage} step failed: {e}", deciding ? 0x5CA0002 : 0x5CA0001);
                if (++failedTicks >= MaxFailedTicks)
                    PauseControl();
            }
            finally
            {
                ReplayHooks.EndAfterPawns();
                meter.EndTick();
            }
        }

        private void PauseControl()
        {
            pausedSource = source;
            pauseReason = "SCAModelFailed".Translate();
            sourceStatus = pauseReason;
            source = null;
            ReleaseAll(pauseReason);
            Messages.Message(pauseReason, MessageTypeDefOf.NegativeEvent);
        }

        internal string FailureFor(IDecisionSource candidate) => candidate == pausedSource ? pauseReason : null;

        // Called on the game thread, including when collecting an error from a worker.
        internal void DecisionFailed(BrainPawnState state, string stage, Exception error)
        {
            state.RetryDecisionAt = Find.TickManager.TicksGame + DecisionRetryDelay;
            Log.ErrorOnce($"[SmarterCombatAI] Failed to {stage} for {state.Pawn}: {error}", state.Pawn.thingIDNumber ^ 0x5CA0003);
            BrainTrace.Simple(TraceKind.Error, state.Pawn, stage, note: error.Message);
            if (state.Controlled)
                Release(state, "decision failed");
        }

        public override void GameComponentOnGUI()
        {
            if (SmarterCombatAIMod.Settings.BudgetReadout && Event.current.type == EventType.Repaint)
            {
                BudgetReadout.Draw(this);
            }
        }

        /// <summary>Hands every driven pawn back to the vanilla AI.</summary>
        public void ReleaseAll(string reason)
        {
            asyncGeneration = Interlocked.Increment(ref lastAsyncGeneration);
            for (int i = controlled.Count - 1; i >= 0; i--)
            {
                Release(controlled[i], reason);
            }
        }

        private const float HazardNearCells = 3f;

        private IDecisionSource ResolveSource(BrainSettings settings, out string status)
        {
            if (!settings.Enabled)
            {
                status = "SCABrainOff".Translate();
                return null;
            }

            IDecisionSource candidate = SourceOverride;
            if (candidate != null)
            {
                status = "SCATestSourceActive".Translate(candidate.Name);
            }
            else if (settings.DebugDecisionSource && Prefs.DevMode)
            {
                candidate = debugRule;
                status = "SCADebugRuleActive".Translate();
            }
            else
            {
                candidate = ModelHost.Source;
                status = ModelHost.Source?.DecidesStatus ?? ModelHost.Status;
            }

            if (candidate != null && candidate == pausedSource)
            {
                status = pauseReason;
                return null;
            }

            if (candidate != Source)
            {
                failedTicks = 0;
                pausedSource = null;
                pauseReason = null;
            }
            return candidate;
        }

        // ---- 1. Who the brain drives ----------------------------------------------------------

        private void RefreshControl(BrainSettings settings, int tick)
        {
            float threatScale = Find.Storyteller?.difficulty?.threatScale ?? 1f;
            if (lastEnemyTier != settings.EnemyTier
                || lastPlayerTier != settings.PlayerSideTier
                || lastFloorTicks != settings.DecisionFloorTicks
                || lastScaleHuman != settings.ScaleHumanSkillWithStats
                || lastThreatScale != threatScale)
            {
                lastEnemyTier = settings.EnemyTier;
                lastPlayerTier = settings.PlayerSideTier;
                lastFloorTicks = settings.DecisionFloorTicks;
                lastScaleHuman = settings.ScaleHumanSkillWithStats;
                lastThreatScale = threatScale;
                tierVersion++;
            }

            List<Map> maps = Find.Maps;
            for (int m = 0; m < maps.Count; m++)
            {
                fightGapMap = null;
                threatMap = null;
                activeThreatBySide.Clear();
                activeThreatsPopulated.Clear();
                lordSummaryById.Clear();
                scan.Clear();
                IReadOnlyList<Pawn> pawns = maps[m].mapPawns.AllPawnsSpawned;
                for (int i = 0; i < pawns.Count; i++)
                {
                    if (Coverage.TrackedRace(pawns[i].def))
                    {
                        scan.Add(pawns[i]);
                    }
                }
                for (int i = 0; i < scan.Count; i++)
                {
                    Refresh(scan[i], settings, tick);
                }
            }

            for (int i = controlled.Count - 1; i >= 0; i--)
            {
                BrainPawnState state = controlled[i];
                Pawn pawn = state.Pawn;
                if (state.SeenTick != tick && (!Flying.Contains(pawn) || pawn.Dead || pawn.Destroyed))
                {
                    Flying.Remove(pawn);
                    Release(state, "left the map");
                }
            }
        }

        private void Refresh(Pawn pawn, BrainSettings settings, int tick)
        {
            CompBrainPawn comp = pawn?.GetComp<CompBrainPawn>();
            if (comp == null)
            {
                return;
            }

            BrainPawnState state = comp.State;
            state.SeenTick = tick;
            if (tick < state.RetryDecisionAt)
                return;

            bool wants = Wants(pawn, comp, state, settings, tick, out string reason);
            if (wants && !state.Controlled)
            {
                Take(state);
            }
            else if (!wants && state.Controlled)
            {
                Release(state, reason);
            }
            else if (state.Controlled)
            {
                if (state.TierVersion != tierVersion || tick < state.TierTick || tick - state.TierTick >= TierRecheckTicks)
                {
                    state.Tier = BrainControl.Tier(pawn, state.Tier);
                    state.TierTick = tick;
                    state.TierVersion = tierVersion;
                }
            }
        }

        private bool Wants(Pawn pawn, CompBrainPawn comp, BrainPawnState state, BrainSettings settings, int tick, out string reason)
        {
            Seat seat = ControlTable.SeatOf(pawn);
            bool enabled = DemoMatch.Active?.Controls(pawn) ?? ControlTable.SeatEnabled(seat, settings);
            if (!enabled || (seat == Seat.Colonist && !comp.OptIn))
            {
                reason = "its seat is off";
                state.CombatReason = CombatReason.None;
                return false;
            }

            if (pawn.Dead || pawn.Downed)
            {
                reason = "it is down";
                state.CombatReason = CombatReason.None;
                return false;
            }

            CompCanBeDormant dormant = pawn.TryGetComp<CompCanBeDormant>();
            if (dormant != null && !dormant.Awake)
            {
                reason = "it is dormant";
                state.CombatReason = CombatReason.None;
                return false;
            }

            if (!ThinkNode_ConditionalBrainControlled.Supports(pawn.thinker?.MainThinkTree))
            {
                reason = "its job tree has no combat hook";
                state.CombatReason = CombatReason.None;
                return false;
            }

            DutyControl control = ControlTable.ForPawn(pawn);
            if (!control.Controlled)
            {
                reason = "its Lord toil or duty stays with the game";
                state.CombatReason = CombatReason.None;
                return false;
            }

            if (seat == Seat.Colonist && pawn.WorkTagIsDisabled(WorkTags.Violent))
            {
                reason = "it is incapable of violence";
                state.CombatReason = CombatReason.None;
                return false;
            }

            if (pawn.Drafted && pawn.Faction.IsPlayer)
            {
                state.CombatReason = CombatReason.None;
                reason = "paused while drafted";
                return false;
            }

            bool useLocalGate = control.EngagementMode != LocalEngagementMode.None
                && DemoMatch.Active == null && !LiveCombatReplay.Enabled;
            if (useLocalGate)
            {
                state.CombatReason = EvaluateLocalEngagement(pawn, control, tick, settings.EngagementMemoryTicks);
                if (state.CombatReason == CombatReason.None)
                {
                    reason = "waiting for local engagement";
                    return false;
                }
            }
            else if (HasActiveThreatForSide(pawn.Map, pawn.Faction, tick, settings.EngagementMemoryTicks))
            {
                state.CombatReason = CombatReason.ThreatOnMap;
            }
            else
            {
                var signals = new CombatSignals
                {
                    SeatGate = true,
                    NearestThreatDistance = float.PositiveInfinity,
                    TargetedByThreat = false,
                    TicksSinceHarmed = tick - pawn.mindState.lastHarmTick,
                    TicksSinceAttacked = tick - pawn.mindState.lastAttackTargetTick,
                };
                state.CombatReason = InCombatRule.Evaluate(signals, settings.EngagementMemoryTicks);
            }

            if (state.CombatReason == CombatReason.None)
            {
                reason = "it left combat";
                return false;
            }

            if (!Covered(pawn, state, tick))
            {
                reason = "its " + state.CoverageGap + " is outside what the brain trained on";
                return false;
            }

            Pawn uncovered = FindFightGap(pawn, tick, settings);
            if (uncovered != null)
            {
                ReportFightGap(pawn, uncovered, tick, settings.EngagementMemoryTicks);
                reason = "its fight has the " + (uncovered.HostileTo(pawn.Faction) ? "enemy " : "ally ") + uncovered.LabelShort + " ("
                         + Coverage.CachedGapOf(uncovered, tick, CoverageRecheckTicks) + "), outside what the brain trained on";
                return false;
            }

            reason = null;
            return true;
        }

        private bool HasActiveThreatForSide(Map map, Faction faction, int tick, int engagementMemoryTicks)
        {
            if (map == null || faction == null)
            {
                return false;
            }

            EnsureThreatCache(map, tick);
            if (activeThreatBySide.TryGetValue(faction, out bool cached))
            {
                return cached;
            }

            bool has = CombatSense.HasActiveThreat(map, faction, tick, engagementMemoryTicks);
            activeThreatBySide[faction] = has;
            return has;
        }

        private void EnsureThreatCache(Map map, int tick)
        {
            if (threatMap != map || threatTick != tick)
            {
                threatMap = map;
                threatTick = tick;
                activeThreatBySide.Clear();
                activeThreatsPopulated.Clear();
                lordSummaryById.Clear();
            }
        }

        private List<Thing> GetActiveThreatsForSide(Map map, Faction faction, int tick, int engagementMemoryTicks)
        {
            EnsureThreatCache(map, tick);
            if (!activeThreatsBySide.TryGetValue(faction, out List<Thing> threats))
            {
                threats = new List<Thing>(16);
                activeThreatsBySide[faction] = threats;
            }

            if (activeThreatsPopulated.Add(faction))
            {
                CombatSense.CollectActiveThreats(map, faction, tick, engagementMemoryTicks, threats);
                activeThreatBySide[faction] = threats.Count > 0;
            }

            return threats;
        }

        private LordEngagementSummary GetLordEngagementSummary(Lord lord, List<Thing> threats, int tick)
        {
            if (lord == null)
            {
                return new LordEngagementSummary
                {
                    MinTicksSinceHarmed = int.MaxValue,
                    MinTicksSinceAttacked = int.MaxValue,
                };
            }

            if (lordSummaryById.TryGetValue(lord.loadID, out LordEngagementSummary cached))
            {
                return cached;
            }

            var summary = new LordEngagementSummary
            {
                MinTicksSinceHarmed = int.MaxValue,
                MinTicksSinceAttacked = int.MaxValue,
            };

            List<Pawn> owned = lord.ownedPawns;
            for (int i = 0; i < owned.Count; i++)
            {
                Pawn member = owned[i];
                if (member == null || !member.Spawned || member.Dead || member.mindState == null)
                {
                    continue;
                }

                int sinceHarmed = tick - member.mindState.lastHarmTick;
                if (sinceHarmed >= 0 && sinceHarmed < summary.MinTicksSinceHarmed)
                {
                    summary.MinTicksSinceHarmed = sinceHarmed;
                }

                if (!CrewsOverheadMortar(member))
                {
                    int sinceAttacked = tick - member.mindState.lastAttackTargetTick;
                    if (sinceAttacked >= 0 && sinceAttacked < summary.MinTicksSinceAttacked)
                    {
                        summary.MinTicksSinceAttacked = sinceAttacked;
                    }
                }
            }

            for (int i = 0; i < threats.Count; i++)
            {
                if (CombatSense.TargetsAnyInLord(threats[i], lord))
                {
                    summary.AnyTargeted = true;
                    break;
                }
            }

            lordSummaryById[lord.loadID] = summary;
            return summary;
        }

        private static bool CrewsOverheadMortar(Pawn pawn)
        {
            Building_Turret turret = MountOrders.CrewedTurret(pawn);
            return turret != null && (MountOrders.IsMortar(turret) || MountOrders.TurretProjectileOverhead(turret));
        }

        private CombatReason EvaluateLocalEngagement(Pawn pawn, DutyControl control, int tick, int engagementMemoryTicks)
        {
            Map map = pawn.Map;
            Faction faction = pawn.Faction;
            if (map == null || faction == null)
            {
                return CombatReason.None;
            }

            List<Thing> threats = GetActiveThreatsForSide(map, faction, tick, engagementMemoryTicks);
            IntVec3 anchor = control.HasArea ? control.AreaCenter : pawn.Position;
            IntVec3 pawnPos = pawn.Position;
            float nearestAnchorSq = float.PositiveInfinity;
            float nearestPawnSq = float.PositiveInfinity;
            bool pawnTargeted = false;

            for (int i = 0; i < threats.Count; i++)
            {
                Thing threat = threats[i];
                float anchorSq = (threat.Position - anchor).LengthHorizontalSquared;
                if (anchorSq < nearestAnchorSq)
                {
                    nearestAnchorSq = anchorSq;
                }

                float pawnSq = (threat.Position - pawnPos).LengthHorizontalSquared;
                if (pawnSq < nearestPawnSq)
                {
                    nearestPawnSq = pawnSq;
                }

                if (!pawnTargeted && CombatSense.Targets(threat, pawn))
                {
                    pawnTargeted = true;
                }
            }

            LordEngagementSummary summary = GetLordEngagementSummary(pawn.GetLord(), threats, tick);
            var signals = new LocalEngagementSignals
            {
                Mode = control.EngagementMode,
                NearestThreatToAnchor = float.IsPositiveInfinity(nearestAnchorSq) ? float.PositiveInfinity : Mathf.Sqrt(nearestAnchorSq),
                NearestThreatToPawn = float.IsPositiveInfinity(nearestPawnSq) ? float.PositiveInfinity : Mathf.Sqrt(nearestPawnSq),
                EngageRadius = control.LocalEngageRadius,
                SquadTargeted = summary.AnyTargeted,
                MinSquadTicksSinceHarmed = summary.MinTicksSinceHarmed,
                MinSquadTicksSinceAttacked = summary.MinTicksSinceAttacked,
                PawnTargeted = pawnTargeted,
                PawnTicksSinceHarmed = pawn.mindState != null ? tick - pawn.mindState.lastHarmTick : int.MaxValue,
                PawnTicksSinceAttacked = pawn.mindState != null && !CrewsOverheadMortar(pawn)
                    ? tick - pawn.mindState.lastAttackTargetTick
                    : int.MaxValue,
            };
            return RaidControlRules.Evaluate(signals, engagementMemoryTicks);
        }

        // The first uncovered pawn hostile to the pawn's side on its map, once per side and tick.
        internal Pawn FindFightGap(Pawn pawn, int tick, BrainSettings settings)
        {
            Map map = pawn.Map;
            Faction faction = pawn.Faction;
            if (fightGapMap != map || fightGapTick != tick)
            {
                fightGapMap = map;
                fightGapTick = tick;
                fightGapBySide.Clear();
            }

            if (fightGapBySide.TryGetValue(faction, out Pawn found))
            {
                return found;
            }

            int mapId = map.uniqueID;
            if (!uncoveredCacheByMap.TryGetValue(mapId, out UncoveredMapCache uncoveredCache))
            {
                uncoveredCache = new UncoveredMapCache();
                uncoveredCacheByMap[mapId] = uncoveredCache;
            }

            if (uncoveredCache.Version != uncoveredScanVersion
                || tick < uncoveredCache.Tick
                || tick - uncoveredCache.Tick >= UncoveredScanIntervalTicks)
            {
                uncoveredCache.Pawns.Clear();
                IReadOnlyList<Pawn> all = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < all.Count; i++)
                {
                    Pawn other = all[i];
                    if (Coverage.CachedGapOf(other, tick, CoverageRecheckTicks).Length > 0)
                    {
                        uncoveredCache.Pawns.Add(other);
                    }
                }

                uncoveredCache.Version = uncoveredScanVersion;
                uncoveredCache.Tick = tick;
            }

            List<Pawn> uncoveredList = uncoveredCache.Pawns;

            // Only active hostile combatants count as enemy fight gaps: peaceful colony animals,
            // non-combat worker mechs, fogged ancient-danger pawns, dormant clusters, and downed
            // enemies do not push a side back to vanilla AI.
            found = null;
            for (int i = 0; i < uncoveredList.Count && found == null; i++)
            {
                Pawn other = uncoveredList[i];
                if (other.Spawned && !other.Destroyed
                    && CombatSense.IsActiveHostileCombatant(other, faction, tick, settings.EngagementMemoryTicks))
                {
                    found = other;
                }
            }

            for (int i = 0; i < uncoveredList.Count && found == null && !settings.AllowUncoveredAllies; i++)
            {
                Pawn other = uncoveredList[i];
                if (other != pawn && other.Spawned && !other.Destroyed
                    && Coverage.OwnSide(other, faction) && CombatSense.Engaged(other, tick, settings.EngagementMemoryTicks))
                {
                    found = other;
                }
            }

            fightGapBySide[faction] = found;
            return found;
        }

        private void ReportFightGap(Pawn pawn, Pawn found, int tick, int engagementMemoryTicks)
        {
            // Once per fight: a side's fight ends once no uncovered pawn was seen for the engagement memory.
            Faction faction = pawn.Faction;
            Map map = pawn.Map;
            var key = new FightKey(map.uniqueID, faction.loadID);
            if (!loggedFightGaps.TryGetValue(key, out int lastSeen) || tick - lastSeen > engagementMemoryTicks)
            {
                string role = found.HostileTo(faction) ? "enemy " : "ally ";
                string gap = Coverage.CachedGapOf(found, tick, CoverageRecheckTicks);
                Log.Message("[SmarterCombatAI] The squads of " + faction.Name + " on " + map + " go to the vanilla AI: their fight has the " + role
                            + found.LabelShort + " (" + gap + "), outside what the brain trained on. They come back once it is gone.");
                BrainTrace.Simple(TraceKind.Fallback, pawn, "fight " + role.Trim(), found, gap);
            }

            loggedFightGaps[key] = tick;
        }

        private static bool Covered(Pawn pawn, BrainPawnState state, int tick)
        {
            string gap = Coverage.CachedGapOf(pawn, tick, CoverageRecheckTicks);
            if (gap.Length == 0)
            {
                return true;
            }

            if (state.LoggedGap != state.CoverageGap)
            {
                state.LoggedGap = state.CoverageGap;
                Log.Message("[SmarterCombatAI] " + pawn.LabelShort + " (" + pawn.thingIDNumber + ") stays with the vanilla AI: its "
                            + state.CoverageGap + " is outside what the brain trained on.");
                BrainTrace.Simple(TraceKind.Fallback, pawn, state.CoverageGap);
            }

            return false;
        }

        private void Take(BrainPawnState state)
        {
            Pawn pawn = state.Pawn;
            state.Controlled = true;
            ControlledCount++;
            controlled.Add(state);
            state.ClearIntent();
            state.Clock.Reset();
            state.Tier = BrainControl.Tier(pawn);
            state.TierTick = Find.TickManager?.TicksGame ?? 0;
            state.TierVersion = tierVersion;
            state.TeamKey = pawn.Faction?.loadID ?? -1;
            state.EffectSignature = CombatSense.EffectSignature(pawn);
            state.LastMeleeThreatId = pawn.mindState.meleeThreat?.thingIDNumber ?? -1;
            state.AbilityCount = -1;
            state.AbilityCooldownDirty = true;
            PollAbilities(state);
            BrainTrace.Simple(TraceKind.Take, pawn, state.CombatReason.ToString());

            // A pawn without a job of the brain's tree thinks now. For undrafted colony pawns,
            // interrupt peacetime work or sleep (ThinkNode_ConditionalMustKeepLyingDown sits
            // above Humanlike_PostMentalState) so they jump into combat immediately.
            if (pawn.jobs != null && !Actuator.RunsInsertJob(pawn) && !Actuator.PlayerOrderActive(pawn))
            {
                if (pawn.Faction.IsPlayer && !pawn.Drafted)
                {
                    pawn.jobs.ClearQueuedJobs(canReturnToPool: true);
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
                }
                else
                {
                    pawn.jobs.CheckForJobOverride();
                }
            }
        }

        private void Release(BrainPawnState state, string reason)
        {
            Pawn pawn = state.Pawn;
            state.Controlled = false;
            state.PendingDecision = null;
            ControlledCount--;
            controlled.Remove(state);
            bool intentJob = Actuator.RunsIntentJob(pawn);
            Building_Turret mannedTurret = state.Intent.Kind == IntentKind.ManTurret
                ? state.Intent.Target.Thing as Building_Turret
                : null;
            if (state.CarryTakee != null && pawn.carryTracker?.CarriedThing == state.CarryTakee)
            {
                pawn.carryTracker.TryDropCarriedThing(pawn.Position, ThingPlaceMode.Near, out _);
            }

            ShelteredWork.Exit(state, interruptJob: false);
            state.ClearIntent();
            state.Clock.DropEvents();
            BrainTrace.Simple(TraceKind.Release, pawn, reason ?? "");

            if (mannedTurret != null)
            {
                Actuator.EndManning(pawn, mannedTurret);
            }

            // The vanilla AI starts its own job at once; any other job (a player order, a melee
            // reaction, a drug) runs on under the vanilla AI.
            if (intentJob && pawn.Spawned && !pawn.Dead && pawn.jobs != null)
            {
                pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
            }
        }

        // ---- 2. The decision events ------------------------------------------------------------

        private void AfterTick(int tick)
        {
            // A path failure fails a walking intent whose job was current at the last refresh, or a ManTurret intent.
            for (int i = 0; i < pathFailures.Count; i++)
            {
                BrainPawnState state = pathFailures[i];
                if (state.Controlled && ((state.IntentJobId >= 0 && Walks(state.Intent)) || state.Intent.Kind == IntentKind.ManTurret))
                {
                    Actuator.FailIntent(state);
                }
            }

            pathFailures.Clear();
            for (int i = 0; i < controlled.Count; i++)
            {
                BrainPawnState state = controlled[i];
                Pawn pawn = state.Pawn;
                if (!pawn.Spawned)
                {
                    continue;
                }

                if (state.Intent.Kind == IntentKind.Attack && !state.IntentFailed && TargetGone(state.Intent.Target.Thing))
                {
                    Actuator.FailIntent(state);
                    Notify(state, DecisionEvent.TargetDown, tick);
                }

                RefreshManning(state, tick);

                // The brain's Wear or swap ended, done or failed: the pawn decides at once (rwsim GearDone).
                if (state.GearJobId >= 0 && GearOrders.CurrentOrQueued(pawn, state.GearJobId) == null)
                {
                    state.GearJobId = -1;
                    Notify(state, DecisionEvent.GearDone, tick);
                }

                if (state.IntentFailed && !state.FailureNoticed)
                {
                    state.FailureNoticed = true;
                    Notify(state, DecisionEvent.IntentFailed, tick);
                }

                int effects = CombatSense.EffectSignature(pawn);
                if (effects != state.EffectSignature)
                {
                    state.EffectSignature = effects;
                    Notify(state, DecisionEvent.EffectChanged, tick);
                }

                if (PollAbilities(state))
                {
                    Notify(state, DecisionEvent.AbilityReady, tick);
                }

                Pawn threat = pawn.mindState.meleeThreat;
                if (threat != null && threat.thingIDNumber != state.LastMeleeThreatId)
                {
                    state.LastMeleeThreatId = threat.thingIDNumber;
                    Notify(state, DecisionEvent.MeleeThreat, tick);
                }

                StepCarryOrder(state);
                ShelteredWork.RefreshPawn(state, tick);
                state.IntentJobId = Actuator.RunsIntentJob(pawn) ? pawn.CurJob.loadID : -1;
            }

            WatchHazards(tick);
        }

        private static bool Walks(BrainIntent intent)
        {
            return intent.Kind == IntentKind.Move || intent.Kind == IntentKind.Attack && intent.Verb != null && intent.Verb.verbProps.IsMeleeAttack;
        }

        private static bool TargetGone(Thing target)
        {
            return target != null && (target.Destroyed || !target.Spawned || target is Pawn victim && (victim.Dead || victim.Downed));
        }

        // Whether a covered ability came off cooldown since the last check (rwsim AbilityReady).
        private static bool PollAbilities(BrainPawnState state)
        {
            List<Ability> abilities = state.Pawn.abilities?.AllAbilitiesForReading;
            int count = abilities?.Count ?? 0;
            if (state.CoolingMask == 0 && !state.AbilityCooldownDirty && state.AbilityCount == count)
            {
                return false;
            }

            state.AbilityCooldownDirty = false;
            int cooling = 0;
            for (int i = 0; i < count && i < 32; i++)
            {
                if (abilities[i].OnCooldown)
                {
                    cooling |= 1 << i;
                }
            }

            bool ready = state.AbilityCount == count && (state.CoolingMask & ~cooling) != 0;
            state.AbilityCount = count;
            state.CoolingMask = cooling;
            return ready;
        }

        // The carry order's Drop (rwsim carry_order_step): once the queued move has ended, a
        // carrier standing on its cell with the teammate in its hands puts it down there.
        private static void StepCarryOrder(BrainPawnState state)
        {
            if (state.CarryTakee == null)
            {
                return;
            }

            Pawn pawn = state.Pawn;
            if (pawn.CurJob != null && pawn.CurJob.loadID == state.CarryMoveJobId || QueuedJob(pawn, state.CarryMoveJobId))
            {
                return;
            }

            if (pawn.Position == state.CarryDestination && pawn.carryTracker?.CarriedThing == state.CarryTakee)
            {
                pawn.carryTracker.TryDropCarriedThing(pawn.Position, ThingPlaceMode.Near, out _);
            }

            state.CarryTakee = null;
            state.CarryDestination = IntVec3.Invalid;
            state.CarryMoveJobId = -1;
        }

        private static bool QueuedJob(Pawn pawn, int loadId)
        {
            JobQueue queue = pawn.jobs?.jobQueue;
            if (queue == null)
            {
                return false;
            }

            for (int i = 0; i < queue.Count; i++)
            {
                if (queue[i].job.loadID == loadId)
                {
                    return true;
                }
            }

            return false;
        }

        private Hazard HazardOf(Thing exploder)
        {
            for (int i = 0; i < hazards.Count; i++)
            {
                if (hazards[i].Exploder == exploder)
                {
                    return hazards[i];
                }
            }

            float radius = exploder is Projectile ? exploder.def.projectile?.explosionRadius ?? 0f : exploder.TryGetComp<CompExplosive>()?.ExplosiveRadius() ?? 0f;
            var hazard = new Hazard { Exploder = exploder, Reach = radius + HazardNearCells };
            hazards.Add(hazard);
            return hazard;
        }

        private void WatchHazards(int tick)
        {
            for (int h = hazards.Count - 1; h >= 0; h--)
            {
                Hazard hazard = hazards[h];
                Thing exploder = hazard.Exploder;
                if (exploder.Destroyed || !exploder.Spawned)
                {
                    hazards.RemoveAt(h);
                    continue;
                }

                for (int i = 0; i < controlled.Count; i++)
                {
                    BrainPawnState state = controlled[i];
                    Pawn pawn = state.Pawn;
                    if (pawn.Map == exploder.Map && !hazard.Notified.Contains(state) && pawn.Position.InHorDistOf(exploder.Position, hazard.Reach))
                    {
                        hazard.Notified.Add(state);
                        Notify(state, DecisionEvent.Hazard, tick);
                    }
                }
            }
        }

        private static void Notify(BrainPawnState state, DecisionEvent decisionEvent, int tick)
        {
            // A lost mount and a finished gear job leave the pawn idle: it decides at once.
            bool atOnce = decisionEvent == DecisionEvent.TurretLost || decisionEvent == DecisionEvent.GearDone;
            state.Clock.Notify(tick, atOnce ? 0 : state.Tier.ReactionTicks);
            BrainTrace.Simple(TraceKind.Event, state.Pawn, decisionEvent.ToString());
        }

        // Watches a pawn manning an emplacement for shot, reload, threat, damage, and loss events
        // (rwsim env.cpp refresh_manning). Loss wakes the pawn immediately (reactionTicks = 0).
        private static void RefreshManning(BrainPawnState state, int tick)
        {
            if (state.Intent.Kind != IntentKind.ManTurret)
            {
                state.MountId = -1;
                return;
            }

            Pawn pawn = state.Pawn;
            Building_Turret turret = state.Intent.Target.Thing as Building_Turret;
            if (turret == null || turret.Destroyed || !turret.Spawned)
            {
                Actuator.SetIntent(state, BrainIntent.Idle(), tick);
                Notify(state, DecisionEvent.TurretLost, tick);
                state.MountId = -1;
                return;
            }

            bool reloading = MountOrders.TurretCrewReloading(pawn, turret);
            if (turret.LastAttackTargetTick == tick)
            {
                Notify(state, DecisionEvent.TurretFired, tick);
            }

            if (state.IntentFailed || !MountOrders.CanCrewTurret(pawn, turret)
                || (!reloading && !MountOrders.TurretHasSupply(pawn, turret)))
            {
                Actuator.SetIntent(state, BrainIntent.Idle(), tick);
                Notify(state, DecisionEvent.TurretLost, tick);
                state.MountId = -1;
                return;
            }

            bool sameMount = state.MountId == turret.thingIDNumber;
            bool threatened = MountOrders.TurretCrewThreatened(pawn, turret);
            if (reloading && (!sameMount || !state.MountReloading))
            {
                Notify(state, DecisionEvent.TurretReloading, tick);
            }

            if (threatened && (!sameMount || !state.MountThreatened))
            {
                Notify(state, DecisionEvent.TurretThreat, tick);
            }

            if (sameMount && turret.HitPoints < state.MountHp)
            {
                Notify(state, DecisionEvent.TurretDamaged, tick);
            }

            state.MountId = turret.thingIDNumber;
            state.MountHp = turret.HitPoints;
            state.MountReloading = reloading;
            state.MountThreatened = threatened;
        }

        // ---- 3. The decisions ------------------------------------------------------------------

        // A player order holds the pawn, except the brain's own gear order: a suiting-up pawn still
        // decides on events (rwsim Env::can_decide).
        private static bool CanDecide(BrainPawnState state)
        {
            return !state.InFlight && CanDecideNow(state);
        }

        private static bool CanDecideNow(BrainPawnState state)
        {
            Pawn pawn = state.Pawn;
            return state.Controlled && pawn.Spawned && !pawn.Dead && !pawn.Downed && !pawn.InMentalState
                   && !Actuator.PlayerOrderActive(pawn, state.GearJobId) && ControlTable.ForPawn(pawn).Controlled;
        }

        // While the brain's gear order runs the pawn has no floor and decides on events alone (rwsim collect_due).
        private static int FloorTicks(BrainPawnState state) => state.GearJobId >= 0 ? int.MaxValue : state.Tier.DecisionFloorTicks;

        // A new Idle, Move or Attack ends the brain's gear order, as a player's order ends a Wear or a
        // swap (rwsim Env::apply_intent); only Continue keeps it. The director wakes the pawn when it sees the job end.
        private static void EndGearOrder(BrainPawnState state)
        {
            if (state.GearJobId >= 0)
            {
                GearOrders.EndOrderedJob(state.Pawn, state.GearJobId);
            }
        }

        private void DecideRounds(int tick)
        {
            ModelDecisionSource modelSource = source as ModelDecisionSource;
            if (modelSource != null)
            {
                modelSource.DrainCompleted(tick, asyncGeneration, CanDecideNow, Apply);
            }

            bool useAsync = modelSource != null && !LiveCombatReplay.Enabled;
            int tickBudget = DecisionRounds<BrainPawnState>.DecisionsPerTick;

            modelSource?.BeginTickBatch(tick);
            try
            {
                if (useAsync)
                {
                    modelSource.DrainPrepared(tick, asyncGeneration, CanDecideNow, meter);
                }

                rounds.BeginTick(tick, tickBudget);
                foreach (BrainPawnState state in controlled)
                {
                    rounds.Offer(state.TeamKey, state, state.Clock, FloorTicks(state), CanDecide);
                }

                if (!rounds.HasCandidates) return;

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
                    roundPawns.Clear();
                    roundDecisions.Clear();
                    for (int i = 0; i < rounds.Current.Count; i++)
                    {
                        BrainPawnState state = rounds.Current[i];
                        // An earlier round can change which orders are legal.
                        if (!CanDecide(state))
                        {
                            continue;
                        }

                        if (useAsync && CombatInspection.Watching(state.Pawn) == null)
                        {
                            context.Tick = tick;
                            context.Tier = state.Tier;
                            context.Control = ControlTable.ForPawn(state.Pawn);
                            context.Meter = meter;
                            context.Random = VerseRandom.Instance;
                            // Offload TravelFlood + CandidatePool/Generators to worker threads first;
                            // never fall through to a synchronous forward pass when workers are busy.
                            if (!modelSource.TrySubmitPrepAsync(state, context, asyncGeneration))
                            {
                                break;
                            }

                            continue;
                        }

                        BrainDecision decision = DecideOne(state, tick);
                        if (state.Controlled)
                        {
                            roundPawns.Add(state);
                            roundDecisions.Add(decision);
                        }
                    }

                    if (roundPawns.Count > 0)
                    {
                        modelSource?.EndTickBatch();
                        for (int i = 0; i < roundPawns.Count; i++)
                        {
                            Apply(roundPawns[i], roundDecisions[i], tick);
                        }

                        modelSource?.BeginTickBatch(tick);
                    }
                }
            }
            finally
            {
                modelSource?.EndTickBatch();
            }
        }

        private BrainDecision DecideOne(BrainPawnState state, int tick)
        {
            state.Clock.Decided(tick);
            context.Tick = tick;
            context.Tier = state.Tier;
            context.Control = ControlTable.ForPawn(state.Pawn);
            context.Meter = meter;
            context.Random = VerseRandom.Instance;
            meter.AddDecision();
            Rand.PushState(Gen.HashCombineInt(tick, state.Pawn.thingIDNumber));
            try
            {
                return source.Decide(state, context);
            }
            catch (Exception e)
            {
                DecisionFailed(state, "decide", e);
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
                    case ActionKind.Idle:
                        note = state.Intent.Kind == IntentKind.ManTurret ? "kept" : Intend(state, BrainIntent.Idle(), tick);
                        EndGearOrder(state);
                        break;
                    case ActionKind.Move:
                        note = Intend(state, BrainIntent.Move(decision.Cell), tick);
                        EndGearOrder(state);
                        break;
                    case ActionKind.Attack:
                        note = Intend(state, BrainIntent.Attack(decision.Target, decision.Verb, decision.AimMode), tick);
                        EndGearOrder(state);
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
            meter.AddSince(BudgetPart.Jobs, start);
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

            bool changes = !(intent.SameAs(state.Intent) && !state.IntentFailed);
            if (changes && source.IsPolicy && state.Intent.Kind != IntentKind.ManTurret
                && Discipline.SwitchRefused(state.Tier.MinSwitchTicks, state.Intent.ChangedTick, tick))
            {
                return "switch refused by the tier's discipline";
            }

            return Actuator.SetIntent(state, intent, tick) ? null : "kept";
        }

        private struct FightKey : IEquatable<FightKey>
        {
            private readonly int map;
            private readonly int faction;

            public FightKey(int map, int faction)
            {
                this.map = map;
                this.faction = faction;
            }

            public bool Equals(FightKey other) => map == other.map && faction == other.faction;

            public override bool Equals(object obj) => obj is FightKey other && Equals(other);

            public override int GetHashCode() => map * 397 ^ faction;
        }

        private sealed class Hazard
        {
            public Thing Exploder;
            public float Reach;
            public readonly List<BrainPawnState> Notified = new List<BrainPawnState>();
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
