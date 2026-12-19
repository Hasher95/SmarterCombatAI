using System;
using System.Runtime.CompilerServices;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>Thread-local direct-mapped LOS and cover cache backed by an immutable GeometrySnapshot.</summary>
    internal sealed class WorkerSightCache : ICandidateSight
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

        public void Sync(GeometrySnapshot snapshot)
        {
            bool mapChanged = !ReferenceEquals(geom?.MapKey, snapshot.MapKey);
            geom = snapshot;
            if (mapChanged || snapshot.LosVersion != lastLosVer)
            {
                lastLosVer = snapshot.LosVersion;
                if (++losEpoch == int.MaxValue)
                {
                    Array.Clear(losStamps, 0, TableSize);
                    losEpoch = 1;
                }
            }

            if (mapChanged || snapshot.CoverVersion != lastCovVer)
            {
                lastCovVer = snapshot.CoverVersion;
                if (++covEpoch == int.MaxValue)
                {
                    Array.Clear(covStamps, 0, TableSize);
                    covEpoch = 1;
                }
            }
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
}
