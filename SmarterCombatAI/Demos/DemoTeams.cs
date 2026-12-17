using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Control;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Demos
{
    internal static class DemoTeams
    {
        private const int MaxManhunters = 24;
        private static readonly Kit[] Duel = { new Kit("SCADemoNameRifleman", "Gun_BoltActionRifle") };
        private static readonly Kit[] Crossfire =
        {
            new Kit("SCADemoNameRifleman", "Gun_AssaultRifle"),
            new Kit("SCADemoNameFlanker", "Gun_HeavySMG"),
        };
        private static readonly Kit[] Raiders =
        {
            new Kit("SCADemoNameGunner", "Gun_AssaultRifle", "Apparel_FlakVest"),
            new Kit("SCADemoNameGunner", "Gun_LMG", "Apparel_FlakVest"),
            new Kit("SCADemoNameBreacher", "Weapon_GrenadeFrag", "Apparel_FlakVest"),
            new Kit("SCADemoNameGrenadier", "Weapon_GrenadeFrag"),
            new Kit("SCADemoNameShieldBearer", "MeleeWeapon_Mace", "Apparel_PlateArmor", "Apparel_ShieldBelt"),
            new Kit("SCADemoNameShieldBearer", "MeleeWeapon_LongSword", "Apparel_PlateArmor", "Apparel_ShieldBelt"),
            new Kit("SCADemoNameRifleman", "Gun_BoltActionRifle"),
            new Kit("SCADemoNameFlanker", "Gun_HeavySMG", utility: "Apparel_SmokepopBelt"),
        };
        private static readonly Kit[] Garrison =
        {
            new Kit("SCADemoNameMarksman", "Gun_SniperRifle", "Apparel_FlakVest"),
            new Kit("SCADemoNameGunner", "Gun_AssaultRifle", "Apparel_FlakVest"),
            new Kit("SCADemoNameGunner", "Gun_LMG", "Apparel_FlakVest"),
            new Kit("SCADemoNameFlanker", "Gun_HeavySMG"),
            new Kit("SCADemoNameShotgunner", "Gun_ChainShotgun", "Apparel_FlakVest"),
            new Kit("SCADemoNameGuard", "MeleeWeapon_Mace", "Apparel_PlateArmor", "Apparel_ShieldBelt"),
        };
        private static readonly Kit[] PowerGridRaiders =
        {
            new Kit("SCADemoNameGunner", "Gun_AssaultRifle", "Apparel_FlakVest"),
            new Kit("SCADemoNameRifleman", "Gun_BoltActionRifle", "Apparel_FlakVest"),
            new Kit("SCADemoNameShotgunner", "Gun_PumpShotgun", "Apparel_FlakVest"),
            new Kit("SCADemoNameSlasher", "MeleeWeapon_Gladius", "Apparel_PlateArmor", "Apparel_ShieldBelt"),
            new Kit("SCADemoNameGrenadier", "Weapon_GrenadeFrag", "Apparel_FlakVest"),
            new Kit("SCADemoNameFlanker", "Gun_Revolver", utility: "Apparel_SmokepopBelt"),
        };
        private static readonly Kit[] PowerGridGarrison =
        {
            new Kit("SCADemoNameGuard", "Gun_AssaultRifle", "Apparel_FlakVest"),
            new Kit("SCADemoNameMarksman", "Gun_BoltActionRifle", "Apparel_FlakVest"),
            new Kit("SCADemoNameShotgunner", "Gun_PumpShotgun", "Apparel_FlakVest"),
            new Kit("SCADemoNameFlanker", "Gun_HeavySMG"),
            new Kit("SCADemoNameGuard", "Gun_AssaultRifle", "Apparel_FlakVest"),
            new Kit("SCADemoNameMarksman", "Gun_BoltActionRifle"),
        };
        private static readonly Kit[] MechGarrison =
        {
            new Kit("SCADemoNameEMPSpecialist", "Weapon_GrenadeEMP", "Apparel_FlakVest"),
            new Kit("SCADemoNameGunner", "Gun_AssaultRifle", "Apparel_FlakVest"),
            new Kit("SCADemoNameGunner", "Gun_LMG", "Apparel_FlakVest"),
            new Kit("SCADemoNameMarksman", "Gun_ChargeLance", "Apparel_FlakVest"),
            new Kit("SCADemoNameShotgunner", "Gun_ChainShotgun", "Apparel_FlakVest"),
            new Kit("SCADemoNameFlanker", "Gun_HeavySMG", utility: "Apparel_SmokepopBelt"),
        };
        private static readonly Kit[] DropRaiders =
        {
            new Kit("SCADemoNamePoint", "Gun_PumpShotgun", "Apparel_FlakVest", "Apparel_SmokepopBelt"),
            new Kit("SCADemoNameBreacher", "Gun_ChainShotgun"),
            new Kit("SCADemoNameFlanker", "Gun_HeavySMG", "Apparel_FlakVest"),
            new Kit("SCADemoNameShieldBearer", "MeleeWeapon_Mace", "Apparel_PlateArmor", "Apparel_ShieldBelt"),
            new Kit("SCADemoNameRearGuard", "Gun_MachinePistol"),
        };
        private static readonly Kit[] InteriorGuards =
        {
            new Kit("SCADemoNameGuard", "Gun_PumpShotgun", "Apparel_FlakVest"),
            new Kit("SCADemoNameGuard", "Gun_HeavySMG", "Apparel_FlakVest", "Apparel_SmokepopBelt"),
            new Kit("SCADemoNameBrawler", "MeleeWeapon_LongSword", "Apparel_PlateArmor", "Apparel_ShieldBelt"),
            new Kit("SCADemoNameGuard", "Gun_MachinePistol"),
            new Kit("SCADemoNameGuard", "Gun_ChainShotgun"),
        };
        private static readonly Kit[] Mechs =
        {
            Kit.Mech("Mech_CentipedeGunner"), Kit.Mech("Mech_Scyther"), Kit.Mech("Mech_Lancer"),
            Kit.Mech("Mech_Pikeman"), Kit.Mech("Mech_Tunneler"), Kit.Mech("Mech_Militor"),
        };
        private static readonly Kit[] MechanitorsA =
        {
            new Kit("SCADemoNameMechanitor", "Gun_ChargeRifle", "Apparel_FlakVest"),
            new Kit("SCADemoNameRifleman", "Gun_AssaultRifle"),
            new Kit("SCADemoNameGuard", "Gun_HeavySMG"),
            Kit.Mech("Mech_Militor"),
            Kit.Mech("Mech_Scyther"),
        };
        private static readonly Kit[] MechanitorsD =
        {
            new Kit("SCADemoNameMechanitor", "Gun_ChargeRifle", "Apparel_FlakVest"),
            new Kit("SCADemoNameRifleman", "Gun_AssaultRifle"),
            new Kit("SCADemoNameGuard", "Gun_PumpShotgun"),
            Kit.Mech("Mech_Militor"),
            Kit.Mech("Mech_Lancer"),
        };
        private static readonly string[] CrucibleWeapons =
        {
            "Bow_Short", "Bow_Great", "MeleeWeapon_Club", "MeleeWeapon_LongSword", "Gun_Revolver", "Gun_PumpShotgun",
            "Gun_BoltActionRifle", "Gun_HeavySMG", "Gun_AssaultRifle", "Gun_ChargeRifle", "Gun_ChargeLance",
        };
        private static readonly string[] CrucibleArmor =
        {
            null, "Apparel_FlakVest", "Apparel_PlateArmor", "Apparel_PowerArmor",
        };
        private static readonly string[] Psycasts = { "Stun", "Skip", "Smokepop", "Berserk" };
        private static readonly string[] Genes = { "FireSpew", "FoamSpray", "LongjumpLegs", "Coagulate" };

        internal static PawnKindDef SpawnManhunters(Map map, DemoScene scene, List<Pawn> team,
            DemoMapBlueprint blueprint = null, IntVec3 blueprintOrigin = default)
        {
            float points = Math.Max(scene.animalPoints, 200f);
            PawnKindDef kind = !string.IsNullOrEmpty(scene.animalKind)
                ? DefDatabase<PawnKindDef>.GetNamed(scene.animalKind)
                : null;
            if (kind == null
                && !AggressiveAnimalIncidentUtility.TryFindAggressiveAnimalKind(points, map, out kind)
                && !AggressiveAnimalIncidentUtility.TryFindAggressiveAnimalKind(points, RimWorld.Planet.PlanetTile.Invalid, out kind))
            {
                kind = DefDatabase<PawnKindDef>.GetNamed("Warg");
            }

            int count = Math.Clamp(AggressiveAnimalIncidentUtility.GetAnimalsCount(kind, points), 2, MaxManhunters);
            List<Pawn> animals = AggressiveAnimalIncidentUtility.GenerateAnimals(kind, map.Tile, points, count);
            List<IntVec3> cells = blueprint != null
                ? BlueprintSpawnCells(map, blueprint, blueprintOrigin, attacks: true, animals.Count)
                : null;

            for (int i = 0; i < animals.Count; i++)
            {
                Pawn animal = animals[i];
                team.Add(animal);
                IntVec3 cell = cells != null ? cells[i] : map.Center + SpawnOffset(DemoArena.Manhunter, attacks: true, i, animals.Count);
                if (!IsValidSpawnCell(map, cell))
                {
                    foreach (IntVec3 radial in GenRadial.RadialCellsAround(cell, 10f, true))
                    {
                        if (IsValidSpawnCell(map, radial))
                        {
                            cell = radial;
                            break;
                        }
                    }
                }
                GenSpawn.Spawn(animal, cell, map, Rot4.East);
                animal.health.AddHediff(HediffDefOf.Scaria);
                animal.mindState.mentalStateHandler.TryStartMentalState(
                    MentalStateDefOf.ManhunterPermanent, null, forced: true, forceWake: true, causedByMood: false);
            }
            return kind;
        }

        internal static void Spawn(Map map, DemoArena arena, int squadSize, Faction faction, List<Pawn> team, bool attacks,
            DemoMapBlueprint blueprint = null, IntVec3 blueprintOrigin = default, CellRect? prefabRect = null)
        {
            IReadOnlyList<Kit> kits = Roster(arena, attacks, squadSize);
            Color color = attacks ? DemoScene.AttackerColor : DemoScene.DefenderColor;
            List<IntVec3> customCells = blueprint != null
                ? BlueprintSpawnCells(map, blueprint, blueprintOrigin, attacks, kits.Count)
                : prefabRect.HasValue
                    ? PrefabSpawnCells(map, prefabRect.Value, attacks, kits.Count)
                    : null;

            for (int i = 0; i < kits.Count; i++)
            {
                Kit kit = kits[i];
                Pawn pawn = MakePawn(kit, faction, map, color, i, arena == DemoArena.Crucible);
                team.Add(pawn);
                IntVec3 cell = customCells != null ? customCells[i] : map.Center + SpawnOffset(arena, attacks, i, kits.Count);
                if (arena == DemoArena.Interior && attacks)
                {
                    var pod = new ActiveTransporterInfo { openDelay = 15, leaveSlag = false };
                    pod.innerContainer.TryAdd(pawn);
                    DropPodUtility.MakeDropPodAt(cell, map, pod, faction);
                }
                else
                {
                    GenSpawn.Spawn(pawn, cell, map, attacks ? Rot4.East : Rot4.West);
                }
            }

            if (arena == DemoArena.Mechanitors)
            {
                AssignMechs(team[0], team, 3);
            }
            else if (arena == DemoArena.MechAssault && attacks && faction == Faction.OfPlayer)
            {
                var kit = new Kit("SCADemoNameMechanitor", "Gun_Revolver", "Apparel_MechlordSuit");
                Pawn overseer = MakePawn(kit, faction, map, color, team.Count, random: false);
                Wear(overseer, "Apparel_IntegratorHeadset", color);
                IntVec3 cell = map.Center + SpawnOffset(arena, attacks, team.Count, team.Count + 1);
                GenSpawn.Spawn(overseer, cell, map, Rot4.East);
                AssignMechs(overseer, team, 0);
                team.Add(overseer);
            }
        }

        private static void AssignMechs(Pawn overseer, List<Pawn> team, int firstMech)
        {
            overseer.health.AddHediff(HediffDefOf.MechlinkImplant, overseer.health.hediffSet.GetBrain());
            for (int i = firstMech; i < team.Count; i++)
            {
                Pawn mech = team[i];
                // RimWorld only creates a relations tracker automatically for player mechanoids.
                mech.relations ??= new Pawn_RelationsTracker(mech);
                mech.relations.AddDirectRelation(PawnRelationDefOf.Overseer, overseer);
            }
        }

        internal static bool CanFieldTeams(DemoScene scene)
        {
            DemoMapBlueprint map = scene.Layout;
            return map == null || map.CanFieldTeams(scene.IsManhunter ? MaxManhunters : TeamSize(scene.arena, true),
                TeamSize(scene.arena, false), BlockedCells(map), CanStand);
        }

        internal static bool[] SpawnableCells(DemoMapBlueprint map) => map.SpawnableCells(BlockedCells(map), CanStand);

        private static bool CanStand(string name)
        {
            TerrainDef terrain = DefDatabase<TerrainDef>.GetNamedSilentFail(name);
            return terrain == null || !terrain.IsWater && terrain.passability != Traversability.Impassable;
        }

        private static IEnumerable<BlueprintCell> BlockedCells(DemoMapBlueprint blueprint)
        {
            foreach (BlueprintThing thing in blueprint.Things)
            {
                ThingDef def = DemoTerrain.ResolveThingDef(thing.DefName);
                if (def == null || def.passability == Traversability.Standable || DemoStock.IsStock(def))
                    continue;

                Rot4 rotation = def.rotatable ? new Rot4(thing.Rot) : def.defaultPlacingRot;
                foreach (IntVec3 cell in GenAdj.OccupiedRect(new IntVec3(thing.X, 0, thing.Z), rotation, def.size))
                    yield return new BlueprintCell(cell.x, cell.z);
            }
        }

        private static List<IntVec3> BlueprintSpawnCells(Map map, DemoMapBlueprint blueprint, IntVec3 origin,
            bool attacks, int count)
        {
            string edge = attacks && blueprint.AttackerEdges.Count > 0
                ? blueprint.AttackerEdges[Rand.Range(0, blueprint.AttackerEdges.Count)] : "west";
            List<IntVec3> cells = BlueprintStarts(blueprint, origin, attacks, count, edge, cell => IsValidSpawnCell(map, cell));
            if (cells.Count != count)
                throw new InvalidOperationException($"Only {cells.Count} of {count} starting cells available on {blueprint.Name}.");
            return cells;
        }

        internal static List<IntVec3> BlueprintStarts(DemoMapBlueprint blueprint, IntVec3 origin, bool attacks,
            int count, string edge, Predicate<IntVec3> valid)
        {
            var chosen = new List<IntVec3>(count);
            bool TryAdd(IntVec3 cell)
            {
                if (chosen.Contains(cell) || !valid(cell))
                    return false;
                chosen.Add(cell);
                return true;
            }

            IntVec3 At(BlueprintCell cell) => origin + new IntVec3(cell.X, 0, cell.Z);
            if (attacks)
            {
                for (int i = 0; i < count; i++)
                {
                    IntVec3 start = At(blueprint.AttackerStart(edge, i, count));
                    foreach (IntVec3 candidate in GenRadial.RadialCellsAround(start, 12f, true))
                        if (TryAdd(candidate))
                            break;
                }
            }
            else
            {
                foreach (BlueprintCell post in blueprint.DefenderCells)
                    if (TryAdd(At(post)) && chosen.Count == count)
                        return chosen;
            }

            if (chosen.Count < count)
            {
                foreach (IntVec3 candidate in GenRadial.RadialCellsAround(At(blueprint.EffectiveCenter), 34f, true))
                    if (TryAdd(candidate) && chosen.Count == count)
                        return chosen;

                // Imported plans can have their entire walkable area far from the declared center.
                foreach (IntVec3 candidate in new CellRect(origin.x, origin.z, blueprint.Width, blueprint.Height))
                    if (TryAdd(candidate) && chosen.Count == count)
                        break;
            }
            return chosen;
        }

        private static List<IntVec3> PrefabSpawnCells(Map map, CellRect rect, bool attacks, int count)
        {
            var chosen = new List<IntVec3>(count);
            var used = new HashSet<IntVec3>();

            if (!attacks)
            {
                float radius = Math.Max(rect.Width, rect.Height) * 0.6f + 8f;
                foreach (IntVec3 radial in GenRadial.RadialCellsAround(rect.CenterCell, radius, true))
                {
                    if (rect.Contains(radial) && IsValidSpawnCell(map, radial) && used.Add(radial))
                    {
                        chosen.Add(radial);
                        if (chosen.Count >= count)
                            break;
                    }
                }
                if (chosen.Count < count)
                {
                    foreach (IntVec3 radial in GenRadial.RadialCellsAround(rect.CenterCell, radius + 12f, true))
                    {
                        if (IsValidSpawnCell(map, radial) && used.Add(radial))
                        {
                            chosen.Add(radial);
                            if (chosen.Count >= count)
                                break;
                        }
                    }
                }
            }
            else
            {
                var anchor = ClampInside(map, new IntVec3(rect.minX - 5, 0, rect.CenterCell.z));
                for (int i = 0; i < count; i++)
                {
                    int offset = i * 2 - (count - 1);
                    IntVec3 target = ClampInside(map, new IntVec3(anchor.x, 0, anchor.z + offset));
                    if (IsValidSpawnCell(map, target) && used.Add(target))
                    {
                        chosen.Add(target);
                        continue;
                    }
                    foreach (IntVec3 radial in GenRadial.RadialCellsAround(target, 12f, true))
                    {
                        if (IsValidSpawnCell(map, radial) && used.Add(radial))
                        {
                            chosen.Add(radial);
                            break;
                        }
                    }
                }
            }

            while (chosen.Count < count)
            {
                bool added = false;
                foreach (IntVec3 radial in GenRadial.RadialCellsAround(map.Center, 34f, true))
                {
                    if (IsValidSpawnCell(map, radial) && used.Add(radial))
                    {
                        chosen.Add(radial);
                        added = true;
                        break;
                    }
                }
                if (!added)
                    chosen.Add(map.Center);
            }

            return chosen;
        }

        private static IntVec3 ClampInside(Map map, IntVec3 cell) =>
            new IntVec3(Math.Clamp(cell.x, 3, map.Size.x - 4), 0, Math.Clamp(cell.z, 3, map.Size.z - 4));

        private static bool IsValidSpawnCell(Map map, IntVec3 cell)
        {
            if (!cell.InBounds(map) || !cell.Standable(map))
                return false;
            TerrainDef terrain = cell.GetTerrain(map);
            if (terrain != null && terrain.IsWater)
                return false;
            if (map.Biome.inVacuum && map.terrainGrid.FoundationAt(cell)?.IsSubstructure != true)
                return false;
            Building building = cell.GetFirstBuilding(map);
            if (building != null && building.def.passability == Traversability.Impassable)
                return false;
            return cell.GetFirstPawn(map) == null;
        }

        private static Pawn MakePawn(Kit kit, Faction faction, Map map, Color color, int index, bool random)
        {
            bool mech = kit.MechKind != null;
            PawnKindDef kind = mech ? DefDatabase<PawnKindDef>.GetNamed(kit.MechKind) : PawnKindDefOf.Colonist;
            var request = new PawnGenerationRequest(kind, faction, tile: map.Tile, forceGenerateNewPawn: true,
                canGeneratePawnRelations: false, mustBeCapableOfViolence: true, forceNoGear: !mech, allowAddictions: false,
                forbidAnyTitle: true, fixedBiologicalAge: mech ? null : 28f, fixedChronologicalAge: mech ? null : 28f,
                forceBaselinerChance: 1f);
            Pawn pawn = PawnGenerator.GeneratePawn(request);
            if (mech)
                return pawn;

            pawn.Name = new NameSingle(kit.NameKey.Translate(index + 1));
            pawn.skills.GetSkill(SkillDefOf.Shooting).Level = random ? Rand.RangeInclusive(5, 17) : 10;
            pawn.skills.GetSkill(SkillDefOf.Melee).Level = random ? Rand.RangeInclusive(5, 17) : 10;
            ThingDef weapon = ThingDef.Named(kit.Weapon);
            pawn.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(weapon, GenStuff.DefaultStuffFor(weapon)));
            Wear(pawn, "Apparel_BasicShirt", color, ThingDefOf.Cloth);
            Wear(pawn, "Apparel_Pants", color, ThingDefOf.Cloth);
            if (map.Biome.inVacuum)
            {
                Wear(pawn, "Apparel_Vacsuit", color);
                Wear(pawn, "Apparel_VacsuitHelmet", color);
            }
            else
                Wear(pawn, kit.Armor ?? "Apparel_Jacket", color);
            Wear(pawn, kit.Utility, color);
            CeDetector.Api?.PrepareDemoLoadout(pawn);

            if (kit.Psycast != null)
            {
                AbilityDef ability = DefDatabase<AbilityDef>.GetNamed(kit.Psycast);
                pawn.ChangePsylinkLevel(ability.level, sendLetter: false);
                pawn.abilities.GainAbility(ability);
                pawn.psychicEntropy.OffsetPsyfocusDirectly(1f);
            }
            if (kit.Gene != null)
            {
                if (kit.Gene == "Coagulate")
                    pawn.genes.AddGene(DefDatabase<GeneDef>.GetNamed("Hemogenic"), xenogene: true);
                pawn.genes.AddGene(DefDatabase<GeneDef>.GetNamed(kit.Gene), xenogene: true);
            }
            return pawn;
        }

        private static void Wear(Pawn pawn, string name, Color color, ThingDef overrideStuff = null)
        {
            if (name == null)
                return;
            ThingDef def = ThingDef.Named(name);
            var item = (Apparel)ThingMaker.MakeThing(def, overrideStuff ?? GenStuff.DefaultStuffFor(def));
            item.TryGetComp<CompColorable>()?.SetColor(color);
            pawn.apparel.Wear(item, dropReplacedApparel: false);
        }

        /// <summary>How many fighters a side fields in an arena whose roster is fixed.</summary>
        internal static int TeamSize(DemoArena arena, bool attacks) => Roster(arena, attacks, 0).Count;

        private static IReadOnlyList<Kit> Roster(DemoArena arena, bool attacks, int squadSize)
        {
            switch (arena)
            {
                case DemoArena.Duel: return Duel;
                case DemoArena.Crossfire: return Crossfire;
                case DemoArena.Compound:
                case DemoArena.Blueprint:
                case DemoArena.Prefab:
                case DemoArena.Manhunter: return attacks ? Raiders : Garrison;
                case DemoArena.PowerGrid: return attacks ? PowerGridRaiders : PowerGridGarrison;
                case DemoArena.MechAssault: return attacks ? Mechs : MechGarrison;
                case DemoArena.Mechanitors: return attacks ? MechanitorsA : MechanitorsD;
                case DemoArena.Interior: return attacks ? DropRaiders : InteriorGuards;
            }

            var roster = new Kit[squadSize];
            for (int i = 0; i < squadSize; i++)
            {
                string weapon = CrucibleWeapons[Rand.Range(0, CrucibleWeapons.Length)];
                string armor = CrucibleArmor[Rand.Range(0, CrucibleArmor.Length)];
                bool melee = ThingDef.Named(weapon).IsMeleeWeapon;
                string utility = Rand.Range(0, 5) switch
                {
                    0 => melee ? "Apparel_ShieldBelt" : "Apparel_SmokepopBelt",
                    1 => "Apparel_SmokepopBelt",
                    2 when ModsConfig.RoyaltyActive => "Apparel_PackJump",
                    3 when ModsConfig.RoyaltyActive => "Apparel_PackBroadshield",
                    _ => null,
                };
                string psycast = ModsConfig.RoyaltyActive && Rand.Chance(0.45f) ? Psycasts.RandomElement() : null;
                string gene = ModsConfig.BiotechActive && Rand.Chance(0.55f) ? Genes.RandomElement() : null;
                roster[i] = new Kit(melee ? "SCADemoNameBrawler" : "SCADemoNameGunner", weapon, armor, utility, psycast, gene);
            }
            return roster;
        }

        internal static IntVec3 SpawnOffset(DemoArena arena, bool attacks, int i, int count)
        {
            int side = attacks ? -1 : 1;
            int x = side * 12;
            int z = i * 3 - (count - 1) * 3 / 2;
            switch (arena)
            {
                case DemoArena.Crossfire:
                    z = i == 0 ? -5 : 5;
                    break;
                case DemoArena.Compound:
                case DemoArena.MechAssault:
                    x = attacks ? -21 - i % 2 * 3 : 5 + i % 2 * 2;
                    break;
                case DemoArena.Manhunter:
                    x = attacks ? -23 - (i % 4) * 2 : 5 + i % 2 * 2;
                    z = attacks ? (i / 4) * 3 - (count / 4) * 3 / 2 : i * 3 - (count - 1) * 3 / 2;
                    break;
                case DemoArena.Crucible:
                case DemoArena.Mechanitors:
                    x = side * (13 + i % 2 * 2);
                    break;
                case DemoArena.Interior:
                    x = attacks ? -2 + i % 2 * 3 : i % 2 == 0 ? 12 : 8;
                    z = attacks ? i * 2 - 4 : i % 2 == 0 ? 3 * (i - 2) : i - 2;
                    break;
            }

            return new IntVec3(x, 0, z);
        }

        private readonly struct Kit
        {
            internal Kit(string nameKey, string weapon, string armor = null, string utility = null,
                string psycast = null, string gene = null, string mechKind = null)
            {
                NameKey = nameKey;
                Weapon = weapon;
                Armor = armor;
                Utility = utility;
                Psycast = psycast;
                Gene = gene;
                MechKind = mechKind;
            }

            internal static Kit Mech(string kind) => new Kit(null, null, mechKind: kind);
            internal string NameKey { get; }
            internal string Weapon { get; }
            internal string Armor { get; }
            internal string Utility { get; }
            internal string Psycast { get; }
            internal string Gene { get; }
            internal string MechKind { get; }
        }
    }
}
