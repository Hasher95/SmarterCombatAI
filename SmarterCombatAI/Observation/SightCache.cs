using System.Runtime.CompilerServices;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>One cache per live or worker context, invalidated by map identity and grid revisions.</summary>
    public sealed class SightCache
    {
        private const int TableSize = 1 << 15; // 32,768 slots (~512 KB)
        private const int TableMask = TableSize - 1;

        private readonly LosEntry[] losTable = new LosEntry[TableSize];
        private readonly CoverEntry[] coverTable = new CoverEntry[TableSize];

        private Map map;
        private MapGeometryMirror mirror;
        private object mapKey;
        private SightGrid grid;
        private int cachedLosVersion = -1;
        private int cachedCoverVersion = -1;
        private uint losEpoch = 1;
        private uint coverEpoch = 1;
        private int sizeX;
        private int sizeZ;
        private long cells;

        /// <summary>Lookups, and the computations they caused, since the cache was made (for the cost readout).</summary>
        public long Lookups { get; private set; }

        public long Computed { get; private set; }

        internal MapGeometryMirror Mirror => mirror;

        public void Sync(Map current, int currentTick)
        {
            map = current;
            mirror = MapGeometryMirror.For(current);
            SyncGrid(mirror.Sight, mirror, mirror.LosVersion, mirror.CoverVersion);
        }

        internal void SyncSnapshot(GeometrySnapshot snapshot)
        {
            // A worker has only the copied grids and a per-map identity token.
            map = null;
            mirror = null;
            SyncGrid(snapshot.Sight, snapshot.MapKey, snapshot.LosVersion, snapshot.CoverVersion);
        }

        private void SyncGrid(SightGrid next, object key, int losVersion, int coverVersion)
        {
            bool mapChanged = !ReferenceEquals(mapKey, key);
            mapKey = key;
            grid = next;
            sizeX = grid.Width;
            sizeZ = grid.Height;
            cells = sizeX * sizeZ;
            if (mapChanged || losVersion != cachedLosVersion)
            {
                cachedLosVersion = losVersion;
                AdvanceLosEpoch();
            }
            if (mapChanged || coverVersion != cachedCoverVersion)
            {
                cachedCoverVersion = coverVersion;
                AdvanceCoverEpoch();
            }
        }

        private void AdvanceLosEpoch()
        {
            losEpoch++;
            if (losEpoch == 0)
            {
                System.Array.Clear(losTable, 0, losTable.Length);
                losEpoch = 1;
            }
        }

        private void AdvanceCoverEpoch()
        {
            coverEpoch++;
            if (coverEpoch == 0)
            {
                System.Array.Clear(coverTable, 0, coverTable.Length);
                coverEpoch = 1;
            }
        }

        /// <summary>Exact zero-allocation equivalent of ShootLeanUtility.CellCanSeeCell(source, to, map).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool SeesFrom(IntVec3 source, IntVec3 to)
        {
            Lookups++;
            if ((uint)source.x >= (uint)sizeX || (uint)source.z >= (uint)sizeZ
                || (uint)to.x >= (uint)sizeX || (uint)to.z >= (uint)sizeZ)
            {
                Computed++;
                return false;
            }

            long key = (long)(source.z * sizeX + source.x) * cells + (to.z * sizeX + to.x);
            int slot = SlotOf(key);
            ref LosEntry e = ref losTable[slot];
            if (e.Epoch == losEpoch && e.Key == key)
            {
                return e.Sees != 0;
            }

            Computed++;
            bool sees = grid.CellCanSeeCell(source, to);
            e.Key = key;
            e.Epoch = losEpoch;
            e.Sees = sees ? (byte)1 : (byte)0;
            return sees;
        }

        /// <summary>Exact zero-allocation equivalent of GenSight.LineOfSight(start, end, map, skipFirstCell: true).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool DirectLineOfSight(IntVec3 start, IntVec3 end) => grid.LineOfSightSkipFirst(start, end);

        /// <summary>Exact zero-allocation equivalent of CoverUtility.CalculateOverallBlockChance(to, source, map).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float CoverFrom(IntVec3 source, IntVec3 to)
        {
            Lookups++;
            if ((uint)source.x >= (uint)sizeX || (uint)source.z >= (uint)sizeZ
                || (uint)to.x >= (uint)sizeX || (uint)to.z >= (uint)sizeZ)
            {
                Computed++;
                return map == null ? 0f : CoverUtility.CalculateOverallBlockChance(to, source, map);
            }

            int toIdx = to.z * sizeX + to.x;
            if (grid.AdjCoverCount[toIdx] == 0)
            {
                return 0f;
            }

            long key = (long)(source.z * sizeX + source.x) * cells + toIdx;
            int slot = SlotOf(key);
            ref CoverEntry e = ref coverTable[slot];
            if (e.Epoch == coverEpoch && e.Key == key)
            {
                return e.Cover;
            }

            Computed++;
            float cover = grid.CalculateCellBlockChance(source, to);
            e.Key = key;
            e.Epoch = coverEpoch;
            e.Cover = cover;
            return cover;
        }

        /// <summary>The cover a threat at the source leaves the cell: its block chance where the source sees the cell, else full (1).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float ThreatCover(IntVec3 source, IntVec3 to) => SeesFrom(source, to) ? CoverFrom(source, to) : 1f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int SlotOf(long key)
        {
            ulong h = (ulong)key;
            h ^= h >> 33;
            h *= 0xFF51AFD7ED558CCDUL;
            h ^= h >> 33;
            return (int)h & TableMask;
        }

        private struct LosEntry
        {
            public long Key;
            public uint Epoch;
            public byte Sees;
        }

        private struct CoverEntry
        {
            public long Key;
            public uint Epoch;
            public float Cover;
        }
    }
}
