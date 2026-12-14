using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using SmarterCombatAI.Observation.Families;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// The ability_cell family: the cells a Use ability may target and their features (rwsim
    /// env/ability_cells.cpp, line for line on the game's own functions). Only the generators the
    /// pawn's usables need run (<see cref="AbilityCellNeeds"/>); whether a usable may target a cell
    /// is the usable's own legality query, never the generator's. Made once per schema with the
    /// observation builder; reused.
    /// </summary>
    internal sealed class AbilityCellStage
    {
        private static readonly float[] FlankTurns = { 45f, -45f, 90f, -90f };

        private readonly AbilityCellFields fields;
        private readonly SightCache sight;
        private readonly AbilityCellLists lists = new AbilityCellLists();
        private readonly List<AbilityCellPick> picks = new List<AbilityCellPick>(32);
        private readonly List<Pawn> standing = new List<Pawn>();
        private readonly List<Pawn> threats = new List<Pawn>(CandidateGenerators.Threats);
        private readonly List<TurretArc> turrets = new List<TurretArc>();
        private readonly List<IntVec3> centres = new List<IntVec3>();
        private readonly List<Scored> scored = new List<Scored>();
        private readonly List<Pawn> allies = new List<Pawn>();
        private readonly HashSet<int> seenGearCells = new HashSet<int>();
        private readonly Dictionary<ApparelUpgradeKey, GearValues> apparelGearMemo = new Dictionary<ApparelUpgradeKey, GearValues>();
        private readonly Dictionary<int, GearValues> cellGearCache = new Dictionary<int, GearValues>();

        private readonly struct ApparelUpgradeKey : IEquatable<ApparelUpgradeKey>
        {
            public readonly ThingDef Def;
            public readonly ThingDef Stuff;
            public readonly QualityCategory Quality;
            public readonly int HpBucket;

            public ApparelUpgradeKey(ThingDef def, ThingDef stuff, QualityCategory quality, int hpBucket)
            {
                Def = def;
                Stuff = stuff;
                Quality = quality;
                HpBucket = hpBucket;
            }

            public bool Equals(ApparelUpgradeKey other) =>
                Def == other.Def && Stuff == other.Stuff && Quality == other.Quality && HpBucket == other.HpBucket;

            public override bool Equals(object obj) => obj is ApparelUpgradeKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Def?.shortHash ?? 0;
                    h = h * 397 ^ (Stuff?.shortHash ?? 0);
                    h = h * 397 ^ (int)Quality;
                    return h * 397 ^ HpBucket;
                }
            }
        }

        private DecisionContext ctx;
        private Map map;
        private Pawn me;
        private AbilityCellNeeds needs;
        private bool supportsManning;
        private bool supportsGear;
        private bool combatExtended;
        private ArmorRatings gearBefore;
        private PawnReader.PawnNaturalArmor gearNaturalArmor;
        private bool hasGearNaturalArmor;

        public AbilityCellStage(SchemaBinding binding, SightCache sight)
        {
            fields = new AbilityCellFields(binding);
            this.sight = sight;
        }

        /// <summary>
        /// Fills the frame's ability cell rows for the needs of the pawn's usables: none without a
        /// generator to run or for a pawn that cannot act. Reads the frame's candidate rows (the
        /// candidate generator proposes rows 1 on).
        /// </summary>
        public void Build(ObservationBuilder builder, AbilityCellNeeds cellNeeds)
        {
            DecisionContext context = builder.Context;
            ObservationFrame frame = builder.Frame;
            if (cellNeeds.Generators == 0 || !context.CanAct)
            {
                return;
            }

            ctx = context;
            map = context.Map;
            me = context.Pawn;
            needs = cellNeeds;
            supportsManning = builder.SupportsManning;
            supportsGear = builder.SupportsGear;
            combatExtended = builder.UsesCombatExtended;
            if (supportsGear)
            {
                gearBefore = builder.MyArmor;
                hasGearNaturalArmor = false;
                cellGearCache.Clear();
            }
            sight.Sync(map, context.Tick);
            sight.Mirror?.SyncStandingPawns(context.Tick, force: !builder.PawnCache.BatchActive);
            lists.Clear();
            standing.Clear();
            threats.Clear();
            foreach (Pawn enemy in context.Enemies)
            {
                if (enemy.Downed)
                {
                    continue;
                }

                standing.Add(enemy);
                if (threats.Count < CandidateGenerators.Threats)
                {
                    threats.Add(enemy);
                }
            }

            turrets.Clear();
            foreach (StructureInfo structure in builder.Targets.Structures)
            {
                if (structure.Turret && structure.Relation != StructureRelation.Neutral && structure.Thing is Building_TurretGun turret
                    && StructureFamily.TurretCanFire(turret))
                {
                    Verb verb = turret.AttackVerb;
                    float range = combatExtended ? CeDetector.Api.EffectiveRange(verb) : verb.EffectiveRange;
                    VerbProperties props = verb.verbProps;
                    float minRange = props.EffectiveMinRange(allowAdjacentShot: true);
                    bool fastVanilla = !combatExtended && !props.IsMeleeAttack && range > 1.42f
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
                        RequireLos = props.requireLineOfSight,
                        FastVanilla = fastVanilla,
                    });
                }
            }

            if (needs.Wants(AbilityCellGenerator.Self))
            {
                Add(AbilityCellGenerator.Self, me.Position);
            }

            if (needs.Wants(AbilityCellGenerator.Enemy))
            {
                if (needs.TurretTargets)
                {
                    foreach (StructureInfo structure in builder.Targets.Structures)
                    {
                        if (structure.Relation == StructureRelation.Hostile
                            && MountOrders.TargetTurretLegal(me, structure.Thing))
                        {
                            Add(AbilityCellGenerator.Enemy, structure.Thing.Position);
                        }
                    }
                }

                foreach (Pawn enemy in standing)
                {
                    Add(AbilityCellGenerator.Enemy, enemy.Position);
                }
            }

            if (needs.Wants(AbilityCellGenerator.BesideEnemy))
            {
                foreach (Pawn enemy in standing)
                {
                    IntVec3 at = Beside(enemy.Position, me.Position);
                    if (at.IsValid)
                    {
                        Add(AbilityCellGenerator.BesideEnemy, at);
                    }
                }
            }

            if (needs.Wants(AbilityCellGenerator.Cluster))
            {
                Cluster();
            }

            if (needs.Wants(AbilityCellGenerator.FireLine))
            {
                FireLine();
            }

            if (needs.Wants(AbilityCellGenerator.BesideAlly))
            {
                BesideAlly();
            }

            if (needs.Wants(AbilityCellGenerator.Choke))
            {
                Choke();
            }

            if (needs.Wants(AbilityCellGenerator.Flank))
            {
                Flank();
            }

            if (needs.Wants(AbilityCellGenerator.BeyondWall))
            {
                BeyondWall();
            }

            if (needs.Wants(AbilityCellGenerator.Candidate))
            {
                for (int row = 1; row < frame.Candidates.Count; row++)
                {
                    Add(AbilityCellGenerator.Candidate, frame.Candidates[row]);
                }
            }

            if (needs.Wants(AbilityCellGenerator.Weapon))
            {
                Weapon();
            }

            if (needs.Wants(AbilityCellGenerator.Mannable))
            {
                Mannable();
            }

            if (needs.Wants(AbilityCellGenerator.Gear))
            {
                Gear();
            }

            lists.Select(frame.AbilityCells.Capacity, picks);
            foreach (AbilityCellPick pick in picks)
            {
                IntVec3 cell = map.cellIndices.IndexToCell(pick.Cell);
                int row = frame.AbilityCells.Add(cell);
                AbilityCellValues values = Features(cell);
                values.Generators = pick.Generators;
                fields.Write(frame.AbilityCells.Writer(row), values);
            }
        }

        private void Add(AbilityCellGenerator generator, IntVec3 cell)
        {
            if (cell.InBounds(map))
            {
                lists.Add(generator, map.cellIndices.CellToIndex(cell));
            }
        }

        // A standing pawn other than the deciding one stands on the cell.
        private bool Occupied(IntVec3 cell)
        {
            MapGeometryMirror mirror = sight.Mirror;
            if (mirror != null && (uint)cell.x < (uint)mirror.SizeX && (uint)cell.z < (uint)mirror.SizeZ)
            {
                int idx = cell.z * mirror.SizeX + cell.x;
                byte cnt = mirror.StandingPawnCount[idx];
                return cnt > 1 || (cnt == 1 && mirror.StandingPawnId[idx] != me.thingIDNumber);
            }

            List<Thing> things = cell.GetThingList(map);
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i] is Pawn pawn && pawn != me && pawn.Spawned && !pawn.Downed)
                {
                    return true;
                }
            }

            return false;
        }

        private bool FreeStandable(IntVec3 cell)
        {
            MapGeometryMirror mirror = sight.Mirror;
            if (mirror != null)
            {
                if ((uint)cell.x >= (uint)mirror.SizeX || (uint)cell.z >= (uint)mirror.SizeZ)
                {
                    return false;
                }

                int idx = cell.z * mirror.SizeX + cell.x;
                if (mirror.NonStandableStatic[idx] != 0)
                {
                    return false;
                }

                byte cnt = mirror.StandingPawnCount[idx];
                if (cnt > 1 || (cnt == 1 && mirror.StandingPawnId[idx] != me.thingIDNumber))
                {
                    return false;
                }

                return map.pathing.Normal.pathGrid.WalkableFast(idx);
            }

            return cell.InBounds(map) && cell.Standable(map) && !Occupied(cell);
        }

        // The free standable cell nearest the cell within two cells (GenRadial order), or invalid.
        private IntVec3 Snap(IntVec3 cell)
        {
            int count = GenRadial.NumCellsInRadius(2f);
            for (int i = 0; i < count; i++)
            {
                IntVec3 at = cell + GenRadial.RadialPattern[i];
                if (FreeStandable(at))
                {
                    return at;
                }
            }

            return IntVec3.Invalid;
        }

        // The free standable 8-way neighbour of the cell nearest to toward (ties in GenAdj order), or invalid.
        private IntVec3 Beside(IntVec3 cell, IntVec3 toward)
        {
            IntVec3 best = IntVec3.Invalid;
            int bestDistance = 0;
            for (int i = 0; i < 8; i++)
            {
                IntVec3 at = cell + GenAdj.AdjacentCells[i];
                if (!FreeStandable(at))
                {
                    continue;
                }

                int distance = at.DistanceToSquared(toward);
                if (!best.IsValid || distance < bestDistance)
                {
                    best = at;
                    bestDistance = distance;
                }
            }

            return best;
        }

        // Blast centres over the standing enemies within the largest area radius: each enemy's cell
        // and the midpoint of each pair within twice the radius, by enemies caught less twice the
        // allies (the pawn included) caught, then nearest the pawn.
        private void Cluster()
        {
            float radius = needs.AreaRadius;
            if (radius <= 0f)
            {
                return;
            }

            centres.Clear();
            for (int i = 0; i < standing.Count; i++)
            {
                centres.Add(standing[i].Position);
                for (int j = i + 1; j < standing.Count; j++)
                {
                    IntVec3 a = standing[i].Position;
                    IntVec3 b = standing[j].Position;
                    if (a.DistanceTo(b) <= 2f * radius)
                    {
                        centres.Add(new IntVec3(Mathf.RoundToInt((a.x + b.x) * 0.5f), 0, Mathf.RoundToInt((a.z + b.z) * 0.5f)));
                    }
                }
            }

            scored.Clear();
            for (int i = 0; i < centres.Count; i++)
            {
                IntVec3 centre = centres[i];
                int enemies = 0;
                foreach (Pawn enemy in standing)
                {
                    enemies += enemy.Position.InHorDistOf(centre, radius) ? 1 : 0;
                }

                int alliesCaught = me.Position.InHorDistOf(centre, radius) ? 1 : 0;
                foreach (Pawn mate in ctx.Teammates)
                {
                    if (!mate.Downed && mate.Position.InHorDistOf(centre, radius))
                    {
                        alliesCaught++;
                    }
                }

                int score = enemies - 2 * alliesCaught;
                if (score > 0)
                {
                    scored.Add(new Scored { Cell = centre, Primary = -score, Secondary = centre.DistanceToSquared(me.Position), Order = i });
                }
            }

            scored.Sort(ScoredOrder.Instance);
            foreach (Scored entry in scored)
            {
                Add(AbilityCellGenerator.Cluster, entry.Cell);
            }
        }

        // Per threat, the midpoint of its line to the pawn and the cell two cells from the pawn toward it.
        private void FireLine()
        {
            IntVec3 from = me.Position;
            foreach (Pawn threat in threats)
            {
                IntVec3 to = threat.Position;
                Add(AbilityCellGenerator.FireLine,
                    new IntVec3(Mathf.RoundToInt((from.x + to.x) * 0.5f), 0, Mathf.RoundToInt((from.z + to.z) * 0.5f)));
                float distance = from.DistanceTo(to);
                if (distance > 2f)
                {
                    float step = 2f / distance;
                    Add(AbilityCellGenerator.FireLine,
                        new IntVec3(from.x + Mathf.RoundToInt((to.x - from.x) * step), 0, from.z + Mathf.RoundToInt((to.z - from.z) * step)));
                }
            }
        }

        // Per standing teammate, melee teammates first, then the rest, each group nearest first, the
        // free standable neighbour nearest the nearest standing enemy.
        private void BesideAlly()
        {
            IntVec3 toward = standing.Count == 0 ? me.Position : standing[0].Position;
            allies.Clear();
            foreach (Pawn mate in ctx.Teammates)
            {
                if (!mate.Downed && !PawnReader.MainAttackShoots(mate))
                {
                    allies.Add(mate);
                }
            }

            foreach (Pawn mate in ctx.Teammates)
            {
                if (!mate.Downed && PawnReader.MainAttackShoots(mate))
                {
                    allies.Add(mate);
                }
            }

            foreach (Pawn mate in allies)
            {
                IntVec3 at = Beside(mate.Position, toward);
                if (at.IsValid)
                {
                    Add(AbilityCellGenerator.BesideAlly, at);
                }
            }
        }

        // Along the nearest standing enemy's walking path to the pawn, doors and cells with at most
        // four standable neighbours, with the path cells on either side, nearest the enemy first.
        private void Choke()
        {
            if (standing.Count == 0)
            {
                return;
            }

            Pawn enemy = standing[0];
            PawnPath path = map.pathFinder.FindPathNow(enemy.Position, me.Position,
                TraverseParms.For(enemy, Danger.Deadly, TraverseMode.ByPawn, canBashDoors: false), null, PathEndMode.OnCell);
            try
            {
                if (path == null || !path.Found)
                {
                    return;
                }

                // The nodes run from the destination (the pawn) back to the enemy: walk them from the enemy's end.
                List<IntVec3> nodes = path.NodesReversed;
                for (int k = nodes.Count - 1; k >= 0; k--)
                {
                    if (!Narrow(nodes[k]))
                    {
                        continue;
                    }

                    if (k + 1 < nodes.Count)
                    {
                        ProposeChoke(nodes[k + 1], enemy);
                    }

                    ProposeChoke(nodes[k], enemy);
                    if (k > 0)
                    {
                        ProposeChoke(nodes[k - 1], enemy);
                    }
                }
            }
            finally
            {
                path?.ReleaseToPool();
            }
        }

        private bool Narrow(IntVec3 cell)
        {
            if (cell.GetEdifice(map) is Building_Door)
            {
                return true;
            }

            int open = 0;
            for (int i = 0; i < 8; i++)
            {
                open += (cell + GenAdj.AdjacentCells[i]).Standable(map) ? 1 : 0;
            }

            return open <= 4;
        }

        private void ProposeChoke(IntVec3 cell, Pawn enemy)
        {
            if (cell != enemy.Position && cell != me.Position)
            {
                Add(AbilityCellGenerator.Choke, cell);
            }
        }

        // Around the nearest threat, the pawn's offset from it turned 45 and 90 degrees each way,
        // snapped to the nearest free standable cell.
        private void Flank()
        {
            if (threats.Count == 0)
            {
                return;
            }

            IntVec3 centre = threats[0].Position;
            float dx = me.Position.x - centre.x;
            float dz = me.Position.z - centre.z;
            foreach (float degrees in FlankTurns)
            {
                float radians = degrees * Mathf.Deg2Rad;
                float cos = Mathf.Cos(radians);
                float sin = Mathf.Sin(radians);
                var at = new IntVec3(centre.x + Mathf.RoundToInt(dx * cos - dz * sin), 0, centre.z + Mathf.RoundToInt(dx * sin + dz * cos));
                IntVec3 snapped = Snap(at);
                if (snapped.IsValid)
                {
                    Add(AbilityCellGenerator.Flank, snapped);
                }
            }
        }

        // Free standable cells within the largest jump range that the pawn sees and walking reaches
        // late (beyond twice the straight walk at its ticks per cell) or never, best covered from
        // the threats first, then nearest.
        private void BeyondWall()
        {
            float range = needs.JumpRange;
            if (range <= 0f)
            {
                return;
            }

            float ticksPerCell = me.TicksPerMoveCardinal;
            scored.Clear();
            int count = GenRadial.NumCellsInRadius(range);
            for (int i = 1; i < count; i++)
            {
                IntVec3 cell = me.Position + GenRadial.RadialPattern[i];
                if (!FreeStandable(cell) || !sight.SeesFrom(me.Position, cell))
                {
                    continue;
                }

                int travel = ctx.TravelTicks(cell);
                float straight = cell.DistanceTo(me.Position) * ticksPerCell;
                if (travel >= 0 && travel <= 2f * straight)
                {
                    continue;
                }

                float cover = 0f;
                foreach (Pawn threat in threats)
                {
                    cover += sight.ThreatCover(threat.Position, cell);
                }

                if (threats.Count > 0)
                {
                    cover /= threats.Count;
                }

                scored.Add(new Scored { Cell = cell, Primary = -cover, Secondary = cell.DistanceTo(me.Position), Order = i });
            }

            scored.Sort(ScoredOrder.Instance);
            foreach (Scored entry in scored)
            {
                Add(AbilityCellGenerator.BeyondWall, entry.Cell);
            }
        }

        // The cells of the weapons lying on the map that walking reaches, nearest first, ties in ListerThings order.
        private void Weapon()
        {
            scored.Clear();
            List<Thing> weapons = MapBuildingCache.OrderWeapons(map);
            for (int i = 0; i < weapons.Count; i++)
            {
                Thing thing = weapons[i];
                if (!thing.Spawned || thing.Destroyed || ctx.TravelTicks(thing.Position) < 0)
                {
                    continue;
                }

                scored.Add(new Scored { Cell = thing.Position, Primary = thing.Position.DistanceToSquared(me.Position), Order = i });
            }

            scored.Sort(ScoredOrder.Instance);
            foreach (Scored entry in scored)
            {
                Add(AbilityCellGenerator.Weapon, entry.Cell);
            }
        }

        // Friendly mannable turrets: the pawn's current emplacement first, then all faction emplacements
        // whose seat lies inside its allowed area and is reachable (or mannable), available ones first,
        // then nearest to the pawn, ties in ListerThings order (rwsim ability_cells.cpp mannable).
        private void Mannable()
        {
            DutyControl dutyControl = ControlTable.ForPawn(me);
            Building_Turret own = MountOrders.CrewedTurret(me);
            if (own != null)
            {
                Add(AbilityCellGenerator.Mannable, own.Position);
            }

            if (!dutyControl.AllowManTurret)
            {
                return;
            }

            scored.Clear();
            List<Building_Turret> mannable = MapBuildingCache.MannableTurrets(map);
            for (int i = 0; i < mannable.Count; i++)
            {
                Building_Turret turret = mannable[i];
                if (!turret.Spawned || turret.Destroyed || turret.Faction != me.Faction)
                {
                    continue;
                }

                IntVec3 seat = turret.InteractionCell;
                if (!dutyControl.AreaContains(seat)
                    || (ctx.TravelTicks(seat) < 0 && !MountOrders.CanManTurret(me, turret)))
                {
                    continue;
                }

                bool available = MountOrders.CanCrewTurret(me, turret) && MountOrders.TurretHasSupply(me, turret);
                scored.Add(new Scored
                {
                    Cell = turret.Position,
                    Primary = available ? 0f : 1f,
                    Secondary = seat.DistanceToSquared(me.Position),
                    Order = i,
                });
            }

            scored.Sort(ScoredOrder.Instance);
            foreach (Scored entry in scored)
            {
                Add(AbilityCellGenerator.Mannable, entry.Cell);
            }
        }

        // Loose apparel and stocked outfit stands the pawn walks to (a stand by its interaction cell):
        // upgrades first, then the nearer, ties in ListerThings order with the apparel before the stands
        // (rwsim ability_cells.cpp gear).
        private void Gear()
        {
            if (!GearOrders.UserReady(me))
            {
                return;
            }

            scored.Clear();
            seenGearCells.Clear();
            apparelGearMemo.Clear();
            if (!combatExtended && !hasGearNaturalArmor)
            {
                gearNaturalArmor = PawnReader.ReadNaturalArmor(me);
                hasGearNaturalArmor = true;
            }

            int order = 0;
            List<Thing> apparel = map.listerThings.ThingsInGroup(ThingRequestGroup.Apparel);
            for (int i = 0; i < apparel.Count; i++)
            {
                IntVec3 cell = apparel[i].Position;
                if (ctx.TravelTicks(cell) < 0)
                {
                    continue;
                }

                int cellIdx = map.cellIndices.CellToIndex(cell);
                if (!seenGearCells.Add(cellIdx))
                {
                    continue;
                }

                GearValues described;
                Apparel first = GearOrders.ApparelAt(map, cell);
                if (first != null && !CompBiocodable.IsBiocoded(first))
                {
                    QualityCategory quality = first.TryGetQuality(out QualityCategory q) ? q : QualityCategory.Normal;
                    int hpBucket = combatExtended ? first.HitPoints : 0;
                    var key = new ApparelUpgradeKey(first.def, first.Stuff, quality, hpBucket);
                    if (!apparelGearMemo.TryGetValue(key, out described))
                    {
                        described = GearOrders.Describe(me, cell, combatExtended, gearBefore, hasGearNaturalArmor, in gearNaturalArmor);
                        apparelGearMemo[key] = described;
                    }
                }
                else
                {
                    described = GearOrders.Describe(me, cell, combatExtended, gearBefore, hasGearNaturalArmor, in gearNaturalArmor);
                }

                cellGearCache[cellIdx] = described;
                scored.Add(new Scored
                {
                    Cell = cell,
                    Primary = described.Upgrade ? 0f : 1f,
                    Secondary = cell.DistanceToSquared(me.Position),
                    Order = order++,
                });
            }

            List<Building_OutfitStand> stands = MapBuildingCache.OutfitStands(map);
            for (int i = 0; i < stands.Count; i++)
            {
                Building_OutfitStand stand = stands[i];
                if (!stand.Spawned || stand.Destroyed || stand.HeldItems.Count == 0)
                {
                    continue;
                }

                IntVec3 seat = stand.InteractionCell;
                if (ctx.TravelTicks(seat) < 0)
                {
                    continue;
                }

                GearValues gear = GearOrders.Describe(me, stand.Position, combatExtended, gearBefore, hasGearNaturalArmor, in gearNaturalArmor);
                cellGearCache[map.cellIndices.CellToIndex(stand.Position)] = gear;
                scored.Add(new Scored
                {
                    Cell = stand.Position,
                    Primary = gear.Upgrade ? 0f : 1f,
                    Secondary = seat.DistanceToSquared(me.Position),
                    Order = order++,
                });
            }

            scored.Sort(ScoredOrder.Instance);
            foreach (Scored entry in scored)
            {
                Add(AbilityCellGenerator.Gear, entry.Cell);
            }
        }

        private AbilityCellValues Features(IntVec3 cell)
        {
            AbilityCellValues v = AbilityCellValues.Empty;
            v.Dx = cell.x - me.Position.x;
            v.Dz = cell.z - me.Position.z;
            Thing weapon = WeaponDescriptions.WeaponAt(map, cell);
            if (weapon != null)
            {
                v.Weapon = WeaponDescriptions.Describe(weapon);
            }

            if (supportsManning)
            {
                Building_Turret turret = MountOrders.MannableAt(me, cell);
                if (turret != null)
                {
                    v.FriendlyMannable = true;
                    v.MannableIsMortar = MountOrders.IsMortar(turret);
                    Pawn crew = MountOrders.ManningPawn(turret);
                    v.MannableIsMannedByOther = crew != null && crew != me;
                    v.MannableHasSupply = MountOrders.TurretHasSupply(me, turret);
                    for (int i = 0; i < standing.Count; i++)
                    {
                        if (MountOrders.TurretCanTarget(turret, standing[i]))
                        {
                            v.MannableInRangeOfEnemy = true;
                            break;
                        }
                    }
                }
            }

            if (supportsGear)
            {
                int cellIdx = map.cellIndices.CellToIndex(cell);
                if (cellGearCache.TryGetValue(cellIdx, out GearValues cachedGear))
                {
                    v.Gear = cachedGear;
                }
                else
                {
                    if (!combatExtended && !hasGearNaturalArmor)
                    {
                        gearNaturalArmor = PawnReader.ReadNaturalArmor(me);
                        hasGearNaturalArmor = true;
                    }

                    v.Gear = GearOrders.Describe(me, cell, combatExtended, gearBefore, hasGearNaturalArmor, in gearNaturalArmor);
                }
            }

            v.TravelTicks = ctx.TravelTicks(cell);
            v.Standable = cell.Standable(map);
            v.Occupied = Occupied(cell);
            if (threats.Count > 0)
            {
                float total = 0f;
                foreach (Pawn threat in threats)
                {
                    total += sight.ThreatCover(threat.Position, cell);
                }

                v.Cover = total / threats.Count;
            }

            float radius = needs.AreaRadius;
            foreach (Pawn enemy in standing)
            {
                if (sight.SeesFrom(enemy.Position, cell))
                {
                    v.EnemyLos++;
                }

                if (enemy.Position.InHorDistOf(cell, radius))
                {
                    v.EnemiesNear++;
                }

                float distance = cell.DistanceTo(enemy.Position);
                if (v.NearestEnemyDistance < 0f || distance < v.NearestEnemyDistance)
                {
                    v.NearestEnemyDistance = distance;
                }
            }

            v.AlliesNear = me.Position.InHorDistOf(cell, radius) ? 1 : 0;
            foreach (Pawn mate in ctx.Teammates)
            {
                if (!mate.Downed && mate.Position.InHorDistOf(cell, radius))
                {
                    v.AlliesNear++;
                }

                float distance = cell.DistanceTo(mate.Position);
                if (v.NearestTeammateDistance < 0f || distance < v.NearestTeammateDistance)
                {
                    v.NearestTeammateDistance = distance;
                }
            }

            v.InSmoke = map.gasGrid.CalculateGasEffects && cell.AnyGas(map, GasType.BlindSmoke);
            MapGeometryMirror mirror = sight.Mirror;
            foreach (TurretArc turret in turrets)
            {
                bool inArc;
                if (turret.FastVanilla && mirror != null)
                {
                    inArc = mirror.CanHitVanillaTurretCell(turret.Pos, in turret.Rect, turret.RangeSq,
                        turret.MinRangeSq, turret.RequireLos, cell);
                }
                else
                {
                    int dx = cell.x - turret.Pos.x;
                    int dz = cell.z - turret.Pos.z;
                    if (dx * dx + dz * dz > turret.RangeSq)
                    {
                        continue;
                    }

                    inArc = combatExtended
                        ? CeDetector.Api.CanHitTargetFrom(turret.Verb, turret.Pos, cell)
                        : turret.Verb.CanHitTargetFrom(turret.Pos, cell);
                }

                if (!inArc)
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
            public bool RequireLos;
            public bool FastVanilla;
        }

        // A proposal ranked by Primary, then Secondary, low first; Order (the proposal's place in its
        // source list) keeps the sort stable, as the sim's stable sorts are.
        private struct Scored
        {
            public IntVec3 Cell;
            public float Primary;
            public float Secondary;
            public int Order;
        }

        private sealed class ScoredOrder : IComparer<Scored>
        {
            public static readonly ScoredOrder Instance = new ScoredOrder();

            public int Compare(Scored a, Scored b)
            {
                if (a.Primary != b.Primary)
                {
                    return a.Primary < b.Primary ? -1 : 1;
                }

                if (a.Secondary != b.Secondary)
                {
                    return a.Secondary < b.Secondary ? -1 : 1;
                }

                return a.Order.CompareTo(b.Order);
            }
        }
    }
}
