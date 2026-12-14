using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimWorld;
using SmarterCombatAI.Replay;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// L2-cache-resident flat per-map geometry mirror (visibility, cover block chance, adjacent
    /// cover counts, and corner-blocking edifices), maintained in O(1) per dirty cell by Harmony
    /// hooks on <see cref="CoverGrid"/>, <see cref="EdificeGrid"/>, and <see cref="Building_Door"/>.
    /// Eliminates full-map rescans and cache wipes caused by bullets/plants/doors while providing
    /// zero-allocation, thread-safe sight and cover queries identical to RimWorld's
    /// <see cref="GenSight"/>, <see cref="ShootLeanUtility"/>, and <see cref="CoverUtility"/>.
    /// </summary>
    internal sealed class MapGeometryMirror
    {
        // Exact GenAdj.AdjacentCells order: N, E, S, W, SE, NE, NW, SW.
        private static readonly int[] AdjDx = { 0, 1, 0, -1, 1, 1, -1, -1 };
        private static readonly int[] AdjDz = { 1, 0, -1, 0, -1, 1, 1, -1 };
        private static readonly float[] AdjAngles = { 0f, 90f, 180f, 270f, 135f, 45f, 315f, 225f };
        private static readonly float RadToDeg = 180f / MathF.PI;

        private static readonly ConditionalWeakTable<Map, MapGeometryMirror> Mirrors = new();
        private static volatile bool hasAnyMirrors;
        private static Map lastMap;
        private static MapGeometryMirror lastMirror;

        public readonly int SizeX;
        public readonly int SizeZ;
        public readonly int Cells;

        /// <summary>1 when the cell's edifice (if any) can be seen over (GenGrid.CanBeSeenOverFast).</summary>
        public readonly byte[] CanSeeOver;

        /// <summary>1 when map.coverGrid[idx] != null (including open doors, matching ShootLeanUtility).</summary>
        public readonly byte[] HasCover;

        /// <summary>CoverUtility.BaseBlockChance(map.coverGrid[idx]), or 0 when null / open door.</summary>
        public readonly float[] CoverBlock;

        /// <summary>Count (0..8) of 8-way neighbors with HasCover != 0 for O(1) open-field cover skip.</summary>
        public readonly byte[] AdjCoverCount;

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

        /// <summary>Incremented when RimWorld clears ReachabilityCache or doors/edifices change.</summary>
        public int ReachabilityVersion;

        private const int GridRingSize = 8;
        private const int GeometryRingSize = 4;
        private const int GridSafetyRefreshTicks = 60;
        private const int ReachCacheMaxEntries = 4096;

        private static readonly Dictionary<Type, bool> VerbOverridesCanHitCache = new Dictionary<Type, bool>(32);

        private readonly Map map;
        private GeometrySnapshot cachedSnapshot;
        private int snapshotLosVer = -1;
        private int snapshotCovVer = -1;
        private int snapshotEdifVer = -1;
        private int snapshotNonStandVer = -1;

        // Pooled copy-on-write rings for GeometrySnapshot layers so wall/tree destruction never allocates on the LOH.
        private readonly byte[][] canSeeOverRing = new byte[GeometryRingSize][];
        private readonly byte[][] hasCoverRing = new byte[GeometryRingSize][];
        private readonly byte[][] adjCoverRing = new byte[GeometryRingSize][];
        private int losRingCursor = -1;
        private readonly float[][] coverBlockRing = new float[GeometryRingSize][];
        private int covRingCursor = -1;
        private readonly byte[][] edifCornerRing = new byte[GeometryRingSize][];
        private readonly byte[][] isDoorRing = new byte[GeometryRingSize][];
        private int edifRingCursor = -1;
        private readonly byte[][] nonStandRing = new byte[GeometryRingSize][];
        private int nonStandRingCursor = -1;

        private readonly Dictionary<ReachKey, bool> reachCache = new Dictionary<ReachKey, bool>(256);
        private int reachCacheVersion = -1;

        private readonly int[][] normalPathRing = new int[GridRingSize][];
        private readonly int[][] fencePathRing = new int[GridRingSize][];
        private int pathRingCursor = -1;
        private int[] cachedNormalPathGrid;
        private int[] cachedFencePathGrid;
        private int cachedPathGridVer = -1;
        private int cachedPathGridTick = -1;

        private readonly byte[][] avoidGridRing = new byte[GridRingSize][];
        private int avoidRingCursor = -1;
        private byte[] cachedAvoidGrid;
        private int cachedAvoidGridVer = -1;
        private int cachedAvoidGridTick = -1;

        private MapGeometryMirror(Map map)
        {
            this.map = map;
            SizeX = map.Size.x;
            SizeZ = map.Size.z;
            Cells = SizeX * SizeZ;
            CanSeeOver = new byte[Cells];
            HasCover = new byte[Cells];
            CoverBlock = new float[Cells];
            AdjCoverCount = new byte[Cells];
            EdificeBlocksCorner = new byte[Cells];
            IsDoor = new byte[Cells];
            NonStandableStatic = new byte[Cells];
            StandingPawnCount = new byte[Cells];
            StandingPawnId = new int[Cells];
            AnyPawnCount = new byte[Cells];
            RebuildAll();
            hasAnyMirrors = true;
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
                mirror.ReachabilityVersion++;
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
            mirror.ReachabilityVersion++;
            if (!door.Open)
            {
                mirror.DoorCloseVersion++;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void OnReachabilityChanged(Map map)
        {
            if (!hasAnyMirrors || map == null)
            {
                return;
            }

            MapGeometryMirror mirror = TryGet(map);
            if (mirror != null)
            {
                mirror.ReachabilityVersion++;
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
                    CanSeeOver[idx] = (ed == null || ed.CanBeSeenOver()) ? (byte)1 : (byte)0;
                    EdificeBlocksCorner[idx] = (ed != null && (ed.def.Fillage == FillCategory.Full || ed.def.IsFence))
                        ? (byte)1
                        : (byte)0;
                    IsDoor[idx] = ed is Building_Door ? (byte)1 : (byte)0;

                    Thing cov = coverGrid[idx];
                    if (cov != null)
                    {
                        HasCover[idx] = 1;
                        CoverBlock[idx] = cov.BaseBlockChance();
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

        /// <summary>
        /// Returns an immutable copy-on-write snapshot of static map geometry arrays safe to read on
        /// worker threads with zero copying when geometry has not changed, cloning only dirty layers.
        /// </summary>
        public GeometrySnapshot GetGeometrySnapshot()
        {
            if (cachedSnapshot != null
                && snapshotLosVer == LosVersion
                && snapshotCovVer == CoverVersion
                && snapshotEdifVer == PathEdificeVersion
                && snapshotNonStandVer == NonStandableVersion)
            {
                return cachedSnapshot;
            }

            GeometrySnapshot prev = cachedSnapshot;
            bool losDirty = prev == null || snapshotLosVer != LosVersion;
            bool covDirty = prev == null || snapshotCovVer != CoverVersion;
            bool edifDirty = prev == null || snapshotEdifVer != PathEdificeVersion;
            bool nonStandDirty = prev == null || snapshotNonStandVer != NonStandableVersion;

            byte[] snapSee = prev?.CanSeeOver;
            byte[] snapHasCov = prev?.HasCover;
            byte[] snapAdjCov = prev?.AdjCoverCount;
            if (losDirty)
            {
                losRingCursor = (losRingCursor + 1) & (GeometryRingSize - 1);
                snapSee = CopyPooledBytes(canSeeOverRing, losRingCursor, CanSeeOver, Cells);
                snapHasCov = CopyPooledBytes(hasCoverRing, losRingCursor, HasCover, Cells);
                snapAdjCov = CopyPooledBytes(adjCoverRing, losRingCursor, AdjCoverCount, Cells);
            }

            float[] snapCovBlock = prev?.CoverBlock;
            if (covDirty)
            {
                covRingCursor = (covRingCursor + 1) & (GeometryRingSize - 1);
                float[] dst = coverBlockRing[covRingCursor];
                if (dst == null || dst.Length != Cells)
                {
                    dst = new float[Cells];
                    coverBlockRing[covRingCursor] = dst;
                }

                Buffer.BlockCopy(CoverBlock, 0, dst, 0, Cells * sizeof(float));
                snapCovBlock = dst;
            }

            byte[] snapCorner = prev?.EdificeBlocksCorner;
            byte[] snapDoor = prev?.IsDoor;
            if (edifDirty)
            {
                edifRingCursor = (edifRingCursor + 1) & (GeometryRingSize - 1);
                snapCorner = CopyPooledBytes(edifCornerRing, edifRingCursor, EdificeBlocksCorner, Cells);
                snapDoor = CopyPooledBytes(isDoorRing, edifRingCursor, IsDoor, Cells);
            }

            byte[] snapNonStand = prev?.NonStandableStatic;
            if (nonStandDirty)
            {
                nonStandRingCursor = (nonStandRingCursor + 1) & (GeometryRingSize - 1);
                snapNonStand = CopyPooledBytes(nonStandRing, nonStandRingCursor, NonStandableStatic, Cells);
            }

            cachedSnapshot = new GeometrySnapshot(
                SizeX, SizeZ, LosVersion, CoverVersion,
                snapSee, snapHasCov, snapCovBlock, snapAdjCov,
                snapCorner, snapDoor, snapNonStand);
            snapshotLosVer = LosVersion;
            snapshotCovVer = CoverVersion;
            snapshotEdifVer = PathEdificeVersion;
            snapshotNonStandVer = NonStandableVersion;
            return cachedSnapshot;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte[] CopyPooledBytes(byte[][] ring, int cursor, byte[] src, int length)
        {
            byte[] dst = ring[cursor];
            if (dst == null || dst.Length != length)
            {
                dst = new byte[length];
                ring[cursor] = dst;
            }

            Buffer.BlockCopy(src, 0, dst, 0, length);
            return dst;
        }

        /// <summary>
        /// Returns immutable pooled snapshots of Normal and FenceBlocked path grids, skipping the
        /// 500 KB/tick native copy whenever PathGridVersion has not changed since the last capture.
        /// </summary>
        public unsafe void GetPathGridsSnapshot(int tick, out int[] normalGrid, out int[] fenceGrid)
        {
            if (cachedNormalPathGrid != null
                && cachedPathGridVer == PathGridVersion
                && tick >= cachedPathGridTick
                && tick - cachedPathGridTick < GridSafetyRefreshTicks)
            {
                normalGrid = cachedNormalPathGrid;
                fenceGrid = cachedFencePathGrid;
                return;
            }

            pathRingCursor = (pathRingCursor + 1) & (GridRingSize - 1);
            int[] dstNormalArr = normalPathRing[pathRingCursor];
            int[] dstFenceArr = fencePathRing[pathRingCursor];
            if (dstNormalArr == null || dstNormalArr.Length != Cells)
            {
                dstNormalArr = new int[Cells];
                normalPathRing[pathRingCursor] = dstNormalArr;
            }

            if (dstFenceArr == null || dstFenceArr.Length != Cells)
            {
                dstFenceArr = new int[Cells];
                fencePathRing[pathRingCursor] = dstFenceArr;
            }

            long intBytes = (long)Cells * sizeof(int);
            void* srcNormal = NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(map.pathing.Normal.pathGrid.Grid_Unsafe);
            void* srcFence = NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(map.pathing.FenceBlocked.pathGrid.Grid_Unsafe);
            fixed (int* dstNormal = dstNormalArr, dstFence = dstFenceArr)
            {
                Buffer.MemoryCopy(srcNormal, dstNormal, intBytes, intBytes);
                Buffer.MemoryCopy(srcFence, dstFence, intBytes, intBytes);
            }

            cachedNormalPathGrid = dstNormalArr;
            cachedFencePathGrid = dstFenceArr;
            cachedPathGridVer = PathGridVersion;
            cachedPathGridTick = tick;
            normalGrid = dstNormalArr;
            fenceGrid = dstFenceArr;
        }

        /// <summary>
        /// Returns an immutable pooled snapshot of the map's AvoidGrid (triggering RimWorld's lazy
        /// Regenerate if dirty before checking AvoidGridVersion), skipping the 62.5 KB/tick copy on
        /// quiet ticks.
        /// </summary>
        public unsafe bool GetAvoidGridSnapshot(int tick, out byte[] avoidGrid)
        {
            AvoidGrid mapAvoid = map.avoidGrid;
            if (mapAvoid == null)
            {
                avoidGrid = null;
                return false;
            }

            // Read Grid first so RimWorld calls Regenerate() (bumping AvoidGridVersion) if dirty.
            NativeArray<byte>.ReadOnly avoidNative = mapAvoid.Grid;
            if (cachedAvoidGrid != null
                && cachedAvoidGridVer == AvoidGridVersion
                && tick >= cachedAvoidGridTick
                && tick - cachedAvoidGridTick < GridSafetyRefreshTicks)
            {
                avoidGrid = cachedAvoidGrid;
                return true;
            }

            avoidRingCursor = (avoidRingCursor + 1) & (GridRingSize - 1);
            byte[] dstAvoidArr = avoidGridRing[avoidRingCursor];
            if (dstAvoidArr == null || dstAvoidArr.Length != Cells)
            {
                dstAvoidArr = new byte[Cells];
                avoidGridRing[avoidRingCursor] = dstAvoidArr;
            }

            void* srcAvoid = NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(avoidNative);
            fixed (byte* dstAvoid = dstAvoidArr)
            {
                Buffer.MemoryCopy(srcAvoid, dstAvoid, Cells, Cells);
            }

            cachedAvoidGrid = dstAvoidArr;
            cachedAvoidGridVer = AvoidGridVersion;
            cachedAvoidGridTick = tick;
            avoidGrid = dstAvoidArr;
            return true;
        }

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

                    byte oldHas = HasCover[idx];
                    if (oldHas != newHas)
                    {
                        HasCover[idx] = newHas;
                        AdjustNeighbors(x, z, newHas != 0 ? 1 : -1);
                        losChanged = true;
                        coverChanged = true;
                    }

                    if (CoverBlock[idx] != newBlock)
                    {
                        CoverBlock[idx] = newBlock;
                        coverChanged = true;
                    }
                }
            }

            if (losChanged)
            {
                LosVersion++;
                SightCache.GeometryVersion++;
            }

            if (coverChanged)
            {
                CoverVersion++;
                if (!losChanged)
                {
                    SightCache.GeometryVersion++;
                }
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
                    if (CanSeeOver[idx] != newSee)
                    {
                        CanSeeOver[idx] = newSee;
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
                SightCache.GeometryVersion++;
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
                        AdjCoverCount[nRow + nx] = (byte)(AdjCoverCount[nRow + nx] + delta);
                    }
                }
            }
        }

        /// <summary>Exact zero-allocation port of GenSight.LineOfSight(..., skipFirstCell: true).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool LineOfSightSkipFirst(IntVec3 start, IntVec3 end) =>
            LineOfSightSkipFirst(CanSeeOver, SizeX, SizeZ, start, end);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool LineOfSightSkipFirst(byte[] see, int sizeX, int sizeZ, IntVec3 start, IntVec3 end)
        {
            int sx = start.x;
            int sz = start.z;
            int ex = end.x;
            int ez = end.z;
            if ((uint)sx >= (uint)sizeX || (uint)sz >= (uint)sizeZ
                || (uint)ex >= (uint)sizeX || (uint)ez >= (uint)sizeZ)
            {
                return false;
            }

            return LineOfSightSkipFirstUnchecked(see, sizeX, sx, sz, ex, ez);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool LineOfSightSkipFirstUnchecked(int sx, int sz, int ex, int ez) =>
            LineOfSightSkipFirstUnchecked(CanSeeOver, SizeX, sx, sz, ex, ez);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool LineOfSightSkipFirstUnchecked(byte[] see, int w, int sx, int sz, int ex, int ez)
        {
            bool sideOnEqual = sx != ex ? sx < ex : sz < ez;
            int dx = ex - sx;
            int dz = ez - sz;
            int stepX = dx > 0 ? 1 : -1;
            int stepZ = dz > 0 ? 1 : -1;
            int absDx = dx >= 0 ? dx : -dx;
            int absDz = dz >= 0 ? dz : -dz;
            int n = 1 + absDx + absDz;
            if (n <= 2)
            {
                return true;
            }

            int scaledDx = absDx << 2;
            int scaledDz = absDz << 2;
            int error = (scaledDx >> 1) - (scaledDz >> 1);
            int strideZ = stepZ * w;
            int idx = sz * w + sx;

            // Skip start cell (first iteration of GenSight.LineOfSight with skipFirstCell: true).
            if (error > 0 || (error == 0 && sideOnEqual))
            {
                idx += stepX;
                error -= scaledDz;
            }
            else
            {
                idx += strideZ;
                error += scaledDx;
            }
            n--;

            while (n > 1)
            {
                if (see[idx] == 0)
                {
                    return false;
                }

                if (error > 0 || (error == 0 && sideOnEqual))
                {
                    idx += stepX;
                    error -= scaledDz;
                }
                else
                {
                    idx += strideZ;
                    error += scaledDx;
                }

                n--;
            }

            return true;
        }

        /// <summary>Exact zero-allocation port of ShootLeanUtility.CellCanSeeCell(source, dest, map).</summary>
        public bool CellCanSeeCell(IntVec3 source, IntVec3 dest) =>
            CellCanSeeCell(CanSeeOver, HasCover, SizeX, SizeZ, source, dest);

        internal static bool CellCanSeeCell(byte[] see, byte[] hasCov, int sizeX, int sizeZ, IntVec3 source, IntVec3 dest)
        {
            int sx = source.x;
            int sz = source.z;
            int dx = dest.x;
            int dz = dest.z;
            if ((uint)sx >= (uint)sizeX || (uint)sz >= (uint)sizeZ
                || (uint)dx >= (uint)sizeX || (uint)dz >= (uint)sizeZ)
            {
                return false;
            }

            if (see[sz * sizeX + sx] == 0 || see[dz * sizeX + dx] == 0)
            {
                return false;
            }

            // Since dest.CanBeSeenOver is true, dest is always in LeanShootingSourcesFromTo(dest, source),
            // so direct LineOfSight(source, dest, skipFirstCell: true) immediately guarantees true.
            if (LineOfSightSkipFirstUnchecked(see, sizeX, sx, sz, dx, dz))
            {
                return true;
            }

            Span<int> destX = stackalloc int[9];
            Span<int> destZ = stackalloc int[9];
            int destCount = FillLeanSources(see, hasCov, sizeX, sizeZ, dx, dz, sx, sz, destX, destZ);

            Span<int> srcX = stackalloc int[9];
            Span<int> srcZ = stackalloc int[9];
            int srcCount = FillLeanSources(see, hasCov, sizeX, sizeZ, sx, sz, dx, dz, srcX, srcZ);

            for (int j = 0; j < srcCount; j++)
            {
                int lx = srcX[j];
                int lz = srcZ[j];
                for (int k = 0; k < destCount; k++)
                {
                    int rx = destX[k];
                    int rz = destZ[k];
                    if (lx == sx && lz == sz && rx == dx && rz == dz)
                    {
                        continue; // Already tested above and returned false.
                    }

                    if (LineOfSightSkipFirstUnchecked(see, sizeX, lx, lz, rx, rz))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // Exact zero-allocation port of ShootLeanUtility.LeanShootingSourcesFromTo(shooter, target, map).
        internal int FillLeanSources(int sx, int sz, int tx, int tz, Span<int> outX, Span<int> outZ) =>
            FillLeanSources(CanSeeOver, HasCover, SizeX, SizeZ, sx, sz, tx, tz, outX, outZ);

        internal static int FillLeanSources(byte[] see, byte[] hasCov, int w, int h,
            int sx, int sz, int tx, int tz, Span<int> outX, Span<int> outZ)
        {
            int ddx = tx - sx;
            int ddz = tz - sz;
            // Exact integer equivalents of RimWorld/Unity's AngleFlat thresholds (90, 180, 270):
            // Unity Quaternion.LookRotation((+x, 0, 0)).eulerAngles.y == 90.00001f > 90f,
            // while (-x, 0, 0) == 270f, (0, 0, +z) == 0f, (0, 0, -z) == 180f, (0, 0, 0) == 0f.
            bool flag = ddz > 0 || (ddx == 0 && ddz == 0);
            bool flag2 = ddz < 0 || (ddx > 0 && ddz == 0);
            bool flag3 = ddx < 0;
            bool flag4 = ddx > 0 || (ddx == 0 && ddz >= 0);

            int blockedMask = 0;
            for (int i = 0; i < 8; i++)
            {
                int nx = sx + AdjDx[i];
                int nz = sz + AdjDz[i];
                if ((uint)nx >= (uint)w || (uint)nz >= (uint)h || see[nz * w + nx] == 0)
                {
                    blockedMask |= 1 << i;
                }
            }

            bool b0 = (blockedMask & (1 << 0)) != 0;
            bool b1 = (blockedMask & (1 << 1)) != 0;
            bool b2 = (blockedMask & (1 << 2)) != 0;
            bool b3 = (blockedMask & (1 << 3)) != 0;
            bool b4 = (blockedMask & (1 << 4)) != 0;
            bool b5 = (blockedMask & (1 << 5)) != 0;
            bool b6 = (blockedMask & (1 << 6)) != 0;
            bool b7 = (blockedMask & (1 << 7)) != 0;

            int count = 0;
            if (!b1 && ((b0 && !b5 && flag) || (b2 && !b4 && flag2)))
            {
                outX[count] = sx + 1;
                outZ[count++] = sz;
            }

            if (!b3 && ((b0 && !b6 && flag) || (b2 && !b7 && flag2)))
            {
                outX[count] = sx - 1;
                outZ[count++] = sz;
            }

            if (!b2 && ((b3 && !b7 && flag3) || (b1 && !b4 && flag4)))
            {
                outX[count] = sx;
                outZ[count++] = sz - 1;
            }

            if (!b0 && ((b3 && !b6 && flag3) || (b1 && !b5 && flag4)))
            {
                outX[count] = sx;
                outZ[count++] = sz + 1;
            }

            if ((uint)sx < (uint)w && (uint)sz < (uint)h && see[sz * w + sx] != 0)
            {
                outX[count] = sx;
                outZ[count++] = sz;
            }

            for (int j = 0; j < 4; j++)
            {
                if ((blockedMask & (1 << j)) != 0)
                {
                    continue;
                }

                if ((j == 0 && !flag) || (j == 1 && !flag4) || (j == 2 && !flag2) || (j == 3 && !flag3))
                {
                    continue;
                }

                int cx = sx + AdjDx[j];
                int cz = sz + AdjDz[j];
                if ((uint)cx < (uint)w && (uint)cz < (uint)h && hasCov[cz * w + cx] != 0)
                {
                    outX[count] = cx;
                    outZ[count++] = cz;
                }
            }

            return count;
        }

        /// <summary>
        /// Exact zero-allocation port of CoverUtility.CalculateOverallBlockChance(targetCell, shooter, map).
        /// </summary>
        public float CalculateCellBlockChance(IntVec3 shooter, IntVec3 target) =>
            CalculateCellBlockChance(HasCover, CoverBlock, AdjCoverCount, SizeX, SizeZ, shooter, target);

        internal static float CalculateCellBlockChance(byte[] hasCov, float[] covBlock, byte[] adjCov,
            int w, int h, IntVec3 shooter, IntVec3 target)
        {
            int tx = target.x;
            int tz = target.z;
            if ((uint)tx >= (uint)w || (uint)tz >= (uint)h)
            {
                return 0f;
            }

            int sx = shooter.x;
            int sz = shooter.z;
            if (sx == tx && sz == tz)
            {
                return 0f;
            }

            int tIdx = tz * w + tx;
            if (adjCov[tIdx] == 0)
            {
                return 0f;
            }

            float shooterAngle = FlatAngle(sx - tx, sz - tz);
            float total = 0f;

            for (int i = 0; i < 8; i++)
            {
                int nx = tx + AdjDx[i];
                int nz = tz + AdjDz[i];
                if ((uint)nx >= (uint)w || (uint)nz >= (uint)h)
                {
                    continue;
                }

                if (nx == sx && nz == sz)
                {
                    continue;
                }

                int nIdx = nz * w + nx;
                if (hasCov[nIdx] == 0)
                {
                    continue;
                }

                float angle = AngleDifference(AdjAngles[i], shooterAngle);
                if (i >= 4)
                {
                    angle *= 1.75f;
                }

                float block = covBlock[nIdx];
                if (angle < 15f)
                {
                    // * 1f
                }
                else if (angle < 27f)
                {
                    block *= 0.8f;
                }
                else if (angle < 40f)
                {
                    block *= 0.6f;
                }
                else if (angle < 52f)
                {
                    block *= 0.4f;
                }
                else if (angle < 65f)
                {
                    block *= 0.2f;
                }
                else
                {
                    continue;
                }

                int ddx = sx - nx;
                int ddz = sz - nz;
                int distSq = ddx * ddx + ddz * ddz;
                // 1.9^2 = 3.61 -> integer distSq <= 3 (0, 1, 2 -> sqrt 0, 1, 1.414 < 1.9; 4 -> sqrt 2 >= 1.9).
                // 2.9^2 = 8.41 -> integer distSq <= 8 (4, 5, 8 -> sqrt 2, 2.236, 2.828 < 2.9; 9 -> sqrt 3 >= 2.9).
                if (distSq <= 3)
                {
                    block *= 0.3333f;
                }
                else if (distSq <= 8)
                {
                    block *= 0.66666f;
                }

                total += (1f - total) * block;
            }

            return total;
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
            int srcCount = FillLeanSources(rx, rz, tx, tz, srcX, srcZ);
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
        /// Caller must ensure !IsMeleeAttack, EffectiveRange &gt; 1.42f, !mustCastOnOpenGround, and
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
                    && LineOfSightSkipFirstUnchecked(sx, sz, ex, ez);
            }

            for (int sz = turretRect.minZ; sz <= turretRect.maxZ; sz++)
            {
                if ((uint)sz >= (uint)SizeZ)
                {
                    continue;
                }

                for (int sx = turretRect.minX; sx <= turretRect.maxX; sx++)
                {
                    if ((uint)sx < (uint)SizeX && LineOfSightSkipFirstUnchecked(sx, sz, ex, ez))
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

        /// <summary>
        /// ReachabilityVersion-stamped cache over <see cref="Reachability.CanReach(IntVec3, LocalTargetInfo, PathEndMode, TraverseParms)"/>
        /// for standard ByPawn Deadly (no door bashing) checks, eliminating tens of thousands of repeated
        /// TouchPathEndModeUtility / region BFS allocations per second on large maps.
        /// </summary>
        public bool FastCanReach(Pawn pawn, LocalTargetInfo target, PathEndMode peMode, TraverseParms parms)
        {
            if (pawn == null || !pawn.Spawned || pawn.Map != map)
            {
                return false;
            }

            IntVec3 start = pawn.Position;
            if (ReachabilityImmediate.CanReachImmediate(start, target, map, peMode, pawn))
            {
                return true;
            }

            if (!target.IsValid || (target.HasThing && target.Thing.MapHeld != map)
                || !start.InBounds(map) || !target.Cell.InBounds(map))
            {
                return false;
            }

            District startDistrict = null;
            if (peMode == PathEndMode.OnCell || peMode == PathEndMode.Touch || peMode == PathEndMode.ClosestTouch)
            {
                startDistrict = RegionAndRoomQuery.DistirctAtFast(start, map);
                if (startDistrict != null
                    && parms.mode != TraverseMode.NoPassClosedDoorsOrWater
                    && parms.mode != TraverseMode.PassAllDestroyableThingsNotWater)
                {
                    District sameDest = RegionAndRoomQuery.DistirctAtFast(target.Cell, map);
                    if (sameDest != null && startDistrict == sameDest)
                    {
                        return true;
                    }
                }
            }

            if (LiveCombatReplay.Enabled
                || parms.mode != TraverseMode.ByPawn
                || parms.maxDanger != Danger.Deadly
                || parms.canBashDoors
                || parms.canBashFences
                || parms.alwaysUseAvoidGrid)
            {
                return map.reachability.CanReach(start, target, peMode, parms);
            }

            if (startDistrict == null)
            {
                startDistrict = RegionAndRoomQuery.DistirctAtFast(start, map);
                if (startDistrict == null)
                {
                    return map.reachability.CanReach(start, target, peMode, parms);
                }
            }

            int targetKey;
            int targetExtra;
            if (target.HasThing && target.Thing is Pawn)
            {
                District destDistrict = RegionAndRoomQuery.DistirctAtFast(target.Cell, map);
                if (destDistrict == null)
                {
                    return map.reachability.CanReach(start, target, peMode, parms);
                }

                targetKey = destDistrict.ID << 1;
                targetExtra = 0;
            }
            else
            {
                targetKey = ((target.Cell.z * SizeX + target.Cell.x) << 1) | 1;
                targetExtra = target.HasThing ? target.Thing.thingIDNumber : 0;
            }

            int profileKey = ComputeReachProfileKey(pawn);
            if (reachCacheVersion != ReachabilityVersion || reachCache.Count >= ReachCacheMaxEntries)
            {
                reachCache.Clear();
                reachCacheVersion = ReachabilityVersion;
            }

            var key = new ReachKey(startDistrict.ID, targetKey, targetExtra, (byte)peMode, profileKey);
            if (reachCache.TryGetValue(key, out bool cached))
            {
                return cached;
            }

            bool reachable = map.reachability.CanReach(start, target, peMode, parms);
            reachCache[key] = reachable;
            return reachable;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ComputeReachProfileKey(Pawn pawn)
        {
            // Share cache entries across ordinary same-faction pawns with identical door-opening capabilities
            // (matches Building_Door.PawnCanOpen); isolate unusual pawns by thingIDNumber.
            if (pawn.HostFaction == null
                && !pawn.InMentalState
                && !pawn.FenceBlocked
                && pawn.CanOpenDoors
                && !pawn.CanOpenAnyDoor
                && !Control.ShelteredWork.IsActive(pawn)
                && (pawn.guest == null || !pawn.guest.Released)
                && (pawn.roping == null || !pawn.roping.IsRopedByPawn))
            {
                int facId = pawn.Faction?.loadID ?? -1;
                int flags = (pawn.RaceProps.canOpenFactionlessDoors ? 1 : 0)
                    | (pawn.RaceProps.IsMechanoid ? 2 : 0)
                    | (pawn.RaceProps.Humanlike ? 4 : 0);
                return ((facId + 2) << 3) | flags;
            }

            return int.MinValue | (pawn.thingIDNumber & 0x7FFFFFFF);
        }

        private readonly struct ReachKey : IEquatable<ReachKey>
        {
            public readonly int StartDistrictId;
            public readonly int TargetKey;
            public readonly int TargetExtra;
            public readonly int ProfileAndMode;

            public ReachKey(int startDistrictId, int targetKey, int targetExtra, byte peMode, int profileKey)
            {
                StartDistrictId = startDistrictId;
                TargetKey = targetKey;
                TargetExtra = targetExtra;
                ProfileAndMode = (profileKey * 31) ^ peMode;
            }

            public bool Equals(ReachKey other) =>
                StartDistrictId == other.StartDistrictId
                && TargetKey == other.TargetKey
                && TargetExtra == other.TargetExtra
                && ProfileAndMode == other.ProfileAndMode;

            public override bool Equals(object obj) => obj is ReachKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = StartDistrictId * 397 ^ TargetKey;
                    h = h * 397 ^ TargetExtra;
                    return h * 397 ^ ProfileAndMode;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryCanHitVanillaFrom(int sx, int sz, int tx, int tz, bool targetIsPawn, out IntVec3 goodDest)
        {
            if (!targetIsPawn)
            {
                if (LineOfSightSkipFirstUnchecked(sx, sz, tx, tz))
                {
                    goodDest = new IntVec3(tx, 0, tz);
                    return true;
                }

                goodDest = IntVec3.Invalid;
                return false;
            }

            Span<int> dstX = stackalloc int[9];
            Span<int> dstZ = stackalloc int[9];
            int dstCount = FillLeanSources(tx, tz, sx, sz, dstX, dstZ);
            for (int i = 0; i < dstCount; i++)
            {
                if (LineOfSightSkipFirstUnchecked(sx, sz, dstX[i], dstZ[i]))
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float AngleDifference(float a, float b)
        {
            float diff = MathF.Abs(a - b);
            float d2 = MathF.Abs(a + 360f - b);
            if (d2 < diff)
            {
                diff = d2;
            }

            float d3 = MathF.Abs(a - (b + 360f));
            if (d3 < diff)
            {
                diff = d3;
            }

            return diff;
        }
    }

    /// <summary>Immutable copy-on-write snapshot of static map geometry arrays for lock-free worker-thread reads.</summary>
    internal sealed class GeometrySnapshot
    {
        public readonly int SizeX;
        public readonly int SizeZ;
        public readonly int LosVersion;
        public readonly int CoverVersion;
        public readonly byte[] CanSeeOver;
        public readonly byte[] HasCover;
        public readonly float[] CoverBlock;
        public readonly byte[] AdjCoverCount;
        public readonly byte[] EdificeBlocksCorner;
        public readonly byte[] IsDoor;
        public readonly byte[] NonStandableStatic;

        public GeometrySnapshot(int sizeX, int sizeZ, int losVersion, int coverVersion,
            byte[] canSeeOver, byte[] hasCover, float[] coverBlock, byte[] adjCoverCount,
            byte[] edificeBlocksCorner, byte[] isDoor, byte[] nonStandableStatic)
        {
            SizeX = sizeX;
            SizeZ = sizeZ;
            LosVersion = losVersion;
            CoverVersion = coverVersion;
            CanSeeOver = canSeeOver;
            HasCover = hasCover;
            CoverBlock = coverBlock;
            AdjCoverCount = adjCoverCount;
            EdificeBlocksCorner = edificeBlocksCorner;
            IsDoor = isDoor;
            NonStandableStatic = nonStandableStatic;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool LineOfSightSkipFirst(IntVec3 start, IntVec3 end) =>
            MapGeometryMirror.LineOfSightSkipFirst(CanSeeOver, SizeX, SizeZ, start, end);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CellCanSeeCell(IntVec3 source, IntVec3 dest) =>
            MapGeometryMirror.CellCanSeeCell(CanSeeOver, HasCover, SizeX, SizeZ, source, dest);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float CalculateCellBlockChance(IntVec3 shooter, IntVec3 target) =>
            MapGeometryMirror.CalculateCellBlockChance(HasCover, CoverBlock, AdjCoverCount, SizeX, SizeZ, shooter, target);
    }
}
