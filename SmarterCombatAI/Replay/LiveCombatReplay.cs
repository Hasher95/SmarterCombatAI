using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Channels;
using System.Threading.Tasks;
using RimWorld;
using SmarterCombatAI.Brain.Replay;
using SmarterCombatAI.Control;
using SmarterCombatAI.Demos;
using SmarterCombatAI.Observation;
using SmarterCombatAI.Settings;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Replay
{
    /// <summary>Owns a map's optional recording from its first observed hostile pair to the observed outcome.</summary>
    public sealed class LiveCombatReplay : MapComponent
    {
        private const int SampleTicks = 30;
        private const int QuietTicks = 120;

        private static readonly List<LiveCombatReplay> Active = new List<LiveCombatReplay>();
        private readonly List<Faction> candidateFactions = new List<Faction>();
        private Session session;
        private int nextAttemptTick;

        public LiveCombatReplay(Map map) : base(map)
        {
        }

        internal static bool Enabled => SmarterCombatAIMod.Settings?.RecordCombatReplays == true;
        public static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "sca-replays");

        internal static Session Recording(Map map) => Enabled && map != null ? map.GetComponent<LiveCombatReplay>()?.session : null;

        internal static Session OnlyActiveRecording() => Enabled && Active.Count == 1 ? Active[0].session : null;

        internal static void BeforeTick(int tick)
        {
            if (!Enabled)
            {
                FinishAll("recording_disabled");
                return;
            }

            List<Map> maps = Find.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                LiveCombatReplay recorder = maps[i].GetComponent<LiveCombatReplay>();
                if (recorder?.session == null)
                {
                    recorder?.TryStart(tick);
                    continue;
                }

                recorder.session.FlushBuildingPower(tick + 1);
                recorder.session.RecordMapConditions(tick + 1);
            }
        }

        internal static void AfterTick(int tick)
        {
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                LiveCombatReplay recorder = Active[i];
                try
                {
                    recorder.Sample(tick);
                }
                catch (Exception error)
                {
                    recorder.Failed(error);
                }
            }
        }

        internal static void FinishAll(string reason)
        {
            while (Active.Count > 0)
            {
                Active[^1].Finish(reason, finalSample: false);
            }
        }

        internal static void PawnEntered(Map map)
        {
            if (map.GetComponent<LiveCombatReplay>() is { } recorder && recorder.session == null)
            {
                recorder.nextAttemptTick = 0;
            }
        }

        internal static void FinishMap(Map map) => map.GetComponent<LiveCombatReplay>()?.Finish("map_unloaded", finalSample: true);

        /// <summary>Finalizes any active recording on the map and waits for its archive file to flush.</summary>
        public static string FinishAndWaitForPath(Map map, string reason)
        {
            LiveCombatReplay recorder = map?.GetComponent<LiveCombatReplay>();
            Session active = recorder?.session;
            if (active == null) return null;
            recorder.Finish(reason, finalSample: true);
            try
            {
                active.WriterTask?.Wait(TimeSpan.FromSeconds(30));
            }
            catch (AggregateException)
            {
            }
            return active.CompletedPath;
        }

        public override void MapRemoved() => Finish("map_unloaded", finalSample: false);

        private void TryStart(int tick)
        {
            if (tick < nextAttemptTick || map == Find.CurrentMap && DemoMatch.Active?.Finished == true) return;
            nextAttemptTick = tick + SampleTicks;

            try
            {
                candidateFactions.Clear();
                foreach (Pawn pawn in map.mapPawns.AllPawnsSpawned)
                {
                    Faction faction = pawn.Faction;
                    if (Standing(pawn) && faction != null && !candidateFactions.Contains(faction))
                    {
                        candidateFactions.Add(faction);
                    }
                }

                Faction anchor = null;
                Faction opponent = null;
                Faction owner = FightClock.OwnerOf(map);
                if (owner != null && candidateFactions.Remove(owner))
                {
                    candidateFactions.Insert(0, owner);
                }

                foreach (Faction faction in candidateFactions)
                {
                    if (GenHostility.AnyHostileActiveThreatTo(map, faction, out IAttackTarget threat) && threat.Thing.Faction != null)
                    {
                        anchor = faction;
                        opponent = threat.Thing.Faction;
                        break;
                    }
                }

                if (anchor == null) return;

                string caseId = FormattableString.Invariant($"fight-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}");
                var settings = BrainControl.Settings;
                var manifest = settings.Enabled && !settings.DebugDecisionSource
                    && BrainDirector.SourceOverride?.IsPolicy != false ? ModelHost.Model?.Manifest : null;
                var capture = new Session(map, tick, anchor, opponent);
                var header = new
                {
                    Case = caseId,
                    Format = "sca-live-combat",
                    Version = 1,
                    RimWorldVersion = VersionControl.CurrentVersionStringWithRev,
                    Ruleset = capture.CombatExtended ? "combat_extended" : "vanilla",
                    TickRate = GenTicks.TicksPerRealSecond,
                    Difficulty = Find.Storyteller?.difficultyDef?.defName,
                    ThreatScale = Find.Storyteller?.difficulty?.threatScale,
                    ScaVersion = typeof(LiveCombatReplay).Assembly.GetName().Version?.ToString(),
                    Model = manifest?.Name,
                    ModelFingerprint = manifest?.Weights.Sha256,
                    ObservationSchema = manifest?.Schema.Name,
                    ObservationFingerprint = manifest?.SchemaFile.Sha256,
                    Map = ReplayState.MapIdentity(map),
                    Mods = LoadedModManager.RunningModsListForReading.Select(mod => new
                    {
                        mod.PackageId,
                        mod.Name,
                        Version = mod.ModMetaData?.ModVersion,
                        Dlc = mod.IsOfficialMod && !mod.IsCoreMod,
                    }).ToArray(),
                };

                // Opening the header precedes the first capture of any mutable combat state.
                capture.Archive = new ReplayArchive(DirectoryPath, caseId, header);
                session = capture;
                Active.Add(this);
                capture.RefreshParticipants();
                capture.Begin(tick);
            }
            catch (Exception error)
            {
                Failed(error);
            }
        }

        private void Sample(int tick)
        {
            if (session.WriterStopped)
            {
                session = null;
                Active.Remove(this);
                nextAttemptTick = tick + QuietTicks;
                return;
            }
            DemoMatch demo = map == Find.CurrentMap ? DemoMatch.Active : null;
            if (tick - session.LastSampleTick < SampleTicks && demo?.Finished != true) return;

            session.RefreshParticipants();
            session.Observe(tick);
            // A pawn can stop being a threat before the demo's win condition is decided.
            if (demo != null)
            {
                if (demo.Finished) Finish("demo_finished", finalSample: false);
                return;
            }

            if (session.StillFighting())
            {
                session.LastHostileTick = tick;
            }
            else if (tick - session.LastHostileTick >= QuietTicks)
            {
                Finish("combat_ended", finalSample: false);
            }
        }

        private void Finish(string reason, bool finalSample)
        {
            if (session == null) return;

            try
            {
                int tick = Find.TickManager?.TicksGame ?? session.LastSampleTick;
                if (finalSample && session.LastSampleTick != tick)
                {
                    session.RefreshParticipants();
                    session.Observe(tick);
                }

                session.Complete(session.Outcome(tick, reason));
                session = null;
                Active.Remove(this);
            }
            catch (Exception error)
            {
                Failed(error);
            }
        }

        internal static void CaptureFailed(Map map, Exception error) => map?.GetComponent<LiveCombatReplay>()?.Failed(error);

        private void Failed(Exception error)
        {
            Session failed = session;
            session = null;
            Active.Remove(this);
            nextAttemptTick = (Find.TickManager?.TicksGame ?? 0) + QuietTicks;
            failed?.Abort(error);
            Log.Warning("[SmarterCombatAI] Could not record combat replay: " + error.Message);
        }

        private static bool Standing(Pawn pawn) => pawn.Spawned && !pawn.Dead && !pawn.Downed && !pawn.IsPrisoner;

        internal sealed class Session
        {
            private readonly Map map;
            private readonly Faction anchor;
            private readonly Faction opponent;
            private readonly Dictionary<Pawn, (int Side, int UpdateRate)> participants = new();
            private readonly List<object> commands = new List<object>();
            private readonly List<object> observations = new List<object>();
            private readonly Channel<ReplayBatch> batches = Channel.CreateBounded<ReplayBatch>(32);
            private Task writer;
            private string completedPath;
            private object outcome;
            private int sequence;
            private ReplayState.MapConditions mapConditions;
            private readonly List<BuildingPowerChange> powerChanges = new();

            private record struct BuildingPowerChange(int ActorId, bool PowerOn, int ObservedTick);

            internal Session(Map map, int tick, Faction anchor, Faction opponent)
            {
                this.map = map;
                this.anchor = anchor;
                this.opponent = opponent;
                mapConditions = ReplayState.ReadMapConditions(map);
                LastHostileTick = tick;
                CombatExtended = CeDetector.Active;
            }

            internal ReplayArchive Archive { get; set; }
            internal bool CombatExtended { get; }
            internal int LastHostileTick { get; set; }
            internal int LastSampleTick { get; private set; }
            internal int? ApplyingDecisionSequence { get; set; }
            internal bool ApplyingBrainDecision => ApplyingDecisionSequence.HasValue;
            internal int Sequence => sequence;
            internal bool WriterStopped => writer?.IsCompleted == true;
            internal Task WriterTask => writer;
            internal string CompletedPath => completedPath;

            internal void Collect(object command)
            {
                if (WriterStopped || commands.Count >= 256) return;
                commands.Add(command);
                sequence++;
                if (commands.Count >= 256) QueueBatch();
            }

            internal void RecordUpdateRate(Pawn pawn, int updateRate)
            {
                if (!participants.TryGetValue(pawn, out var participant) || participant.UpdateRate == updateRate) return;

                participants[pawn] = (participant.Side, updateRate);
                Collect(new
                {
                    Tick = ReplayHooks.CommandTick,
                    Sequence,
                    PawnId = pawn.thingIDNumber,
                    Source = "game",
                    Kind = "updateRate",
                    Timing = "between_ticks",
                    Value = updateRate,
                });
            }

            internal void QueueBuildingPower(int actorId, bool powerOn, int observedTick) =>
                powerChanges.Add(new BuildingPowerChange(actorId, powerOn, observedTick));

            internal void FlushBuildingPower(int tick, int? actorId = null)
            {
                for (int i = 0; i < powerChanges.Count;)
                {
                    BuildingPowerChange change = powerChanges[i];
                    if (actorId.HasValue && actorId.Value != change.ActorId)
                    {
                        i++;
                        continue;
                    }

                    Collect(new
                    {
                        Tick = tick,
                        Sequence,
                        Source = "game",
                        Kind = "buildingPower",
                        Timing = "between_ticks",
                        change.ActorId,
                        change.PowerOn,
                        change.ObservedTick,
                    });
                    powerChanges.RemoveAt(i);
                }
            }

            internal void RecordMapConditions(int tick)
            {
                ReplayState.MapConditions current = ReplayState.ReadMapConditions(map);
                if (mapConditions == current) return;

                mapConditions = current;
                Collect(new
                {
                    Tick = tick,
                    Sequence,
                    Source = "game",
                    Kind = "mapConditions",
                    Timing = "between_ticks",
                    current.SkyGlow,
                    current.WeatherMoveSpeedMultiplier,
                    current.WeatherAccuracyMultiplier,
                });
            }

            internal bool Includes(Pawn pawn)
            {
                if (participants.ContainsKey(pawn)) return true;
                Faction faction = pawn.Faction;
                if (faction == null || pawn.IsPrisoner) return false;

                int? side = faction == anchor || faction.RelationKindWith(anchor) == FactionRelationKind.Ally ? 0
                    : faction == opponent || faction.HostileTo(anchor) ? 1 : null;
                if (!side.HasValue) return false;

                participants.Add(pawn, (side.Value, pawn.UpdateRateTicks));
                if (writer != null)
                {
                    Collect(new
                    {
                        Tick = ReplayHooks.CommandTick,
                        Sequence,
                        PawnId = pawn.thingIDNumber,
                        Kind = "join",
                        Source = "game",
                        Pawn = ReplayState.PawnState(pawn, side, full: true, CombatExtended),
                    });
                }
                return true;
            }

            internal void RefreshParticipants()
            {
                foreach (Pawn pawn in map.mapPawns.AllPawnsSpawned)
                {
                    if (!pawn.Dead) Includes(pawn);
                }
            }

            internal void Begin(int tick)
            {
                Faction[] factions = participants.Keys.Select(pawn => pawn.Faction).Append(anchor).Append(opponent)
                    .Where(faction => faction != null).Distinct().OrderBy(faction => faction.loadID).ToArray();
                object initial = new
                {
                    Tick = tick,
                    Map = ReplayState.MapStart(map, factions),
                    Pawns = PawnStates(true),
                    Effects = ReplayState.Effects(map),
                };
                LastSampleTick = tick;
                writer = Task.Run(() => Write(initial));
            }

            internal void Observe(int tick)
            {
                ReplayState.EffectState effects = ReplayState.Effects(map);
                observations.Add(new { Tick = tick, Pawns = PawnStates(false), effects.Projectiles,
                    effects.Explosions, effects.Fires, effects.Smoke, effects.Shields });
                LastSampleTick = tick;
                QueueBatch();
            }

            internal bool StillFighting() =>
                HasStandingFaction(anchor) && GenHostility.AnyHostileActiveThreatTo(map, anchor)
                || HasStandingFaction(opponent) && GenHostility.AnyHostileActiveThreatTo(map, opponent);

            private bool HasStandingFaction(Faction faction)
            {
                List<Pawn> pawns = map.mapPawns.PawnsInFaction(faction);
                for (int i = 0; i < pawns.Count; i++)
                {
                    if (Standing(pawns[i])) return true;
                }

                List<Thing> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial);
                for (int i = 0; i < buildings.Count; i++)
                {
                    if (buildings[i] is Building_Turret turret && turret.Faction == faction && GenHostility.IsPotentialThreat(turret))
                    {
                        return true;
                    }
                }

                return false;
            }

            internal object Outcome(int tick, string reason)
            {
                int[] standing = new int[2];
                int[] downed = new int[2];
                int[] dead = new int[2];
                int[] departed = new int[2];
                foreach (var (pawn, participant) in participants)
                {
                    int side = participant.Side;
                    if (pawn.Dead) dead[side]++;
                    else if (pawn.Downed) downed[side]++;
                    else if (pawn.MapHeld == map || BrainDirector.Flying.Contains(pawn)) standing[side]++;
                    else departed[side]++;
                }

                int? winner = standing[0] > 0 && standing[1] == 0 ? 0
                    : standing[1] > 0 && standing[0] == 0 ? 1 : null;
                return new { Tick = tick, Reason = reason, WinnerSide = winner, Standing = standing,
                    Downed = downed, Dead = dead, Departed = departed };
            }

            private record ReplayBatch(object[] Commands, object[] Observations);

            private void QueueBatch()
            {
                if (commands.Count == 0 && observations.Count == 0) return;
                var batch = new ReplayBatch(commands.ToArray(), observations.ToArray());
                if (!batches.Writer.TryWrite(batch))
                {
                    // Backpressure cannot stall the game or publish an archive with missing rows.
                    batches.Writer.TryComplete(new IOException("the local replay writer fell behind"));
                }
                commands.Clear();
                observations.Clear();
            }

            internal void Complete(object observedOutcome)
            {
                QueueBatch();
                outcome = observedOutcome;
                batches.Writer.TryComplete();
            }

            internal void Abort(Exception error)
            {
                if (writer != null)
                {
                    batches.Writer.TryComplete(error);
                }
                else
                {
                    try
                    {
                        Archive.Dispose();
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }

            // The writer receives detached values only. It never reads Verse state off the game thread.
            private async Task Write(object initial)
            {
                try
                {
                    using (Archive)
                    {
                        Archive.Begin(initial);
                        await foreach (ReplayBatch batch in batches.Reader.ReadAllAsync().ConfigureAwait(false))
                        {
                            await Archive.AppendAsync(batch.Commands, batch.Observations).ConfigureAwait(false);
                        }
                        string path = Archive.Complete(outcome);
                        completedPath = path;
                        Log.Message("[SmarterCombatAI] Saved combat replay to " + path);
                    }
                }
                catch (Exception error)
                {
                    batches.Writer.TryComplete(error);
                    Log.Warning("[SmarterCombatAI] Could not save combat replay: " + error.Message);
                }
            }

            private object[] PawnStates(bool full) => participants.Select(entry =>
                ReplayState.PawnState(entry.Key, entry.Value.Side, full, CombatExtended)).ToArray();
        }
    }
}
