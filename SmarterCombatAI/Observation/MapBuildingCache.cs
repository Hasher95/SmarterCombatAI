using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Per-map pre-filtered building, explosive-item, and ground order-weapon lists with decoupled
    /// invalidation (edifice hooks + building count for buildings; ThingGrid item/weapon hooks for
    /// explosive items and order weapons). Avoids rescanning thousands of colony buildings or
    /// haulables when unrelated items drop or get hauled.
    /// </summary>
    internal static class MapBuildingCache
    {
        private const int MaxAgeTicks = 120;

        private static readonly Dictionary<ThingDef, DefFlags> DefCache = new Dictionary<ThingDef, DefFlags>();

        internal struct CachedStructureEntry
        {
            public Building Building;
            public CompPower PowerComp;
            public PowerRole PowerRole;
            public bool Turret;
            public bool Door;
            public bool Wall;
            public bool PossibleCover;
            public bool PowerOrExplosive;
            public bool HasExposedPowerRole;
        }

        // Buildings cache (decoupled from haulable items and ground weapons).
        private static readonly List<Building> structures = new List<Building>(128);
        private static readonly List<CachedStructureEntry> structureEntries = new List<CachedStructureEntry>(128);
        private static readonly HashSet<Building> structureSet = new HashSet<Building>();
        private static readonly List<Building_OutfitStand> outfitStands = new List<Building_OutfitStand>(8);
        private static readonly List<Building_Turret> mannableTurrets = new List<Building_Turret>(16);
        private static readonly List<Building> explosiveOrBattery = new List<Building>(16);
        private static readonly List<Building> lifespanImpassable = new List<Building>(16);
        private static int buildingVersion;
        private static Map cachedBuildingMap;
        private static int cachedBuildingVersion = -1;
        private static int cachedBuildingTick = -1;
        private static int cachedBuildingCount = -1;
        private static bool hasBlockingEdifice;

        // Shootable ground explosive items cache (invalidated only when an explosive Item registers/deregisters).
        private static readonly List<Thing> explosiveItems = new List<Thing>(16);
        private static int explosiveItemVersion;
        private static Map cachedExplosiveMap;
        private static int cachedExplosiveVersion = -1;
        private static int cachedExplosiveTick = -1;

        // Ground order weapons cache (invalidated only when a ThingDef.IsWeapon registers/deregisters).
        private static readonly List<Thing> orderWeapons = new List<Thing>(32);
        private static int weaponVersion;
        private static Map cachedWeaponMap;
        private static int cachedWeaponVersion = -1;
        private static int cachedWeaponTick = -1;
        private static int cachedWeaponCount = -1;

        internal static void Invalidate() => buildingVersion++;

        internal static void InvalidateAll()
        {
            buildingVersion++;
            explosiveItemVersion++;
            weaponVersion++;
            cachedBuildingMap = null;
            cachedExplosiveMap = null;
            cachedWeaponMap = null;
            structures.Clear();
            structureEntries.Clear();
            structureSet.Clear();
            outfitStands.Clear();
            mannableTurrets.Clear();
            explosiveOrBattery.Clear();
            lifespanImpassable.Clear();
            explosiveItems.Clear();
            orderWeapons.Clear();
            hasBlockingEdifice = false;
            cachedBuildingCount = -1;
            cachedWeaponCount = -1;
            PawnReader.ClearApparelStatCache();
            GearOrders.ClearCache();
            Targets.ClearStaticCache();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void OnThingGridChanged(Thing thing)
        {
            if (thing == null)
            {
                return;
            }

            ThingDef def = thing.def;
            if (def.IsWeapon)
            {
                weaponVersion++;
            }

            if (def.category == ThingCategory.Item && FlagsOf(def).ExplosiveItem)
            {
                explosiveItemVersion++;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsOrderWeaponDef(ThingDef def) => def != null && def.IsWeapon && FlagsOf(def).OrderWeapon;

        internal static void EnsureBuildingsFresh(Map map)
        {
            if (map == null)
            {
                structures.Clear();
                outfitStands.Clear();
                mannableTurrets.Clear();
                explosiveOrBattery.Clear();
                lifespanImpassable.Clear();
                hasBlockingEdifice = false;
                cachedBuildingMap = null;
                cachedBuildingCount = -1;
                return;
            }

            int tick = Find.TickManager?.TicksGame ?? 0;
            List<Thing> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial);
            int count = buildings.Count;
            if (cachedBuildingMap == map && cachedBuildingVersion == buildingVersion && cachedBuildingCount == count
                && tick >= cachedBuildingTick && tick - cachedBuildingTick < MaxAgeTicks)
            {
                return;
            }

            cachedBuildingMap = map;
            cachedBuildingVersion = buildingVersion;
            cachedBuildingTick = tick;
            cachedBuildingCount = count;
            structures.Clear();
            structureEntries.Clear();
            structureSet.Clear();
            outfitStands.Clear();
            mannableTurrets.Clear();
            explosiveOrBattery.Clear();
            lifespanImpassable.Clear();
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
                    CompPower powerComp = flags.HasPower ? building.GetComp<CompPower>() : null;
                    PowerRole powerRole = powerComp != null ? PowerTargets.RoleOf(powerComp) : PowerRole.None;
                    bool exposed = flags.IsExposed;
                    if (exposed || powerRole == PowerRole.None)
                    {
                        structures.Add(building);
                        structureSet.Add(building);
                        structureEntries.Add(new CachedStructureEntry
                        {
                            Building = building,
                            PowerComp = powerComp,
                            PowerRole = powerRole,
                            Turret = flags.Turret,
                            Door = flags.Door && building is Building_Door,
                            Wall = flags.Wall,
                            PossibleCover = flags.PossibleCover,
                            PowerOrExplosive = flags.PowerOrExplosive,
                            HasExposedPowerRole = exposed && powerRole != PowerRole.None,
                        });
                    }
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

        private static void EnsureExplosiveItemsFresh(Map map)
        {
            if (map == null)
            {
                explosiveItems.Clear();
                cachedExplosiveMap = null;
                return;
            }

            int tick = Find.TickManager?.TicksGame ?? 0;
            if (cachedExplosiveMap == map && cachedExplosiveVersion == explosiveItemVersion
                && tick >= cachedExplosiveTick && tick - cachedExplosiveTick < MaxAgeTicks)
            {
                return;
            }

            cachedExplosiveMap = map;
            cachedExplosiveVersion = explosiveItemVersion;
            cachedExplosiveTick = tick;
            explosiveItems.Clear();

            List<Thing> haulables = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver);
            for (int i = 0; i < haulables.Count; i++)
            {
                Thing item = haulables[i];
                if (item == null || !item.Spawned || item.Destroyed)
                {
                    continue;
                }

                if (item.def.category == ThingCategory.Item && FlagsOf(item.def).ExplosiveItem)
                {
                    explosiveItems.Add(item);
                }
            }
        }

        private static void EnsureOrderWeaponsFresh(Map map)
        {
            if (map == null)
            {
                orderWeapons.Clear();
                cachedWeaponMap = null;
                cachedWeaponCount = -1;
                return;
            }

            int tick = Find.TickManager?.TicksGame ?? 0;
            List<Thing> weapons = map.listerThings.ThingsInGroup(ThingRequestGroup.Weapon);
            int count = weapons.Count;
            if (cachedWeaponMap == map && cachedWeaponVersion == weaponVersion && cachedWeaponCount == count
                && tick >= cachedWeaponTick && tick - cachedWeaponTick < MaxAgeTicks)
            {
                return;
            }

            cachedWeaponMap = map;
            cachedWeaponVersion = weaponVersion;
            cachedWeaponTick = tick;
            cachedWeaponCount = count;
            orderWeapons.Clear();

            for (int i = 0; i < count; i++)
            {
                Thing weapon = weapons[i];
                if (weapon != null && weapon.Spawned && !weapon.Destroyed && IsOrderWeaponDef(weapon.def))
                {
                    orderWeapons.Add(weapon);
                }
            }
        }

        internal static List<Building> Structures(Map map)
        {
            EnsureBuildingsFresh(map);
            return structures;
        }

        internal static List<CachedStructureEntry> StructureEntries(Map map)
        {
            EnsureBuildingsFresh(map);
            return structureEntries;
        }

        internal static bool IsCachedStructure(Building building) => structureSet.Contains(building);

        internal static List<Building_OutfitStand> OutfitStands(Map map)
        {
            EnsureBuildingsFresh(map);
            return outfitStands;
        }

        internal static List<Building_Turret> MannableTurrets(Map map)
        {
            EnsureBuildingsFresh(map);
            return mannableTurrets;
        }

        internal static List<Building> ExplosiveOrBatteryBuildings(Map map)
        {
            EnsureBuildingsFresh(map);
            return explosiveOrBattery;
        }

        internal static List<Building> LifespanImpassableBuildings(Map map)
        {
            EnsureBuildingsFresh(map);
            return lifespanImpassable;
        }

        internal static List<Thing> ExplosiveItems(Map map)
        {
            EnsureExplosiveItemsFresh(map);
            return explosiveItems;
        }

        internal static List<Thing> OrderWeapons(Map map)
        {
            EnsureOrderWeaponsFresh(map);
            return orderWeapons;
        }

        internal static bool HasBlockingEdifice(Map map)
        {
            EnsureBuildingsFresh(map);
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
            bool wall = def.passability == Traversability.Impassable && def.IsEdifice() && !turret;
            bool possibleCover = def.passability != Traversability.Impassable && def.fillPercent >= 0.2f;
            bool isExposed = PowerTargets.IsExposed(def);
            bool battery = def.thingClass != null && typeof(Building_Battery).IsAssignableFrom(def.thingClass);
            bool blockingEdifice = def.IsEdifice() && (door || def.passability == Traversability.Impassable || def.IsFence);
            bool powerOrExplosive = false;
            bool hasPower = false;
            bool mannable = false;
            bool hasExplosive = false;
            bool hasLifespan = false;
            bool hasEquippable = false;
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
                    hasEquippable |= typeof(CompEquippable).IsAssignableFrom(compClass);
                }
            }

            bool isThingWithComps = def.thingClass != null && typeof(ThingWithComps).IsAssignableFrom(def.thingClass);
            var flags = new DefFlags
            {
                StructureCandidate = turret || door || powerOrExplosive || hasPower,
                Turret = turret,
                Door = door,
                Wall = wall,
                PossibleCover = possibleCover,
                PowerOrExplosive = powerOrExplosive,
                IsExposed = isExposed,
                HasPower = hasPower,
                BlockingEdifice = blockingEdifice,
                MannableTurret = turret && mannable,
                ExplosiveOrBattery = hasExplosive || battery,
                LifespanImpassable = hasLifespan && def.passability == Traversability.Impassable,
                ExplosiveItem = def.category == ThingCategory.Item && def.useHitPoints && def.destroyable && hasExplosive,
                OrderWeapon = def.IsWeapon && hasEquippable && isThingWithComps,
            };
            DefCache[def] = flags;
            return flags;
        }

        private struct DefFlags
        {
            public bool StructureCandidate;
            public bool Turret;
            public bool Door;
            public bool Wall;
            public bool PossibleCover;
            public bool PowerOrExplosive;
            public bool IsExposed;
            public bool HasPower;
            public bool BlockingEdifice;
            public bool MannableTurret;
            public bool ExplosiveOrBattery;
            public bool LifespanImpassable;
            public bool ExplosiveItem;
            public bool OrderWeapon;
        }
    }
}
