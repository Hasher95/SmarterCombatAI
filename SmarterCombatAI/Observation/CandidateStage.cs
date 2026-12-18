using System;
using System.Collections.Generic;
using System.Numerics;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using SmarterCombatAI.Observation.Families;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// The candidate family: the cells a Move may choose and their features (rwsim
    /// env/candidates.cpp, line for line on the game's own functions). Row 0 is the pawn's cell;
    /// twelve generators propose the rest from the pool of standable cells the travel flood reaches
    /// inside the allowed area and no other standing pawn holds, each ranking its cells, and the
    /// rows take each generator's next cell in turn under its quota until the tier's max_candidates.
    /// Made once per schema with the observation builder; reused for every decision.
    /// </summary>
    internal sealed class CandidateStage
    {
        private readonly CandidateFields fields;
        private readonly SightCache sight;

        // The pool: every candidate cell the generators may propose, in map index order.
        private readonly List<PrepPoolCell> ownPool = new List<PrepPoolCell>();
        private readonly List<int> ownNearPoolIndices = new List<int>(512);
        private float[] ownPoolCover = new float[CandidateGenerators.Threats * 256];
        private int[] ownPoolIndex = new int[0];
        private int[] poolCellIndices = new int[256];
        private int poolCellCount;
        private bool poolBuilt;

        // Active references pointing either to own* buffers (sync) or PrepWorkerSlot buffers (zero-copy worker handoff).
        private List<PrepPoolCell> pool;
        private List<int> nearPoolIndices;
        private float[] poolCover;
        private int[] poolIndex;
        private List<int>[] ranked;

        private readonly List<Threat> threats = new List<Threat>(CandidateGenerators.Threats);
        private readonly HashSet<int> breachSeen = new HashSet<int>();
        private readonly List<MeleeFight> fights = new List<MeleeFight>();
        private readonly List<TurretArc> turrets = new List<TurretArc>();
        private readonly List<IntVec3> crossfireRefs = new List<IntVec3>();
        private readonly List<Pawn> standing = new List<Pawn>();
        private readonly List<int>[] ownRanked = new List<int>[CandidateGenerators.Count];
        private readonly RankedCells ranker = new RankedCells();
        private readonly List<ScoredPool>[] breachKinds = { new List<ScoredPool>(), new List<ScoredPool>(), new List<ScoredPool>() };
        private readonly List<CandidatePick> picks = new List<CandidatePick>(32);
        private readonly int[] next = new int[CandidateGenerators.Count];
        private readonly int[] taken = new int[CandidateGenerators.Count];
        private readonly Dictionary<Thing, int> structureIndex = new Dictionary<Thing, int>();

        private ObservationBuilder currentBuilder;
        private DecisionContext ctx;
        private ObservationFrame currentFrame;
        private Targets targets;
        private WeaponSummary myWeapon;
        private Map map;
        private Pawn me;
        private Verb ranged;
        private bool hasArea;
        private IntVec3 areaCenter;
        private float areaRadius;
        private Pawn crossfireTarget;
        private float crossfireReach;
        private float crossfireMinReach;
        private float supportRange;
        private bool meOneByOne;

        public CandidateStage(SchemaBinding binding, SightCache sight)
        {
            fields = new CandidateFields(binding);
            this.sight = sight;
            for (int g = 0; g < ownRanked.Length; g++)
            {
                ownRanked[g] = new List<int>(12);
            }

            pool = ownPool;
            nearPoolIndices = ownNearPoolIndices;
            poolCover = ownPoolCover;
            poolIndex = ownPoolIndex;
            ranked = ownRanked;
        }

        /// <summary>
        /// Fills the frame's candidate rows (cells in the slot map, features in the buffer) for the
        /// builder's pawn: none for a pawn off the map, only row 0 for a pawn that cannot act. Reads
        /// the builder's context, targets and weapon summary.
        /// </summary>
        public void Build(ObservationBuilder builder, PrepWorkerSlot prep = null)
        {
            DecisionContext context = builder.Context;
            ObservationFrame frame = builder.Frame;
            currentBuilder = builder;
            ctx = context;
            currentFrame = frame;
            targets = builder.Targets;
            myWeapon = builder.MyWeapon;
            map = context.Map;
            me = context.Pawn;
            if (me == null || !me.Spawned)
            {
                return;
            }

            sight.Sync(map, context.Tick);
            sight.Mirror?.SyncStandingPawns(context.Tick, force: !builder.PawnCache.BatchActive);
            meOneByOne = me.def.size.x == 1 && me.def.size.z == 1;
            ranged = context.Primary.Present ? context.Primary.Verb : null;
            hasArea = BrainControl.TryGetAllowedArea(me, out areaCenter, out areaRadius);
            structureIndex.Clear();
            for (int i = 0; i < targets.Structures.Count; i++)
            {
                structureIndex[targets.Structures[i].Thing] = i;
            }

            pool = ownPool;
            nearPoolIndices = ownNearPoolIndices;
            poolCover = ownPoolCover;
            poolIndex = ownPoolIndex;
            ranked = ownRanked;
            pool.Clear();
            nearPoolIndices.Clear();
            poolBuilt = false;
            for (int g = 0; g < ranked.Length; g++)
            {
                ranked[g].Clear();
            }

            CollectThreats();
            CollectTurrets();
            fights.Clear();
            crossfireTarget = null;
            crossfireRefs.Clear();
            standing.Clear();
            foreach (Pawn enemy in context.Enemies)
            {
                if (!enemy.Downed)
                {
                    standing.Add(enemy);
                }
            }

            picks.Clear();
            picks.Add(new CandidatePick
            {
                Pool = -1,
                Generator = CandidateGenerator.Current,
                Generators = CandidateGenerators.Bit(CandidateGenerator.Current),
            });
            if (context.CanAct)
            {
                CollectFights();
                CollectCrossfire();
                CollectGuarded();

                if (CanAdoptPreparedPool(prep))
                {
                    pool = prep.Pool;
                    nearPoolIndices = prep.NearPoolIndices;
                    poolCover = prep.PoolCover;
                    poolIndex = prep.PoolIndex;
                    ranked = prep.Ranked;
                    poolBuilt = true;
                    picks[0] = new CandidatePick { Pool = PoolOf(me.Position), Generator = CandidateGenerator.Current, Generators = picks[0].Generators };

                    // Independent per-generator adoption: Pool hits ~95%, Objective ~99.9%, Threat gens ~80%.
                    bool threatsMatch = PreparedThreatsMatch(prep);
                    if (!threatsMatch)
                    {
                        // Refresh SeenBy & PoolCover only on near pool cells (~1,200) without re-running BuildPool (30,000 cells).
                        for (int n = 0; n < nearPoolIndices.Count; n++)
                        {
                            int pi = nearPoolIndices[n];
                            PrepPoolCell pc = pool[pi];
                            pc.SeenBy = ViewOf(pc.Cell, pi);
                            pool[pi] = pc;
                        }

                        ranked[(int)CandidateGenerator.Cover].Clear();
                        ranked[(int)CandidateGenerator.FiringLine].Clear();
                        ranked[(int)CandidateGenerator.Peek].Clear();
                        ranked[(int)CandidateGenerator.Kite].Clear();
                        ranked[(int)CandidateGenerator.Retreat].Clear();
                        Cover();
                        FiringLine();
                        Peek();
                        Kite();
                        Retreat();
                    }

                    if (!PreparedFightsMatch(prep))
                    {
                        ranked[(int)CandidateGenerator.Support].Clear();
                        if (fights.Count > 0)
                        {
                            supportRange = currentBuilder.UsesCombatExtended ? CeDetector.Api.EffectiveRange(ranged) : ranged.EffectiveRange;
                            Rank(CandidateGenerator.Support, true);
                        }
                    }

                    if (!PreparedCrossfireMatch(prep))
                    {
                        ranked[(int)CandidateGenerator.Crossfire].Clear();
                        if (crossfireTarget != null)
                        {
                            Rank(CandidateGenerator.Crossfire, true);
                        }
                    }

                    if (!PreparedGuardedMatch(prep))
                    {
                        ranked[(int)CandidateGenerator.Guard].Clear();
                        if (guarded.Count > 0)
                        {
                            Rank(CandidateGenerator.Guard, true);
                        }
                    }

                    if (!PreparedObjectivesMatch(prep))
                    {
                        ranked[(int)CandidateGenerator.Objective].Clear();
                        Objective();
                    }

                    ranked[(int)CandidateGenerator.Breach].Clear();
                    ranked[(int)CandidateGenerator.Random].Clear();
                    Breach();
                    Random();
                }
                else
                {
                    BuildPool();
                    picks[0] = new CandidatePick { Pool = PoolOf(me.Position), Generator = CandidateGenerator.Current, Generators = picks[0].Generators };
                    Cover();
                    FiringLine();
                    Peek();
                    Kite();
                    if (fights.Count > 0)
                    {
                        supportRange = currentBuilder.UsesCombatExtended ? CeDetector.Api.EffectiveRange(ranged) : ranged.EffectiveRange;
                        Rank(CandidateGenerator.Support, true);
                    }
                    if (crossfireTarget != null)
                    {
                        Rank(CandidateGenerator.Crossfire, true);
                    }
                    Breach();
                    Retreat();
                    if (guarded.Count > 0)
                    {
                        Rank(CandidateGenerator.Guard, true);
                    }
                    Objective();
                    Random();
                }

                int rows = frame.Candidates.Capacity;
                CandidateSelection.Select(ranked, context.Tier.MaxCandidates, rows, picks, next, taken,
                    BreathableRetreat());
            }

            Unity.Collections.NativeArray<byte>.ReadOnly avoidGrid = map.avoidGrid.Grid;
            for (int i = 0; i < picks.Count && i < frame.Candidates.Capacity; i++)
            {
                IntVec3 cell = picks[i].Pool >= 0 ? pool[picks[i].Pool].Cell : me.Position;
                int row = frame.Candidates.Add(cell);
                CandidateValues values = Features(cell, avoidGrid);
                if (builder.UsesCombatExtended) CeDetector.Api.Candidate(me.Map, cell, ref values);
                values.Generators = picks[i].Generators;
                if (builder.Schema.Version >= 8 && PawnReader.InVacuum(map)) values.Vacuum = cell.GetVacuum(map);
                fields.Write(frame.Candidates.Writer(row), values);
            }

            // Release any borrowed PrepWorkerSlot references before returning.
            pool = ownPool;
            nearPoolIndices = ownNearPoolIndices;
            poolCover = ownPoolCover;
            poolIndex = ownPoolIndex;
            ranked = ownRanked;
        }

        private bool CanAdoptPreparedPool(PrepWorkerSlot prep)
        {
            if (prep == null || !prep.CanAct || !prep.HasReached || prep.Map != map || prep.StartPos != me.Position)
            {
                return false;
            }

            return prep.HasArea == hasArea && (!hasArea || (prep.AreaCenter == areaCenter && prep.AreaRadius == areaRadius));
        }

        private bool PreparedThreatsMatch(PrepWorkerSlot prep)
        {
            if (prep.HasRanged != (ranged != null) || prep.ThreatCount != threats.Count
                || (ranged != null && Math.Abs(prep.WeaponRange - myWeapon.Range) > 1e-4f))
            {
                return false;
            }

            for (int k = 0; k < threats.Count; k++)
            {
                if (prep.Threats[k].Pos != threats[k].Pos)
                {
                    return false;
                }
            }

            return true;
        }

        private bool PreparedFightsMatch(PrepWorkerSlot prep)
        {
            if (prep.HasRanged != (ranged != null) || prep.Fights.Count != fights.Count)
            {
                return false;
            }

            for (int i = 0; i < fights.Count; i++)
            {
                if (prep.Fights[i].AllyPos != fights[i].Ally.Position || prep.Fights[i].EnemyPos != fights[i].Enemy.Position)
                {
                    return false;
                }
            }

            return true;
        }

        private bool PreparedCrossfireMatch(PrepWorkerSlot prep)
        {
            if (prep.HasRanged != (ranged != null))
            {
                return false;
            }

            bool hasCross = crossfireTarget != null;
            if (prep.HasCrossfire != hasCross)
            {
                return false;
            }

            if (!hasCross)
            {
                return true;
            }

            if (prep.CrossfireTargetPos != crossfireTarget.Position || prep.CrossfireRefs.Count != crossfireRefs.Count)
            {
                return false;
            }

            for (int i = 0; i < crossfireRefs.Count; i++)
            {
                if (prep.CrossfireRefs[i] != crossfireRefs[i])
                {
                    return false;
                }
            }

            return true;
        }

        private bool PreparedGuardedMatch(PrepWorkerSlot prep)
        {
            if (prep.Guarded.Count != guarded.Count)
            {
                return false;
            }

            if (guarded.Count > 0)
            {
                bool prepHasThreat0 = prep.ThreatCount > 0;
                bool liveHasThreat0 = threats.Count > 0;
                if (prepHasThreat0 != liveHasThreat0 || (liveHasThreat0 && prep.Threats[0].Pos != threats[0].Pos))
                {
                    return false;
                }
            }

            for (int i = 0; i < guarded.Count; i++)
            {
                if (prep.Guarded[i] != guarded[i].Position)
                {
                    return false;
                }
            }

            return true;
        }

        private bool PreparedObjectivesMatch(PrepWorkerSlot prep)
        {
            if (prep.Objectives.Count != ctx.Objectives.Count)
            {
                return false;
            }

            for (int i = 0; i < ctx.Objectives.Count; i++)
            {
                if (prep.Objectives[i] != ctx.Objectives[i])
                {
                    return false;
                }
            }

            return true;
        }

        private int BreathableRetreat()
        {
            if (!PawnReader.InVacuum(map) || me.Position.GetVacuum(map) < 0.5f ||
                PawnReader.VacuumExposure(me) <= 0f || PawnReader.VacuumResistance(me) >= 1f) return -1;
            int best = -1;
            for (int i = 0; i < pool.Count; i++)
            {
                if ((best < 0 || pool[i].Travel < pool[best].Travel) && pool[i].Cell.GetVacuum(map) < 0.5f) best = i;
            }
            return best;
        }

        private void CollectThreats()
        {
            threats.Clear();
            bool ce = currentBuilder.UsesCombatExtended;
            float myRangedRange = ranged != null ? (ce ? CeDetector.Api.EffectiveRange(ranged) : ranged.EffectiveRange) : 0f;
            float myRangedRangeSq = myRangedRange * myRangedRange;
            foreach (Pawn enemy in ctx.Enemies)
            {
                if (enemy.Downed)
                {
                    continue;
                }

                if (threats.Count >= CandidateGenerators.Threats)
                {
                    break;
                }

                var threat = new Threat
                {
                    Pawn = enemy,
                    Pos = enemy.Position,
                    OneByOne = enemy.def.size.x == 1 && enemy.def.size.z == 1,
                    Range = ShootTuning.MeleeRange,
                    RangeSq = ShootTuning.MeleeRange * ShootTuning.MeleeRange,
                };
                Verb verb = enemy.equipment?.PrimaryEq?.PrimaryVerb;
                if (verb != null && !verb.verbProps.IsMeleeAttack && verb.verbProps.LaunchesProjectile)
                {
                    threat.Verb = verb;
                    threat.Range = ce ? CeDetector.Api.EffectiveRange(verb) : verb.EffectiveRange;
                    threat.RangeSq = threat.Range * threat.Range;
                }

                if (ranged != null)
                {
                    threat.HasMyVerb = true;
                    threat.MyRange = myRangedRange;
                    threat.MyRangeSq = myRangedRangeSq;
                    threat.MyMinRange = ranged.verbProps.EffectiveMinRange(enemy, me);
                    threat.MyMinRangeSq = threat.MyMinRange * threat.MyMinRange;
                }

                threats.Add(threat);
            }
        }

        private void CollectTurrets()
        {
            turrets.Clear();
            bool ce = currentBuilder.UsesCombatExtended;
            foreach (StructureInfo structure in targets.Structures)
            {
                if (!structure.Turret || structure.Relation == StructureRelation.Neutral || !(structure.Thing is Building_TurretGun turret)
                    || !StructureFamily.TurretCanFire(turret))
                {
                    continue;
                }

                Verb verb = turret.AttackVerb;
                float range = ce ? CeDetector.Api.EffectiveRange(verb) : verb.EffectiveRange;
                float reachPlus2 = range + 2f;
                VerbProperties props = verb.verbProps;
                float minRange = props.EffectiveMinRange(allowAdjacentShot: true);
                bool fastVanilla = !ce && !props.IsMeleeAttack && range > ShootTuning.MeleeRange
                    && !props.mustCastOnOpenGround && !MapGeometryMirror.VerbOverridesCanHitTargetFrom(verb);
                turrets.Add(new TurretArc
                {
                    Turret = turret,
                    Pos = turret.Position,
                    Rect = turret.OccupiedRect(),
                    Relation = structure.Relation,
                    Verb = verb,
                    Range = range,
                    RangeSq = range * range,
                    MinRangeSq = minRange * minRange,
                    ReachPlus2Sq = reachPlus2 * reachPlus2,
                    RequireLos = props.requireLineOfSight,
                    FastVanilla = fastVanilla,
                });
            }
        }

        // The turret's attack verb can hit the cell from the turret (Verb.CanHitTargetFrom).
        private bool InArc(TurretArc turret, IntVec3 cell)
        {
            if (turret.FastVanilla)
            {
                MapGeometryMirror mirror = sight.Mirror;
                if (mirror != null)
                {
                    return mirror.CanHitVanillaTurretCell(turret.Pos, in turret.Rect, turret.RangeSq,
                        turret.MinRangeSq, turret.RequireLos, cell);
                }
            }

            int dx = cell.x - turret.Pos.x;
            int dz = cell.z - turret.Pos.z;
            if (dx * dx + dz * dz > turret.RangeSq)
            {
                return false;
            }

            if (currentBuilder.UsesCombatExtended)
            {
                return CeDetector.Api.CanHitTargetFrom(turret.Verb, turret.Pos, cell);
            }

            return turret.Verb.CanHitTargetFrom(turret.Pos, cell);
        }

        private unsafe void BuildPool()
        {
            pool.Clear();
            int cells = map.cellIndices.NumGridCells;
            if (ownPoolIndex.Length != cells)
            {
                ownPoolIndex = new int[cells];
                for (int i = 0; i < cells; i++)
                {
                    ownPoolIndex[i] = -1;
                }

                poolCellCount = 0;
            }
            else
            {
                for (int i = 0; i < poolCellCount; i++)
                {
                    ownPoolIndex[poolCellIndices[i]] = -1;
                }

                poolCellCount = 0;
            }

            poolIndex = ownPoolIndex;

            // Scan the travel flood's tight bounding box in natural z*sizeX + x order:
            // identical map-index order without Array.Sort or div/mod, reading grids via raw pointers.
            TravelFlood travel = ctx.Travel;
            int[] costsArr = travel.CostsRaw;
            if (!travel.HasReached || costsArr == null)
            {
                poolBuilt = true;
                return;
            }

            int sizeX = map.Size.x;
            int meX = me.Position.x;
            int meZ = me.Position.z;
            int nearRadiusSq = (int)(CandidateGenerators.Radius * CandidateGenerators.Radius);
            int minX = travel.ReachedMinX;
            int maxX = travel.ReachedMaxX;
            int minZ = travel.ReachedMinZ;
            int maxZ = travel.ReachedMaxZ;

            int* pNormal = (int*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(map.pathing.Normal.pathGrid.Grid_Unsafe);
            int* pFence = (int*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(map.pathing.FenceBlocked.pathGrid.Grid_Unsafe);
            MapGeometryMirror mirror = sight.Mirror;
            int myId = me.thingIDNumber;
            int areaCenterX = areaCenter.x;
            int areaCenterZ = areaCenter.z;
            float areaRadiusSq = areaRadius * areaRadius;

            fixed (int* pCosts = costsArr)
            fixed (byte* pNonStand = mirror.NonStandableStatic)
            fixed (byte* pPawnCnt = mirror.StandingPawnCount)
            fixed (int* pPawnId = mirror.StandingPawnId)
            {
                for (int cz = minZ; cz <= maxZ; cz++)
                {
                    int rowBase = cz * sizeX;
                    int dz = cz - meZ;
                    int dzSq = dz * dz;
                    int adz = cz - areaCenterZ;
                    int adzSq = adz * adz;
                    for (int cx = minX; cx <= maxX; cx++)
                    {
                        int index = rowBase + cx;
                        int ticks = pCosts[index];
                        if (ticks < 0 || pNormal[index] >= 10000 || pFence[index] >= 10000 || pNonStand[index] != 0)
                        {
                            continue;
                        }

                        byte pawnCnt = pPawnCnt[index];
                        if (pawnCnt > 1 || (pawnCnt == 1 && pPawnId[index] != myId))
                        {
                            continue;
                        }

                        if (hasArea)
                        {
                            int adx = cx - areaCenterX;
                            if (adx * adx + adzSq > areaRadiusSq)
                            {
                                continue;
                            }
                        }

                        var cell = new IntVec3(cx, 0, cz);
                        int at = pool.Count;
                        if (poolCellCount == poolCellIndices.Length)
                        {
                            Array.Resize(ref poolCellIndices, poolCellIndices.Length * 2);
                        }

                        poolCellIndices[poolCellCount++] = index;
                        poolIndex[index] = at;
                        int dx = cx - meX;
                        var entry = new PrepPoolCell { Cell = cell, Travel = ticks };
                        if (dx * dx + dzSq <= nearRadiusSq)
                        {
                            entry.Near = true;
                            entry.SeenBy = ViewOf(cell, at);
                            nearPoolIndices.Add(at);
                        }

                        pool.Add(entry);
                    }
                }
            }

            poolBuilt = true;
        }

        // The threats' lines to the cell and the cover they leave it, into the pool's cover slots
        // (at) or the scratch slots past the pool's end (-1); returns the threats that see it.
        private byte ViewOf(IntVec3 cell, int at)
        {
            int baseSlot = (at >= 0 ? at : pool.Count) * CandidateGenerators.Threats;
            if (poolCover.Length < baseSlot + CandidateGenerators.Threats * 2)
            {
                if (ReferenceEquals(poolCover, ownPoolCover))
                {
                    Array.Resize(ref ownPoolCover, Math.Max(ownPoolCover.Length * 2, baseSlot + CandidateGenerators.Threats * 2));
                    poolCover = ownPoolCover;
                }
                else
                {
                    Array.Resize(ref poolCover, Math.Max(poolCover.Length * 2, baseSlot + CandidateGenerators.Threats * 2));
                }
            }

            byte seenBy = 0;
            for (int k = 0; k < threats.Count; k++)
            {
                IntVec3 source = threats[k].Pos;
                if (sight.SeesFrom(source, cell))
                {
                    seenBy |= (byte)(1 << k);
                    poolCover[baseSlot + k] = sight.CoverFrom(source, cell);
                }
                else
                {
                    poolCover[baseSlot + k] = 1f;
                }
            }

            return seenBy;
        }

        // The structure entry of an edifice, or false when it is no relevant structure.
        private bool TryGetStructure(Thing thing, out StructureInfo structure)
        {
            if (structureIndex.TryGetValue(thing, out int index))
            {
                structure = targets.Structures[index];
                return true;
            }

            structure = default(StructureInfo);
            return false;
        }

        private int PoolOf(IntVec3 cell)
        {
            if (!poolBuilt || !cell.InBounds(map))
            {
                return -1;
            }

            return poolIndex[map.cellIndices.CellToIndex(cell)];
        }

        private bool Seen(int pool, int threat) => (this.pool[pool].SeenBy & (1 << threat)) != 0;

        private float CoverOf(int pool, int threat) => poolCover[pool * CandidateGenerators.Threats + threat];

        // Ranks the pool cells a generator's score accepts (rwsim Generation::rank).
        private void Rank(CandidateGenerator generator, bool nearOnly)
        {
            ranker.Clear();
            IntVec3 mePos = me.Position;
            if (nearOnly)
            {
                for (int n = 0; n < nearPoolIndices.Count; n++)
                {
                    int i = nearPoolIndices[n];
                    PrepPoolCell cell = pool[i];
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
                for (int i = 0; i < pool.Count; i++)
                {
                    PrepPoolCell cell = pool[i];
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

            ranker.CopyTo(ranked[(int)generator]);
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
                default: throw new ArgumentOutOfRangeException(nameof(generator), generator, null);
            }
        }

        // ---- Cover: the best cover from the threats; cover that still sees one ranks above hidden cells.

        private void Cover()
        {
            if (threats.Count > 0)
            {
                Rank(CandidateGenerator.Cover, true);
            }
        }

        private bool CoverScore(int i, out float score)
        {
            float total = 0f;
            for (int k = 0; k < threats.Count; k++)
            {
                total += CoverOf(i, k);
            }

            score = total / threats.Count + (pool[i].SeenBy != 0 ? 0.5f : 0f);
            return true;
        }

        // ---- FiringLine: cells a threat stands within range of and is seen from, best at the
        // weapon's most accurate distance where the threat has the least cover.

        private static readonly float[] AccuracyBands = { 3f, 12f, 25f, 40f };

        private float idealDistance;
        private float weaponRange;

        private void FiringLine()
        {
            if (ranged == null || threats.Count == 0)
            {
                return;
            }

            // The weapon summary's range and accuracy bands (VerbProperties accuracyTouch, Short,
            // Medium and Long hold at 3, 12, 25 and 40 cells); none for a main attack that does not shoot.
            weaponRange = myWeapon.Range;
            idealDistance = 3f;
            float best = -1f;
            for (int band = 0; band < AccuracyBands.Length; band++)
            {
                float accuracy = band == 0 ? myWeapon.AccuracyTouch : band == 1 ? myWeapon.AccuracyShort
                    : band == 2 ? myWeapon.AccuracyMedium : myWeapon.AccuracyLong;
                if (AccuracyBands[band] <= weaponRange + 3f && accuracy > best)
                {
                    best = accuracy;
                    idealDistance = Mathf.Min(AccuracyBands[band], weaponRange);
                }
            }

            Rank(CandidateGenerator.FiringLine, true);
        }

        private bool FiringLineScore(int i, out float score)
        {
            score = 0f;
            bool any = false;
            IntVec3 cell = pool[i].Cell;
            for (int k = 0; k < threats.Count; k++)
            {
                Threat threat = threats[k];
                if (!Seen(i, k) || !threat.HasMyVerb)
                {
                    continue;
                }

                float distance = cell.DistanceTo(threat.Pawn.Position);
                if (distance > threat.MyRange || distance < threat.MyMinRange)
                {
                    continue;
                }

                float block = threat.Pawn.def.CanBenefitFromCover
                    ? sight.CoverFrom(cell, threat.Pawn.Position)
                    : 0f;
                float value = (1f - Mathf.Abs(distance - idealDistance) / Mathf.Max(weaponRange, 1f)) * (1f - block);
                if (!any || value > score)
                {
                    score = value;
                    any = true;
                }
            }

            return any;
        }

        // ---- Peek: cells no threat sees, a step from a cell that sees one, or behind a door the
        // pawn opens.

        private void Peek()
        {
            if (threats.Count > 0)
            {
                Rank(CandidateGenerator.Peek, true);
            }
        }

        private bool PeekScore(int i, out float score)
        {
            score = 0f;
            if (pool[i].SeenBy != 0)
            {
                return false;
            }

            float best = -1f;
            IntVec3 cell = pool[i].Cell;
            MapGeometryMirror mirror = sight.Mirror;
            int w = mirror.SizeX;
            int h = mirror.SizeZ;
            byte[] isDoor = mirror.IsDoor;
            Building[] edifices = map.edificeGrid.InnerArray;
            for (int a = 0; a < 8; a++)
            {
                IntVec3 adj = GenAdj.AdjacentCells[a];
                int sx = cell.x + adj.x;
                int sz = cell.z + adj.z;
                if ((uint)sx >= (uint)w || (uint)sz >= (uint)h)
                {
                    continue;
                }

                int stepIdx = sz * w + sx;
                int sees = 0;
                bool throughDoor = false;
                if (isDoor[stepIdx] != 0 && edifices[stepIdx] is Building_Door door)
                {
                    if (!door.PawnCanOpen(me))
                    {
                        continue;
                    }

                    // Standing in the doorway opens the door: the line starts past it.
                    var step = new IntVec3(sx, 0, sz);
                    for (int k = 0; k < threats.Count; k++)
                    {
                        if (sight.DirectLineOfSight(step, threats[k].Pos))
                        {
                            sees++;
                        }
                    }

                    throughDoor = true;
                }
                else
                {
                    int stepPool = poolIndex[stepIdx];
                    if (stepPool >= 0 && pool[stepPool].Near)
                    {
                        sees = BitOperations.PopCount(pool[stepPool].SeenBy);
                    }
                }

                if (sees > 0)
                {
                    best = Mathf.Max(best, sees + (throughDoor ? 0.5f : 0f));
                }
            }

            if (best < 0f)
            {
                return false;
            }

            score = best;
            return true;
        }

        // ---- Kite: inside the pawn's range of the nearest threat and outside the threat's.

        private void Kite()
        {
            if (ranged != null && threats.Count > 0 && threats[0].HasMyVerb)
            {
                Rank(CandidateGenerator.Kite, true);
            }
        }

        private bool KiteScore(int i, out float score)
        {
            score = 0f;
            Threat threat = threats[0];
            if (!Seen(i, 0))
            {
                return false;
            }

            float distance = pool[i].Cell.DistanceTo(threat.Pawn.Position);
            if (distance > threat.MyRange || distance < threat.MyMinRange)
            {
                return false;
            }

            score = (distance > threat.Range ? 1f : 0f) + distance / threat.MyRange;
            return true;
        }

        // ---- Support: behind a teammate fighting a threat in melee, where the pawn's shots cannot hit it.

        private void CollectFights()
        {
            fights.Clear();
            if (ranged == null)
            {
                return;
            }

            foreach (Pawn ally in ctx.Teammates)
            {
                if (ally.Downed)
                {
                    continue;
                }

                if (PawnReader.MainAttackShoots(ally) && ally.CurJobDef != JobDefOf.AttackMelee)
                {
                    continue;
                }

                Pawn enemy = null;
                if (PawnReader.AimTarget(ally) is Pawn aimed && ctx.Enemies.Contains(aimed))
                {
                    enemy = aimed;
                }

                if (enemy == null)
                {
                    foreach (Pawn candidate in ctx.Enemies)
                    {
                        if (!candidate.Downed && candidate.Position.AdjacentTo8WayOrInside(ally.Position))
                        {
                            enemy = candidate;
                            break;
                        }
                    }
                }

                if (enemy != null && !enemy.Downed)
                {
                    fights.Add(new MeleeFight { Ally = ally, Enemy = enemy });
                }
            }
        }

        private bool SupportScore(int i, out float score)
        {
            score = 0f;
            IntVec3 cell = pool[i].Cell;
            foreach (MeleeFight fight in fights)
            {
                IntVec3 enemy = fight.Enemy.Position;
                if (VerbUtility.InterceptChanceFactorFromDistance(cell.ToVector3Shifted(), fight.Ally.Position) != 0f)
                {
                    continue;
                }

                if (cell.DistanceToSquared(enemy) <= fight.Ally.Position.DistanceToSquared(enemy))
                {
                    continue;
                }

                if (cell.DistanceTo(enemy) > supportRange || !sight.SeesFrom(enemy, cell))
                {
                    continue;
                }

                score = 1f;
                return true;
            }

            return false;
        }

        // ---- Crossfire: cells that see the enemy most teammates aim at, at the widest angle from
        // their firing lines (the pawn's own line when no teammate aims).

        private void CollectCrossfire()
        {
            crossfireTarget = null;
            crossfireRefs.Clear();
            Thing[] mateAims = currentBuilder.TeammateAims;
            int mateCount = ctx.Teammates.Count < mateAims.Length ? ctx.Teammates.Count : mateAims.Length;
            int bestCount = 0;
            for (int e = 0; e < ctx.Enemies.Count; e++)
            {
                Pawn enemy = ctx.Enemies[e];
                if (enemy.Downed)
                {
                    continue;
                }

                int count = 0;
                for (int m = 0; m < mateCount; m++)
                {
                    if (mateAims[m] == enemy)
                    {
                        count++;
                    }
                }

                if (count > bestCount)
                {
                    bestCount = count;
                    crossfireTarget = enemy;
                }
            }

            if (crossfireTarget != null)
            {
                for (int m = 0; m < mateCount; m++)
                {
                    if (mateAims[m] == crossfireTarget)
                    {
                        crossfireRefs.Add(ctx.Teammates[m].Position);
                    }
                }
            }
            else if (threats.Count > 0)
            {
                crossfireTarget = threats[0].Pawn;
                crossfireRefs.Add(me.Position);
            }

            if (crossfireTarget == null)
            {
                return;
            }

            crossfireReach = CandidateGenerators.Radius;
            crossfireMinReach = 0f;
            if (ranged != null)
            {
                // The verb's ranges against this target: an adjacent standing hostile is inside a
                // projectile verb's minimum range.
                crossfireReach = currentBuilder.UsesCombatExtended ? CeDetector.Api.EffectiveRange(ranged) : ranged.EffectiveRange;
                crossfireMinReach = ranged.verbProps.EffectiveMinRange(crossfireTarget, me);
            }
        }

        private bool CrossfireScore(int i, out float score)
        {
            score = 0f;
            IntVec3 cell = pool[i].Cell;
            IntVec3 target = crossfireTarget.Position;
            float distance = cell.DistanceTo(target);
            if (distance > crossfireReach || distance < crossfireMinReach || !sight.SeesFrom(target, cell))
            {
                return false;
            }

            score = SmallestAngle(cell, target);
            return true;
        }

        private float SmallestAngle(IntVec3 cell, IntVec3 target)
        {
            float angle = FlatAngle(cell - target);
            float smallest = 180f;
            foreach (IntVec3 reference in crossfireRefs)
            {
                float delta = Mathf.Abs(angle - FlatAngle(reference - target));
                if (delta > 180f)
                {
                    delta = 360f - delta;
                }

                smallest = Mathf.Min(smallest, delta);
            }

            return smallest;
        }

        // Matches rwsim Cell::angle_flat() directly via Atan2 rather than Unity's
        // Quaternion.LookRotation Euler extraction, avoiding ~1e-5 asymmetry on ties.
        private static float FlatAngle(IntVec3 delta)
        {
            if (delta.x == 0 && delta.z == 0)
            {
                return 0f;
            }

            float angle = Mathf.Atan2(delta.x, delta.z) * Mathf.Rad2Deg;
            return angle < 0f ? angle + 360f : angle;
        }

        // ---- Breach: beside a hostile door or a path-blocking structure, a hostile turret's blind
        // spots, and a friendly turret's arc.

        private void Breach()
        {
            foreach (List<ScoredPool> kind in breachKinds)
            {
                kind.Clear();
            }

            IntVec3 mePos = me.Position;
            int w = map.Size.x;
            int h = map.Size.z;
            Building[] edifices = map.edificeGrid.InnerArray;

            // 1. Breach kind 0: near pool cells cardinally adjacent to a path-blocking structure or hostile door.
            // Scan the <=16 relevant structures directly instead of checking 4 neighbors on all ~1,200 near cells.
            breachSeen.Clear();
            List<StructureInfo> structures = targets.Structures;
            for (int s = 0; s < structures.Count; s++)
            {
                StructureInfo structure = structures[s];
                if (!structure.PathBlocker && !(structure.Door && structure.Relation == StructureRelation.Hostile))
                {
                    continue;
                }

                Thing thing = structure.Thing;
                CellRect rect = thing.OccupiedRect();
                int minX = Math.Max(0, rect.minX);
                int maxX = Math.Min(w - 1, rect.maxX);
                int minZ = Math.Max(0, rect.minZ);
                int maxZ = Math.Min(h - 1, rect.maxZ);
                for (int sz = minZ; sz <= maxZ; sz++)
                {
                    int sRow = sz * w;
                    for (int sx = minX; sx <= maxX; sx++)
                    {
                        if (edifices[sRow + sx] != thing)
                        {
                            continue;
                        }

                        for (int d = 0; d < 4; d++)
                        {
                            IntVec3 dir = GenAdj.CardinalDirections[d];
                            int nx = sx + dir.x;
                            int nz = sz + dir.z;
                            if ((uint)nx >= (uint)w || (uint)nz >= (uint)h)
                            {
                                continue;
                            }

                            int at = poolIndex[nz * w + nx];
                            if (at >= 0 && pool[at].Near && pool[at].Cell != mePos && breachSeen.Add(at))
                            {
                                breachKinds[0].Add(new ScoredPool(-pool[at].Travel, at));
                            }
                        }
                    }
                }
            }

            // 2. Breach kinds 1 & 2: hostile turret blind spots and friendly turret arcs.
            if (turrets.Count > 0)
            {
                for (int n = 0; n < nearPoolIndices.Count; n++)
                {
                    int i = nearPoolIndices[n];
                    PrepPoolCell cell = pool[i];
                    if (cell.Cell == mePos)
                    {
                        continue;
                    }

                    for (int t = 0; t < turrets.Count; t++)
                    {
                        TurretArc turret = turrets[t];
                        int dx = cell.Cell.x - turret.Pos.x;
                        int dz = cell.Cell.z - turret.Pos.z;
                        int distSq = dx * dx + dz * dz;
                        if (distSq > turret.ReachPlus2Sq)
                        {
                            continue;
                        }

                        float distance = Mathf.Sqrt(distSq);
                        bool inArc = distSq <= turret.RangeSq && InArc(turret, cell.Cell);
                        if (turret.Relation == StructureRelation.Hostile)
                        {
                            if (!inArc)
                            {
                                breachKinds[1].Add(new ScoredPool(-distance, i));
                            }
                        }
                        else if (inArc)
                        {
                            breachKinds[2].Add(new ScoredPool((cell.SeenBy != 0 ? 1f : 0f) - distance * 0.01f, i));
                        }
                    }
                }
            }

            CandidateSelection.BreachRoundRobin(breachKinds, ranked[(int)CandidateGenerator.Breach]);
        }

        // ---- Retreat: farther from the threats than the pawn stands, hidden from them first.

        private float retreatHere;

        private void Retreat()
        {
            if (threats.Count == 0)
            {
                return;
            }

            retreatHere = NearestThreat(me.Position);
            Rank(CandidateGenerator.Retreat, true);
        }

        private float NearestThreat(IntVec3 cell)
        {
            float nearest = 1e9f;
            foreach (Threat threat in threats)
            {
                nearest = Mathf.Min(nearest, cell.DistanceTo(threat.Pawn.Position));
            }

            return nearest;
        }

        private bool RetreatScore(int i, out float score)
        {
            score = 0f;
            PrepPoolCell cell = pool[i];
            float away = NearestThreat(cell.Cell);
            if (away <= retreatHere)
            {
                return false;
            }

            score = away + (cell.SeenBy == 0 ? 4f : 0f) - cell.Travel * 0.002f;
            return true;
        }

        // ---- Guard: beside a VIP or objective-carrying teammate (none in the game: every VIP
        // value and carrying flag is 0), else beside a downed teammate, toward the nearest threat.

        private readonly List<Pawn> guarded = new List<Pawn>();

        private void CollectGuarded()
        {
            guarded.Clear();
            foreach (Pawn ally in ctx.Teammates)
            {
                if (ally.Downed)
                {
                    guarded.Add(ally);
                }
            }
        }

        private bool GuardScore(int i, out float score)
        {
            score = 0f;
            PrepPoolCell cell = pool[i];
            foreach (Pawn ally in guarded)
            {
                if (!cell.Cell.InHorDistOf(ally.Position, 2f))
                {
                    continue;
                }

                float toward = threats.Count > 0 ? -cell.Cell.DistanceTo(threats[0].Pawn.Position) : 0f;
                score = toward - cell.Travel * 0.001f;
                return true;
            }

            return false;
        }

        // ---- Objective: the reached cell nearest the team's objective, and the one about half as far along.

        private float objectiveHere;
        private int objectiveHereSq;
        private bool singleObjective;
        private IntVec3 soleObjective;

        private void Objective()
        {
            if (ctx.Objectives.Count == 0)
            {
                return;
            }

            singleObjective = ctx.Objectives.Count == 1;
            if (singleObjective)
            {
                soleObjective = ctx.Objectives[0];
                objectiveHereSq = (me.Position - soleObjective).LengthHorizontalSquared;
                objectiveHere = Mathf.Sqrt(objectiveHereSq);
            }
            else
            {
                objectiveHere = ObjectiveDistanceOf(me.Position);
            }

            Rank(CandidateGenerator.Objective, false);
            List<int> list = ranked[(int)CandidateGenerator.Objective];
            if (list.Count == 0)
            {
                return;
            }

            IntVec3 best = pool[list[0]].Cell;
            var middle = new IntVec3((me.Position.x + best.x) / 2, 0, (me.Position.z + best.z) / 2);
            int half = -1;
            int halfDistance = 0;
            IntVec3 mePos = me.Position;
            for (int i = 0; i < pool.Count; i++)
            {
                IntVec3 cell = pool[i].Cell;
                if (cell == mePos || cell == best)
                {
                    continue;
                }

                if (singleObjective)
                {
                    if ((cell - soleObjective).LengthHorizontalSquared >= objectiveHereSq)
                    {
                        continue;
                    }
                }
                else if (ObjectiveDistanceOf(cell) >= objectiveHere)
                {
                    continue;
                }

                int distance = cell.DistanceToSquared(middle);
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
            for (int i = 0; i < ctx.Objectives.Count; i++)
            {
                nearest = Mathf.Min(nearest, cell.DistanceTo(ctx.Objectives[i]));
            }

            return nearest;
        }

        private bool ObjectiveScore(int i, out float score)
        {
            IntVec3 cell = pool[i].Cell;
            if (singleObjective)
            {
                int dx = cell.x - soleObjective.x;
                int dz = cell.z - soleObjective.z;
                int distSq = dx * dx + dz * dz;
                if (distSq >= objectiveHereSq)
                {
                    score = 0f;
                    return false;
                }

                // Strictly order-preserving with -sqrt(distSq) for RankedCells (exact float for distSq <= 2^24).
                score = -distSq;
                return true;
            }

            float distance = ObjectiveDistanceOf(cell);
            score = -distance;
            return distance < objectiveHere;
        }

        // ---- Random: reachable cells drawn uniformly. The sim draws from its own seeded stream
        // (rng_purpose kEnvRandomCandidates); the game's draws come from the game's Rand, seeded
        // by the tick and the pawn so a decision repeats, and cannot equal the sim's cells.

        private void Random()
        {
            List<int> list = ranked[(int)CandidateGenerator.Random];
            if (pool.Count <= 1)
            {
                return;
            }

            Rand.PushState(Gen.HashCombineInt(Find.TickManager.TicksGame, me.thingIDNumber));
            try
            {
                for (int draw = 0; draw < CandidateGenerators.RankedPerGenerator; draw++)
                {
                    int index = Rand.Range(0, pool.Count);
                    if (pool[index].Cell == me.Position)
                    {
                        continue;
                    }

                    if (!list.Contains(index))
                    {
                        list.Add(index);
                        currentFrame?.RandomCandidates.Add(pool[index].Cell);
                    }
                }
            }
            finally
            {
                Rand.PopState();
            }
        }

        // ---- The row's features (rwsim Generation::features).

        private CandidateValues Features(IntVec3 cell, Unity.Collections.NativeArray<byte>.ReadOnly avoidGrid)
        {
            CandidateValues v = CandidateValues.Empty;
            v.Dx = cell.x - me.Position.x;
            v.Dz = cell.z - me.Position.z;
            v.TravelTicks = Math.Max(ctx.TravelTicks(cell), 0);

            bool hasNearSeen = false;
            byte nearSeenBy = 0;
            if (threats.Count > 0)
            {
                int poolAt = PoolOf(cell);
                if (poolAt >= 0 && pool[poolAt].Near)
                {
                    hasNearSeen = true;
                    nearSeenBy = pool[poolAt].SeenBy;
                    float total = 0f;
                    int baseSlot = poolAt * CandidateGenerators.Threats;
                    for (int k = 0; k < threats.Count; k++)
                    {
                        total += poolCover[baseSlot + k];
                    }

                    v.Cover = total / threats.Count;
                }
                else
                {
                    float total = 0f;
                    for (int k = 0; k < threats.Count; k++)
                    {
                        IntVec3 source = threats[k].Pos;
                        if (sight.SeesFrom(source, cell))
                        {
                            nearSeenBy |= (byte)(1 << k);
                            total += sight.CoverFrom(source, cell);
                        }
                        else
                        {
                            total += 1f;
                        }
                    }

                    hasNearSeen = true;
                    v.Cover = total / threats.Count;
                }
            }

            int threatCount = threats.Count;
            for (int s = 0; s < standing.Count; s++)
            {
                Pawn enemy = standing[s];
                IntVec3 ePos = enemy.Position;
                if (hasNearSeen && s < threatCount)
                {
                    if ((nearSeenBy & (1 << s)) != 0)
                    {
                        v.EnemyLos++;
                    }
                }
                else if (sight.SeesFrom(ePos, cell))
                {
                    v.EnemyLos++;
                }

                float distance = cell.DistanceTo(ePos);
                if (v.NearestEnemyDistance < 0f || distance < v.NearestEnemyDistance)
                {
                    v.NearestEnemyDistance = distance;
                }
            }

            bool useWeaponAcc = !currentBuilder.UsesCombatExtended;
            ref PawnSnapshot selfSnap = ref currentBuilder.PawnCache.Get(me, currentBuilder, isSelf: true);
            for (int k = 0; k < threats.Count; k++)
            {
                Threat threat = threats[k];
                int dx = cell.x - threat.Pos.x;
                int dz = cell.z - threat.Pos.z;
                int distSq = dx * dx + dz * dz;
                if (threat.HasMyVerb
                    && (!threat.OneByOne || (distSq <= threat.MyRangeSq && distSq >= threat.MyMinRangeSq)))
                {
                    bool wasInit = selfSnap.ShotProfile.Initialized;
                    if (CellShots.TryHitChance(ref selfSnap.ShotProfile, me, ranged, cell, threat.Pawn, threat.Pos,
                        myWeapon, useWeaponAcc, sight, out float mine))
                    {
                        if (!wasInit && selfSnap.ShotProfile.Initialized)
                        {
                            currentBuilder.PawnCache.StoreShotProfile(me, in selfSnap.ShotProfile);
                        }

                        v.MyHitChance = Mathf.Max(v.MyHitChance, mine);
                        if (distSq > threat.RangeSq)
                        {
                            v.RangeAdvantage = true;
                        }
                    }
                }

                if (threat.Verb != null && (!meOneByOne || distSq <= threat.RangeSq))
                {
                    ref PawnSnapshot threatSnap = ref currentBuilder.PawnCache.Get(threat.Pawn, currentBuilder, isSelf: false);
                    bool wasInit = threatSnap.ShotProfile.Initialized;
                    if (CellShots.TryHitChance(ref threatSnap.ShotProfile, threat.Pawn, threat.Verb, threat.Pos,
                        me, cell, threatSnap.Weapon, true, sight, out float theirs))
                    {
                        if (!wasInit && threatSnap.ShotProfile.Initialized)
                        {
                            currentBuilder.PawnCache.StoreShotProfile(threat.Pawn, in threatSnap.ShotProfile);
                        }

                        v.TheirHitChance = Mathf.Max(v.TheirHitChance, theirs);
                    }
                }
            }

            if (crossfireTarget != null && crossfireRefs.Count > 0)
            {
                v.CrossfireAngle = SmallestAngle(cell, crossfireTarget.Position);
            }

            foreach (MeleeFight fight in fights)
            {
                IntVec3 enemy = fight.Enemy.Position;
                if (VerbUtility.InterceptChanceFactorFromDistance(cell.ToVector3Shifted(), fight.Ally.Position) == 0f
                    && cell.DistanceToSquared(enemy) > fight.Ally.Position.DistanceToSquared(enemy))
                {
                    v.FriendlyFireFree = true;
                }
            }

            foreach (TurretArc turret in turrets)
            {
                if (!InArc(turret, cell))
                {
                    continue;
                }

                if (turret.Relation == StructureRelation.Friendly)
                {
                    v.InFriendlyTurretArc = true;
                }

                if (turret.Relation == StructureRelation.Hostile)
                {
                    v.InHostileTurretArc = true;
                }
            }

            Building[] edifices = map.edificeGrid.InnerArray;
            int mapW = map.Size.x;
            int mapH = map.Size.z;
            for (int d = 0; d < 4; d++)
            {
                IntVec3 dir = GenAdj.CardinalDirections[d];
                int sx = cell.x + dir.x;
                int sz = cell.z + dir.z;
                if ((uint)sx >= (uint)mapW || (uint)sz >= (uint)mapH)
                {
                    continue;
                }

                Building edifice = edifices[sz * mapW + sx];
                if (edifice == null)
                {
                    continue;
                }

                if (edifice is Building_Door)
                {
                    StructureRelation relation = Targets.RelationOf(ctx, edifice);
                    if (relation == StructureRelation.Friendly)
                    {
                        v.AdjacentToFriendlyDoor = true;
                    }

                    if (relation == StructureRelation.Hostile)
                    {
                        v.AdjacentToHostileDoor = true;
                        v.AdjacentToBreach = true;
                    }
                }

                if (TryGetStructure(edifice, out StructureInfo structure) && structure.PathBlocker)
                {
                    v.AdjacentToBreach = true;
                }
            }

            foreach (Pawn ally in ctx.Teammates)
            {
                float distance = cell.DistanceTo(ally.Position);
                if (v.NearestTeammateDistance < 0f || distance < v.NearestTeammateDistance)
                {
                    v.NearestTeammateDistance = distance;
                }

                if (ctx.Tier.SeeIntents && BrainControl.IsControlled(ally))
                {
                    BrainIntent intent = BrainControl.Intent(ally);
                    if (intent.Kind == IntentKind.Move && intent.Target.IsValid && intent.Target.Cell == cell)
                    {
                        v.Reserved = true;
                    }
                }
            }

            foreach (IntVec3 objective in ctx.Objectives)
            {
                float distance = cell.DistanceTo(objective);
                if (v.ObjectiveDistance < 0f || distance < v.ObjectiveDistance)
                {
                    v.ObjectiveDistance = distance;
                }
            }

            if (!v.Reserved && currentBuilder.PawnCache.IsActivelyReservedByOther(map, ctx.Tick, cell, me))
            {
                v.Reserved = true;
            }

            // Read via AvoidGrid.Grid (fetched once per decision so RimWorld regenerates a dirty grid
            // immediately after turrets or walls are spawned or destroyed).
            v.AvoidWeight = avoidGrid[map.cellIndices.CellToIndex(cell)];
            return v;
        }

        private struct Threat
        {
            public Pawn Pawn;
            public IntVec3 Pos;
            public bool OneByOne;

            // The threat's primary ranged verb and its reach: the verb's range, else melee reach.
            public Verb Verb;
            public float Range;
            public float RangeSq;

            // The pawn's primary ranged verb against the threat: its range and the minimum range it has at this target.
            public bool HasMyVerb;
            public float MyRange;
            public float MyRangeSq;
            public float MyMinRange;
            public float MyMinRangeSq;
        }

        private struct MeleeFight
        {
            public Pawn Ally;
            public Pawn Enemy;
        }

        private struct TurretArc
        {
            public Building_TurretGun Turret;
            public IntVec3 Pos;
            public CellRect Rect;
            public StructureRelation Relation;
            public Verb Verb;
            public float Range;
            public float RangeSq;
            public float MinRangeSq;
            public float ReachPlus2Sq;
            public bool RequireLos;
            public bool FastVanilla;
        }
    }
}
