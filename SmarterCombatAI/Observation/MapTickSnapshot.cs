using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// A map owns one buffer per overlapping tick. Only the game thread acquires and releases
    /// readers. From dispatch until the last reader returns, no layer of this buffer can change.
    /// </summary>
    internal sealed class MapTickSnapshot
    {
        public int Tick { get; private set; } = -1;
        public int Readers { get; private set; }
        public readonly int SizeX;
        public readonly int SizeZ;
        public readonly GeometrySnapshot Geometry;
        public readonly int[] NormalPathGrid;
        public readonly int[] FencePathGrid;
        public readonly byte[] AvoidGrid;
        public bool HasMapAvoidGrid { get; private set; }
        public int[] StandingPawnCells = new int[256];
        public int[] StandingPawnIds = new int[256];
        public int StandingPawnCount;

        private int pathVersion = -1;
        private int avoidVersion = -1;
        private int pathTick = -1;
        private int avoidTick = -1;

        public MapTickSnapshot(MapGeometryMirror mirror, object mapKey)
        {
            SizeX = mirror.SizeX;
            SizeZ = mirror.SizeZ;
            Geometry = new GeometrySnapshot(mirror, mapKey);
            NormalPathGrid = new int[mirror.Cells];
            FencePathGrid = new int[mirror.Cells];
            AvoidGrid = new byte[mirror.Cells];
        }

        public MapTickSnapshot Acquire(Map map, MapGeometryMirror mirror, int tick)
        {
            if (Tick != tick)
            {
                if (Readers != 0)
                    throw new InvalidOperationException("Cannot refresh a map snapshot while it is in use.");

                Tick = -1;
                Geometry.Refresh(mirror);
                RefreshPathCosts(map, mirror, tick);
                CapturePawns(map);
                Tick = tick;
            }

            Readers++;
            return this;
        }

        public void Release()
        {
            if (Readers == 0)
                throw new InvalidOperationException("Map snapshot already released.");

            Readers--;
        }

        private void RefreshPathCosts(Map map, MapGeometryMirror mirror, int tick)
        {
            // Periodically refresh even if another mod writes a grid without notifying the game.
            if (pathVersion != mirror.PathGridVersion || tick < pathTick || tick - pathTick >= GenTicks.TicksPerRealSecond)
            {
                CopyGrid(map.pathing.Normal.pathGrid.Grid_Unsafe.AsReadOnly(), NormalPathGrid);
                CopyGrid(map.pathing.FenceBlocked.pathGrid.Grid_Unsafe.AsReadOnly(), FencePathGrid);
                pathVersion = mirror.PathGridVersion;
                pathTick = tick;
            }

            HasMapAvoidGrid = map.avoidGrid != null;
            if (!HasMapAvoidGrid)
            {
                avoidVersion = -1;
                return;
            }

            // The getter can regenerate the grid and increment its version.
            var grid = map.avoidGrid.Grid;
            if (avoidVersion != mirror.AvoidGridVersion || tick < avoidTick || tick - avoidTick >= GenTicks.TicksPerRealSecond)
            {
                CopyGrid(grid, AvoidGrid);
                avoidVersion = mirror.AvoidGridVersion;
                avoidTick = tick;
            }
        }

        // Unity's grid only supports copying to another native array. Copy directly into
        // the managed buffer so the worker never holds a pointer to a live game grid.
        internal static unsafe void CopyGrid<T>(NativeArray<T>.ReadOnly source, T[] destination) where T : unmanaged
        {
            void* data = NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(source);
            new ReadOnlySpan<T>(data, source.Length).CopyTo(destination);
        }

        private void CapturePawns(Map map)
        {
            int w = SizeX;
            int h = SizeZ;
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

    internal sealed class GeometrySnapshot
    {
        // Shared by snapshots from the same map, without keeping the live map alive.
        public readonly object MapKey;
        public readonly int SizeX;
        public readonly int SizeZ;
        public int LosVersion { get; private set; } = -1;
        public int CoverVersion { get; private set; } = -1;
        private int edificeVersion = -1;
        private int nonStandableVersion = -1;
        public readonly byte[] CanSeeOver;
        public readonly byte[] HasCover;
        public readonly float[] CoverBlock;
        public readonly byte[] AdjCoverCount;
        public readonly byte[] EdificeBlocksCorner;
        public readonly byte[] IsDoor;
        public readonly byte[] NonStandableStatic;

        public GeometrySnapshot(MapGeometryMirror mirror, object mapKey)
        {
            MapKey = mapKey;
            SizeX = mirror.SizeX;
            SizeZ = mirror.SizeZ;
            CanSeeOver = new byte[mirror.Cells];
            HasCover = new byte[mirror.Cells];
            CoverBlock = new float[mirror.Cells];
            AdjCoverCount = new byte[mirror.Cells];
            EdificeBlocksCorner = new byte[mirror.Cells];
            IsDoor = new byte[mirror.Cells];
            NonStandableStatic = new byte[mirror.Cells];
        }

        public void Refresh(MapGeometryMirror mirror)
        {
            if (LosVersion != mirror.LosVersion)
            {
                mirror.CanSeeOver.CopyTo(CanSeeOver, 0);
                mirror.HasCover.CopyTo(HasCover, 0);
                mirror.AdjCoverCount.CopyTo(AdjCoverCount, 0);
                LosVersion = mirror.LosVersion;
            }

            if (CoverVersion != mirror.CoverVersion)
            {
                mirror.CoverBlock.CopyTo(CoverBlock, 0);
                CoverVersion = mirror.CoverVersion;
            }

            if (edificeVersion != mirror.PathEdificeVersion)
            {
                mirror.EdificeBlocksCorner.CopyTo(EdificeBlocksCorner, 0);
                mirror.IsDoor.CopyTo(IsDoor, 0);
                edificeVersion = mirror.PathEdificeVersion;
            }

            if (nonStandableVersion != mirror.NonStandableVersion)
            {
                mirror.NonStandableStatic.CopyTo(NonStandableStatic, 0);
                nonStandableVersion = mirror.NonStandableVersion;
            }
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
