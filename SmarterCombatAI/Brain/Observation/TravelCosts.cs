using System;
using System.Runtime.CompilerServices;

namespace SmarterCombatAI.Brain.Observation
{
    /// <summary>
    /// Shortest travel times for one pawn. The live builder and background workers pass the
    /// same inputs, using either live grids on the game thread or a snapshot on a worker.
    /// </summary>
    internal sealed class TravelCosts
    {
        public const int MaxCost = 900;
        private const int Unknown = int.MinValue;
        private const int AvoidCost = 8;
        private const int BlockedPawnCost = 175;

        private readonly int impassable;
        private int width;
        private int height;
        private int[] entry;
        private int[] touched;
        private ushort[] providers;
        private bool[] blocked;
        private int[] dynamicCells = new int[128];
        private int dynamicCount;

        // Integer tick costs allow a queue per cost. A cell can be queued again when a
        // cheaper route is found. Old entries are skipped when their bucket is visited.
        private readonly int[] heads = new int[MaxCost + 1];
        private int[] queuedCells;
        private int[] next;
        private int queueCount;

        public TravelCosts(int impassable)
        {
            this.impassable = impassable;
        }

        public int[] Costs { get; private set; }
        public int Width => width;
        public int Height => height;
        public int TouchedCount { get; private set; }
        public int TouchedAt(int index) => touched[index];
        public bool HasReached { get; private set; }
        public int ReachedMinX { get; private set; }
        public int ReachedMaxX { get; private set; }
        public int ReachedMinZ { get; private set; }
        public int ReachedMaxZ { get; private set; }

        public void Reset(int sizeX, int sizeZ)
        {
            int cells = sizeX * sizeZ;
            if (Costs == null || Costs.Length != cells)
            {
                Costs = new int[cells];
                entry = new int[cells];
                touched = new int[cells];
                providers = new ushort[cells];
                blocked = new bool[cells];
                queuedCells = new int[cells];
                next = new int[cells];
                Array.Fill(Costs, -1);
                Array.Fill(entry, Unknown);
            }
            else
            {
                for (int i = 0; i < TouchedCount; i++)
                {
                    int cell = touched[i];
                    Costs[cell] = -1;
                    entry[cell] = Unknown;
                }

                for (int i = 0; i < dynamicCount; i++)
                {
                    int cell = dynamicCells[i];
                    providers[cell] = 0;
                    blocked[cell] = false;
                }
            }

            width = sizeX;
            height = sizeZ;
            HasReached = false;
            TouchedCount = 0;
            dynamicCount = 0;
            queueCount = 0;
            Array.Fill(heads, -1);
        }

        public void AddProviderCost(int cell, ushort cost)
        {
            RememberDynamicCell(cell);
            providers[cell] = (ushort)Math.Min(ushort.MaxValue, providers[cell] + cost);
        }

        public void BlockCell(int cell)
        {
            RememberDynamicCell(cell);
            blocked[cell] = true;
        }

        private void GrowQueue()
        {
            Array.Resize(ref queuedCells, queueCount * 2);
            Array.Resize(ref next, queueCount * 2);
        }

        private void RememberDynamicCell(int cell)
        {
            if (providers[cell] != 0 || blocked[cell])
                return;

            if (dynamicCount == dynamicCells.Length)
                Array.Resize(ref dynamicCells, dynamicCount * 2);
            dynamicCells[dynamicCount++] = cell;
        }

        public void Flood(int start, int cardinal, int diagonal, ReadOnlySpan<int> terrain,
            ReadOnlySpan<byte> avoid, ReadOnlySpan<byte> corners)
        {
            bool longerDiagonal = diagonal >= cardinal;
            int minX = start % width;
            int maxX = minX;
            int minZ = start / width;
            int maxZ = minZ;
            touched[TouchedCount++] = start;
            Enqueue(start, 0);

            for (int cost = 0; cost <= MaxCost; cost++)
            {
                int node = heads[cost];
                while (node >= 0)
                {
                    int cell = queuedCells[node];
                    node = next[node];
                    if (Costs[cell] != cost)
                        continue;

                    int z = cell / width;
                    int x = cell - z * width;
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minZ = Math.Min(minZ, z);
                    maxZ = Math.Max(maxZ, z);

                    // The two adjacent cardinal cells must allow the diagonal between them.
                    int step = cost + cardinal;
                    bool north = z + 1 < height && Visit(cell + width, step, terrain, avoid, corners);
                    bool south = z > 0 && Visit(cell - width, step, terrain, avoid, corners);
                    bool east = x + 1 < width && Visit(cell + 1, step, terrain, avoid, corners);
                    bool west = x > 0 && Visit(cell - 1, step, terrain, avoid, corners);

                    int across = cost + diagonal;
                    if (across > MaxCost)
                        continue;
                    if (north && east) VisitDiagonal(cell + width + 1, across, longerDiagonal, terrain, avoid, corners);
                    if (south && east) VisitDiagonal(cell - width + 1, across, longerDiagonal, terrain, avoid, corners);
                    if (south && west) VisitDiagonal(cell - width - 1, across, longerDiagonal, terrain, avoid, corners);
                    if (north && west) VisitDiagonal(cell + width - 1, across, longerDiagonal, terrain, avoid, corners);
                }
            }

            ReachedMinX = minX;
            ReachedMinZ = minZ;
            ReachedMaxX = maxX;
            ReachedMaxZ = maxZ;
            HasReached = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void VisitDiagonal(int cell, int step, bool longer, ReadOnlySpan<int> terrain, ReadOnlySpan<byte> avoid, ReadOnlySpan<byte> corners)
        {
            // Buckets are visited in increasing cost order. If a neighboring cell was already
            // checked, another path taking the longer step cannot improve its cost.
            if (longer && entry[cell] != Unknown)
                return;
            Visit(cell, step, terrain, avoid, corners);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Visit(int cell, int step, ReadOnlySpan<int> terrain, ReadOnlySpan<byte> avoid, ReadOnlySpan<byte> corners)
        {
            int cost = entry[cell];
            if (cost == Unknown)
            {
                if (Costs[cell] < 0)
                    touched[TouchedCount++] = cell;

                cost = terrain[cell];
                if (cost < impassable)
                {
                    if (!avoid.IsEmpty)
                        cost += avoid[cell] * AvoidCost;
                    cost = Math.Max(cost, providers[cell]);
                    if (blocked[cell])
                        cost += BlockedPawnCost;
                }
                entry[cell] = cost;
            }

            if (cost >= impassable)
                return false;

            int total = step + cost;
            // An unreached cost of -1 sorts after all valid tick counts as an unsigned value.
            if (total <= MaxCost && (uint)total < (uint)Costs[cell])
                Enqueue(cell, total);
            return corners[cell] == 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Enqueue(int cell, int cost)
        {
            if (queueCount == queuedCells.Length)
                GrowQueue();

            Costs[cell] = cost;
            queuedCells[queueCount] = cell;
            next[queueCount] = heads[cost];
            heads[cost] = queueCount++;
        }
    }
}
