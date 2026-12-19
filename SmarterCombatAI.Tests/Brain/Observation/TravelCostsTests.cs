using System;
using System.Collections.Generic;
using System.Linq;
using SmarterCombatAI.Brain.Observation;
using Xunit;

namespace SmarterCombatAI.Tests.Brain.Observation
{
    public sealed class TravelCostsTests
    {
        private const int Impassable = 10000;

        [Fact]
        public void OverlappingCostsCannotReopenAnImpassableDoor()
        {
            var travel = new TravelCosts(Impassable);
            travel.Reset(3, 1);
            travel.AddProviderCost(1, ushort.MaxValue);
            travel.AddProviderCost(1, 30);
            travel.Flood(0, 10, 14, new int[3], default, new byte[3]);
            Assert.Equal(new[] { 0, -1, -1 }, travel.Costs);
        }

        [Fact]
        public void DiagonalStepsNeedTwoOpenCorners()
        {
            var travel = new TravelCosts(Impassable);
            var terrain = new int[4];
            var corners = new byte[4];
            void Flood(int expected)
            {
                travel.Reset(2, 2);
                travel.Flood(0, 10, 14, terrain, default, corners);
                Assert.Equal(expected, travel.Costs[3]);
            }

            Flood(14);
            corners[1] = 1;
            Flood(20);
            corners[1] = 0;
            terrain[2] = Impassable;
            Flood(20);
            terrain[1] = Impassable;
            Flood(-1);
        }

        [Fact]
        public void CostLimitIsInclusiveAndPreviousPawnCostsAreCleared()
        {
            var travel = new TravelCosts(Impassable);
            travel.Reset(4, 1);
            travel.BlockCell(1);
            travel.AddProviderCost(1, 200);
            travel.Flood(0, 10, 14, new int[4], new byte[] { 0, 1, 0, 0 }, new byte[4]);
            Assert.Equal(385, travel.Costs[1]);

            travel.Reset(4, 1);
            travel.Flood(0, 10, 14, new[] { 0, 0, 880, 0 }, default, new byte[4]);
            Assert.Equal(new[] { 0, 10, 900, -1 }, travel.Costs);
            Assert.Equal(2, travel.ReachedMaxX);
        }

        [Fact]
        public void RepeatedFloodsMatchShortestPathsOnRectangularMaps()
        {
            var random = new Random(9501);
            var travel = new TravelCosts(Impassable);
            for (int run = 0; run < 48; run++)
            {
                int width = run < 24 ? 17 : 13;
                int height = run < 24 ? 13 : 17;
                int count = width * height;
                int origin = random.Next(count);
                int[] terrain = new int[count];
                byte[] corners = new byte[count];
                byte[] avoid = new byte[count];
                for (int i = 0; i < count; i++)
                {
                    terrain[i] = random.Next(6) == 0 ? Impassable : random.Next(100);
                    corners[i] = (byte)(random.Next(8) == 0 ? 1 : 0);
                    avoid[i] = (byte)random.Next(12);
                }

                travel.Reset(width, height);
                int diagonal = run % 2 == 0 ? 16 : 9;
                travel.Flood(origin, 11, diagonal, terrain, avoid, corners);
                var expected = ShortestPaths(width, height, origin, diagonal, terrain, avoid, corners);
                Assert.Equal(expected, travel.Costs);
                var reached = Enumerable.Range(0, count).Where(i => expected[i] >= 0).ToArray();
                Assert.Equal(reached.Min(i => i % width), travel.ReachedMinX);
                Assert.Equal(reached.Max(i => i % width), travel.ReachedMaxX);
                Assert.Equal(reached.Min(i => i / width), travel.ReachedMinZ);
                Assert.Equal(reached.Max(i => i / width), travel.ReachedMaxZ);
            }
        }

        private static int[] ShortestPaths(int width, int height, int origin, int diagonalCost, int[] terrain, byte[] avoid, byte[] corners)
        {
            int Entry(int cell) => terrain[cell] + 8 * avoid[cell];
            bool Open(int cell) => Entry(cell) < Impassable && corners[cell] == 0;

            int[] best = Enumerable.Repeat(-1, terrain.Length).ToArray();
            best[origin] = 0;
            var queue = new PriorityQueue<int, int>();
            queue.Enqueue(origin, 0);
            while (queue.TryDequeue(out int cell, out int cost))
            {
                int x = cell % width;
                int z = cell / width;
                for (int nz = Math.Max(0, z - 1); nz <= Math.Min(height - 1, z + 1); nz++)
                {
                    for (int nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                    {
                        int next = nz * width + nx;
                        bool diagonal = nx != x && nz != z;
                        if (diagonal && (!Open(nz * width + x) || !Open(z * width + nx)))
                            continue;

                        int total = cost + (diagonal ? diagonalCost : 11) + Entry(next);
                        if (total <= 900 && (best[next] == -1 || best[next] > total))
                        {
                            best[next] = total;
                            queue.Enqueue(next, total);
                        }
                    }
                }
            }

            return best;
        }
    }
}
