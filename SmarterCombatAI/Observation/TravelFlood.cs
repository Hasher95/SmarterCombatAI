using System;
using System.Collections.Generic;
using RimWorld;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// The decision's travel flood (rwsim world path_cost_flood, the context's travel): the cheapest path
    /// cost from the pawn's cell to every cell within <see cref="MaxCost"/>, by the moves and step costs
    /// of the game's path finder (Verse.PathFinderJob): a cardinal or diagonal step costs the pawn's
    /// rounded TicksPerMoveCardinal or TicksPerMoveDiagonal plus the entered cell's cost, which is
    /// PathFinderJob.IndexCost: the larger of the cell's path grid cost (with the avoid grid's 8 a
    /// point for a pawn that uses one) and the cost the game's PathGridDoorsBlockedJob gives its
    /// cell (a door's PathUtility.GetDoorCost, a cost provider's), plus 175 where that job finds a
    /// pawn that blocks this one. A step into a cell costing 10000 or more is impossible, and a
    /// diagonal step needs both cells beside it enterable and free of buildings. The traverse
    /// parameters are a Goto's: Danger.Deadly, ByPawn, no door or fence bashing. The flood has no
    /// destination, so pawns block as in a search to the start's own cell.
    /// </summary>
    /// <remarks>
    /// The game's PathGridJob adds terms the simulator's flood leaves out (terrain perceived costs,
    /// faction costs, fog, the lord's walk grid, an allowed area, danger); the flood follows the
    /// simulator there. Arrays are sized to the map once and reset only where the last flood wrote.
    /// </remarks>
    public sealed class TravelFlood : IDisposable
    {
        /// <summary>The flood's cap, about fifteen seconds of walking (rwsim env kTravelFloodMaxCost).</summary>
        public const int MaxCost = 900;

        private const int Impassable = 10000;
        private const int Unknown = int.MinValue;

        private readonly int[] bucketHead = new int[MaxCost + 1];
        private Map map;
        private int sizeX;
        private int sizeZ;
        private int[] costs;
        private int[] preparedCosts;
        private int preparedSizeX;
        private int preparedSizeZ;
        private int[] enter;
        private bool[] corner;
        private int[] touched;
        private int touchedCount;
        private int[] dynamicTouched = new int[128];
        private int dynamicTouchedCount;
        private int[] queueIndex;
        private int[] queueNext;
        private int queueCount;
        private ushort[] providerCost;
        private bool[] blocked;
        private NativeArray<int> pathGrid;
        private NativeArray<byte>.ReadOnly avoidGrid;
        private bool useAvoidGrid;
        private byte[] edificeBlocksCorner;

        /// <summary>The cell the last flood started from.</summary>
        public IntVec3 Start { get; private set; }

        /// <summary>The number of map cell indices touched by the last flood.</summary>
        public int TouchedCount => touchedCount;

        /// <summary>The i-th touched map cell index (CellIndices order).</summary>
        public int TouchedAt(int i) => touched[i];

        /// <summary>Tight bounding box of cells with finite cost (&gt;= 0) from the last flood.</summary>
        internal int ReachedMinX { get; private set; }
        internal int ReachedMaxX { get; private set; }
        internal int ReachedMinZ { get; private set; }
        internal int ReachedMaxZ { get; private set; }
        internal bool HasReached { get; private set; }
        internal int[] CostsRaw => preparedCosts ?? costs;

        /// <summary>Adopts a background-computed travel flood buffer with zero copying until Clear/Reset/Build.</summary>
        internal void AdoptPrepared(PrepWorkerSlot prep)
        {
            preparedCosts = prep.Costs;
            preparedSizeX = prep.SizeX;
            preparedSizeZ = prep.SizeZ;
            Start = prep.StartPos;
            ReachedMinX = prep.ReachedMinX;
            ReachedMaxX = prep.ReachedMaxX;
            ReachedMinZ = prep.ReachedMinZ;
            ReachedMaxZ = prep.ReachedMaxZ;
            HasReached = prep.HasReached;
        }

        internal void ClearPrepared()
        {
            preparedCosts = null;
        }

        /// <summary>The cheapest path cost from the start to the cell, -1 where the flood did not reach it.</summary>
        public int Cost(IntVec3 cell)
        {
            int[] arr = preparedCosts ?? costs;
            int sx = preparedCosts != null ? preparedSizeX : sizeX;
            int sz = preparedCosts != null ? preparedSizeZ : sizeZ;
            if (arr == null || cell.x < 0 || cell.z < 0 || cell.x >= sx || cell.z >= sz)
            {
                return -1;
            }

            return arr[cell.z * sx + cell.x];
        }

        /// <summary>The cost to the cell of a map index (CellIndices order: z times the map's width plus x), -1 where unreached.</summary>
        public int CostAt(int index)
        {
            int[] arr = preparedCosts ?? costs;
            return arr != null ? arr[index] : -1;
        }

        /// <summary>Forgets the last flood: every cell unreached (a pawn that cannot act floods nothing).</summary>
        public void Clear(Map onMap)
        {
            preparedCosts = null;
            Reset(onMap);
            Start = IntVec3.Invalid;
            HasReached = false;
        }

        /// <summary>Floods from the pawn's cell; an unspawned pawn's flood reaches nothing.</summary>
        public unsafe void Build(Pawn pawn)
        {
            preparedCosts = null;
            Reset(pawn.MapHeld);
            HasReached = false;
            if (!pawn.Spawned)
            {
                return;
            }

            Start = pawn.Position;
            TraverseParms parms = TraverseParms.For(pawn, Danger.Deadly, TraverseMode.ByPawn, canBashDoors: false, alwaysUseAvoidGrid: false, canBashFences: false);
            int cardinal = Mathf.RoundToInt(pawn.TicksPerMoveCardinal);
            int diagonal = Mathf.RoundToInt(pawn.TicksPerMoveDiagonal);
            pathGrid = map.pathing.For(parms).pathGrid.Grid_Unsafe;
            useAvoidGrid = false;
            if (!pawn.Downed && PawnUtility.TryGetAvoidGrid(pawn, out AvoidGrid avoid))
            {
                useAvoidGrid = true;
                avoidGrid = avoid.Grid;
            }

            edificeBlocksCorner = MapGeometryMirror.For(map).EdificeBlocksCorner;
            int minStep = Math.Max(1, Math.Min(cardinal, diagonal));
            int maxDist = MaxCost / minStep + 2;
            int minX = Math.Max(0, Start.x - maxDist);
            int maxX = Math.Min(sizeX - 1, Start.x + maxDist);
            int minZ = Math.Max(0, Start.z - maxDist);
            int maxZ = Math.Min(sizeZ - 1, Start.z + maxDist);
            FillDoorsAndBlocked(pawn, parms, minX, maxX, minZ, maxZ);

            int sx = Start.x;
            int sz = Start.z;
            int start = sz * sizeX + sx;
            int rMinX = sx, rMaxX = sx, rMinZ = sz, rMaxZ = sz;

            int* pPath = (int*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(pathGrid);
            byte* pAvoid = useAvoidGrid ? (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(avoidGrid) : null;
            int w = sizeX;
            int h = sizeZ;
            int wMinus1 = w - 1;
            int hMinus1 = h - 1;

            int tCount = touchedCount;
            int qCount = queueCount;
            int qCap = queueIndex.Length;

            fixed (int* pCosts = costs, pEnter = enter, pTouched = touched, pHead = bucketHead)
            fixed (ushort* pProv = providerCost)
            fixed (bool* pBlocked = blocked, pCorner = corner)
            fixed (byte* pEdifBlock = edificeBlocksCorner)
            {
                if (pEnter[start] == Unknown && pCosts[start] < 0)
                {
                    pTouched[tCount++] = start;
                }

                pCosts[start] = 0;
                if (qCount == qCap)
                {
                    GrowQueue(ref qCap);
                }

                queueIndex[qCount] = start;
                queueNext[qCount] = pHead[0];
                pHead[0] = qCount++;

                int[] qIdx = queueIndex;
                int[] qNxt = queueNext;

                for (int cost = 0; cost <= MaxCost; cost++)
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

                        int cardBase = cost + cardinal;
                        int diagBase = cost + diagonal;

                        bool openN = false, openS = false, openE = false, openW = false;

                        // Cardinal neighbors first — populates pCorner[] for all 4 adjacent cells
                        // so diagonal steps read pCorner[] directly with zero extra EnterCost work.
                        if (hasN)
                        {
                            int nIdx = index + w;
                            int step = EnterCostFast(nIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                            openN = pCorner[nIdx];
                            if (step >= 0)
                            {
                                int nc = cardBase + step;
                                if (nc <= MaxCost && (pCosts[nIdx] < 0 || nc < pCosts[nIdx]))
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
                            int step = EnterCostFast(sIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                            openS = pCorner[sIdx];
                            if (step >= 0)
                            {
                                int nc = cardBase + step;
                                if (nc <= MaxCost && (pCosts[sIdx] < 0 || nc < pCosts[sIdx]))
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
                            int step = EnterCostFast(eIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                            openE = pCorner[eIdx];
                            if (step >= 0)
                            {
                                int nc = cardBase + step;
                                if (nc <= MaxCost && (pCosts[eIdx] < 0 || nc < pCosts[eIdx]))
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
                            int step = EnterCostFast(wIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                            openW = pCorner[wIdx];
                            if (step >= 0)
                            {
                                int nc = cardBase + step;
                                if (nc <= MaxCost && (pCosts[wIdx] < 0 || nc < pCosts[wIdx]))
                                {
                                    pCosts[wIdx] = nc;
                                    if (qCount == qCap) { GrowQueue(ref qCap); qIdx = queueIndex; qNxt = queueNext; }
                                    qIdx[qCount] = wIdx; qNxt[qCount] = pHead[nc]; pHead[nc] = qCount++;
                                }
                            }
                        }

                        if (diagBase <= MaxCost)
                        {
                            if (openN && openE)
                            {
                                int neIdx = index + w + 1;
                                int step = EnterCostFast(neIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                                if (step >= 0)
                                {
                                    int nc = diagBase + step;
                                    if (nc <= MaxCost && (pCosts[neIdx] < 0 || nc < pCosts[neIdx]))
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
                                int step = EnterCostFast(seIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                                if (step >= 0)
                                {
                                    int nc = diagBase + step;
                                    if (nc <= MaxCost && (pCosts[seIdx] < 0 || nc < pCosts[seIdx]))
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
                                int step = EnterCostFast(swIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                                if (step >= 0)
                                {
                                    int nc = diagBase + step;
                                    if (nc <= MaxCost && (pCosts[swIdx] < 0 || nc < pCosts[swIdx]))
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
                                int step = EnterCostFast(nwIdx, pPath, pAvoid, pProv, pBlocked, pEnter, pCosts, pCorner, pTouched, ref tCount, pEdifBlock);
                                if (step >= 0)
                                {
                                    int nc = diagBase + step;
                                    if (nc <= MaxCost && (pCosts[nwIdx] < 0 || nc < pCosts[nwIdx]))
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
            queueCount = qCount;
            ReachedMinX = rMinX;
            ReachedMaxX = rMaxX;
            ReachedMinZ = rMinZ;
            ReachedMaxZ = rMaxZ;
            HasReached = true;
        }

        private unsafe static int EnterCostFast(int index, int* pPath, byte* pAvoid, ushort* pProv, bool* pBlocked,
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

        private void GrowQueue(ref int qCap)
        {
            qCap *= 2;
            Array.Resize(ref queueIndex, qCap);
            Array.Resize(ref queueNext, qCap);
        }

        public void Dispose()
        {
            map = null;
            costs = null;
            enter = null;
            corner = null;
            touched = null;
            providerCost = null;
            blocked = null;
            touchedCount = 0;
            dynamicTouchedCount = 0;
        }

        // Matches Verse.PathGridDoorsBlockedJob.Execute within the flood's reachable bounding box,
        // avoiding full-map array clears and distant door/pawn scans on every decision.
        private void FillDoorsAndBlocked(Pawn pawn, TraverseParms parms, int minX, int maxX, int minZ, int maxZ)
        {
            PathFinderCostTuning tuning = PathFinderCostTuning.DefaultTuning;
            List<Thing> doors = map.listerThings.ThingsInGroup(ThingRequestGroup.Door);
            for (int i = 0; i < doors.Count; i++)
            {
                if (!(doors[i] is Building_Door door))
                {
                    continue;
                }

                CellRect rect = door.OccupiedRect();
                if (rect.maxX < minX || rect.minX > maxX || rect.maxZ < minZ || rect.minZ > maxZ)
                {
                    continue;
                }

                ushort cost = PathUtility.GetDoorCost(door, parms, pawn, tuning);
                if (cost == 0)
                {
                    continue;
                }

                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    if (z < 0 || z >= sizeZ)
                    {
                        continue;
                    }

                    int row = z * sizeX;
                    for (int x = rect.minX; x <= rect.maxX; x++)
                    {
                        if (x < 0 || x >= sizeX)
                        {
                            continue;
                        }

                        int index = row + x;
                        providerCost[index] = cost;
                        TouchDynamic(index);
                    }
                }
            }

            List<Thing> costProviders = map.listerThings.ThingsInGroup(ThingRequestGroup.CostProvider);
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

                ushort extra = provider.PathFindCostFor(pawn);
                if (extra == 0)
                {
                    continue;
                }

                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    if (z < 0 || z >= sizeZ)
                    {
                        continue;
                    }

                    int row = z * sizeX;
                    for (int x = rect.minX; x <= rect.maxX; x++)
                    {
                        if (x < 0 || x >= sizeX)
                        {
                            continue;
                        }

                        int index = row + x;
                        providerCost[index] += extra;
                        TouchDynamic(index);
                    }
                }
            }

            if (!PawnUtility.ShouldCollideWithPawns(pawn))
            {
                return;
            }

            bool checkAllPawns = pawn.pather.BestPathHadPawnsInTheWayRecently();
            bool collideWithNonHostile = pawn.CurJob != null
                && (pawn.CurJob.collideWithPawns || pawn.CurJob.def.collideWithPawns
                    || (pawn.jobs?.curDriver != null && pawn.jobs.curDriver.collideWithPawns));
            IReadOnlyList<Pawn> pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn other = pawns[i];
                if (other == pawn || other.Destroyed || other.Discarded || !other.Spawned)
                {
                    continue;
                }

                IntVec3 pos = other.Position;
                if (pos.x < minX || pos.x > maxX || pos.z < minZ || pos.z > maxZ)
                {
                    continue;
                }

                int index = pos.z * sizeX + pos.x;
                if (blocked[index])
                {
                    continue;
                }

                if (!checkAllPawns && (pos - Start).LengthManhattan > 32)
                {
                    continue;
                }

                if (!PawnUtility.ShouldCollideWithPawns(other))
                {
                    continue;
                }

                if (PawnUtility.PawnBlockedBy(pawn, other, collideOnlyWithStandingPawns: false, collideWithNonHostile, forPathFinder: true))
                {
                    blocked[index] = true;
                    TouchDynamic(index);
                }
            }
        }

        private void Reset(Map newMap)
        {
            if (newMap != map || costs == null || newMap == null)
            {
                Dispose();
                map = newMap;
                if (map == null)
                {
                    costs = null;
                    return;
                }

                sizeX = map.Size.x;
                sizeZ = map.Size.z;
                int cells = sizeX * sizeZ;
                costs = new int[cells];
                enter = new int[cells];
                corner = new bool[cells];
                touched = new int[cells];
                queueIndex = new int[cells];
                queueNext = new int[cells];
                for (int i = 0; i < cells; i++)
                {
                    costs[i] = -1;
                    enter[i] = Unknown;
                }

                providerCost = new ushort[cells];
                blocked = new bool[cells];
                touchedCount = 0;
                dynamicTouchedCount = 0;
            }

            for (int i = 0; i < touchedCount; i++)
            {
                int index = touched[i];
                costs[index] = -1;
                enter[index] = Unknown;
            }

            for (int i = 0; i < dynamicTouchedCount; i++)
            {
                int index = dynamicTouched[i];
                providerCost[index] = 0;
                blocked[index] = false;
            }

            touchedCount = 0;
            dynamicTouchedCount = 0;
            queueCount = 0;
            for (int i = 0; i < bucketHead.Length; i++)
            {
                bucketHead[i] = -1;
            }
        }

        private void TouchDynamic(int index)
        {
            if (dynamicTouchedCount == dynamicTouched.Length)
            {
                Array.Resize(ref dynamicTouched, dynamicTouched.Length * 2);
            }

            dynamicTouched[dynamicTouchedCount++] = index;
        }
    }
}
