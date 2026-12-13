using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Observation.Families
{
    /// <summary>
    /// The hazard rows (rwsim observation.cpp hazard_rows): explosive projectiles in flight or landed, lit
    /// wicks, fires (v1's kind, blast radius, ticks to the blast, damage kind, fire size), and v2's areas:
    /// shield bubbles, smoke clouds and raised walls. All are sorted nearest first (a stable sort, so ties
    /// keep the scan's order: projectiles, wicks, fires, bubbles, clouds, walls), the first 8 kept.
    /// </summary>
    internal sealed class HazardFamily
    {
        public const int MaxRows = 8;

        private readonly FieldSlot pos;
        private readonly FieldSlot kind;
        private readonly FieldSlot blastRadius;
        private readonly FieldSlot ticksToBlast;
        private readonly FieldSlot insideBlast;
        private readonly FieldSlot damage;
        private readonly FieldSlot fireSize;
        private readonly FieldSlot areaKind;
        private readonly FieldSlot areaRadius;
        private readonly FieldSlot remainingTicks;
        private readonly FieldSlot insideArea;
        private readonly FieldSlot areaActive;
        private readonly FieldSlot blocksOutgoing;
        private readonly FieldSlot shieldHpFraction;
        private readonly HazardScan scan = new HazardScan();
        private readonly List<int> order = new List<int>(64);
        private readonly List<int> distances = new List<int>(64);

        public HazardFamily(SchemaBinding binding)
        {
            FamilyBinding f = binding.Claim("hazard");
            pos = f.RelPos("pos");
            kind = f.OneHot("kind", Labels.HazardKind);
            blastRadius = f.Linear("blast_radius");
            ticksToBlast = f.Ticks("ticks_to_blast");
            insideBlast = f.Flag("inside_blast");
            damage = f.OneHot("damage", Labels.DamageKind);
            fireSize = f.Linear("fire_size");
            areaKind = f.OneHot("area_kind", Labels.AreaKind);
            areaRadius = f.Linear("area_radius");
            remainingTicks = f.Ticks("remaining_ticks");
            insideArea = f.Flag("inside_area");
            areaActive = f.Flag("area_active");
            blocksOutgoing = f.Flag("blocks_outgoing");
            shieldHpFraction = f.Linear("shield_hp_fraction");
        }

        public void Write(ObservationBuilder builder)
        {
            Pawn pawn = builder.Context.Pawn;
            List<Hazard> hazards = scan.Of(builder.Context.Map, builder.Context.Tick);
            order.Clear();
            distances.Clear();
            for (int i = 0; i < hazards.Count; i++)
            {
                IntVec3 d = hazards[i].Cell - pawn.Position;
                distances.Add(d.x * d.x + d.z * d.z);
                order.Add(i);
            }

            // A stable insertion sort by squared distance: the lists are short.
            for (int i = 1; i < order.Count; i++)
            {
                int item = order[i];
                int j = i - 1;
                while (j >= 0 && distances[order[j]] > distances[item])
                {
                    order[j + 1] = order[j];
                    j--;
                }

                order[j + 1] = item;
            }

            FamilySlots<LocalTargetInfo> rows = builder.Frame.Hazards;
            for (int i = 0; i < order.Count && rows.Count < rows.Capacity && rows.Count < MaxRows; i++)
            {
                Hazard hazard = hazards[order[i]];
                int row = rows.Add(hazard.Thing != null ? new LocalTargetInfo(hazard.Thing) : new LocalTargetInfo(hazard.Cell));
                WriteRow(rows.Writer(row), hazard, pawn);
            }
        }

        private void WriteRow(RowWriter w, Hazard hazard, Pawn pawn)
        {
            w.RelPos(pos, hazard.Cell.x - pawn.Position.x, hazard.Cell.z - pawn.Position.z);
            w.OneHot(kind, hazard.Kind);
            w.Linear(blastRadius, hazard.Radius);
            w.Ticks(ticksToBlast, hazard.TicksToBlast);
            w.Flag(insideBlast, hazard.Radius > 0f && pawn.Position.InHorDistOf(hazard.Cell, hazard.Radius));
            w.OneHot(damage, hazard.Damage);
            w.Linear(fireSize, hazard.FireSize);
            w.OneHot(areaKind, hazard.AreaKind);
            w.Linear(areaRadius, hazard.AreaRadius);
            w.Ticks(remainingTicks, hazard.RemainingTicks);
            w.Flag(insideArea, scan.Inside(hazard, pawn));
            w.Flag(areaActive, hazard.AreaActive);
            w.Flag(blocksOutgoing, hazard.BlocksOutgoing);
            w.Linear(shieldHpFraction, hazard.ShieldHpFraction);
        }
    }

    /// <summary>One hazard before it is placed relative to a pawn: a v1 hazard (Kind, Damage) or a v2 area (AreaKind).</summary>
    internal struct Hazard
    {
        public Thing Thing;
        public IntVec3 Cell;
        public int Kind;
        public float Radius;
        public int TicksToBlast;
        public int Damage;
        public float FireSize;
        public int AreaKind;
        public float AreaRadius;
        public int RemainingTicks;
        public bool AreaActive;
        public bool BlocksOutgoing;
        public float ShieldHpFraction;

        /// <summary>A smoke cloud's index in the scan's cloud grid, -1 for any other hazard.</summary>
        public int Cloud;
    }

    /// <summary>The map's hazards at one tick, shared by every pawn deciding on it.</summary>
    internal sealed class HazardScan
    {
        private const int DissipationBlindSmoke = 4;

        private static readonly AccessTools.FieldRef<Projectile, bool> Landed = AccessTools.FieldRefAccess<Projectile, bool>("landed");
        private static readonly AccessTools.FieldRef<Projectile, int> TicksToImpact = AccessTools.FieldRefAccess<Projectile, int>("ticksToImpact");
        private static readonly AccessTools.FieldRef<Projectile_Explosive, int> TicksToDetonation =
            AccessTools.FieldRefAccess<Projectile_Explosive, int>("ticksToDetonation");

        private static readonly AccessTools.FieldRef<CompProjectileInterceptor, int> ActivatedTick =
            AccessTools.FieldRefAccess<CompProjectileInterceptor, int>("activatedTick");

        private static readonly AccessTools.FieldRef<Building_Battery, int> BatteryTicksToExplode =
            AccessTools.FieldRefAccess<Building_Battery, int>("ticksToExplode");

        private static readonly AccessTools.FieldRef<GasGrid, uint[]> GasDensityArray =
            AccessTools.FieldRefAccess<GasGrid, uint[]>("gasDensity");

        private static readonly Dictionary<ThingDef, bool> ExplosiveDefCache = new Dictionary<ThingDef, bool>();

        private static bool DefHasExplosive(ThingDef def)
        {
            if (def == null)
            {
                return false;
            }

            if (ExplosiveDefCache.TryGetValue(def, out bool cached))
            {
                return cached;
            }

            bool has = false;
            List<CompProperties> comps = def.comps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    System.Type compClass = comps[i]?.compClass;
                    if (compClass != null && typeof(CompExplosive).IsAssignableFrom(compClass))
                    {
                        has = true;
                        break;
                    }
                }
            }

            ExplosiveDefCache[def] = has;
            return has;
        }

        private readonly List<Hazard> hazards = new List<Hazard>(64);
        private readonly List<ThingWithComps> explosiveHaulables = new List<ThingWithComps>(32);
        private Map haulablesMap;
        private int haulablesTick = -1;
        private int haulablesCount = -1;
        private readonly List<Thing> rocks = new List<Thing>();
        private readonly List<int> group = new List<int>();
        private readonly Stack<int> stack = new Stack<int>();
        private Map map;
        private int tick = -1;
        private int[] cloudOf;
        private readonly List<int> clouded = new List<int>();
        private bool[] taken = new bool[16];

        public List<Hazard> Of(Map onMap, int atTick)
        {
            if (onMap == map && atTick == tick)
            {
                return hazards;
            }

            if (onMap != map)
            {
                cloudOf = null;
                clouded.Clear();
                explosiveHaulables.Clear();
                haulablesMap = null;
                haulablesTick = -1;
                haulablesCount = -1;
            }

            map = onMap;
            tick = atTick;
            hazards.Clear();
            ScanProjectiles();
            ScanHaulableWicks();
            ScanBuildingWicks();
            ScanFires();
            ScanShields();
            ScanSmoke();
            ScanWalls();
            return hazards;
        }

        /// <summary>v2's inside_area: in a bubble's radius (cell centres), or on a cloud's cell; never for a wall.</summary>
        public bool Inside(Hazard hazard, Pawn pawn)
        {
            if (!pawn.Spawned)
            {
                return false;
            }

            if (hazard.AreaKind == 0)
            {
                Vector3 me = pawn.Position.ToVector3Shifted();
                Vector3 center = hazard.Cell.ToVector3Shifted();
                float dx = me.x - center.x;
                float dz = me.z - center.z;
                return dx * dx + dz * dz <= hazard.AreaRadius * hazard.AreaRadius;
            }

            if (hazard.AreaKind == 1 && cloudOf != null)
            {
                return cloudOf[map.cellIndices.CellToIndex(pawn.Position)] == hazard.Cloud;
            }

            return false;
        }

        private static int DamageKind(DamageDef def)
        {
            if (def == null)
            {
                return 3;
            }

            if (def == DamageDefOf.Bomb)
            {
                return 0;
            }

            if (def == DamageDefOf.Flame)
            {
                return 1;
            }

            return def == DamageDefOf.EMP ? 2 : 3;
        }

        private static Hazard V1(Thing thing, int kind)
        {
            return new Hazard { Thing = thing, Cell = thing.Position, Kind = kind, AreaKind = -1, Cloud = -1 };
        }

        private static Hazard Area(Thing thing, IntVec3 cell, int areaKind)
        {
            return new Hazard { Thing = thing, Cell = cell, Kind = -1, Damage = -1, AreaKind = areaKind, Cloud = -1 };
        }

        // Explosive projectiles: a landed one's fuse, else its flight left and the explosion delay.
        private void ScanProjectiles()
        {
            List<Thing> projectiles = map.listerThings.ThingsInGroup(ThingRequestGroup.Projectile);
            for (int i = 0; i < projectiles.Count; i++)
            {
                if (!(projectiles[i] is Projectile projectile) || !projectile.Spawned || projectile.Destroyed)
                {
                    continue;
                }

                ProjectileProperties props = projectile.def.projectile;
                if (props == null || props.explosionRadius <= 0f)
                {
                    continue;
                }

                Hazard hazard = V1(projectile, 0);
                hazard.Radius = props.explosionRadius;
                bool landed = Landed(projectile);
                hazard.TicksToBlast = landed && projectile is Projectile_Explosive explosive
                    ? TicksToDetonation(explosive)
                    : TicksToImpact(projectile) + props.explosionDelay;
                hazard.Damage = DamageKind(props.damageDef);
                hazards.Add(hazard);
            }
        }

        // Lit wicks on haulables: maintain a pre-filtered list of CompExplosive haulables (refreshed
        // when HaulableEver.Count changes or every 30 ticks) instead of scanning thousands of items every tick.
        private void ScanHaulableWicks()
        {
            List<Thing> things = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver);
            int count = things.Count;
            if (haulablesMap != map || haulablesCount != count || tick < haulablesTick || tick - haulablesTick >= 30)
            {
                haulablesMap = map;
                haulablesCount = count;
                haulablesTick = tick;
                explosiveHaulables.Clear();
                for (int i = 0; i < count; i++)
                {
                    Thing thing = things[i];
                    if (DefHasExplosive(thing.def) && thing.Spawned && !thing.Destroyed && thing is ThingWithComps withComps)
                    {
                        explosiveHaulables.Add(withComps);
                    }
                }
            }

            for (int i = 0; i < explosiveHaulables.Count; i++)
            {
                ThingWithComps withComps = explosiveHaulables[i];
                if (!withComps.Spawned || withComps.Destroyed)
                {
                    continue;
                }

                CompExplosive explosive = withComps.GetComp<CompExplosive>();
                if (explosive != null && explosive.wickStarted)
                {
                    Hazard hazard = V1(withComps, 1);
                    hazard.Radius = explosive.ExplosiveRadius();
                    hazard.TicksToBlast = explosive.wickTicksLeft;
                    hazard.Damage = DamageKind(explosive.Props.explosiveDamageType);
                    hazards.Add(hazard);
                }
            }
        }

        // Lit wicks on buildings: CompExplosive.wickStarted and burning Building_Battery fuses.
        private void ScanBuildingWicks()
        {
            List<Building> buildings = MapBuildingCache.ExplosiveOrBatteryBuildings(map);
            for (int i = 0; i < buildings.Count; i++)
            {
                Building building = buildings[i];
                if (!building.Spawned || building.Destroyed)
                {
                    continue;
                }

                if (DefHasExplosive(building.def))
                {
                    CompExplosive explosive = building.GetComp<CompExplosive>();
                    if (explosive != null && explosive.wickStarted)
                    {
                        Hazard hazard = V1(building, 1);
                        hazard.Radius = explosive.ExplosiveRadius();
                        hazard.TicksToBlast = explosive.wickTicksLeft;
                        hazard.Damage = DamageKind(explosive.Props.explosiveDamageType);
                        hazards.Add(hazard);
                    }
                }

                if (building is Building_Battery battery)
                {
                    int batteryTicks = BatteryTicksToExplode(battery);
                    if (batteryTicks > 0)
                    {
                        Hazard hazard = V1(battery, 1);
                        hazard.Radius = 3f;
                        hazard.TicksToBlast = batteryTicks;
                        hazard.Damage = DamageKind(DamageDefOf.Flame);
                        hazards.Add(hazard);
                    }
                }
            }
        }

        private void ScanFires()
        {
            List<Thing> fires = map.listerThings.ThingsInGroup(ThingRequestGroup.Fire);
            for (int i = 0; i < fires.Count; i++)
            {
                if (!(fires[i] is Fire fire) || !fire.Spawned || fire.Destroyed)
                {
                    continue;
                }

                Hazard hazard = V1(fire, 2);
                hazard.Damage = 1;
                hazard.FireSize = fire.fireSize;
                hazards.Add(hazard);
            }
        }

        // The shield bubbles: interceptors that stop ground shots, with a deployed one's time left
        // (CompDestroyAfterDelay) or an activated one's active duration left, its state and hit points.
        private void ScanShields()
        {
            List<Thing> interceptors = map.listerThings.ThingsInGroup(ThingRequestGroup.ProjectileInterceptor);
            for (int i = 0; i < interceptors.Count; i++)
            {
                Thing thing = interceptors[i];
                CompProjectileInterceptor comp = thing.TryGetComp<CompProjectileInterceptor>();
                if (!thing.Spawned || thing.Destroyed || comp == null || !comp.Props.interceptGroundProjectiles)
                {
                    continue;
                }

                Hazard hazard = Area(thing, thing.Position, 0);
                hazard.AreaRadius = comp.Props.radius;
                CompDestroyAfterDelay delay = thing.TryGetComp<CompDestroyAfterDelay>();
                if (delay != null)
                {
                    hazard.RemainingTicks = Mathf.Max(delay.TicksLeft, 0);
                }
                else if (comp.Props.activated)
                {
                    hazard.RemainingTicks = Mathf.Max(ActivatedTick(comp) + comp.Props.activeDuration - tick, 0);
                }

                hazard.AreaActive = comp.Active;
                hazard.BlocksOutgoing = comp.Props.interceptOutgoingProjectiles;
                int maxHp = comp.HitPointsMax;
                hazard.ShieldHpFraction = maxHp > 0 ? (float)comp.currentHitPoints / maxHp : 1f;
                hazards.Add(hazard);
            }
        }

        // The smoke clouds: 8-way connected groups of cells holding blind smoke, each at its rounded
        // centroid with the radius of a disc of its cell count, clearing when its densest cell has lost its
        // density at GasGrid's dissipation (4 a visit, 2 under a roof; a visit every area / ceil(area / 64)
        // ticks).
        private void ScanSmoke()
        {
            for (int i = 0; i < clouded.Count; i++)
            {
                cloudOf[clouded[i]] = -1;
            }

            clouded.Clear();
            if (!map.gasGrid.CalculateGasEffects)
            {
                return;
            }

            CellIndices indices = map.cellIndices;
            int area = indices.NumGridCells;
            if (cloudOf == null)
            {
                cloudOf = new int[area];
                for (int i = 0; i < area; i++)
                {
                    cloudOf[i] = -1;
                }
            }

            GasGrid gasGrid = map.gasGrid;
            uint[] densityArr = GasDensityArray(gasGrid);
            int perTick = Mathf.CeilToInt(area * (1f / 64f));
            int period = (area + perTick - 1) / perTick;
            int cloud = 0;
            int vecLen = System.Numerics.Vector<uint>.Count;
            var smokeMask = new System.Numerics.Vector<uint>(0xFFu);
            var zeroVec = System.Numerics.Vector<uint>.Zero;
            int index = 0;
            int vecLimit = densityArr != null && densityArr.Length >= area ? area - vecLen : 0;

            while (index < area)
            {
                // SIMD fast-skip across empty cells (typically 99%+ of the map when only rot stink or tox gas exists).
                if (index <= vecLimit)
                {
                    var v = new System.Numerics.Vector<uint>(densityArr, index);
                    if (System.Numerics.Vector.EqualsAll(System.Numerics.Vector.BitwiseAnd(v, smokeMask), zeroVec))
                    {
                        index += vecLen;
                        continue;
                    }
                }

                uint raw = densityArr != null ? densityArr[index] : gasGrid.GetDirect(index);
                if (cloudOf[index] >= 0 || (raw & 0xFFu) == 0u)
                {
                    index++;
                    continue;
                }

                int cells = 0;
                long sumX = 0;
                long sumZ = 0;
                int densest = 0;
                IntVec3 densestCell = indices.IndexToCell(index);
                cloudOf[index] = cloud;
                clouded.Add(index);
                stack.Push(index);
                while (stack.Count > 0)
                {
                    int popIdx = stack.Pop();
                    IntVec3 c = indices.IndexToCell(popIdx);
                    cells++;
                    sumX += c.x;
                    sumZ += c.z;
                    int density = (int)((densityArr != null ? densityArr[popIdx] : gasGrid.GetDirect(popIdx)) & 0xFFu);
                    if (density > densest)
                    {
                        densest = density;
                        densestCell = c;
                    }

                    for (int k = 0; k < 8; k++)
                    {
                        IntVec3 next = c + GenAdj.AdjacentCells[k];
                        if (!next.InBounds(map))
                        {
                            continue;
                        }

                        int at = indices.CellToIndex(next);
                        if (cloudOf[at] >= 0 || ((densityArr != null ? densityArr[at] : gasGrid.GetDirect(at)) & 0xFFu) == 0u)
                        {
                            continue;
                        }

                        cloudOf[at] = cloud;
                        clouded.Add(at);
                        stack.Push(at);
                    }
                }

                var centre = new IntVec3(Mathf.RoundToInt((float)sumX / cells), 0, Mathf.RoundToInt((float)sumZ / cells));
                Hazard hazard = Area(null, centre, 1);
                hazard.AreaRadius = Mathf.Sqrt(cells / Mathf.PI);
                int drop = Mathf.RoundToInt(DissipationBlindSmoke * (densestCell.Roofed(map) ? 0.5f : 1f));
                hazard.RemainingTicks = (densest + drop - 1) / drop * period;
                hazard.AreaActive = true;
                hazard.Cloud = cloud;
                hazards.Add(hazard);
                cloud++;
                index++;
            }
        }

        // The raised walls: 8-way connected groups of impassable buildings with a CompLifespan (Wallraise's
        // rocks), each at its rounded centroid with the radius of a disc of its rock count and the ticks
        // its longest-lived rock has left.
        private void ScanWalls()
        {
            rocks.Clear();
            List<Building> buildings = MapBuildingCache.LifespanImpassableBuildings(map);
            for (int i = 0; i < buildings.Count; i++)
            {
                Building thing = buildings[i];
                if (thing.Spawned && !thing.Destroyed && thing.GetComp<CompLifespan>() != null)
                {
                    rocks.Add(thing);
                }
            }

            if (taken.Length < rocks.Count)
            {
                taken = new bool[rocks.Count * 2];
            }

            System.Array.Clear(taken, 0, rocks.Count);
            for (int first = 0; first < rocks.Count; first++)
            {
                if (taken[first])
                {
                    continue;
                }

                taken[first] = true;
                group.Clear();
                group.Add(first);
                for (int k = 0; k < group.Count; k++)
                {
                    for (int other = 0; other < rocks.Count; other++)
                    {
                        if (!taken[other] && rocks[other].Position.AdjacentTo8WayOrInside(rocks[group[k]].Position))
                        {
                            taken[other] = true;
                            group.Add(other);
                        }
                    }
                }

                long sumX = 0;
                long sumZ = 0;
                int left = 0;
                for (int k = 0; k < group.Count; k++)
                {
                    Thing rock = rocks[group[k]];
                    sumX += rock.Position.x;
                    sumZ += rock.Position.z;
                    CompLifespan lifespan = rock.TryGetComp<CompLifespan>();
                    left = Mathf.Max(left, lifespan.Props.lifespanTicks - lifespan.age);
                }

                float count = group.Count;
                var centre = new IntVec3(Mathf.RoundToInt(sumX / count), 0, Mathf.RoundToInt(sumZ / count));
                Hazard hazard = Area(null, centre, 2);
                hazard.AreaRadius = Mathf.Sqrt(count / Mathf.PI);
                hazard.RemainingTicks = Mathf.Max(left, 0);
                hazard.AreaActive = true;
                hazards.Add(hazard);
            }
        }
    }
}
