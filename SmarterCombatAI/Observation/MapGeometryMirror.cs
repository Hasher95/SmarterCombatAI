using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>Tracks changes to the live map and lends a stable snapshot to each active worker.</summary>
    internal sealed class MapGeometryMirror
    {
        private static readonly ConditionalWeakTable<Map, MapGeometryMirror> Mirrors = new();
        private static volatile bool hasAnyMirrors;
        private static Map lastMap;
        private static MapGeometryMirror lastMirror;

        public readonly int SizeX;
        public readonly int SizeZ;
        public readonly int Cells;

        public readonly SightGrid Sight;

        /// <summary>1 when map.edificeGrid[idx] blocks diagonal corner cutting (Full fillage or fence).</summary>
        public readonly byte[] EdificeBlocksCorner;

        /// <summary>1 when map.edificeGrid[idx] is a Building_Door (for O(1) PeekScore checks).</summary>
        public readonly byte[] IsDoor;

        /// <summary>1 when any non-pawn spawned Thing on the cell has passability != Standable.</summary>
        public readonly byte[] NonStandableStatic;

        /// <summary>Per-tick standing and any-pawn occupancy for zero-ThingGrid BuildPool and CE raycast scans.</summary>
        public readonly byte[] StandingPawnCount;
        public readonly int[] StandingPawnId;
        public readonly byte[] AnyPawnCount;
        private int[] stampedPawnCells = new int[256];
        private int stampedPawnCellCount;
        private int standingPawnTick = -1;

        /// <summary>Incremented only when CanSeeOver or HasCover actually changes on a cell.</summary>
        public int LosVersion;

        /// <summary>Incremented only when CoverBlock or HasCover actually changes on a cell.</summary>
        public int CoverVersion;

        /// <summary>Incremented only when an impassable edifice, fence, or door registers/deregisters/toggles.</summary>
        public int PathEdificeVersion;

        /// <summary>Incremented only when an impassable edifice, fence, or door registers/deregisters (not door open/close).</summary>
        public int StaticEdificeVersion;

        /// <summary>Incremented when a door closes (may turn a previously clear hostile breach path into a blocked door).</summary>
        public int DoorCloseVersion;

        /// <summary>Incremented when any non-pawn static non-standable thing changes on a cell.</summary>
        public int NonStandableVersion;

        /// <summary>Incremented when PathGrid perceived path costs are recalculated on this map.</summary>
        public int PathGridVersion;

        /// <summary>Incremented when AvoidGrid regenerates on this map.</summary>
        public int AvoidGridVersion;

        internal readonly CombatReachability Reachability = new();

        private static readonly Dictionary<Type, bool> VerbOverridesCanHitCache = new Dictionary<Type, bool>(32);

        private readonly Map map;
        private readonly List<MapTickSnapshot> snapshots = new();
        private readonly object snapshotKey = new();

        private MapGeometryMirror(Map map)
        {
            this.map = map;
            SizeX = map.Size.x;
            SizeZ = map.Size.z;
            Cells = SizeX * SizeZ;
            Sight = new SightGrid(SizeX, SizeZ);
            EdificeBlocksCorner = new byte[Cells];
            IsDoor = new byte[Cells];
            NonStandableStatic = new byte[Cells];
            StandingPawnCount = new byte[Cells];
            StandingPawnId = new int[Cells];
            AnyPawnCount = new byte[Cells];
            RebuildAll();
            hasAnyMirrors = true;
        }

        internal static void Forget(Map map)
        {
            Mirrors.Remove(map);
            if (ReferenceEquals(map, lastMap))
            {
                ResetStaticCache();
            }
        }

        public static void ResetStaticCache()
        {
            lastMap = null;
            lastMirror = null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static MapGeometryMirror For(Map map)
        {
            if (map == null)
            {
                return null;
            }

            if (ReferenceEquals(map, lastMap))
            {
                return lastMirror;
            }

            if (!Mirrors.TryGetValue(map, out MapGeometryMirror mirror))
            {
                mirror = new MapGeometryMirror(map);
                Mirrors.Add(map, mirror);
            }

            lastMap = map;
            lastMirror = mirror;
            return mirror;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static MapGeometryMirror TryGet(Map map)
        {
            if (map == null)
            {
                return null;
            }

            if (ReferenceEquals(map, lastMap))
            {
                return lastMirror;
            }

            return Mirrors.TryGetValue(map, out MapGeometryMirror mirror) ? mirror : null;
        }

        public static void OnCoverChanged(Map map, Thing thing)
        {
            if (thing == null || thing.def.Fillage == FillCategory.None)
            {
                return;
            }

            TryGet(map)?.RefreshCoverRect(thing.OccupiedRect());
        }

        public static void OnEdificeChanged(Map map, Building building)
        {
            if (building == null)
            {
                return;
            }

            MapGeometryMirror mirror = TryGet(map);
            if (mirror == null)
            {
                return;
            }

            mirror.RefreshEdificeRect(building.OccupiedRect());
            if (building is Building_Door || building.def.passability == Traversability.Impassable || building.def.IsFence)
            {
                mirror.PathEdificeVersion++;
                mirror.StaticEdificeVersion++;
                mirror.Reachability.Clear();
            }
        }

        public static void OnNonStandableThingChanged(Map map, Thing thing)
        {
            if (thing == null || thing is Pawn || thing.def.passability == Traversability.Standable)
            {
                return;
            }

            TryGet(map)?.RefreshNonStandableRect(thing.OccupiedRect());
        }

        public static void OnDoorToggled(Building_Door door)
        {
            Map m = door?.Map;
            if (m == null)
            {
                return;
            }

            MapGeometryMirror mirror = TryGet(m);
            if (mirror == null)
            {
                return;
            }

            CellRect rect = door.OccupiedRect();
            mirror.RefreshEdificeRect(rect);
            mirror.RefreshCoverRect(rect);
            mirror.PathEdificeVersion++;
            mirror.Reachability.Clear();
            if (!door.Open)
            {
                mirror.DoorCloseVersion++;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void OnPathGridChanged(Map map)
        {
            if (!hasAnyMirrors || map == null)
            {
                return;
            }

            MapGeometryMirror mirror = TryGet(map);
            if (mirror != null)
            {
                mirror.PathGridVersion++;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void OnAvoidGridChanged(Map map)
        {
            if (!hasAnyMirrors || map == null)
            {
                return;
            }

            MapGeometryMirror mirror = TryGet(map);
            if (mirror != null)
            {
                mirror.AvoidGridVersion++;
            }
        }

        private void RebuildAll()
        {
            Building[] edifices = map.edificeGrid.InnerArray;
            CoverGrid coverGrid = map.coverGrid;
            ThingGrid thingGrid = map.thingGrid;
            int w = SizeX;
            int h = SizeZ;

            for (int z = 0; z < h; z++)
            {
                int row = z * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x;
                    Building ed = edifices[idx];
                    Sight.CanSeeOver[idx] = (ed == null || ed.CanBeSeenOver()) ? (byte)1 : (byte)0;
                    EdificeBlocksCorner[idx] = (ed != null && (ed.def.Fillage == FillCategory.Full || ed.def.IsFence))
                        ? (byte)1
                        : (byte)0;
                    IsDoor[idx] = ed is Building_Door ? (byte)1 : (byte)0;

                    Thing cov = coverGrid[idx];
                    if (cov != null)
                    {
                        Sight.HasCover[idx] = 1;
                        Sight.CoverBlock[idx] = cov.BaseBlockChance();
                        AdjustNeighbors(x, z, +1);
                    }

                    System.Collections.Generic.List<Thing> things = thingGrid.ThingsListAtFast(idx);
                    byte nonStand = 0;
                    for (int t = 0; t < things.Count; t++)
                    {
                        Thing thing = things[t];
                        if (!(thing is Pawn) && thing.def.passability != Traversability.Standable)
                        {
                            nonStand = 1;
                            break;
                        }
                    }

                    NonStandableStatic[idx] = nonStand;
                }
            }
        }

        private void RefreshNonStandableRect(CellRect rect)
        {
            ThingGrid thingGrid = map.thingGrid;
            int minX = Math.Max(0, rect.minX);
            int maxX = Math.Min(SizeX - 1, rect.maxX);
            int minZ = Math.Max(0, rect.minZ);
            int maxZ = Math.Min(SizeZ - 1, rect.maxZ);
            bool changed = false;
            for (int z = minZ; z <= maxZ; z++)
            {
                int row = z * SizeX;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = row + x;
                    System.Collections.Generic.List<Thing> things = thingGrid.ThingsListAtFast(idx);
                    byte nonStand = 0;
                    for (int t = 0; t < things.Count; t++)
                    {
                        Thing thing = things[t];
                        if (!(thing is Pawn) && thing.def.passability != Traversability.Standable)
                        {
                            nonStand = 1;
                            break;
                        }
                    }

                    if (NonStandableStatic[idx] != nonStand)
                    {
                        NonStandableStatic[idx] = nonStand;
                        changed = true;
                    }
                }
            }

            if (changed)
            {
                NonStandableVersion++;
            }
        }

        public MapTickSnapshot AcquireSnapshot(int tick)
        {
            MapTickSnapshot free = null;
            foreach (MapTickSnapshot snapshot in snapshots)
            {
                if (snapshot.Tick == tick)
                    return snapshot.Acquire(map, this, tick);

                if (snapshot.Readers == 0)
                    free ??= snapshot;
            }

            // The number of buffers is bounded by the number of active preparation workers.
            if (free == null)
            {
                free = new MapTickSnapshot(this, snapshotKey);
                snapshots.Add(free);
            }

            return free.Acquire(map, this, tick);
        }

        public ReadOnlySpan<int> OccupiedCells => stampedPawnCells.AsSpan(0, stampedPawnCellCount);

        public void InvalidateStandingPawns() => standingPawnTick = -1;

        /// <summary>Stamps all spawned pawns (standing and downed) onto flat occupancy arrays once per tick batch.</summary>
        public void SyncStandingPawns(int tick, bool force = false)
        {
            if (!force && standingPawnTick == tick)
            {
                return;
            }

            standingPawnTick = tick;
            for (int i = 0; i < stampedPawnCellCount; i++)
            {
                int idx = stampedPawnCells[i];
                StandingPawnCount[idx] = 0;
                StandingPawnId[idx] = 0;
                AnyPawnCount[idx] = 0;
            }

            stampedPawnCellCount = 0;
            System.Collections.Generic.List<Thing> pawns = map.listerThings.ThingsInGroup(ThingRequestGroup.Pawn);
            int w = SizeX;
            int h = SizeZ;
            for (int i = 0; i < pawns.Count; i++)
            {
                if (!(pawns[i] is Pawn p) || !p.Spawned)
                {
                    continue;
                }

                bool standing = !p.Dead && !p.Downed;
                IntVec2 size = p.def.size;
                if (size.x == 1 && size.z == 1)
                {
                    IntVec3 pos = p.Position;
                    if ((uint)pos.x < (uint)w && (uint)pos.z < (uint)h)
                    {
                        StampPawnCell(pos.z * w + pos.x, p.thingIDNumber, standing);
                    }
                }
                else
                {
                    CellRect rect = p.OccupiedRect();
                    int minX = Math.Max(0, rect.minX);
                    int maxX = Math.Min(w - 1, rect.maxX);
                    int minZ = Math.Max(0, rect.minZ);
                    int maxZ = Math.Min(h - 1, rect.maxZ);
                    int pid = p.thingIDNumber;
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        int row = z * w;
                        for (int x = minX; x <= maxX; x++)
                        {
                            StampPawnCell(row + x, pid, standing);
                        }
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void StampPawnCell(int idx, int pawnId, bool standing)
        {
            byte prevAny = AnyPawnCount[idx];
            if (prevAny == 0)
            {
                if (stampedPawnCellCount == stampedPawnCells.Length)
                {
                    Array.Resize(ref stampedPawnCells, stampedPawnCells.Length * 2);
                }

                stampedPawnCells[stampedPawnCellCount++] = idx;
                AnyPawnCount[idx] = 1;
            }
            else if (prevAny < 255)
            {
                AnyPawnCount[idx] = (byte)(prevAny + 1);
            }

            if (standing)
            {
                byte prevStanding = StandingPawnCount[idx];
                if (prevStanding == 0)
                {
                    StandingPawnId[idx] = pawnId;
                    StandingPawnCount[idx] = 1;
                }
                else if (prevStanding < 255)
                {
                    StandingPawnCount[idx] = (byte)(prevStanding + 1);
                }
            }
        }

        private void RefreshCoverRect(CellRect rect)
        {
            CoverGrid coverGrid = map.coverGrid;
            int minX = Math.Max(0, rect.minX);
            int maxX = Math.Min(SizeX - 1, rect.maxX);
            int minZ = Math.Max(0, rect.minZ);
            int maxZ = Math.Min(SizeZ - 1, rect.maxZ);
            bool losChanged = false;
            bool coverChanged = false;

            for (int z = minZ; z <= maxZ; z++)
            {
                int row = z * SizeX;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = row + x;
                    Thing cov = coverGrid[idx];
                    byte newHas = cov != null ? (byte)1 : (byte)0;
                    float newBlock = cov != null ? cov.BaseBlockChance() : 0f;

                    byte oldHas = Sight.HasCover[idx];
                    if (oldHas != newHas)
                    {
                        Sight.HasCover[idx] = newHas;
                        AdjustNeighbors(x, z, newHas != 0 ? 1 : -1);
                        losChanged = true;
                        coverChanged = true;
                    }

                    if (Sight.CoverBlock[idx] != newBlock)
                    {
                        Sight.CoverBlock[idx] = newBlock;
                        coverChanged = true;
                    }
                }
            }

            if (losChanged)
            {
                LosVersion++;
            }

            if (coverChanged)
            {
                CoverVersion++;
            }
        }

        private void RefreshEdificeRect(CellRect rect)
        {
            Building[] edifices = map.edificeGrid.InnerArray;
            int minX = Math.Max(0, rect.minX);
            int maxX = Math.Min(SizeX - 1, rect.maxX);
            int minZ = Math.Max(0, rect.minZ);
            int maxZ = Math.Min(SizeZ - 1, rect.maxZ);
            bool losChanged = false;
            bool edifChanged = false;

            for (int z = minZ; z <= maxZ; z++)
            {
                int row = z * SizeX;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = row + x;
                    Building ed = edifices[idx];
                    byte newSee = (ed == null || ed.CanBeSeenOver()) ? (byte)1 : (byte)0;
                    if (Sight.CanSeeOver[idx] != newSee)
                    {
                        Sight.CanSeeOver[idx] = newSee;
                        losChanged = true;
                    }

                    byte newCorner = (ed != null && (ed.def.Fillage == FillCategory.Full || ed.def.IsFence))
                        ? (byte)1
                        : (byte)0;
                    if (EdificeBlocksCorner[idx] != newCorner)
                    {
                        EdificeBlocksCorner[idx] = newCorner;
                        edifChanged = true;
                    }

                    byte newDoor = ed is Building_Door ? (byte)1 : (byte)0;
                    if (IsDoor[idx] != newDoor)
                    {
                        IsDoor[idx] = newDoor;
                        edifChanged = true;
                    }
                }
            }

            if (losChanged)
            {
                LosVersion++;
            }

            if (edifChanged)
            {
                PathEdificeVersion++;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AdjustNeighbors(int x, int z, int delta)
        {
            int minNz = z > 0 ? z - 1 : 0;
            int maxNz = z + 1 < SizeZ ? z + 1 : SizeZ - 1;
            int minNx = x > 0 ? x - 1 : 0;
            int maxNx = x + 1 < SizeX ? x + 1 : SizeX - 1;
            for (int nz = minNz; nz <= maxNz; nz++)
            {
                int nRow = nz * SizeX;
                for (int nx = minNx; nx <= maxNx; nx++)
                {
                    if (nx != x || nz != z)
                    {
                        Sight.AdjCoverCount[nRow + nx] = (byte)(Sight.AdjCoverCount[nRow + nx] + delta);
                    }
                }
            }
        }

        /// <summary>
        /// Exact zero-allocation port of Verse.Verb.TryFindShootLineFromTo (ignoreRange: true) for
        /// a pawn caster with requireLineOfSight=true and mustCastOnOpenGround=false against a cell
        /// or 1x1 pawn target (includeCorners=false).
        /// </summary>
        public bool TryFindVanillaPawnShootLine(IntVec3 root, IntVec3 targetCell, bool targetIsPawn, out ShootLine line)
        {
            int rx = root.x;
            int rz = root.z;
            int tx = targetCell.x;
            int tz = targetCell.z;
            if ((uint)rx >= (uint)SizeX || (uint)rz >= (uint)SizeZ
                || (uint)tx >= (uint)SizeX || (uint)tz >= (uint)SizeZ)
            {
                line = new ShootLine(root, targetCell);
                return false;
            }

            if (TryCanHitVanillaFrom(rx, rz, tx, tz, targetIsPawn, out IntVec3 goodDest))
            {
                line = new ShootLine(root, goodDest);
                return true;
            }

            Span<int> srcX = stackalloc int[9];
            Span<int> srcZ = stackalloc int[9];
            int srcCount = Sight.FillLeanSources(rx, rz, tx, tz, srcX, srcZ);
            for (int i = 0; i < srcCount; i++)
            {
                int lx = srcX[i];
                int lz = srcZ[i];
                if (lx == rx && lz == rz)
                {
                    continue; // Already tested above and failed.
                }

                if (TryCanHitVanillaFrom(lx, lz, tx, tz, targetIsPawn, out goodDest))
                {
                    line = new ShootLine(new IntVec3(lx, 0, lz), goodDest);
                    return true;
                }
            }

            line = new ShootLine(root, targetCell);
            return false;
        }

        /// <summary>True when <paramref name="verb"/>'s runtime class overrides <see cref="Verb.CanHitTargetFrom"/>.</summary>
        public static bool VerbOverridesCanHitTargetFrom(Verb verb)
        {
            if (verb == null)
            {
                return true;
            }

            Type type = verb.GetType();
            if (VerbOverridesCanHitCache.TryGetValue(type, out bool overrides))
            {
                return overrides;
            }

            System.Reflection.MethodInfo method = type.GetMethod(
                nameof(Verb.CanHitTargetFrom),
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                null,
                new[] { typeof(IntVec3), typeof(LocalTargetInfo) },
                null);
            overrides = method == null || method.DeclaringType != typeof(Verb);
            VerbOverridesCanHitCache[type] = overrides;
            return overrides;
        }

        /// <summary>
        /// Zero-allocation exact port of <see cref="Verb.CanHitTargetFrom(IntVec3, LocalTargetInfo)"/> for a
        /// non-pawn turret verb targeting a map cell (used by CandidateStage.Breach/Features and AbilityCellStage).
        /// Caller must ensure !IsMeleeAttack, EffectiveRange &gt; ShootTuning.MeleeRange, !mustCastOnOpenGround, and
        /// !VerbOverridesCanHitTargetFrom(verb).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CanHitVanillaTurretCell(IntVec3 turretPos, in CellRect turretRect, float rangeSq, float minRangeSq,
            bool requireLos, IntVec3 targetCell)
        {
            int dx = targetCell.x - turretPos.x;
            int dz = targetCell.z - turretPos.z;
            int distSq = dx * dx + dz * dz;
            if (distSq > rangeSq || distSq < minRangeSq)
            {
                return false;
            }

            if (!requireLos)
            {
                return true;
            }

            int ex = targetCell.x;
            int ez = targetCell.z;
            if ((uint)ex >= (uint)SizeX || (uint)ez >= (uint)SizeZ)
            {
                return false;
            }

            if (turretRect.minX == turretRect.maxX && turretRect.minZ == turretRect.maxZ)
            {
                int sx = turretRect.minX;
                int sz = turretRect.minZ;
                return (uint)sx < (uint)SizeX && (uint)sz < (uint)SizeZ
                    && Sight.LineOfSightSkipFirstUnchecked(sx, sz, ex, ez);
            }

            for (int sz = turretRect.minZ; sz <= turretRect.maxZ; sz++)
            {
                if ((uint)sz >= (uint)SizeZ)
                {
                    continue;
                }

                for (int sx = turretRect.minX; sx <= turretRect.maxX; sx++)
                {
                    if ((uint)sx < (uint)SizeX && Sight.LineOfSightSkipFirstUnchecked(sx, sz, ex, ez))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Zero-allocation exact port of <see cref="Verb.CanHitTargetFrom(IntVec3, LocalTargetInfo)"/> for a
        /// standard vanilla pawn ranged verb against a target (1x1 pawn/cell directly via MapGeometryMirror,
        /// fast range rejection before falling back for multi-cell/building targets).
        /// </summary>
        public bool CanHitVanillaPawnTarget(Pawn caster, Verb verb, float effRangeSq, LocalTargetInfo target, bool apparelPrevents)
        {
            if (target.Thing != null && target.Thing == caster)
            {
                return verb.targetParams.canTargetSelf;
            }

            if (target.Pawn != null && target.Pawn.IsPsychologicallyInvisible() && caster.HostileTo(target.Pawn))
            {
                return false;
            }

            if (apparelPrevents)
            {
                return false;
            }

            if (target.HasThing && target.Thing.Map != map)
            {
                return false;
            }

            VerbProperties props = verb.verbProps;
            IntVec3 root = caster.Position;
            CellRect rect = target.HasThing ? target.Thing.OccupiedRect() : CellRect.SingleCell(target.Cell);
            float minRange = props.EffectiveMinRange(target, caster);
            float distSq = rect.ClosestDistSquaredTo(root);
            if (distSq > effRangeSq || distSq < minRange * minRange)
            {
                return false;
            }

            if (!props.requireLineOfSight)
            {
                return true;
            }

            if (!target.HasThing || (target.Thing is Pawn && target.Thing.def.size.x == 1 && target.Thing.def.size.z == 1))
            {
                return TryFindVanillaPawnShootLine(root, target.Cell, target.HasThing, out _);
            }

            return verb.CanHitTargetFrom(root, target);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryCanHitVanillaFrom(int sx, int sz, int tx, int tz, bool targetIsPawn, out IntVec3 goodDest)
        {
            if (!targetIsPawn)
            {
                if (Sight.LineOfSightSkipFirstUnchecked(sx, sz, tx, tz))
                {
                    goodDest = new IntVec3(tx, 0, tz);
                    return true;
                }

                goodDest = IntVec3.Invalid;
                return false;
            }

            Span<int> dstX = stackalloc int[9];
            Span<int> dstZ = stackalloc int[9];
            int dstCount = Sight.FillLeanSources(tx, tz, sx, sz, dstX, dstZ);
            for (int i = 0; i < dstCount; i++)
            {
                if (Sight.LineOfSightSkipFirstUnchecked(sx, sz, dstX[i], dstZ[i]))
                {
                    goodDest = new IntVec3(dstX[i], 0, dstZ[i]);
                    return true;
                }
            }

            goodDest = IntVec3.Invalid;
            return false;
        }

        /// <summary>
        /// Zero-allocation equivalent of iterating ShootLine.Points() (GenSight.PointsOnLineOfSight)
        /// and checking GasType.BlindSmoke on each cell.
        /// </summary>
        public static bool HasBlindSmokeOnLine(Map map, IntVec3 start, IntVec3 end)
        {
            GasGrid gasGrid = map.gasGrid;
            if (!gasGrid.CalculateGasEffects)
            {
                return false;
            }

            int w = map.Size.x;
            int h = map.Size.z;
            bool sideOnEqual = start.x != end.x ? start.x < end.x : start.z < end.z;
            int dx = end.x - start.x;
            int dz = end.z - start.z;
            int absDx = dx >= 0 ? dx : -dx;
            int absDz = dz >= 0 ? dz : -dz;
            int x = start.x;
            int z = start.z;
            int n = 1 + absDx + absDz;
            int stepX = dx > 0 ? 1 : -1;
            int stepZ = dz > 0 ? 1 : -1;
            int error = absDx - absDz;
            int dx2 = absDx << 1;
            int dz2 = absDz << 1;

            // GenSight.PointsOnLineOfSight(start, end) yields (1 + |dx| + |dz|) cells including both ends.
            while (n > 0)
            {
                if ((uint)x < (uint)w && (uint)z < (uint)h && (gasGrid.GetDirect(z * w + x) & 0xFFu) != 0u)
                {
                    return true;
                }

                if (error > 0 || (error == 0 && sideOnEqual))
                {
                    x += stepX;
                    error -= dz2;
                }
                else
                {
                    z += stepZ;
                    error += dx2;
                }

                n--;
            }

            return false;
        }
    }
}
