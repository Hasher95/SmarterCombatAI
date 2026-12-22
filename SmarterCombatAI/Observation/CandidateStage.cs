using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using SmarterCombatAI.Observation.Families;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Selects destinations and writes the candidate rows. Jobs, structures and live hit
    /// chances are evaluated here on the game thread, after any worker result is checked.
    /// </summary>
    internal sealed class CandidateStage
    {
        private readonly CandidateFields fields;
        private readonly SightCache sight;
        private readonly CandidateInputs inputs = new();
        private readonly CandidatePool livePool = new();
        private readonly CandidateRanking ranking;
        private readonly Verb[] threatVerbs = new Verb[CandidateGenerators.Threats];
        private readonly HashSet<int> breachSeen = new();
        private readonly List<TurretArc> turrets = new();
        private readonly List<Pawn> standing = new();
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
        private bool meOneByOne;

        public CandidateStage(SchemaBinding binding, SightCache sight)
        {
            fields = new CandidateFields(binding);
            this.sight = sight;
            ranking = new CandidateRanking(inputs, sight);
        }

        public void Build(ObservationBuilder builder, PrepWorkerSlot prep = null)
        {
            currentBuilder = builder;
            ctx = builder.Context;
            currentFrame = builder.Frame;
            targets = builder.Targets;
            myWeapon = builder.MyWeapon;
            map = ctx.Map;
            me = ctx.Pawn;
            if (me == null || !me.Spawned)
                return;

            sight.Sync(map, ctx.Tick);
            sight.Mirror.SyncStandingPawns(ctx.Tick, force: !builder.PawnCache.BatchActive);
            meOneByOne = me.def.size.x == 1 && me.def.size.z == 1;
            ranged = ctx.Primary.Present ? ctx.Primary.Verb : null;
            inputs.Capture(ctx, builder, myWeapon);
            CollectTurrets();
            CollectTargets();

            picks.Clear();
            picks.Add(new CandidatePick
            {
                Pool = -1,
                Generator = CandidateGenerator.Current,
                Generators = CandidateGenerators.Bit(CandidateGenerator.Current),
            });

            CandidatePool candidates = ctx.CanAct ? SelectCells(prep) : null;
            WriteRows(candidates);
        }

        private void CollectTargets()
        {
            structureIndex.Clear();
            for (int i = 0; i < targets.Structures.Count; i++)
                structureIndex[targets.Structures[i].Thing] = i;

            standing.Clear();
            Array.Clear(threatVerbs);
            foreach (Pawn enemy in ctx.Enemies)
            {
                if (enemy.Downed)
                    continue;

                if (standing.Count < inputs.ThreatCount)
                    threatVerbs[standing.Count] = CandidateInputs.RangedVerb(enemy);
                standing.Add(enemy);
            }
        }

        private CandidatePool SelectCells(PrepWorkerSlot prep)
        {
            bool prepared = prep != null && prep.Travel == ctx.Travel.Current && inputs.SameArea(prep.Inputs);
            CandidatePool cells = prepared ? prep.Candidates : livePool;
            if (!prepared)
                cells.BuildLive(map, ctx.Travel.Current, inputs, sight);

            ranking.ScoreCells(cells, sight.Mirror.IsDoor, ctx.Travel.OpenableDoors, prepared ? prep.Inputs : null);

            // These generators use current structures and RimWorld's random stream.
            Breach(cells);
            Random(cells);
            picks[0] = new CandidatePick
            {
                Pool = cells.IndexOf(me.Position),
                Generator = CandidateGenerator.Current,
                Generators = picks[0].Generators
            };
            CandidateSelection.Select(cells.Ranked, ctx.Tier.MaxCandidates, currentFrame.Candidates.Capacity,
                picks, next, taken, BreathableRetreat(cells.Cells));
            return cells;
        }

        private void WriteRows(CandidatePool cells)
        {
            var avoidance = map.avoidGrid.Grid;
            bool ce = currentBuilder.UsesCombatExtended;
            bool vacuum = currentBuilder.Schema.Version >= 8 && PawnReader.InVacuum(map);
            for (int i = 0; i < picks.Count && i < currentFrame.Candidates.Capacity; i++)
            {
                int index = picks[i].Pool;
                IntVec3 cell = index >= 0 ? cells.Cells[index].Cell : me.Position;
                int row = currentFrame.Candidates.Add(cell);
                CandidateValues values = Features(cells, index, cell, avoidance);
                if (ce)
                    CeDetector.Api.Candidate(map, cell, ref values);
                values.Generators = picks[i].Generators;
                if (vacuum)
                    values.Vacuum = cell.GetVacuum(map);
                fields.Write(currentFrame.Candidates.Writer(row), values);
            }
        }

        private int BreathableRetreat(List<CandidateCell> pool)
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

        // ---- Breach: beside a hostile door or a path-blocking structure, a hostile turret's blind
        // spots, and a friendly turret's arc.

        private void Breach(CandidatePool cells)
        {
            var pool = cells.Cells;
            var nearPoolIndices = cells.Nearby;
            var poolIndex = cells.Index;
            var ranked = cells.Ranked;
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
                    CandidateCell cell = pool[i];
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

        private void Random(CandidatePool cells)
        {
            var pool = cells.Cells;
            var ranked = cells.Ranked;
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
                        currentFrame.RandomCandidates.Add(pool[index].Cell);
                    }
                }
            }
            finally
            {
                Rand.PopState();
            }
        }

        // ---- The row's features (rwsim Generation::features).

        private CandidateValues Features(CandidatePool cells, int poolAt, IntVec3 cell, Unity.Collections.NativeArray<byte>.ReadOnly avoidGrid)
        {
            CandidateValues v = CandidateValues.Empty;
            v.Dx = cell.x - me.Position.x;
            v.Dz = cell.z - me.Position.z;
            v.TravelTicks = Math.Max(ctx.TravelTicks(cell), 0);

            bool hasNearSeen = false;
            byte nearSeenBy = 0;
            if (inputs.ThreatCount > 0)
            {
                if (poolAt >= 0 && cells.Cells[poolAt].Near)
                {
                    hasNearSeen = true;
                    nearSeenBy = cells.Cells[poolAt].SeenBy;
                    float total = 0f;
                    for (int k = 0; k < inputs.ThreatCount; k++)
                    {
                        total += cells.Cover(poolAt, k);
                    }

                    v.Cover = total / inputs.ThreatCount;
                }
                else
                {
                    float total = 0f;
                    for (int k = 0; k < inputs.ThreatCount; k++)
                    {
                        IntVec3 source = inputs.Threats[k].Pos;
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
                    v.Cover = total / inputs.ThreatCount;
                }
            }

            int threatCount = inputs.ThreatCount;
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
            for (int k = 0; k < inputs.ThreatCount; k++)
            {
                CandidateThreat threat = inputs.Threats[k];
                Pawn opponent = standing[k];
                Verb theirVerb = threatVerbs[k];
                int dx = cell.x - threat.Pos.x;
                int dz = cell.z - threat.Pos.z;
                int distSq = dx * dx + dz * dz;
                if (inputs.HasRanged
                    && (opponent.def.size.x != 1 || opponent.def.size.z != 1 || (distSq <= inputs.MyRange * inputs.MyRange && distSq >= threat.MyMinRange * threat.MyMinRange)))
                {
                    bool wasInit = selfSnap.ShotProfile.Initialized;
                    if (CellShots.TryHitChance(ref selfSnap.ShotProfile, me, ranged, cell, opponent, threat.Pos,
                        myWeapon, useWeaponAcc, sight, out float mine))
                    {
                        if (!wasInit && selfSnap.ShotProfile.Initialized)
                        {
                            currentBuilder.PawnCache.Stats.StoreShotProfile(me, in selfSnap.ShotProfile);
                        }

                        v.MyHitChance = Mathf.Max(v.MyHitChance, mine);
                        if (distSq > threat.Range * threat.Range)
                        {
                            v.RangeAdvantage = true;
                        }
                    }
                }

                if (theirVerb != null && (!meOneByOne || distSq <= threat.Range * threat.Range))
                {
                    ref PawnSnapshot threatSnap = ref currentBuilder.PawnCache.Get(opponent, currentBuilder, isSelf: false);
                    bool wasInit = threatSnap.ShotProfile.Initialized;
                    if (CellShots.TryHitChance(ref threatSnap.ShotProfile, opponent, theirVerb, threat.Pos,
                        me, cell, threatSnap.Weapon, true, sight, out float theirs))
                    {
                        if (!wasInit && threatSnap.ShotProfile.Initialized)
                        {
                            currentBuilder.PawnCache.Stats.StoreShotProfile(opponent, in threatSnap.ShotProfile);
                        }

                        v.TheirHitChance = Mathf.Max(v.TheirHitChance, theirs);
                    }
                }
            }

            if (inputs.HasCrossfire)
            {
                v.CrossfireAngle = ranking.CrossfireAngle(cell);
            }

            foreach (MeleeFight fight in inputs.Fights)
            {
                IntVec3 enemy = fight.EnemyPos;
                if (VerbUtility.InterceptChanceFactorFromDistance(cell.ToVector3Shifted(), fight.AllyPos) == 0f
                    && cell.DistanceToSquared(enemy) > fight.AllyPos.DistanceToSquared(enemy))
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
