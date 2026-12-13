using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using SmarterCombatAI.Settings;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Immutable per-tick map grid snapshot captured once per tick on the main thread (via
    /// Buffer.MemoryCopy on PathGrid/AvoidGrid and copy-on-write on MapGeometryMirror) so
    /// background worker threads can run TravelFlood and CandidateStage with zero data races.
    /// </summary>
    internal sealed class MapTickSnapshot
    {
        public int MapUniqueId = -1;
        public int Tick = -1;
        public int SizeX;
        public int SizeZ;
        public int Cells;
        public GeometrySnapshot Geometry;
        public int[] NormalPathGrid;
        public int[] FencePathGrid;
        public byte[] AvoidGrid;
        public bool HasMapAvoidGrid;
        public int[] StandingPawnCells = new int[256];
        public int[] StandingPawnIds = new int[256];
        public int StandingPawnCount;

        public unsafe void Capture(Map map, int tick)
        {
            int w = map.Size.x;
            int h = map.Size.z;
            int cells = w * h;
            if (Cells != cells)
            {
                SizeX = w;
                SizeZ = h;
                Cells = cells;
                NormalPathGrid = new int[cells];
                FencePathGrid = new int[cells];
                AvoidGrid = new byte[cells];
            }

            MapUniqueId = map.uniqueID;
            Tick = tick;
            Geometry = MapGeometryMirror.For(map).GetGeometrySnapshot();

            long intBytes = (long)cells * sizeof(int);
            void* srcNormal = NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(map.pathing.Normal.pathGrid.Grid_Unsafe);
            void* srcFence = NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(map.pathing.FenceBlocked.pathGrid.Grid_Unsafe);
            fixed (int* dstNormal = NormalPathGrid, dstFence = FencePathGrid)
            {
                Buffer.MemoryCopy(srcNormal, dstNormal, intBytes, intBytes);
                Buffer.MemoryCopy(srcFence, dstFence, intBytes, intBytes);
            }

            AvoidGrid mapAvoid = map.avoidGrid;
            if (mapAvoid != null)
            {
                HasMapAvoidGrid = true;
                NativeArray<byte>.ReadOnly avoidNative = mapAvoid.Grid;
                void* srcAvoid = NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(avoidNative);
                fixed (byte* dstAvoid = AvoidGrid)
                {
                    Buffer.MemoryCopy(srcAvoid, dstAvoid, cells, cells);
                }
            }
            else
            {
                HasMapAvoidGrid = false;
            }

            StandingPawnCount = 0;
            List<Thing> pawns = map.listerThings.ThingsInGroup(ThingRequestGroup.Pawn);
            for (int i = 0; i < pawns.Count; i++)
            {
                if (!(pawns[i] is Pawn p) || !p.Spawned || p.Dead || p.Downed)
                {
                    continue;
                }

                IntVec2 size = p.def.size;
                int pid = p.thingIDNumber;
                if (size.x == 1 && size.z == 1)
                {
                    IntVec3 pos = p.Position;
                    if ((uint)pos.x < (uint)w && (uint)pos.z < (uint)h)
                    {
                        AddStandingPawnCell(pos.z * w + pos.x, pid);
                    }
                }
                else
                {
                    CellRect rect = p.OccupiedRect();
                    int minX = Math.Max(0, rect.minX);
                    int maxX = Math.Min(w - 1, rect.maxX);
                    int minZ = Math.Max(0, rect.minZ);
                    int maxZ = Math.Min(h - 1, rect.maxZ);
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        int row = z * w;
                        for (int x = minX; x <= maxX; x++)
                        {
                            AddStandingPawnCell(row + x, pid);
                        }
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddStandingPawnCell(int cellIdx, int pawnId)
        {
            if (StandingPawnCount == StandingPawnCells.Length)
            {
                int nextLen = StandingPawnCells.Length * 2;
                Array.Resize(ref StandingPawnCells, nextLen);
                Array.Resize(ref StandingPawnIds, nextLen);
            }

            StandingPawnCells[StandingPawnCount] = cellIdx;
            StandingPawnIds[StandingPawnCount] = pawnId;
            StandingPawnCount++;
        }
    }

    /// <summary>Ring buffer of per-tick map snapshots (one capture per map per tick, zero overwrite of in-flight workers).</summary>
    internal sealed class MapTickSnapshotPool
    {
        private const int RingSize = 4;
        private readonly MapTickSnapshot[] ring = new MapTickSnapshot[RingSize];
        private int lastMapId = -1;
        private int lastTick = -1;
        private int cursor = -1;

        public MapTickSnapshotPool()
        {
            for (int i = 0; i < RingSize; i++)
            {
                ring[i] = new MapTickSnapshot();
            }
        }

        public MapTickSnapshot GetOrCapture(Map map, int tick)
        {
            if (cursor >= 0 && lastMapId == map.uniqueID && lastTick == tick)
            {
                return ring[cursor];
            }

            cursor = (cursor + 1) & (RingSize - 1);
            ring[cursor].Capture(map, tick);
            lastMapId = map.uniqueID;
            lastTick = tick;
            return ring[cursor];
        }
    }

    /// <summary>Thread-local direct-mapped LOS and cover cache backed by an immutable GeometrySnapshot.</summary>
    internal sealed class WorkerSightCache
    {
        private const int TableSize = 1 << 15;
        private const int TableMask = TableSize - 1;

        private readonly ulong[] losKeys = new ulong[TableSize];
        private readonly int[] losStamps = new int[TableSize];
        private readonly byte[] losVals = new byte[TableSize];
        private int losEpoch = 1;

        private readonly ulong[] covKeys = new ulong[TableSize];
        private readonly int[] covStamps = new int[TableSize];
        private readonly float[] covVals = new float[TableSize];
        private int covEpoch = 1;

        private GeometrySnapshot geom;
        private int lastLosVer = -1;
        private int lastCovVer = -1;
        private int lastSizeX = -1;
        private int lastSizeZ = -1;

        public void Sync(GeometrySnapshot snapshot)
        {
            geom = snapshot;
            bool sizeChanged = snapshot.SizeX != lastSizeX || snapshot.SizeZ != lastSizeZ;
            if (sizeChanged || snapshot.LosVersion != lastLosVer)
            {
                lastLosVer = snapshot.LosVersion;
                if (++losEpoch == int.MaxValue)
                {
                    Array.Clear(losStamps, 0, TableSize);
                    losEpoch = 1;
                }
            }

            if (sizeChanged || snapshot.CoverVersion != lastCovVer)
            {
                lastCovVer = snapshot.CoverVersion;
                if (++covEpoch == int.MaxValue)
                {
                    Array.Clear(covStamps, 0, TableSize);
                    covEpoch = 1;
                }
            }

            lastSizeX = snapshot.SizeX;
            lastSizeZ = snapshot.SizeZ;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool DirectLineOfSight(IntVec3 from, IntVec3 to) => geom.LineOfSightSkipFirst(from, to);

        public bool SeesFrom(IntVec3 source, IntVec3 target)
        {
            ulong key = PackKey(source, target);
            int slot = HashSlot(key);
            if (losStamps[slot] == losEpoch && losKeys[slot] == key)
            {
                return losVals[slot] != 0;
            }

            bool sees = geom.CellCanSeeCell(source, target);
            losKeys[slot] = key;
            losStamps[slot] = losEpoch;
            losVals[slot] = sees ? (byte)1 : (byte)0;
            return sees;
        }

        public float CoverFrom(IntVec3 source, IntVec3 target)
        {
            ulong key = PackKey(source, target);
            int slot = HashSlot(key);
            if (covStamps[slot] == covEpoch && covKeys[slot] == key)
            {
                return covVals[slot];
            }

            float block = geom.CalculateCellBlockChance(source, target);
            covKeys[slot] = key;
            covStamps[slot] = covEpoch;
            covVals[slot] = block;
            return block;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong PackKey(IntVec3 a, IntVec3 b) =>
            ((ulong)(uint)(a.x & 0xFFFF))
            | (((ulong)(uint)(a.z & 0xFFFF)) << 16)
            | (((ulong)(uint)(b.x & 0xFFFF)) << 32)
            | (((ulong)(uint)(b.z & 0xFFFF)) << 48);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int HashSlot(ulong key)
        {
            key ^= key >> 33;
            key *= 0xff51afd7ed558ccdUL;
            key ^= key >> 33;
            return (int)(key & TableMask);
        }
    }

    internal struct PrepPoolCell
    {
        public IntVec3 Cell;
        public int Travel;
        public bool Near;
        public byte SeenBy;
    }

    internal struct PrepThreat
    {
        public IntVec3 Pos;
        public float Range;
        public bool HasMyVerb;
        public float MyRange;
        public float MyMinRange;
        public bool CanBenefitFromCover;
    }

    internal struct PrepFight
    {
        public IntVec3 AllyPos;
        public IntVec3 EnemyPos;
    }

    internal struct PrepDoorCost
    {
        public int CellIndex;
        public ushort Cost;
    }

    /// <summary>
    /// Background thread-pool work item that computes TravelFlood (900-cost Dijkstra bucket flood)
    /// and CandidateStage (BuildPool + ViewOf + all 9 pure-math generators) off the Unity main thread
    /// using an immutable MapTickSnapshot.
    /// </summary>
    internal sealed class PrepWorkerSlot : IThreadPoolWorkItem
    {
        private const int Impassable = 10000;
        private const int Unknown = int.MinValue;
        private static readonly float[] AccuracyBands = { 3f, 12f, 25f, 40f };
        private static readonly int[] AdjDx = { 0, 1, 0, -1, 1, 1, -1, -1 };
        private static readonly int[] AdjDz = { 1, 0, -1, 0, -1, 1, 1, -1 };
        private static readonly float RadToDeg = 180f / MathF.PI;

        private readonly Action onFinished;

        // ---- Scheduling metadata (main thread writes while Status==0, reads while Status==2) ----
        public BrainPawnState State;
        public Pawn Pawn;
        public Map Map;
        public TierSettings Tier;
        public int SubmittedTick;
        public int Generation;
        public Exception Error;
        public int Status; // 0 = Free, 1 = Running, 2 = Ready

        // ---- Packed immutable inputs ----
        public MapTickSnapshot Snapshot;
        public bool CanAct;
        public int MyId;
        public IntVec3 StartPos;
        public int Cardinal;
        public int Diagonal;
        public bool UseFencePathGrid;
        public bool UseAvoidGrid;
        public byte[] CustomAvoidGrid;
        public bool UseCustomAvoidGrid;

        public PrepDoorCost[] DoorCosts = new PrepDoorCost[64];
        public int DoorCostCount;
        public int[] BlockedCells = new int[128];
        public int BlockedCellCount;

        public bool HasArea;
        public IntVec3 AreaCenter;
        public float AreaRadius;
        public bool HasRanged;
        public float IdealDistance;
        public float WeaponRange;

        public readonly PrepThreat[] Threats = new PrepThreat[CandidateGenerators.Threats];
        public int ThreatCount;

        public int[] OpenableDoorCells = new int[32];
        public int OpenableDoorCount;

        public readonly List<PrepFight> Fights = new List<PrepFight>(8);
        public float SupportRange;

        public bool HasCrossfire;
        public IntVec3 CrossfireTargetPos;
        public float CrossfireReach;
        public float CrossfireMinReach;
        public readonly List<IntVec3> CrossfireRefs = new List<IntVec3>(16);

        public readonly List<IntVec3> Guarded = new List<IntVec3>(8);
        public readonly List<IntVec3> Objectives = new List<IntVec3>(2);

        // ---- Worker-local scratch & outputs (read by main thread when Status==2) ----
        private readonly WorkerSightCache sight = new WorkerSightCache();
        private readonly int[] bucketHead = new int[TravelFlood.MaxCost + 1];
        private readonly RankedCells ranker = new RankedCells();

        public int SizeX;
        public int SizeZ;
        public int[] Costs;
        private int[] enter;
        private bool[] corner;
        private int[] touched;
        private int touchedCount;
        private int[] queueIndex;
        private int[] queueNext;
        private ushort[] providerCost;
        private bool[] blocked;
        private int[] dynTouched = new int[128];
        private int dynTouchedCount;

        private byte[] standingPawnCount;
        private int[] standingPawnId;
        private int[] stampedCells = new int[256];
        private int stampedCellCount;

        public int ReachedMinX;
        public int ReachedMaxX;
        public int ReachedMinZ;
        public int ReachedMaxZ;
        public bool HasReached;

        public readonly List<PrepPoolCell> Pool = new List<PrepPoolCell>(4096);
        public readonly List<int> NearPoolIndices = new List<int>(1024);
        public float[] PoolCover = new float[CandidateGenerators.Threats * 256];
        public int[] PoolIndex = Array.Empty<int>();
        public int[] PoolCellIndices = new int[256];
        public int PoolCellCount;
        public readonly List<int>[] Ranked = new List<int>[CandidateGenerators.Count];

        // Generator transient state on worker thread.
        private float retreatHere;
        private float objectiveHere;
        private int objectiveHereSq;
        private bool singleObjective;
        private IntVec3 soleObjective;

        public PrepWorkerSlot(Action onFinished)
        {
            this.onFinished = onFinished;
            for (int g = 0; g < Ranked.Length; g++)
            {
                Ranked[g] = new List<int>(12);
            }
        }

        /// <summary>Packs all lightweight inputs from live RimWorld state on the main thread (~0.06 ms).</summary>
        public unsafe void PackOnMainThread(BrainPawnState state, TierSettings tier, int tick, int generation,
            MapTickSnapshot snapshot, DecisionContext scratchCtx, ObservationBuilder obs)
        {
            State = state;
            Pawn = state.Pawn;
            Map = Pawn.MapHeld;
            Tier = tier;
            SubmittedTick = tick;
            Generation = generation;
            Error = null;
            Snapshot = snapshot;

            MyId = Pawn.thingIDNumber;
            StartPos = Pawn.Position;
            CanAct = Pawn.Spawned && !Pawn.Dead && !Pawn.Downed;
            HasReached = false;
            DoorCostCount = 0;
            BlockedCellCount = 0;
            ThreatCount = 0;
            OpenableDoorCount = 0;
            Fights.Clear();
            CrossfireRefs.Clear();
            Guarded.Clear();
            Objectives.Clear();

            if (!CanAct || Map == null)
            {
                return;
            }

            // 1. Collect pawns, role, objectives, primary verb via cached GetSpawnedPawns (~0.02 ms).
            scratchCtx.BuildWithoutTravel(Pawn, obs.PawnCache);

            // 2. TravelFlood inputs: movement costs, grid selection, sparse door costs & blocked pawns.
            TraverseParms parms = TraverseParms.For(Pawn, Danger.Deadly, TraverseMode.ByPawn,
                canBashDoors: false, alwaysUseAvoidGrid: false, canBashFences: false);
            Cardinal = Mathf.RoundToInt(Pawn.TicksPerMoveCardinal);
            Diagonal = Mathf.RoundToInt(Pawn.TicksPerMoveDiagonal);
            UseFencePathGrid = ReferenceEquals(Map.pathing.For(parms), Map.pathing.FenceBlocked);

            UseAvoidGrid = false;
            UseCustomAvoidGrid = false;
            if (!Pawn.Downed && PawnUtility.TryGetAvoidGrid(Pawn, out AvoidGrid avoid))
            {
                UseAvoidGrid = true;
                if (!ReferenceEquals(avoid, Map.avoidGrid) || !snapshot.HasMapAvoidGrid)
                {
                    UseCustomAvoidGrid = true;
                    int cells = snapshot.Cells;
                    if (CustomAvoidGrid == null || CustomAvoidGrid.Length != cells)
                    {
                        CustomAvoidGrid = new byte[cells];
                    }

                    NativeArray<byte>.ReadOnly avoidNative = avoid.Grid;
                    void* src = NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(avoidNative);
                    fixed (byte* dst = CustomAvoidGrid)
                    {
                        Buffer.MemoryCopy(src, dst, cells, cells);
                    }
                }
            }

            int w = snapshot.SizeX;
            int h = snapshot.SizeZ;
            int minStep = Math.Max(1, Math.Min(Cardinal, Diagonal));
            int maxDist = TravelFlood.MaxCost / minStep + 2;
            int minX = Math.Max(0, StartPos.x - maxDist);
            int maxX = Math.Min(w - 1, StartPos.x + maxDist);
            int minZ = Math.Max(0, StartPos.z - maxDist);
            int maxZ = Math.Min(h - 1, StartPos.z + maxDist);
            int peekDist = (int)CandidateGenerators.Radius + 2;
            PackDoorsAndBlocked(parms, w, h, minX, maxX, minZ, maxZ, peekDist);

            // 3. CandidateStage inputs (allowed area, weapon bands, top 4 threats, fights, crossfire, guard, objectives).
            HasArea = BrainControl.TryGetAllowedArea(Pawn, out AreaCenter, out AreaRadius);
            Verb ranged = scratchCtx.Primary.Present ? scratchCtx.Primary.Verb : null;
            HasRanged = ranged != null;
            bool ce = obs.UsesCombatExtended;
            float myRangedRange = ranged != null ? (ce ? CeDetector.Api.EffectiveRange(ranged) : ranged.EffectiveRange) : 0f;

            WeaponSummary myWeapon = obs.PawnCache.GetWeaponSummary(Pawn, ce);
            WeaponRange = myWeapon.Range;
            IdealDistance = 3f;
            if (HasRanged)
            {
                float bestAcc = -1f;
                for (int band = 0; band < AccuracyBands.Length; band++)
                {
                    float acc = band == 0 ? myWeapon.AccuracyTouch : band == 1 ? myWeapon.AccuracyShort
                        : band == 2 ? myWeapon.AccuracyMedium : myWeapon.AccuracyLong;
                    if (AccuracyBands[band] <= WeaponRange + 3f && acc > bestAcc)
                    {
                        bestAcc = acc;
                        IdealDistance = Mathf.Min(AccuracyBands[band], WeaponRange);
                    }
                }
            }

            List<Pawn> enemies = scratchCtx.Enemies;
            for (int i = 0; i < enemies.Count && ThreatCount < CandidateGenerators.Threats; i++)
            {
                Pawn enemy = enemies[i];
                if (enemy.Downed)
                {
                    continue;
                }

                float tRange = 1.42f;
                Verb tVerb = enemy.equipment?.PrimaryEq?.PrimaryVerb;
                if (tVerb != null && !tVerb.verbProps.IsMeleeAttack && tVerb.verbProps.LaunchesProjectile)
                {
                    tRange = ce ? CeDetector.Api.EffectiveRange(tVerb) : tVerb.EffectiveRange;
                }

                Threats[ThreatCount++] = new PrepThreat
                {
                    Pos = enemy.Position,
                    Range = tRange,
                    HasMyVerb = HasRanged,
                    MyRange = myRangedRange,
                    MyMinRange = HasRanged ? ranged.verbProps.EffectiveMinRange(enemy, Pawn) : 0f,
                    CanBenefitFromCover = enemy.def.CanBenefitFromCover,
                };
            }

            List<Pawn> mates = scratchCtx.Teammates;
            if (HasRanged)
            {
                SupportRange = myRangedRange;
                for (int i = 0; i < mates.Count; i++)
                {
                    Pawn ally = mates[i];
                    if (ally.Downed || (PawnReader.MainAttackShoots(ally) && ally.CurJobDef != JobDefOf.AttackMelee))
                    {
                        continue;
                    }

                    Pawn enemy = null;
                    if (PawnReader.AimTarget(ally) is Pawn aimed && enemies.Contains(aimed))
                    {
                        enemy = aimed;
                    }

                    if (enemy == null)
                    {
                        for (int e = 0; e < enemies.Count; e++)
                        {
                            Pawn cand = enemies[e];
                            if (!cand.Downed && cand.Position.AdjacentTo8WayOrInside(ally.Position))
                            {
                                enemy = cand;
                                break;
                            }
                        }
                    }

                    if (enemy != null && !enemy.Downed)
                    {
                        Fights.Add(new PrepFight { AllyPos = ally.Position, EnemyPos = enemy.Position });
                    }
                }
            }

            // Crossfire target + refs (mirrors ObservationBuilder.ComputeTeammateAims + CandidateStage.Crossfire).
            Thing[] mateAims = obs.TeammateAims;
            int mateCount = Math.Min(mates.Count, mateAims.Length);
            for (int m = 0; m < mateCount; m++)
            {
                Pawn mate = mates[m];
                if (mate.Downed)
                {
                    mateAims[m] = null;
                    continue;
                }

                Thing aim = PawnReader.AimTarget(mate);
                if (aim == null && scratchCtx.Tier.SeeIntents && BrainControl.IsControlled(mate))
                {
                    BrainIntent intent = BrainControl.Intent(mate);
                    if (intent.Kind == IntentKind.Attack)
                    {
                        aim = intent.Target.Thing;
                    }
                }

                mateAims[m] = aim;
            }

            Pawn crossTarget = null;
            int bestTargetCount = 0;
            for (int e = 0; e < enemies.Count; e++)
            {
                Pawn enemy = enemies[e];
                if (enemy.Downed)
                {
                    continue;
                }

                int cnt = 0;
                for (int m = 0; m < mateCount; m++)
                {
                    if (mateAims[m] == enemy)
                    {
                        cnt++;
                    }
                }

                if (cnt > bestTargetCount)
                {
                    bestTargetCount = cnt;
                    crossTarget = enemy;
                }
            }

            if (crossTarget != null)
            {
                for (int m = 0; m < mateCount; m++)
                {
                    if (mateAims[m] == crossTarget)
                    {
                        CrossfireRefs.Add(mates[m].Position);
                    }
                }
            }
            else if (ThreatCount > 0)
            {
                for (int e = 0; e < enemies.Count; e++)
                {
                    if (!enemies[e].Downed)
                    {
                        crossTarget = enemies[e];
                        break;
                    }
                }

                CrossfireRefs.Add(StartPos);
            }

            HasCrossfire = crossTarget != null;
            if (HasCrossfire)
            {
                CrossfireTargetPos = crossTarget.Position;
                CrossfireReach = HasRanged ? myRangedRange : CandidateGenerators.Radius;
                CrossfireMinReach = HasRanged ? ranged.verbProps.EffectiveMinRange(crossTarget, Pawn) : 0f;
            }

            for (int i = 0; i < mates.Count; i++)
            {
                if (mates[i].Downed)
                {
                    Guarded.Add(mates[i].Position);
                }
            }

            for (int i = 0; i < scratchCtx.Objectives.Count; i++)
            {
                Objectives.Add(scratchCtx.Objectives[i]);
            }
        }

        private void PackDoorsAndBlocked(TraverseParms parms, int w, int h, int minX, int maxX, int minZ, int maxZ, int peekDist)
        {
            PathFinderCostTuning tuning = PathFinderCostTuning.DefaultTuning;
            List<Thing> doors = Map.listerThings.ThingsInGroup(ThingRequestGroup.Door);
            for (int i = 0; i < doors.Count; i++)
            {
                if (!(doors[i] is Building_Door door))
                {
                    continue;
                }

                CellRect rect = door.OccupiedRect();
                bool inFlood = !(rect.maxX < minX || rect.minX > maxX || rect.maxZ < minZ || rect.minZ > maxZ);
                bool inPeek = Math.Abs(door.Position.x - StartPos.x) <= peekDist && Math.Abs(door.Position.z - StartPos.z) <= peekDist;
                if (!inFlood && !inPeek)
                {
                    continue;
                }

                if (inPeek && door.PawnCanOpen(Pawn))
                {
                    for (int z = Math.Max(0, rect.minZ); z <= Math.Min(h - 1, rect.maxZ); z++)
                    {
                        int row = z * w;
                        for (int x = Math.Max(0, rect.minX); x <= Math.Min(w - 1, rect.maxX); x++)
                        {
                            if (OpenableDoorCount == OpenableDoorCells.Length)
                            {
                                Array.Resize(ref OpenableDoorCells, OpenableDoorCells.Length * 2);
                            }

                            OpenableDoorCells[OpenableDoorCount++] = row + x;
                        }
                    }
                }

                if (!inFlood)
                {
                    continue;
                }

                ushort cost = PathUtility.GetDoorCost(door, parms, Pawn, tuning);
                if (cost == 0)
                {
                    continue;
                }

                for (int z = Math.Max(0, rect.minZ); z <= Math.Min(h - 1, rect.maxZ); z++)
                {
                    int row = z * w;
                    for (int x = Math.Max(0, rect.minX); x <= Math.Min(w - 1, rect.maxX); x++)
                    {
                        AddDoorCost(row + x, cost);
                    }
                }
            }

            List<Thing> costProviders = Map.listerThings.ThingsInGroup(ThingRequestGroup.CostProvider);
            for (int i = 0; i < costProviders.Count; i++)
            {
                if (!(costProviders[i] is IPathFindCostProvider provider))
                {
                    continue;
                }

                CellRect rect = provider.GetOccupiedRect();
                if (rect.maxX < minX || rect.minX > maxX || rect.maxZ < minZ || rect.minZ > maxZ)
                {
                    continue;
                }

                ushort extra = provider.PathFindCostFor(Pawn);
                if (extra == 0)
                {
                    continue;
                }

                for (int z = Math.Max(0, rect.minZ); z <= Math.Min(h - 1, rect.maxZ); z++)
                {
                    int row = z * w;
                    for (int x = Math.Max(0, rect.minX); x <= Math.Min(w - 1, rect.maxX); x++)
                    {
                        AddDoorCost(row + x, extra);
                    }
                }
            }

            if (!PawnUtility.ShouldCollideWithPawns(Pawn))
            {
                return;
            }

            bool checkAllPawns = Pawn.pather.BestPathHadPawnsInTheWayRecently();
            bool collideWithNonHostile = Pawn.CurJob != null
                && (Pawn.CurJob.collideWithPawns || Pawn.CurJob.def.collideWithPawns
                    || (Pawn.jobs?.curDriver != null && Pawn.jobs.curDriver.collideWithPawns));
            IReadOnlyList<Pawn> pawns = Map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn other = pawns[i];
                if (other == Pawn || other.Destroyed || other.Discarded || !other.Spawned)
                {
                    continue;
                }

                IntVec3 pos = other.Position;
                if (pos.x < minX || pos.x > maxX || pos.z < minZ || pos.z > maxZ)
                {
                    continue;
                }

                if (!checkAllPawns && (pos - StartPos).LengthManhattan > 32)
                {
                    continue;
                }

                if (!PawnUtility.ShouldCollideWithPawns(other))
                {
                    continue;
                }

                if (PawnUtility.PawnBlockedBy(Pawn, other, collideOnlyWithStandingPawns: false, collideWithNonHostile, forPathFinder: true))
                {
                    if (BlockedCellCount == BlockedCells.Length)
                    {
                        Array.Resize(ref BlockedCells, BlockedCells.Length * 2);
                    }

                    BlockedCells[BlockedCellCount++] = pos.z * w + pos.x;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddDoorCost(int cellIdx, ushort cost)
        {
            if (DoorCostCount == DoorCosts.Length)
            {
                Array.Resize(ref DoorCosts, DoorCosts.Length * 2);
            }

            DoorCosts[DoorCostCount++] = new PrepDoorCost { CellIndex = cellIdx, Cost = cost };
        }

        // ---- Worker Thread Entry Point (ZERO RimWorld/Unity API calls!) ----

        public void Execute()
        {
            try
            {
                if (CanAct && Snapshot != null)
                {
                    RunTravelFlood();
                    RunCandidatePoolAndGenerators();
                }
            }
            catch (Exception e)
            {
                Error = e;
            }
            finally
            {
                Volatile.Write(ref Status, 2);
                onFinished?.Invoke();
            }
        }

        private void EnsureMapBuffers(int w, int h)
        {
            int cells = w * h;
            if (SizeX == w && SizeZ == h && Costs != null)
            {
                for (int i = 0; i < touchedCount; i++)
                {
                    int idx = touched[i];
                    Costs[idx] = -1;
                    enter[idx] = Unknown;
                }

                for (int i = 0; i < dynTouchedCount; i++)
                {
                    int idx = dynTouched[i];
                    providerCost[idx] = 0;
                    blocked[idx] = false;
                }

                for (int i = 0; i < stampedCellCount; i++)
                {
                    int idx = stampedCells[i];
                    standingPawnCount[idx] = 0;
                    standingPawnId[idx] = 0;
                }

                for (int i = 0; i < PoolCellCount; i++)
                {
                    PoolIndex[PoolCellIndices[i]] = -1;
                }

                touchedCount = 0;
                dynTouchedCount = 0;
                stampedCellCount = 0;
                PoolCellCount = 0;
            }
            else
            {
                SizeX = w;
                SizeZ = h;
                Costs = new int[cells];
                enter = new int[cells];
                corner = new bool[cells];
                touched = new int[cells];
                queueIndex = new int[cells];
                queueNext = new int[cells];
                providerCost = new ushort[cells];
                blocked = new bool[cells];
                standingPawnCount = new byte[cells];
                standingPawnId = new int[cells];
                PoolIndex = new int[cells];
                for (int i = 0; i < cells; i++)
                {
                    Costs[i] = -1;
                    enter[i] = Unknown;
                    PoolIndex[i] = -1;
                }

                touchedCount = 0;
                dynTouchedCount = 0;
                stampedCellCount = 0;
                PoolCellCount = 0;
            }

            for (int i = 0; i < bucketHead.Length; i++)
            {
                bucketHead[i] = -1;
            }
        }

        private unsafe void RunTravelFlood()
        {
            MapTickSnapshot snap = Snapshot;
            int w = snap.SizeX;
            int h = snap.SizeZ;
            EnsureMapBuffers(w, h);

            for (int i = 0; i < DoorCostCount; i++)
            {
                int idx = DoorCosts[i].CellIndex;
                ushort c = DoorCosts[i].Cost;
                if (providerCost[idx] == 0 && !blocked[idx])
                {
                    TouchDyn(idx);
                }

                int sum = providerCost[idx] + c;
                providerCost[idx] = sum > ushort.MaxValue ? ushort.MaxValue : (ushort)sum;
            }

            for (int i = 0; i < BlockedCellCount; i++)
            {
                int idx = BlockedCells[i];
                if (!blocked[idx])
                {
                    if (providerCost[idx] == 0)
                    {
                        TouchDyn(idx);
                    }

                    blocked[idx] = true;
                }
            }

            int sx = StartPos.x;
            int sz = StartPos.z;
            int start = sz * w + sx;
            int rMinX = sx, rMaxX = sx, rMinZ = sz, rMaxZ = sz;
            int wMinus1 = w - 1;
            int hMinus1 = h - 1;
            int tCount = 0;
            int qCount = 0;
            int qCap = queueIndex.Length;

            int[] pathArr = UseFencePathGrid ? snap.FencePathGrid : snap.NormalPathGrid;
            byte[] avoidArr = UseAvoidGrid ? (UseCustomAvoidGrid ? CustomAvoidGrid : snap.AvoidGrid) : null;
            byte[] edifBlockArr = snap.Geometry.EdificeBlocksCorner;

            fixed (int* pCosts = Costs, pEnter = enter, pTouched = touched, pHead = bucketHead, pPath = pathArr)
            fixed (ushort* pProv = providerCost)
            fixed (bool* pBlocked = blocked, pCorner = corner)
            fixed (byte* pEdifBlock = edifBlockArr, pAvoid = avoidArr)
            {
                pTouched[tCount++] = start;
                pCosts[start] = 0;
                queueIndex[qCount] = start;
                queueNext[qCount] = pHead[0];
                pHead[0] = qCount++;

                int[] qIdx = queueIndex;
                int[] qNxt = queueNext;

                for (int cost = 0; cost <= TravelFlood.MaxCost; cost++)
                {
                    int entry = pHead[cost];
                    pHead[cost] = -1;
                    while (entry >= 0)
                    {
                        int index = qIdx[entry];
                        entry = qNxt[entry];
                        if (pCosts[index] != cost)
                        {
                            continue;
                        }

                        int z = index / w;
                        int x = index - z * w;
                        if (x < rMinX) rMinX = x;
                        if (x > rMaxX) rMaxX = x;
                        if (z < rMinZ) rMinZ = z;
                        if (z > rMaxZ) rMaxZ = z;

                        bool hasN = z < hMinus1;
                        bool hasS = z > 0;
                        bool hasE = x < wMinus1;
                        bool hasW = x > 0;
                        int cardBase = cost + Cardinal;
                        int diagBase = cost + Diagonal;
                        bool openN = false, openS = false, openE = false, openW = false;

                        if (hasN)
                        {
                            int nIdx = index + w;
                            int step = EnterCost(nIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                            openN = pCorner[nIdx];
                            if (step >= 0)
                            {
                                int nc = cardBase + step;
                                if (nc <= TravelFlood.MaxCost && (pCosts[nIdx] < 0 || nc < pCosts[nIdx]))
                                {
                                    pCosts[nIdx] = nc;
                                    if (qCount == qCap) { GrowQueue(ref qCap); qIdx = queueIndex; qNxt = queueNext; }
                                    qIdx[qCount] = nIdx; qNxt[qCount] = pHead[nc]; pHead[nc] = qCount++;
                                }
                            }
                        }

                        if (hasS)
                        {
                            int sIdx = index - w;
                            int step = EnterCost(sIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                            openS = pCorner[sIdx];
                            if (step >= 0)
                            {
                                int nc = cardBase + step;
                                if (nc <= TravelFlood.MaxCost && (pCosts[sIdx] < 0 || nc < pCosts[sIdx]))
                                {
                                    pCosts[sIdx] = nc;
                                    if (qCount == qCap) { GrowQueue(ref qCap); qIdx = queueIndex; qNxt = queueNext; }
                                    qIdx[qCount] = sIdx; qNxt[qCount] = pHead[nc]; pHead[nc] = qCount++;
                                }
                            }
                        }

                        if (hasE)
                        {
                            int eIdx = index + 1;
                            int step = EnterCost(eIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                            openE = pCorner[eIdx];
                            if (step >= 0)
                            {
                                int nc = cardBase + step;
                                if (nc <= TravelFlood.MaxCost && (pCosts[eIdx] < 0 || nc < pCosts[eIdx]))
                                {
                                    pCosts[eIdx] = nc;
                                    if (qCount == qCap) { GrowQueue(ref qCap); qIdx = queueIndex; qNxt = queueNext; }
                                    qIdx[qCount] = eIdx; qNxt[qCount] = pHead[nc]; pHead[nc] = qCount++;
                                }
                            }
                        }

                        if (hasW)
                        {
                            int wIdx = index - 1;
                            int step = EnterCost(wIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                            openW = pCorner[wIdx];
                            if (step >= 0)
                            {
                                int nc = cardBase + step;
                                if (nc <= TravelFlood.MaxCost && (pCosts[wIdx] < 0 || nc < pCosts[wIdx]))
                                {
                                    pCosts[wIdx] = nc;
                                    if (qCount == qCap) { GrowQueue(ref qCap); qIdx = queueIndex; qNxt = queueNext; }
                                    qIdx[qCount] = wIdx; qNxt[qCount] = pHead[nc]; pHead[nc] = qCount++;
                                }
                            }
                        }

                        if (diagBase <= TravelFlood.MaxCost)
                        {
                            if (openN && openE)
                            {
                                int neIdx = index + w + 1;
                                int step = EnterCost(neIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                                if (step >= 0)
                                {
                                    int nc = diagBase + step;
                                    if (nc <= TravelFlood.MaxCost && (pCosts[neIdx] < 0 || nc < pCosts[neIdx]))
                                    {
                                        pCosts[neIdx] = nc;
                                        if (qCount == qCap) { GrowQueue(ref qCap); qIdx = queueIndex; qNxt = queueNext; }
                                        qIdx[qCount] = neIdx; qNxt[qCount] = pHead[nc]; pHead[nc] = qCount++;
                                    }
                                }
                            }

                            if (openS && openE)
                            {
                                int seIdx = index - w + 1;
                                int step = EnterCost(seIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                                if (step >= 0)
                                {
                                    int nc = diagBase + step;
                                    if (nc <= TravelFlood.MaxCost && (pCosts[seIdx] < 0 || nc < pCosts[seIdx]))
                                    {
                                        pCosts[seIdx] = nc;
                                        if (qCount == qCap) { GrowQueue(ref qCap); qIdx = queueIndex; qNxt = queueNext; }
                                        qIdx[qCount] = seIdx; qNxt[qCount] = pHead[nc]; pHead[nc] = qCount++;
                                    }
                                }
                            }

                            if (openS && openW)
                            {
                                int swIdx = index - w - 1;
                                int step = EnterCost(swIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                                if (step >= 0)
                                {
                                    int nc = diagBase + step;
                                    if (nc <= TravelFlood.MaxCost && (pCosts[swIdx] < 0 || nc < pCosts[swIdx]))
                                    {
                                        pCosts[swIdx] = nc;
                                        if (qCount == qCap) { GrowQueue(ref qCap); qIdx = queueIndex; qNxt = queueNext; }
                                        qIdx[qCount] = swIdx; qNxt[qCount] = pHead[nc]; pHead[nc] = qCount++;
                                    }
                                }
                            }

                            if (openN && openW)
                            {
                                int nwIdx = index + w - 1;
                                int step = EnterCost(nwIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                                if (step >= 0)
                                {
                                    int nc = diagBase + step;
                                    if (nc <= TravelFlood.MaxCost && (pCosts[nwIdx] < 0 || nc < pCosts[nwIdx]))
                                    {
                                        pCosts[nwIdx] = nc;
                                        if (qCount == qCap) { GrowQueue(ref qCap); qIdx = queueIndex; qNxt = queueNext; }
                                        qIdx[qCount] = nwIdx; qNxt[qCount] = pHead[nc]; pHead[nc] = qCount++;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            touchedCount = tCount;
            ReachedMinX = rMinX;
            ReachedMaxX = rMaxX;
            ReachedMinZ = rMinZ;
            ReachedMaxZ = rMaxZ;
            HasReached = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe int EnterCost(int index, int* pPath, byte* pAvoid, ushort* pProv, bool* pBlocked,
            int* pEnter, int* pCosts, bool* pCorner, int* pTouched, ref int tCount, byte* pEdifBlock)
        {
            int known = pEnter[index];
            if (known != Unknown)
            {
                return known;
            }

            if (pCosts[index] < 0)
            {
                pTouched[tCount++] = index;
            }

            int cost = pPath[index];
            ushort provider = pProv[index];
            if (cost >= Impassable || provider == ushort.MaxValue)
            {
                cost = -1;
            }
            else
            {
                if (pAvoid != null)
                {
                    cost += pAvoid[index] * 8;
                }

                if (provider > cost)
                {
                    cost = provider;
                }

                if (pBlocked[index])
                {
                    cost += 175;
                }

                if (cost >= Impassable)
                {
                    cost = -1;
                }
            }

            pEnter[index] = cost;
            pCorner[index] = cost >= 0 && pEdifBlock[index] == 0;
            return cost;
        }

        private void TouchDyn(int idx)
        {
            if (dynTouchedCount == dynTouched.Length)
            {
                Array.Resize(ref dynTouched, dynTouched.Length * 2);
            }

            dynTouched[dynTouchedCount++] = idx;
        }

        private void GrowQueue(ref int qCap)
        {
            qCap *= 2;
            Array.Resize(ref queueIndex, qCap);
            Array.Resize(ref queueNext, qCap);
        }

        private unsafe void RunCandidatePoolAndGenerators()
        {
            MapTickSnapshot snap = Snapshot;
            GeometrySnapshot geom = snap.Geometry;
            sight.Sync(geom);

            // Stamp standing pawns into worker-local occupancy arrays (~1 us).
            int spCount = snap.StandingPawnCount;
            int[] spCells = snap.StandingPawnCells;
            int[] spIds = snap.StandingPawnIds;
            for (int i = 0; i < spCount; i++)
            {
                int idx = spCells[i];
                byte prev = standingPawnCount[idx];
                if (prev == 0)
                {
                    if (stampedCellCount == stampedCells.Length)
                    {
                        Array.Resize(ref stampedCells, stampedCells.Length * 2);
                    }

                    stampedCells[stampedCellCount++] = idx;
                    standingPawnId[idx] = spIds[i];
                    standingPawnCount[idx] = 1;
                }
                else if (prev < 255)
                {
                    standingPawnCount[idx] = (byte)(prev + 1);
                }
            }

            Pool.Clear();
            NearPoolIndices.Clear();
            for (int g = 0; g < Ranked.Length; g++)
            {
                Ranked[g].Clear();
            }

            if (!HasReached)
            {
                return;
            }

            int sizeX = SizeX;
            int meX = StartPos.x;
            int meZ = StartPos.z;
            int nearRadiusSq = (int)(CandidateGenerators.Radius * CandidateGenerators.Radius);
            int acX = AreaCenter.x;
            int acZ = AreaCenter.z;
            float areaRadiusSq = AreaRadius * AreaRadius;
            int myId = MyId;

            fixed (int* pCosts = Costs, pNormal = snap.NormalPathGrid, pFence = snap.FencePathGrid, pPawnId = standingPawnId)
            fixed (byte* pNonStand = geom.NonStandableStatic, pPawnCnt = standingPawnCount)
            {
                for (int cz = ReachedMinZ; cz <= ReachedMaxZ; cz++)
                {
                    int rowBase = cz * sizeX;
                    int dz = cz - meZ;
                    int dzSq = dz * dz;
                    int adz = cz - acZ;
                    int adzSq = adz * adz;
                    for (int cx = ReachedMinX; cx <= ReachedMaxX; cx++)
                    {
                        int index = rowBase + cx;
                        int ticks = pCosts[index];
                        if (ticks < 0 || pNormal[index] >= Impassable || pFence[index] >= Impassable || pNonStand[index] != 0)
                        {
                            continue;
                        }

                        byte pawnCnt = pPawnCnt[index];
                        if (pawnCnt > 1 || (pawnCnt == 1 && pPawnId[index] != myId))
                        {
                            continue;
                        }

                        if (HasArea)
                        {
                            int adx = cx - acX;
                            if (adx * adx + adzSq > areaRadiusSq)
                            {
                                continue;
                            }
                        }

                        var cell = new IntVec3(cx, 0, cz);
                        int at = Pool.Count;
                        if (PoolCellCount == PoolCellIndices.Length)
                        {
                            Array.Resize(ref PoolCellIndices, PoolCellIndices.Length * 2);
                        }

                        PoolCellIndices[PoolCellCount++] = index;
                        PoolIndex[index] = at;
                        int dx = cx - meX;
                        var entry = new PrepPoolCell { Cell = cell, Travel = ticks };
                        if (dx * dx + dzSq <= nearRadiusSq)
                        {
                            entry.Near = true;
                            entry.SeenBy = ViewOf(cell, at);
                            NearPoolIndices.Add(at);
                        }

                        Pool.Add(entry);
                    }
                }
            }

            // Run all 9 pure-math generators off the main thread.
            if (ThreatCount > 0)
            {
                Rank(CandidateGenerator.Cover, nearOnly: true);
                if (HasRanged)
                {
                    Rank(CandidateGenerator.FiringLine, nearOnly: true);
                }

                Rank(CandidateGenerator.Peek, nearOnly: true);
                if (HasRanged && Threats[0].HasMyVerb)
                {
                    Rank(CandidateGenerator.Kite, nearOnly: true);
                }
            }

            if (HasRanged && Fights.Count > 0)
            {
                Rank(CandidateGenerator.Support, nearOnly: true);
            }

            if (HasCrossfire)
            {
                Rank(CandidateGenerator.Crossfire, nearOnly: true);
            }

            if (ThreatCount > 0)
            {
                retreatHere = NearestThreat(StartPos);
                Rank(CandidateGenerator.Retreat, nearOnly: true);
            }

            if (Guarded.Count > 0)
            {
                Rank(CandidateGenerator.Guard, nearOnly: true);
            }

            if (Objectives.Count > 0)
            {
                RunObjective();
            }
        }

        private byte ViewOf(IntVec3 cell, int at)
        {
            int baseSlot = at * CandidateGenerators.Threats;
            if (PoolCover.Length < baseSlot + CandidateGenerators.Threats * 2)
            {
                Array.Resize(ref PoolCover, Math.Max(PoolCover.Length * 2, baseSlot + CandidateGenerators.Threats * 2));
            }

            byte seenBy = 0;
            for (int k = 0; k < ThreatCount; k++)
            {
                IntVec3 source = Threats[k].Pos;
                if (sight.SeesFrom(source, cell))
                {
                    seenBy |= (byte)(1 << k);
                    PoolCover[baseSlot + k] = sight.CoverFrom(source, cell);
                }
                else
                {
                    PoolCover[baseSlot + k] = 1f;
                }
            }

            return seenBy;
        }

        private void Rank(CandidateGenerator generator, bool nearOnly)
        {
            ranker.Clear();
            IntVec3 mePos = StartPos;
            if (nearOnly)
            {
                for (int n = 0; n < NearPoolIndices.Count; n++)
                {
                    int i = NearPoolIndices[n];
                    PrepPoolCell cell = Pool[i];
                    if (cell.Cell == mePos)
                    {
                        continue;
                    }

                    if (Score(generator, i, out float score))
                    {
                        ranker.Offer(score, cell.Travel, i);
                    }
                }
            }
            else
            {
                for (int i = 0; i < Pool.Count; i++)
                {
                    PrepPoolCell cell = Pool[i];
                    if (cell.Cell == mePos)
                    {
                        continue;
                    }

                    if (Score(generator, i, out float score))
                    {
                        ranker.Offer(score, cell.Travel, i);
                    }
                }
            }

            ranker.CopyTo(Ranked[(int)generator]);
        }

        private bool Score(CandidateGenerator generator, int i, out float score)
        {
            switch (generator)
            {
                case CandidateGenerator.Cover: return CoverScore(i, out score);
                case CandidateGenerator.FiringLine: return FiringLineScore(i, out score);
                case CandidateGenerator.Peek: return PeekScore(i, out score);
                case CandidateGenerator.Kite: return KiteScore(i, out score);
                case CandidateGenerator.Support: return SupportScore(i, out score);
                case CandidateGenerator.Crossfire: return CrossfireScore(i, out score);
                case CandidateGenerator.Retreat: return RetreatScore(i, out score);
                case CandidateGenerator.Guard: return GuardScore(i, out score);
                case CandidateGenerator.Objective: return ObjectiveScore(i, out score);
                default: score = 0f; return false;
            }
        }

        private bool CoverScore(int i, out float score)
        {
            float total = 0f;
            int baseSlot = i * CandidateGenerators.Threats;
            for (int k = 0; k < ThreatCount; k++)
            {
                total += PoolCover[baseSlot + k];
            }

            score = total / ThreatCount + (Pool[i].SeenBy != 0 ? 0.5f : 0f);
            return true;
        }

        private bool FiringLineScore(int i, out float score)
        {
            score = 0f;
            bool any = false;
            IntVec3 cell = Pool[i].Cell;
            byte seenBy = Pool[i].SeenBy;
            float invRange = 1f / MathF.Max(WeaponRange, 1f);
            for (int k = 0; k < ThreatCount; k++)
            {
                if ((seenBy & (1 << k)) == 0 || !Threats[k].HasMyVerb)
                {
                    continue;
                }

                PrepThreat threat = Threats[k];
                float distance = Dist(cell, threat.Pos);
                if (distance > threat.MyRange || distance < threat.MyMinRange)
                {
                    continue;
                }

                float block = threat.CanBenefitFromCover ? sight.CoverFrom(cell, threat.Pos) : 0f;
                float value = (1f - MathF.Abs(distance - IdealDistance) * invRange) * (1f - block);
                if (!any || value > score)
                {
                    score = value;
                    any = true;
                }
            }

            return any;
        }

        private bool PeekScore(int i, out float score)
        {
            score = 0f;
            if (Pool[i].SeenBy != 0)
            {
                return false;
            }

            float best = -1f;
            IntVec3 cell = Pool[i].Cell;
            int w = SizeX;
            int h = SizeZ;
            byte[] isDoor = Snapshot.Geometry.IsDoor;
            for (int a = 0; a < 8; a++)
            {
                int sx = cell.x + AdjDx[a];
                int sz = cell.z + AdjDz[a];
                if ((uint)sx >= (uint)w || (uint)sz >= (uint)h)
                {
                    continue;
                }

                int stepIdx = sz * w + sx;
                int sees = 0;
                bool throughDoor = false;
                if (isDoor[stepIdx] != 0)
                {
                    if (!CanOpenDoor(stepIdx))
                    {
                        continue;
                    }

                    var step = new IntVec3(sx, 0, sz);
                    for (int k = 0; k < ThreatCount; k++)
                    {
                        if (sight.DirectLineOfSight(step, Threats[k].Pos))
                        {
                            sees++;
                        }
                    }

                    throughDoor = true;
                }
                else
                {
                    int stepPool = PoolIndex[stepIdx];
                    if (stepPool >= 0 && Pool[stepPool].Near)
                    {
                        sees = BitOperations.PopCount(Pool[stepPool].SeenBy);
                    }
                }

                if (sees > 0)
                {
                    float val = sees + (throughDoor ? 0.5f : 0f);
                    if (val > best)
                    {
                        best = val;
                    }
                }
            }

            if (best < 0f)
            {
                return false;
            }

            score = best;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanOpenDoor(int cellIdx)
        {
            for (int i = 0; i < OpenableDoorCount; i++)
            {
                if (OpenableDoorCells[i] == cellIdx)
                {
                    return true;
                }
            }

            return false;
        }

        private bool KiteScore(int i, out float score)
        {
            score = 0f;
            if ((Pool[i].SeenBy & 1) == 0)
            {
                return false;
            }

            PrepThreat threat = Threats[0];
            float distance = Dist(Pool[i].Cell, threat.Pos);
            if (distance > threat.MyRange || distance < threat.MyMinRange)
            {
                return false;
            }

            score = (distance > threat.Range ? 1f : 0f) + distance / threat.MyRange;
            return true;
        }

        private bool SupportScore(int i, out float score)
        {
            score = 0f;
            IntVec3 cell = Pool[i].Cell;
            for (int f = 0; f < Fights.Count; f++)
            {
                PrepFight fight = Fights[f];
                int adx = fight.AllyPos.x - cell.x;
                int adz = fight.AllyPos.z - cell.z;
                // VerbUtility.InterceptChanceFactorFromDistance(cell.ToVector3Shifted(), allyPos) == 0f iff distSq <= 25.
                if (adx * adx + adz * adz > 25)
                {
                    continue;
                }

                if (DistSq(cell, fight.EnemyPos) <= DistSq(fight.AllyPos, fight.EnemyPos))
                {
                    continue;
                }

                if (Dist(cell, fight.EnemyPos) > SupportRange || !sight.SeesFrom(fight.EnemyPos, cell))
                {
                    continue;
                }

                score = 1f;
                return true;
            }

            return false;
        }

        private bool CrossfireScore(int i, out float score)
        {
            score = 0f;
            IntVec3 cell = Pool[i].Cell;
            float distance = Dist(cell, CrossfireTargetPos);
            if (distance > CrossfireReach || distance < CrossfireMinReach || !sight.SeesFrom(CrossfireTargetPos, cell))
            {
                return false;
            }

            float angle = FlatAngle(cell.x - CrossfireTargetPos.x, cell.z - CrossfireTargetPos.z);
            float smallest = 180f;
            for (int r = 0; r < CrossfireRefs.Count; r++)
            {
                IntVec3 rf = CrossfireRefs[r];
                float delta = MathF.Abs(angle - FlatAngle(rf.x - CrossfireTargetPos.x, rf.z - CrossfireTargetPos.z));
                if (delta > 180f)
                {
                    delta = 360f - delta;
                }

                if (delta < smallest)
                {
                    smallest = delta;
                }
            }

            score = smallest;
            return true;
        }

        private float NearestThreat(IntVec3 cell)
        {
            float nearest = 1e9f;
            for (int k = 0; k < ThreatCount; k++)
            {
                float d = Dist(cell, Threats[k].Pos);
                if (d < nearest)
                {
                    nearest = d;
                }
            }

            return nearest;
        }

        private bool RetreatScore(int i, out float score)
        {
            score = 0f;
            PrepPoolCell cell = Pool[i];
            float away = NearestThreat(cell.Cell);
            if (away <= retreatHere)
            {
                return false;
            }

            score = away + (cell.SeenBy == 0 ? 4f : 0f) - cell.Travel * 0.002f;
            return true;
        }

        private bool GuardScore(int i, out float score)
        {
            score = 0f;
            PrepPoolCell cell = Pool[i];
            for (int g = 0; g < Guarded.Count; g++)
            {
                if (DistSq(cell.Cell, Guarded[g]) > 4)
                {
                    continue;
                }

                float toward = ThreatCount > 0 ? -Dist(cell.Cell, Threats[0].Pos) : 0f;
                score = toward - cell.Travel * 0.001f;
                return true;
            }

            return false;
        }

        private void RunObjective()
        {
            singleObjective = Objectives.Count == 1;
            if (singleObjective)
            {
                soleObjective = Objectives[0];
                objectiveHereSq = DistSq(StartPos, soleObjective);
                objectiveHere = MathF.Sqrt(objectiveHereSq);
            }
            else
            {
                objectiveHere = ObjectiveDistanceOf(StartPos);
            }

            Rank(CandidateGenerator.Objective, nearOnly: false);
            List<int> list = Ranked[(int)CandidateGenerator.Objective];
            if (list.Count == 0)
            {
                return;
            }

            IntVec3 best = Pool[list[0]].Cell;
            var middle = new IntVec3((StartPos.x + best.x) / 2, 0, (StartPos.z + best.z) / 2);
            int half = -1;
            int halfDistance = 0;
            IntVec3 mePos = StartPos;
            for (int i = 0; i < Pool.Count; i++)
            {
                IntVec3 cell = Pool[i].Cell;
                if (cell == mePos || cell == best)
                {
                    continue;
                }

                if (singleObjective)
                {
                    if (DistSq(cell, soleObjective) >= objectiveHereSq)
                    {
                        continue;
                    }
                }
                else if (ObjectiveDistanceOf(cell) >= objectiveHere)
                {
                    continue;
                }

                int distance = DistSq(cell, middle);
                if (half < 0 || distance < halfDistance)
                {
                    half = i;
                    halfDistance = distance;
                }
            }

            if (half >= 0)
            {
                list.Remove(half);
                list.Insert(1, half);
            }
        }

        private float ObjectiveDistanceOf(IntVec3 cell)
        {
            float nearest = 1e9f;
            for (int i = 0; i < Objectives.Count; i++)
            {
                float d = Dist(cell, Objectives[i]);
                if (d < nearest)
                {
                    nearest = d;
                }
            }

            return nearest;
        }

        private bool ObjectiveScore(int i, out float score)
        {
            IntVec3 cell = Pool[i].Cell;
            if (singleObjective)
            {
                int distSq = DistSq(cell, soleObjective);
                if (distSq >= objectiveHereSq)
                {
                    score = 0f;
                    return false;
                }

                score = -distSq;
                return true;
            }

            float distance = ObjectiveDistanceOf(cell);
            score = -distance;
            return distance < objectiveHere;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int DistSq(IntVec3 a, IntVec3 b)
        {
            int dx = a.x - b.x;
            int dz = a.z - b.z;
            return dx * dx + dz * dz;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Dist(IntVec3 a, IntVec3 b)
        {
            int dx = a.x - b.x;
            int dz = a.z - b.z;
            return MathF.Sqrt(dx * dx + dz * dz);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float FlatAngle(int dx, int dz)
        {
            if (dx == 0 && dz == 0)
            {
                return 0f;
            }

            float angle = MathF.Atan2(dx, dz) * RadToDeg;
            return angle < 0f ? angle + 360f : angle;
        }
    }
}
