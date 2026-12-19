using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Captures the pawn-specific part of a path search on the game thread. Doors,
    /// modded cost providers and pawn collisions depend on the pawn making the move.
    /// </summary>
    internal sealed class TravelInputs
    {
        private readonly List<(int Cell, ushort Cost)> providers = new(64);
        private readonly List<int> blocked = new(128);
        public readonly List<int> OpenableDoors = new(32);
        private int cardinal;
        private int diagonal;
        private int start;
        private bool fenceBlocked;
        private byte[] customAvoid;
        private byte[] avoidCosts;

        public unsafe void BuildLive(Pawn pawn, TravelCosts travel)
        {
            Map map = pawn.MapHeld;
            PathGrid path = Capture(pawn, out AvoidGrid avoid);
            var grid = path.Grid_Unsafe;
            var terrain = new ReadOnlySpan<int>(NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(grid), grid.Length);
            ReadOnlySpan<byte> avoidance = default;
            if (avoid != null)
            {
                var cells = avoid.Grid;
                avoidance = new ReadOnlySpan<byte>(NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(cells), cells.Length);
            }

            Compute(travel, map.Size.x, map.Size.z, terrain, avoidance, MapGeometryMirror.For(map).EdificeBlocksCorner);
        }

        public void CaptureForWorker(Pawn pawn, MapTickSnapshot snapshot)
        {
            PathGrid path = Capture(pawn, out AvoidGrid avoid);
            Map map = pawn.MapHeld;
            fenceBlocked = path == map.pathing.FenceBlocked.pathGrid;
            avoidCosts = null;
            if (avoid == null)
                return;

            if (avoid == map.avoidGrid && snapshot.HasMapAvoidGrid)
            {
                avoidCosts = snapshot.AvoidGrid;
                return;
            }

            var cells = avoid.Grid;
            if (customAvoid == null || customAvoid.Length != cells.Length)
                customAvoid = new byte[cells.Length];
            MapTickSnapshot.CopyGrid(cells, customAvoid);
            avoidCosts = customAvoid;
        }

        public void BuildFromSnapshot(MapTickSnapshot snapshot, TravelCosts travel)
        {
            int[] terrain = fenceBlocked ? snapshot.FencePathGrid : snapshot.NormalPathGrid;
            Compute(travel, snapshot.SizeX, snapshot.SizeZ, terrain, avoidCosts, snapshot.Geometry.EdificeBlocksCorner);
        }

        private void Compute(TravelCosts travel, int width, int height, ReadOnlySpan<int> terrain,
            ReadOnlySpan<byte> avoidance, ReadOnlySpan<byte> corners)
        {
            travel.Reset(width, height);
            foreach (var provider in providers)
                travel.AddProviderCost(provider.Cell, provider.Cost);
            foreach (int cell in blocked)
                travel.BlockCell(cell);
            travel.Flood(start, cardinal, diagonal, terrain, avoidance, corners);
        }

        private PathGrid Capture(Pawn pawn, out AvoidGrid avoid)
        {
            Map map = pawn.MapHeld;
            IntVec3 origin = pawn.Position;
            int width = map.Size.x;
            start = origin.z * width + origin.x;
            cardinal = Mathf.RoundToInt(pawn.TicksPerMoveCardinal);
            diagonal = Mathf.RoundToInt(pawn.TicksPerMoveDiagonal);
            TraverseParms reach = TraverseParms.For(pawn, Danger.Deadly, TraverseMode.ByPawn);
            avoid = null;
            if (!pawn.Downed)
                PawnUtility.TryGetAvoidGrid(pawn, out avoid);

            // Ignore providers too far away to affect a move within the policy's time limit.
            int radius = TravelCosts.MaxCost / Math.Max(1, Math.Min(cardinal, diagonal)) + 2;
            CellRect bounds = CellRect.CenteredOn(origin, radius).ClipInsideMap(map);
            int peekRadius = (int)CandidateGenerators.Radius + 2;
            OpenableDoors.Clear();
            providers.Clear();
            blocked.Clear();

            foreach (Thing thing in map.listerThings.ThingsInGroup(ThingRequestGroup.Door))
            {
                if (thing is not Building_Door door)
                    continue;

                CellRect rect = door.OccupiedRect();
                if (Math.Abs(door.Position.x - origin.x) <= peekRadius
                    && Math.Abs(door.Position.z - origin.z) <= peekRadius && door.PawnCanOpen(pawn))
                {
                    foreach (IntVec3 cell in rect.ClipInsideMap(map))
                        OpenableDoors.Add(cell.z * width + cell.x);
                }

                if (rect.Overlaps(bounds))
                    AddProvider(rect, PathUtility.GetDoorCost(door, reach, pawn, PathFinderCostTuning.DefaultTuning), map);
            }

            foreach (Thing thing in map.listerThings.ThingsInGroup(ThingRequestGroup.CostProvider))
            {
                if (thing is not IPathFindCostProvider provider)
                    continue;

                CellRect rect = provider.GetOccupiedRect();
                if (rect.Overlaps(bounds))
                    AddProvider(rect, provider.PathFindCostFor(pawn), map);
            }

            if (PawnUtility.ShouldCollideWithPawns(pawn))
                CollectBlockers(pawn, map, bounds);
            return map.pathing.For(reach).pathGrid;
        }

        private void AddProvider(CellRect rect, ushort cost, Map map)
        {
            if (cost == 0)
                return;

            int width = map.Size.x;
            foreach (IntVec3 cell in rect.ClipInsideMap(map))
                providers.Add((cell.z * width + cell.x, cost));
        }

        private void CollectBlockers(Pawn pawn, Map map, CellRect bounds)
        {
            // PathGridDoorsBlockedJob.CanBlockEver measures distance to both endpoints.
            // The travel flood has no destination, so both endpoints are the pawn's cell.
            bool checkAll = pawn.pather.BestPathHadPawnsInTheWayRecently();
            var job = pawn.CurJob;
            bool collide = job != null && (job.collideWithPawns || job.def.collideWithPawns ||
                pawn.jobs?.curDriver?.collideWithPawns == true);
            var pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn other = pawns[i];
                if (other == pawn || !other.Spawned || other.Destroyed || other.Discarded)
                    continue;

                IntVec3 pos = other.Position;
                if (!bounds.Contains(pos) || (!checkAll && (pos - pawn.Position).LengthManhattan > 32))
                    continue;

                if (PawnUtility.ShouldCollideWithPawns(other) &&
                    PawnUtility.PawnBlockedBy(pawn, other, collideOnlyWithStandingPawns: false, collide, forPathFinder: true))
                    blocked.Add(pos.z * map.Size.x + pos.x);
            }
        }
    }
}
