using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Demos;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Control
{
    /// <summary>
    /// Lets a controlled colonist keep working in a secure room. Pathfinding workers only read
    /// the published door IDs, never the map's regions or a mutable collection.
    /// </summary>
    internal static class ShelteredWork
    {
        private const int CacheLifetimeTicks = 30;

        internal sealed class MapShelterSnapshot
        {
            public readonly int Tick;
            public readonly HashSet<Region> HostileRegions;
            public readonly HashSet<int> ExteriorDoorIds;
            public readonly List<IntVec3> HostilePositions;
            public readonly bool HasHostiles;

            public MapShelterSnapshot(int tick, HashSet<Region> hostileRegions,
                HashSet<int> exteriorDoorIds, List<IntVec3> hostilePositions)
            {
                Tick = tick;
                HostileRegions = hostileRegions;
                ExteriorDoorIds = exteriorDoorIds;
                HostilePositions = hostilePositions;
                HasHostiles = hostilePositions.Count > 0;
            }
        }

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
            activeDoorBlocks = EmptyActive;
            activeCount = 0;
        }

        internal static void InvalidateMap(Map map)
        {
            CombatMap combat = map?.GetComponent<CombatMap>();
            if (combat != null)
            {
                combat.Shelter = null;
            }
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
            if (DemoMatch.Active != null || pawn == null)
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

        /// <summary>Recheck the shelter before scheduling this tick's decisions.</summary>
        internal static void RefreshPawn(BrainPawnState state, int tick)
        {
            if (state == null)
            {
                return;
            }

            Pawn pawn = state.Pawn;
            if (DemoMatch.Active != null || pawn == null || !pawn.Spawned || pawn.Dead)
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
                state.ShelterIdleStartTick = -1;
                // Shelter breached, door opened/bashed, or enemy gained LOS: snap back to combat immediately.
                if (pawn.jobs != null && !Actuator.RunsIntentJob(pawn) && !Actuator.PlayerOrderActive(pawn, state.GearJobId))
                {
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
                }

                BrainDirector.NotifyEvent(pawn, DecisionEvent.Hazard);
            }
            else if (eligible)
            {
                if (!wasActive && Actuator.RunsIntentJob(pawn))
                {
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
                }

                JobDef curDef = pawn.CurJobDef;
                bool isIdleStand = pawn.CurJob == null
                    || curDef == JobDefOf.Wait
                    || curDef == JobDefOf.Wait_Combat
                    || curDef == JobDefOf.Wait_MaintainPosture;
                if (isIdleStand)
                {
                    if (state.ShelterIdleStartTick < 0)
                    {
                        state.ShelterIdleStartTick = tick;
                    }
                    else if (ShelteredWorkRules.IdleStandExceeded(state.ShelterIdleStartTick, tick))
                    {
                        state.ShelterCooldownUntilTick = tick + ShelteredWorkRules.BackoffCooldownTicks;
                        Exit(state, interruptJob: true);
                        BrainDirector.NotifyEvent(pawn, DecisionEvent.Hazard);
                    }
                }
                else
                {
                    state.ShelterIdleStartTick = -1;
                }
            }
            else
            {
                state.ShelterIdleStartTick = -1;
            }
        }

        /// <summary>Exits sheltered peacetime work on a path failure so a blocked outdoor job never traps the pawn standing.</summary>
        internal static void NotifyPathFailed(BrainPawnState state, int tick)
        {
            if (state == null || !state.ShelteredWorkActive)
            {
                return;
            }

            state.ShelterCooldownUntilTick = tick + ShelteredWorkRules.BackoffCooldownTicks;
            Exit(state, interruptJob: true);
            BrainDirector.NotifyEvent(state.Pawn, DecisionEvent.Hazard);
        }

        /// <summary>Exits sheltered peacetime work immediately (on active combat order or pawn release).</summary>
        internal static void Exit(BrainPawnState state, bool interruptJob)
        {
            if (state == null || !state.ShelteredWorkActive)
            {
                return;
            }

            state.ShelteredWorkActive = false;
            state.ShelterIdleStartTick = -1;
            RemoveActive(state.Pawn.thingIDNumber);
            state.Pawn?.Map?.reachability?.ClearCache();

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

            if (state.GearJobId >= 0 || state.CarryTakee != null)
            {
                return false;
            }

            if (pawn.mindState?.meleeThreat != null || pawn.stances?.curStance is Stance_Busy)
            {
                return false;
            }

            int sinceHarm = pawn.mindState == null ? int.MaxValue : tick - pawn.mindState.lastHarmTick;
            bool settingOn = BrainControl.Settings?.AllowShelteredWork == true;
            if (!ShelteredWorkRules.AllowShelter(settingOn, state.Intent.Kind, sinceHarm, tick, state.ShelterCooldownUntilTick))
                return false;

            Map map = pawn.Map;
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

        private static MapShelterSnapshot GetOrBuildSnapshot(Map map, Faction playerFaction, int tick)
        {
            CombatMap combat = map.GetComponent<CombatMap>();
            MapShelterSnapshot cached = combat.Shelter;
            if (cached != null && tick >= cached.Tick && tick - cached.Tick < CacheLifetimeTicks)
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
                Thing thing = CombatSense.ActiveThreat(target, playerFaction, tick, engagementMemory);
                if (thing == null)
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

            var built = new MapShelterSnapshot(tick, hostileRegions, exteriorDoorIds, hostilePositions);
            combat.Shelter = built;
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
                if (!state.ShelteredWorkActive)
                {
                    // An old decision must stay stale even if the shelter is breached before it returns.
                    state.PendingDecision = null;
                    state.ClearIntent();
                    state.ShelteredWorkActive = true;
                }

                if (needsSwap)
                {
                    var next = new Dictionary<int, HashSet<int>>(activeDoorBlocks);
                    next[pawnId] = snap.ExteriorDoorIds;
                    activeDoorBlocks = next;
                    activeCount = next.Count;
                    state.Pawn?.Map?.reachability?.ClearCache();
                }
            }
            else if (state.ShelteredWorkActive)
            {
                state.ShelteredWorkActive = false;
                state.ShelterIdleStartTick = -1;
                RemoveActive(pawnId);
                state.Pawn?.Map?.reachability?.ClearCache();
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
