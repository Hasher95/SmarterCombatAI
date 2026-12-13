using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Demos;
using SmarterCombatAI.Replay;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Control
{
    /// <summary>
    /// Lets undrafted, brain-controlled player colonists continue normal peacetime work (crafting,
    /// cooking, hauling, eating, sleeping) inside a sealed safe shelter whenever the combat brain
    /// emergently holds Idle (or settles inside an enclosed non-embrasure room with no LOS to any
    /// hostile), while keeping exterior doors facing hostiles forbidden so colonists never step out
    /// into the threat.
    ///
    /// Zero hardcoded threat types: this works identically for manhunters, distant raids, or any
    /// other threat when the model chooses to hunker down behind closed doors. The moment the brain
    /// issues an active combat order or the shelter is breached, peacetime work is interrupted and
    /// combat control resumes immediately.
    ///
    /// Thread-safety: <see cref="IsDoorForbidden"/> may be called from Unity job worker threads
    /// (RimWorld 1.7 PathGridDoorsBlockedJob), so it reads only an atomically swapped immutable
    /// snapshot and never mutates dictionaries or touches Map state.
    /// </summary>
    internal static class ShelteredWork
    {
        private const int CacheLifetimeTicks = 30;

        private sealed class MapShelterSnapshot
        {
            public readonly int Tick;
            public readonly int GeometryVersion;
            public readonly HashSet<Region> HostileRegions;
            public readonly HashSet<int> ExteriorDoorIds;
            public readonly List<IntVec3> HostilePositions;
            public readonly bool HasHostiles;

            public MapShelterSnapshot(int tick, int geometryVersion, HashSet<Region> hostileRegions,
                HashSet<int> exteriorDoorIds, List<IntVec3> hostilePositions)
            {
                Tick = tick;
                GeometryVersion = geometryVersion;
                HostileRegions = hostileRegions;
                ExteriorDoorIds = exteriorDoorIds;
                HostilePositions = hostilePositions;
                HasHostiles = hostilePositions.Count > 0;
            }
        }

        private static readonly Dictionary<int, MapShelterSnapshot> MapSnapshots = new Dictionary<int, MapShelterSnapshot>(4);
        private static readonly Dictionary<int, int> MapVersions = new Dictionary<int, int>(4);
        private static readonly Dictionary<int, HashSet<int>> EmptyActive = new Dictionary<int, HashSet<int>>(0);

        // Atomically swapped immutable map: pawn.thingIDNumber -> immutable ExteriorDoorIds set.
        // Safe for lock-free reads from PathGridDoorsBlockedJob worker threads.
        private static volatile Dictionary<int, HashSet<int>> activeDoorBlocks = EmptyActive;
        private static volatile int activeCount;

        // Thread-local depth counter used on the main thread during player right-click float menus so
        // manual player orders can still target outdoor things without seeing "no path".
        [ThreadStatic]
        private static int uiBypassDepth;

        internal static void PushUiBypass() => uiBypassDepth++;

        internal static void PopUiBypass()
        {
            if (uiBypassDepth > 0)
            {
                uiBypassDepth--;
            }
        }

        internal static void ResetStaticCache()
        {
            MapSnapshots.Clear();
            MapVersions.Clear();
            activeDoorBlocks = EmptyActive;
            activeCount = 0;
        }

        internal static void InvalidateMap(Map map)
        {
            if (map == null)
            {
                return;
            }

            int id = map.uniqueID;
            MapVersions.TryGetValue(id, out int v);
            MapVersions[id] = v + 1;
        }

        internal static bool IsActive(Pawn pawn)
        {
            if (activeCount == 0 || pawn == null)
            {
                return false;
            }

            return activeDoorBlocks.ContainsKey(pawn.thingIDNumber);
        }

        /// <summary>
        /// Lock-free, thread-safe check called from ForbidUtility.IsForbiddenToPass (main thread and
        /// RimWorld 1.7 PathGridDoorsBlockedJob worker threads). Returns true only for closed exterior
        /// doors bordering hostile-reachable regions while this pawn is actively yielding to sheltered
        /// peacetime work.
        /// </summary>
        internal static bool IsDoorForbidden(Pawn pawn, Building_Door door)
        {
            if (activeCount == 0 || uiBypassDepth > 0 || pawn == null || door == null)
            {
                return false;
            }

            Dictionary<int, HashSet<int>> table = activeDoorBlocks;
            if (!table.TryGetValue(pawn.thingIDNumber, out HashSet<int> exteriorDoors))
            {
                return false;
            }

            return exteriorDoors.Contains(door.thingIDNumber);
        }

        /// <summary>
        /// Main-thread check used by JobGiver_BrainIntent: returns true when this undrafted colonist
        /// should yield to RimWorld's peacetime think-tree inside its sealed shelter.
        /// </summary>
        internal static bool ShouldYield(Pawn pawn)
        {
            if (LiveCombatReplay.Enabled || DemoMatch.Active != null || pawn == null)
            {
                return false;
            }

            BrainPawnState state = BrainControl.StateOf(pawn);
            if (state == null)
            {
                return false;
            }

            int tick = Find.TickManager?.TicksGame ?? 0;
            bool eligible = Evaluate(state, tick, out MapShelterSnapshot snap);
            SyncActiveState(state, eligible, snap);
            return eligible;
        }

        /// <summary>
        /// Main-thread per-tick refresh from BrainDirector.AfterTick: interrupts peacetime work
        /// immediately if the shelter is breached or invalidated, and kicks off peacetime work cleanly
        /// when a hunkered colonist settles inside a sealed shelter.
        /// </summary>
        internal static void RefreshPawn(BrainPawnState state, int tick)
        {
            if (state == null)
            {
                return;
            }

            Pawn pawn = state.Pawn;
            if (LiveCombatReplay.Enabled || DemoMatch.Active != null || pawn == null || !pawn.Spawned || pawn.Dead)
            {
                if (state.ShelteredWorkActive)
                {
                    Exit(state, interruptJob: false);
                }

                return;
            }

            // Only evaluate undrafted humanlike player colonists; zero work for raiders, mechs, drafted pawns.
            if (pawn.Drafted || pawn.Faction?.IsPlayer != true || !pawn.RaceProps.Humanlike)
            {
                if (state.ShelteredWorkActive)
                {
                    Exit(state, interruptJob: false);
                }

                return;
            }

            bool wasActive = state.ShelteredWorkActive;
            bool eligible = Evaluate(state, tick, out MapShelterSnapshot snap);
            SyncActiveState(state, eligible, snap);

            if (wasActive && !eligible)
            {
                // Shelter breached, door opened/bashed, or enemy gained LOS: snap back to combat immediately.
                if (pawn.jobs != null && !Actuator.RunsIntentJob(pawn) && !Actuator.PlayerOrderActive(pawn, state.GearJobId))
                {
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
                }

                BrainDirector.NotifyEvent(pawn, DecisionEvent.Hazard);
            }
            else if (!wasActive && eligible)
            {
                // Just settled inside a safe shelter while holding Wait_Combat: yield immediately.
                if (pawn.jobs != null && Actuator.RunsIntentJob(pawn) && pawn.CurJobDef == JobDefOf.Wait_Combat)
                {
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
                }
            }
        }

        /// <summary>Exits sheltered peacetime work immediately (on active combat order or pawn release).</summary>
        internal static void Exit(BrainPawnState state, bool interruptJob)
        {
            if (state == null || !state.ShelteredWorkActive)
            {
                return;
            }

            state.ShelteredWorkActive = false;
            RemoveActive(state.Pawn.thingIDNumber);

            Pawn pawn = state.Pawn;
            if (interruptJob && pawn != null && pawn.Spawned && !pawn.Dead && pawn.jobs != null
                && !Actuator.RunsIntentJob(pawn) && !Actuator.PlayerOrderActive(pawn, state.GearJobId))
            {
                pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
            }
        }

        private static bool Evaluate(BrainPawnState state, int tick, out MapShelterSnapshot snapshot)
        {
            snapshot = null;
            Pawn pawn = state.Pawn;
            if (pawn == null || !pawn.Spawned || pawn.Dead || pawn.Downed || pawn.Drafted
                || pawn.Faction?.IsPlayer != true || !pawn.RaceProps.Humanlike)
            {
                return false;
            }

            if (!state.Controlled || !ControlTable.ForPawn(pawn).Controlled || Actuator.PlayerOrderActive(pawn))
            {
                return false;
            }

            if (state.IntentFailed || state.GearJobId >= 0 || state.CarryTakee != null || state.InFlight)
            {
                return false;
            }

            if (pawn.mindState?.meleeThreat != null || pawn.stances?.curStance is Stance_Busy)
            {
                return false;
            }

            if (pawn.mindState != null && ShelteredWorkRules.RecentlyHarmed(tick - pawn.mindState.lastHarmTick))
            {
                return false;
            }

            Map map = pawn.Map;
            if (map == null)
            {
                return false;
            }

            bool isIdle = state.Intent.Kind == IntentKind.Idle;
            bool isMove = state.Intent.Kind == IntentKind.Move;
            bool adjacentToEmbrasure = isMove && AdjacentToEmbrasure(pawn.Position, map);
            bool atTarget = isMove && pawn.Position == state.Intent.Target.Cell;
            int sinceChanged = state.Intent.ChangedTick >= 0 ? tick - state.Intent.ChangedTick : 0;
            if (!ShelteredWorkRules.IntentAllowsYield(isIdle, isMove, atTarget, state.ShelteredWorkActive,
                sinceChanged, adjacentToEmbrasure))
            {
                return false;
            }

            snapshot = GetOrBuildSnapshot(map, pawn.Faction, tick);
            if (snapshot == null || !snapshot.HasHostiles)
            {
                return false;
            }

            Region reg = pawn.Position.GetRegion(map, RegionType.Set_Passable);
            if (reg == null || !reg.valid || snapshot.HostileRegions.Contains(reg))
            {
                return false;
            }

            if (reg.IsDoorway && (reg.door == null || snapshot.ExteriorDoorIds.Contains(reg.door.thingIDNumber)))
            {
                return false;
            }

            // Never yield if any active hostile currently has direct line-of-sight (e.g. embrasure window).
            List<IntVec3> hostiles = snapshot.HostilePositions;
            for (int i = 0; i < hostiles.Count; i++)
            {
                IntVec3 hp = hostiles[i];
                if ((hp - pawn.Position).LengthHorizontalSquared <= 64f * 64f
                    && GenSight.LineOfSight(hp, pawn.Position, map, skipFirstCell: true))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool AdjacentToEmbrasure(IntVec3 pos, Map map)
        {
            EdificeGrid edifices = map.edificeGrid;
            for (int i = 0; i < 4; i++)
            {
                IntVec3 adj = pos + GenAdj.CardinalDirections[i];
                if (!adj.InBounds(map))
                {
                    continue;
                }

                Building b = edifices[adj];
                if (b != null && b.def.Fillage == FillCategory.Partial && b.def.passability == Traversability.Impassable)
                {
                    return true;
                }
            }

            return false;
        }

        private static MapShelterSnapshot GetOrBuildSnapshot(Map map, Faction playerFaction, int tick)
        {
            int mapId = map.uniqueID;
            MapVersions.TryGetValue(mapId, out int version);
            if (MapSnapshots.TryGetValue(mapId, out MapShelterSnapshot cached)
                && cached.GeometryVersion == version
                && tick - cached.Tick < CacheLifetimeTicks)
            {
                return cached;
            }

            var hostileRegions = new HashSet<Region>();
            var exteriorDoorIds = new HashSet<int>();
            var hostilePositions = new List<IntVec3>(16);
            int engagementMemory = BrainControl.Settings?.EngagementMemoryTicks ?? InCombatRule.DefaultEngagementMemoryTicks;

            TraverseParms noPassClosed = TraverseParms.For(TraverseMode.NoPassClosedDoors, Danger.Deadly);
            var entrySeeds = new List<Region>(16);

            foreach (IAttackTarget target in map.attackTargetsCache.TargetsHostileToFaction(playerFaction))
            {
                Thing thing = target.Thing;
                if (thing == null || !thing.Spawned || !GenHostility.IsActiveThreatTo(target, playerFaction))
                {
                    continue;
                }

                if (thing is Pawn other && (other.Downed || CombatSense.IsPeacefulColonyNonCombatant(other, tick, engagementMemory)))
                {
                    continue;
                }

                hostilePositions.Add(thing.Position);
                Region reg = thing.Position.GetRegion(map, RegionType.Set_Passable);
                if (reg != null && reg.valid)
                {
                    entrySeeds.Add(reg);
                }

                // If a hostile is actively attacking/bashing a door, treat both sides of that door as
                // unsafe so colonists immediately snap to combat rather than working behind a door under attack.
                if (thing is Pawn attacker && attacker.CurJob != null
                    && attacker.CurJob.targetA.Thing is Building_Door bashedDoor && bashedDoor.Spawned)
                {
                    Region doorReg = bashedDoor.Position.GetRegion(map, RegionType.Set_All);
                    if (doorReg != null && doorReg.valid)
                    {
                        hostileRegions.Add(doorReg);
                        foreach (Region nb in doorReg.Neighbors)
                        {
                            if (nb != null && nb.valid)
                            {
                                entrySeeds.Add(nb);
                            }
                        }
                    }
                }
            }

            for (int i = 0; i < entrySeeds.Count; i++)
            {
                Region seed = entrySeeds[i];
                if (hostileRegions.Contains(seed))
                {
                    continue;
                }

                RegionTraverser.BreadthFirstTraverse(
                    seed,
                    (Region from, Region to) => to.Allows(noPassClosed, isDestination: false),
                    (Region r) =>
                    {
                        hostileRegions.Add(r);
                        return false;
                    },
                    9999,
                    RegionType.Set_Passable);
            }

            // Every closed door touching any hostile-reachable region is an exterior boundary door.
            foreach (Region hr in hostileRegions)
            {
                foreach (Region nb in hr.Neighbors)
                {
                    if (nb != null && nb.valid && nb.IsDoorway && nb.door != null && !nb.door.FreePassage)
                    {
                        exteriorDoorIds.Add(nb.door.thingIDNumber);
                    }
                }
            }

            var built = new MapShelterSnapshot(tick, version, hostileRegions, exteriorDoorIds, hostilePositions);
            MapSnapshots[mapId] = built;
            return built;
        }

        private static void SyncActiveState(BrainPawnState state, bool eligible, MapShelterSnapshot snap)
        {
            int pawnId = state.Pawn.thingIDNumber;
            if (eligible && snap != null)
            {
                bool needsSwap = !state.ShelteredWorkActive
                    || !activeDoorBlocks.TryGetValue(pawnId, out HashSet<int> existing)
                    || !ReferenceEquals(existing, snap.ExteriorDoorIds);
                state.ShelteredWorkActive = true;
                if (needsSwap)
                {
                    var next = new Dictionary<int, HashSet<int>>(activeDoorBlocks);
                    next[pawnId] = snap.ExteriorDoorIds;
                    activeDoorBlocks = next;
                    activeCount = next.Count;
                }
            }
            else if (state.ShelteredWorkActive)
            {
                state.ShelteredWorkActive = false;
                RemoveActive(pawnId);
            }
        }

        private static void RemoveActive(int pawnId)
        {
            if (!activeDoorBlocks.ContainsKey(pawnId))
            {
                return;
            }

            if (activeDoorBlocks.Count <= 1)
            {
                activeDoorBlocks = EmptyActive;
                activeCount = 0;
                return;
            }

            var next = new Dictionary<int, HashSet<int>>(activeDoorBlocks);
            next.Remove(pawnId);
            activeDoorBlocks = next;
            activeCount = next.Count;
        }
    }
}
