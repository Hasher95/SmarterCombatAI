using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Control;
using SmarterCombatAI.Replay;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>Shares ordinary ByPawn reachability checks across a raid. RimWorld computes each new route.</summary>
    internal sealed class CombatReachability
    {
        private const int MaxRoutes = 4096;

        private readonly record struct Route(int FromDistrict, int ToDistrict, IntVec3 Cell, int ThingId,
            PathEndMode EndMode, Faction Faction, RaceProperties Race);

        private readonly Dictionary<Route, bool> routes = new(256);

        internal void Clear() => routes.Clear();

        internal static bool CanReach(Pawn pawn, LocalTargetInfo target, PathEndMode mode)
        {
            if (!pawn.Spawned)
                return false;

            Map map = pawn.Map;
            MapGeometryMirror mirror = MapGeometryMirror.TryGet(map);
            if (mirror == null || LiveCombatReplay.Enabled || !target.IsValid
                || (target.HasThing && target.Thing.MapHeld != map) || !target.Cell.InBounds(map))
            {
                return pawn.CanReach(target, mode, Danger.Deadly);
            }

            IntVec3 start = pawn.Position;
            if (ReachabilityImmediate.CanReachImmediate(start, target, map, mode, pawn))
                return true;

            District from = RegionAndRoomQuery.DistirctAtFast(start, map);
            District to = RegionAndRoomQuery.DistirctAtFast(target.Cell, map);
            if (from == null || (to == null && target.Thing is Pawn))
                return pawn.CanReach(target, mode, Danger.Deadly);

            if (from == to && mode is PathEndMode.OnCell or PathEndMode.Touch or PathEndMode.ClosestTouch)
                return true;

            if (!CanShareRoute(pawn))
                return pawn.CanReach(target, mode, Danger.Deadly);

            // Moving pawns share a destination district. Objects can have their own interaction cells.
            Route route = target.Thing is Pawn
                ? new Route(from.ID, to.ID, default, 0, mode, pawn.Faction, pawn.RaceProps)
                : new Route(from.ID, -1, target.Cell, target.Thing?.thingIDNumber ?? 0, mode, pawn.Faction, pawn.RaceProps);
            return mirror.Reachability.Lookup(route, pawn, target);
        }

        private bool Lookup(Route route, Pawn pawn, LocalTargetInfo target)
        {
            if (routes.TryGetValue(route, out bool reachable))
                return reachable;

            if (routes.Count >= MaxRoutes)
                routes.Clear();
            reachable = pawn.CanReach(target, route.EndMode, Danger.Deadly);
            routes.Add(route, reachable);
            return reachable;
        }

        // Door permissions for these pawns depend on individual state that can change without a map edit.
        private static bool CanShareRoute(Pawn pawn) =>
            pawn.HostFaction == null && !pawn.InMentalState && !pawn.FenceBlocked
            && pawn.CanOpenDoors && !pawn.CanOpenAnyDoor && !ShelteredWork.IsActive(pawn)
            && pawn.guest?.Released != true && pawn.roping?.IsRopedByPawn != true;
    }
}
