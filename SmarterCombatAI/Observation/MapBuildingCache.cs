using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Per-map pre-filtered building lists (structures relevant to combat, outfit stands, mannable
    /// turrets, and blocking edifice presence), invalidated immediately when edifices register or
    /// deregister, when the artificial-building count changes, or after a short safety interval.
    /// Avoids scanning thousands of colony beds, tables, walls and floors on every decision.
    /// </summary>
    internal static class MapBuildingCache
    {
        private const int MaxAgeTicks = 30;

        private static readonly Dictionary<ThingDef, DefFlags> DefCache = new Dictionary<ThingDef, DefFlags>();
        private static readonly List<Building> structures = new List<Building>(128);
        private static readonly List<Building_OutfitStand> outfitStands = new List<Building_OutfitStand>(8);
        private static readonly List<Building_Turret> mannableTurrets = new List<Building_Turret>(16);
        private static readonly List<Building> explosiveOrBattery = new List<Building>(16);
        private static readonly List<Building> lifespanImpassable = new List<Building>(16);
        private static readonly List<Thing> explosiveItems = new List<Thing>(16);

        private static int version;
        private static Map cachedMap;
        private static int cachedVersion = -1;
        private static int cachedTick = -1;
        private static int cachedBuildingCount = -1;
        private static int cachedHaulableCount = -1;
        private static bool hasBlockingEdifice;

        internal static void Invalidate() => version++;

        internal static void EnsureFresh(Map map)
        {
            if (map == null)
            {
                structures.Clear();
                outfitStands.Clear();
                mannableTurrets.Clear();
                explosiveOrBattery.Clear();
                lifespanImpassable.Clear();
                explosiveItems.Clear();
                hasBlockingEdifice = false;
                cachedMap = null;
                cachedHaulableCount = -1;
                return;
            }

            int tick = Find.TickManager?.TicksGame ?? 0;
            List<Thing> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial);
            List<Thing> haulables = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver);
            int count = buildings.Count;
            int haulCount = haulables.Count;
            if (cachedMap == map && cachedVersion == version && cachedBuildingCount == count
                && cachedHaulableCount == haulCount
                && tick >= cachedTick && tick - cachedTick < MaxAgeTicks)
            {
                return;
            }

            cachedMap = map;
            cachedVersion = version;
            cachedTick = tick;
            cachedBuildingCount = count;
            cachedHaulableCount = haulCount;
            structures.Clear();
            outfitStands.Clear();
            mannableTurrets.Clear();
            explosiveOrBattery.Clear();
            lifespanImpassable.Clear();
            explosiveItems.Clear();
            hasBlockingEdifice = map.listerThings.ThingsInGroup(ThingRequestGroup.Door).Count > 0;

            for (int i = 0; i < count; i++)
            {
                if (!(buildings[i] is Building building) || !building.Spawned || building.Destroyed)
                {
                    continue;
                }

                DefFlags flags = FlagsOf(building.def);
                if (!hasBlockingEdifice && flags.BlockingEdifice)
                {
                    hasBlockingEdifice = true;
                }

                if (flags.StructureCandidate)
                {
                    structures.Add(building);
                }

                if (building is Building_OutfitStand stand)
                {
                    outfitStands.Add(stand);
                }

                if (flags.MannableTurret && building is Building_Turret turret)
                {
                    mannableTurrets.Add(turret);
                }

                if (flags.ExplosiveOrBattery)
                {
                    explosiveOrBattery.Add(building);
                }

                if (flags.LifespanImpassable)
                {
                    lifespanImpassable.Add(building);
                }
            }

            for (int i = 0; i < haulCount; i++)
            {
                Thing item = haulables[i];
                if (item == null || !item.Spawned || item.Destroyed)
                {
                    continue;
                }

                if (FlagsOf(item.def).ExplosiveItem)
                {
                    explosiveItems.Add(item);
                }
            }

            // Natural rock walls can also block paths on maps without artificial walls/doors.
            if (!hasBlockingEdifice)
            {
                Building[] edifices = map.edificeGrid.InnerArray;
                for (int i = 0; i < edifices.Length; i++)
                {
                    Building edifice = edifices[i];
                    if (edifice != null && edifice.Spawned
                        && (edifice is Building_Door || edifice.def.passability == Traversability.Impassable || edifice.def.IsFence))
                    {
                        hasBlockingEdifice = true;
                        break;
                    }
                }
            }
        }

        internal static List<Building> Structures(Map map)
        {
            EnsureFresh(map);
            return structures;
        }

        internal static List<Building_OutfitStand> OutfitStands(Map map)
        {
            EnsureFresh(map);
            return outfitStands;
        }

        internal static List<Building_Turret> MannableTurrets(Map map)
        {
            EnsureFresh(map);
            return mannableTurrets;
        }

        internal static List<Building> ExplosiveOrBatteryBuildings(Map map)
        {
            EnsureFresh(map);
            return explosiveOrBattery;
        }

        internal static List<Building> LifespanImpassableBuildings(Map map)
        {
            EnsureFresh(map);
            return lifespanImpassable;
        }

        internal static List<Thing> ExplosiveItems(Map map)
        {
            EnsureFresh(map);
            return explosiveItems;
        }

        internal static bool HasBlockingEdifice(Map map)
        {
            EnsureFresh(map);
            return hasBlockingEdifice;
        }

        private static DefFlags FlagsOf(ThingDef def)
        {
            if (DefCache.TryGetValue(def, out DefFlags cached))
            {
                return cached;
            }

            bool turret = def.building != null && def.building.IsTurret;
            bool door = def.thingClass != null && typeof(Building_Door).IsAssignableFrom(def.thingClass);
            bool battery = def.thingClass != null && typeof(Building_Battery).IsAssignableFrom(def.thingClass);
            bool blockingEdifice = def.IsEdifice() && (door || def.passability == Traversability.Impassable || def.IsFence);
            bool powerOrExplosive = false;
            bool hasPower = false;
            bool mannable = false;
            bool hasExplosive = false;
            bool hasLifespan = false;
            List<CompProperties> comps = def.comps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    Type compClass = comps[i]?.compClass;
                    if (compClass == null)
                    {
                        continue;
                    }

                    hasPower |= typeof(CompPower).IsAssignableFrom(compClass);
                    bool isExp = typeof(CompExplosive).IsAssignableFrom(compClass);
                    hasExplosive |= isExp;
                    powerOrExplosive |= typeof(CompPowerTrader).IsAssignableFrom(compClass)
                        || typeof(CompPowerBattery).IsAssignableFrom(compClass)
                        || isExp;
                    mannable |= typeof(CompMannable).IsAssignableFrom(compClass);
                    hasLifespan |= typeof(CompLifespan).IsAssignableFrom(compClass);
                }
            }

            var flags = new DefFlags
            {
                StructureCandidate = turret || door || powerOrExplosive || hasPower,
                BlockingEdifice = blockingEdifice,
                MannableTurret = turret && mannable,
                ExplosiveOrBattery = hasExplosive || battery,
                LifespanImpassable = hasLifespan && def.passability == Traversability.Impassable,
                ExplosiveItem = def.category == ThingCategory.Item && def.useHitPoints && def.destroyable && hasExplosive,
            };
            DefCache[def] = flags;
            return flags;
        }

        private struct DefFlags
        {
            public bool StructureCandidate;
            public bool BlockingEdifice;
            public bool MannableTurret;
            public bool ExplosiveOrBattery;
            public bool LifespanImpassable;
            public bool ExplosiveItem;
        }
    }
}
