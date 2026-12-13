using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Replay;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>A thing's owner seen from the deciding pawn (rwsim env/targets.hpp Relation), in the schema's label order.</summary>
    public enum StructureRelation : byte
    {
        Friendly,
        Hostile,
        Neutral,
    }

    /// <summary>One relevant structure and what makes it relevant (rwsim env/targets.hpp StructureInfo).</summary>
    public struct StructureInfo
    {
        public Thing Thing;
        public StructureRelation Relation;

        /// <summary>A turret (BuildingProperties.IsTurret).</summary>
        public bool Turret;

        public bool Door;

        /// <summary>An impassable edifice that is no turret.</summary>
        public bool Wall;

        /// <summary>A passable building of fillPercent 0.2 or more beside a standing pawn of the decision.</summary>
        public bool Cover;

        /// <summary>A CompPowerTrader, a CompPowerBattery or a CompExplosive.</summary>
        public bool PowerOrExplosive;

        /// <summary>Thing.FlammableNow.</summary>
        public bool Flammable;

        /// <summary>A scenario's high-value tag; the game has none, so false.</summary>
        public bool HighValue;

        /// <summary>PawnPathUtility.FirstBlockingBuilding on the pass-all-destroyable path to an objective.</summary>
        public bool PathBlocker;

        internal PowerRole PowerRole;
        internal int PoweredDefenses;
    }

    /// <summary>
    /// The Attack's typed targets beside the enemies (rwsim env/targets.cpp): structures, symmetric for
    /// both sides, and ground cells for a primary verb that targets cells. Reused between decisions.
    /// </summary>
    public sealed class Targets
    {
        /// <summary>The structure rows: the first 16 structures.</summary>
        public const int MaxStructureRows = 16;

        /// <summary>The cell target rows.</summary>
        public const int MaxCellTargets = 8;

        private static readonly StructureOrder Order = new StructureOrder();
        private static readonly Dictionary<ThingDef, DefStructureFlags> DefFlagsCache = new Dictionary<ThingDef, DefStructureFlags>();

        private readonly List<Building> blockers = new List<Building>(2);
        private readonly HashSet<Building> coverBuildings = new HashSet<Building>();
        private readonly HashSet<Building> consideredBuildings = new HashSet<Building>();
        private readonly PowerTargets powerTargets = new PowerTargets();
        private readonly Dictionary<PathBlockerKey, PathBlockerEntry> pathBlockerCache = new Dictionary<PathBlockerKey, PathBlockerEntry>();
        private Map pathBlockerMap;
        private int pathBlockerGeomVersion = -1;

        private const int PathBlockerTtlTicks = 600;

        private readonly struct PathBlockerKey : IEquatable<PathBlockerKey>
        {
            public readonly int BucketX;
            public readonly int BucketZ;
            public readonly int FactionId;
            public readonly int ObjectiveCell;

            public PathBlockerKey(int bucketX, int bucketZ, int factionId, int objectiveCell)
            {
                BucketX = bucketX;
                BucketZ = bucketZ;
                FactionId = factionId;
                ObjectiveCell = objectiveCell;
            }

            public bool Equals(PathBlockerKey other) =>
                BucketX == other.BucketX && BucketZ == other.BucketZ
                && FactionId == other.FactionId && ObjectiveCell == other.ObjectiveCell;

            public override bool Equals(object obj) => obj is PathBlockerKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = BucketX * 397 ^ BucketZ;
                    h = h * 397 ^ FactionId;
                    return h * 397 ^ ObjectiveCell;
                }
            }
        }

        private struct PathBlockerEntry
        {
            public int Tick;
            public Building Blocker;
        }

        /// <summary>
        /// Every relevant structure in priority order: turrets and path blockers, then sabotage
        /// targets, then doors, then the rest, each nearest first, ties by thingIDNumber. The first
        /// 16 are the structure rows; the candidate generators read them all.
        /// </summary>
        public List<StructureInfo> Structures { get; } = new List<StructureInfo>(64);

        /// <summary>Standing enemies' cells and explosive targets on exposed power infrastructure.</summary>
        public List<CellTarget> Cells { get; } = new List<CellTarget>(MaxCellTargets);

        /// <summary>The cell targets' blast radius: the primary verb's projectile's explosionRadius.</summary>
        public float CellBlastRadius { get; private set; }

        public int StructureRows => Structures.Count < MaxStructureRows ? Structures.Count : MaxStructureRows;

        public void Collect(DecisionContext context)
        {
            CollectStructures(context);
            CollectCells(context);
        }

        /// <summary>The relation of a thing's owner to the deciding pawn (rwsim relation_of).</summary>
        public static StructureRelation RelationOf(DecisionContext context, Thing thing)
        {
            Faction faction = thing.Faction;
            if (faction != null)
            {
                if (faction == context.Pawn.Faction)
                {
                    return StructureRelation.Friendly;
                }

                List<Pawn> mates = context.Teammates;
                for (int i = 0; i < mates.Count; i++)
                {
                    if (mates[i].Faction == faction)
                    {
                        return StructureRelation.Friendly;
                    }
                }

                if (context.Pawn.HostileTo(faction))
                {
                    return StructureRelation.Hostile;
                }
            }

            return StructureRelation.Neutral;
        }

        private void CollectStructures(DecisionContext context)
        {
            Structures.Clear();
            powerTargets.Clear();
            consideredBuildings.Clear();
            if (context.Map == null)
            {
                return;
            }

            FindPathBlockers(context);
            CollectCoverBuildings(context);
            bool hasCover = coverBuildings.Count > 0;
            bool hasBlockers = blockers.Count > 0;

            List<Building> candidates = MapBuildingCache.Structures(context.Map);
            for (int i = 0; i < candidates.Count; i++)
            {
                Building building = candidates[i];
                if (consideredBuildings.Add(building))
                {
                    Consider(context, building, hasCover, hasBlockers);
                }
            }

            if (hasCover)
            {
                foreach (Building cover in coverBuildings)
                {
                    if (consideredBuildings.Add(cover))
                    {
                        Consider(context, cover, hasCover, hasBlockers);
                    }
                }
            }

            for (int i = 0; i < blockers.Count; i++)
            {
                Building blocker = blockers[i];
                if (consideredBuildings.Add(blocker))
                {
                    Consider(context, blocker, hasCover, hasBlockers);
                }
            }

            List<Thing> explosiveItems = MapBuildingCache.ExplosiveItems(context.Map);
            for (int i = 0; i < explosiveItems.Count; i++)
            {
                Thing item = explosiveItems[i];
                if (!item.Spawned || item.Destroyed)
                {
                    continue;
                }

                Structures.Add(new StructureInfo
                {
                    Thing = item,
                    PowerOrExplosive = true,
                    Flammable = item.FlammableNow,
                    Relation = RelationOf(context, item),
                });
            }

            Order.Origin = context.Pawn.Position;
            Structures.Sort(Order);
        }

        private void Consider(DecisionContext context, Building building, bool hasCover, bool hasBlockers)
        {
            if (!building.Spawned || building.Destroyed || PowerTargets.IsUntargetableInfrastructure(building))
            {
                return;
            }

            DefStructureFlags flags = GetDefFlags(building.def);
            bool door = flags.Door && building is Building_Door;
            bool cover = hasCover && flags.PossibleCover && coverBuildings.Contains(building);
            bool pathBlocker = hasBlockers && blockers.Contains(building);
            if (!flags.Turret && !door && !cover && !flags.PowerOrExplosive && !pathBlocker && !flags.HasPower)
            {
                return;
            }

            var info = new StructureInfo
            {
                Thing = building,
                Turret = flags.Turret,
                Door = door,
                Wall = flags.Wall,
                Cover = cover,
                PowerOrExplosive = flags.PowerOrExplosive,
                PathBlocker = pathBlocker,
                Flammable = building.FlammableNow,
                Relation = RelationOf(context, building),
            };
            if (flags.HasPower)
            {
                powerTargets.Read(context, ref info);
            }

            if (flags.Turret || door || cover || flags.PowerOrExplosive || pathBlocker || info.PoweredDefenses > 0)
            {
                Structures.Add(info);
            }
        }

        // Collects passable cover buildings whose anchor cell is adjacent to (or under) any standing
        // participant, matching rwsim next_to_participant without scanning the whole map per pawn.
        private void CollectCoverBuildings(DecisionContext context)
        {
            coverBuildings.Clear();
            Map map = context.Map;
            if (!context.Pawn.Downed)
            {
                AddCoverAround(map, context.Pawn.Position);
            }

            for (int i = 0; i < context.Teammates.Count; i++)
            {
                if (!context.Teammates[i].Downed)
                {
                    AddCoverAround(map, context.Teammates[i].Position);
                }
            }

            for (int i = 0; i < context.Enemies.Count; i++)
            {
                if (!context.Enemies[i].Downed)
                {
                    AddCoverAround(map, context.Enemies[i].Position);
                }
            }
        }

        private void AddCoverAround(Map map, IntVec3 origin)
        {
            for (int i = 0; i < GenAdj.AdjacentCellsAndInside.Length; i++)
            {
                IntVec3 cell = origin + GenAdj.AdjacentCellsAndInside[i];
                if (!cell.InBounds(map))
                {
                    continue;
                }

                List<Thing> things = cell.GetThingList(map);
                for (int t = 0; t < things.Count; t++)
                {
                    if (things[t] is Building building && building.Position == cell && building.Spawned && !building.Destroyed
                        && GetDefFlags(building.def).PossibleCover)
                    {
                        coverBuildings.Add(building);
                    }
                }
            }
        }

        private static DefStructureFlags GetDefFlags(ThingDef def)
        {
            if (DefFlagsCache.TryGetValue(def, out DefStructureFlags cached))
            {
                return cached;
            }

            bool turret = def.building != null && def.building.IsTurret;
            bool door = def.thingClass != null && typeof(Building_Door).IsAssignableFrom(def.thingClass);
            bool wall = def.passability == Traversability.Impassable && def.IsEdifice() && !turret;
            bool possibleCover = def.passability != Traversability.Impassable && def.fillPercent >= 0.2f;
            bool powerOrExplosive = false;
            bool hasPower = false;
            List<CompProperties> comps = def.comps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    System.Type compClass = comps[i]?.compClass;
                    if (compClass == null)
                    {
                        continue;
                    }

                    hasPower |= typeof(CompPower).IsAssignableFrom(compClass);
                    powerOrExplosive |= typeof(CompPowerTrader).IsAssignableFrom(compClass)
                        || typeof(CompPowerBattery).IsAssignableFrom(compClass)
                        || typeof(CompExplosive).IsAssignableFrom(compClass);
                }
            }

            var flags = new DefStructureFlags
            {
                Turret = turret,
                Door = door,
                Wall = wall,
                PossibleCover = possibleCover,
                PowerOrExplosive = powerOrExplosive,
                HasPower = hasPower,
            };
            DefFlagsCache[def] = flags;
            return flags;
        }

        // rwsim path_blockers: the first blocking building on the pass-all-destroyable path to each
        // objective (the wall or door the game's sapper would breach), for a pawn that can act.
        private void FindPathBlockers(DecisionContext context)
        {
            blockers.Clear();
            Pawn pawn = context.Pawn;
            Map map = context.Map;
            if (!context.CanAct || context.Objectives.Count == 0 || !MapBuildingCache.HasBlockingEdifice(map))
            {
                return;
            }

            bool useCache = !LiveCombatReplay.Enabled;
            int geomVer = MapGeometryMirror.For(map).PathEdificeVersion;
            if (useCache && (pathBlockerMap != map || pathBlockerGeomVersion != geomVer || pathBlockerCache.Count > 2048))
            {
                pathBlockerCache.Clear();
                pathBlockerMap = map;
                pathBlockerGeomVersion = geomVer;
            }

            int tick = context.Tick;
            int factionId = pawn.Faction?.loadID ?? -1;
            TraverseParms parms = TraverseParms.For(pawn, Danger.Deadly, TraverseMode.PassAllDestroyableThings);
            for (int i = 0; i < context.Objectives.Count; i++)
            {
                IntVec3 objective = context.Objectives[i];
                if (!objective.IsValid || !objective.InBounds(map))
                {
                    continue;
                }

                Building found = null;
                PathBlockerKey key = default;
                bool hit = false;
                if (useCache)
                {
                    int distSq = (pawn.Position - objective).LengthHorizontalSquared;
                    int shift = distSq > 1024 ? 4 : 3;
                    int bucketX = (pawn.Position.x >> shift) | (shift << 16);
                    int bucketZ = pawn.Position.z >> shift;
                    key = new PathBlockerKey(bucketX, bucketZ, factionId, map.cellIndices.CellToIndex(objective));
                    if (pathBlockerCache.TryGetValue(key, out PathBlockerEntry entry)
                        && tick >= entry.Tick && tick - entry.Tick < PathBlockerTtlTicks
                        && (entry.Blocker == null || (entry.Blocker.Spawned && !entry.Blocker.Destroyed)))
                    {
                        found = entry.Blocker;
                        hit = true;
                    }
                }

                if (!hit)
                {
                    using (PawnPath path = map.pathFinder.FindPathNow(pawn.Position, objective, parms, null, PathEndMode.OnCell))
                    {
                        if (path != null && path.Found)
                        {
                            found = path.FirstBlockingBuilding(out _, pawn) as Building;
                        }
                    }

                    if (useCache)
                    {
                        pathBlockerCache[key] = new PathBlockerEntry { Tick = tick, Blocker = found };
                    }
                }

                if (found != null && !blockers.Contains(found))
                {
                    blockers.Add(found);
                }
            }
        }

        private void CollectCells(DecisionContext context)
        {
            Cells.Clear();
            CellBlastRadius = 0f;
            VerbSlot primary = context.Primary;
            if (!primary.Present || !primary.CanTargetLocations)
            {
                return;
            }

            ThingDef projectile = primary.Verb.GetProjectile();
            CellBlastRadius = projectile?.projectile != null ? projectile.projectile.explosionRadius : 0f;
            List<Pawn> enemies = context.Enemies;
            for (int i = 0; i < enemies.Count && Cells.Count < MaxCellTargets; i++)
            {
                if (enemies[i].Downed || HasCell(enemies[i].Position))
                {
                    continue;
                }

                AddCellTarget(context, enemies[i].Position);
            }

            if (CellBlastRadius <= 0f)
            {
                return;
            }

            int rows = StructureRows;
            for (int i = 0; i < rows && Cells.Count < MaxCellTargets; i++)
            {
                StructureInfo structure = Structures[i];
                if (structure.PoweredDefenses > 0 && !HasCell(structure.Thing.Position))
                {
                    AddCellTarget(context, structure.Thing.Position);
                }
            }
        }

        private void AddCellTarget(DecisionContext context, IntVec3 cell)
        {
            var target = new CellTarget { Cell = cell };
            foreach (Pawn enemy in context.Enemies)
            {
                if (!enemy.Downed && enemy.Position.InHorDistOf(cell, CellBlastRadius))
                {
                    target.EnemiesInBlast++;
                }
            }

            if (context.Pawn.Position.InHorDistOf(cell, CellBlastRadius))
            {
                target.AlliesInBlast++;
            }

            foreach (Pawn teammate in context.Teammates)
            {
                if (!teammate.Downed && teammate.Position.InHorDistOf(cell, CellBlastRadius))
                {
                    target.AlliesInBlast++;
                }
            }

            Cells.Add(target);
        }

        private bool HasCell(IntVec3 cell)
        {
            for (int i = 0; i < Cells.Count; i++)
            {
                if (Cells[i].Cell == cell)
                {
                    return true;
                }
            }

            return false;
        }

        private sealed class StructureOrder : IComparer<StructureInfo>
        {
            public IntVec3 Origin;

            public int Compare(StructureInfo a, StructureInfo b)
            {
                int pa = Priority(a);
                int pb = Priority(b);
                if (pa != pb)
                {
                    return pa.CompareTo(pb);
                }

                int da = (a.Thing.Position - Origin).LengthHorizontalSquared;
                int db = (b.Thing.Position - Origin).LengthHorizontalSquared;
                return da != db ? da.CompareTo(db) : a.Thing.thingIDNumber.CompareTo(b.Thing.thingIDNumber);
            }

            private static int Priority(StructureInfo info) =>
                info.Turret || info.PathBlocker ? 0 : info.PoweredDefenses > 0 ? 1 : (info.Door || (info.PowerOrExplosive && !(info.Thing is Building))) ? 2 : 3;
        }

        private struct DefStructureFlags
        {
            public bool Turret;
            public bool Door;
            public bool Wall;
            public bool PossibleCover;
            public bool PowerOrExplosive;
            public bool HasPower;
        }
    }

    /// <summary>A ground target: a standing enemy's cell and the standing pawns within the blast radius of it.</summary>
    public struct CellTarget
    {
        public IntVec3 Cell;
        public int EnemiesInBlast;

        /// <summary>Standing teammates and the deciding pawn within the blast radius.</summary>
        public int AlliesInBlast;
    }
}
