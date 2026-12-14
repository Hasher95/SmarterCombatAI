using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Schema v4's weapon orders as Use ability rows (rwsim env/usable.cpp weapon_order_usables and ai's
    /// equip queries), for the vanilla ruleset: the switch to a weapon the pawn carries (the gear tab's
    /// drop of it, ITab_Pawn_Gear.InterfaceDrop, then the Equip order on it where the drop puts it) and
    /// the pick-up, the Equip order on a weapon lying on the map (FloatMenuOptionProvider_Equip). The
    /// player-control rules of the float menu and the gear tab are the human player's UI: a pawn the
    /// brain drives counts as the player's own.
    /// </summary>
    public static class WeaponOrders
    {
        private delegate bool PlaceSpotNear(IntVec3 center, Rot4 rot, Map map, Thing thing, bool allowStacking, out IntVec3 bestSpot,
            System.Predicate<IntVec3> extraValidator);

        // GenPlace.TryFindPlaceSpotNear: where ThingOwner.TryDrop's Near placement puts a dropped thing.
        private static readonly PlaceSpotNear FindPlaceSpotNear =
            AccessTools.MethodDelegate<PlaceSpotNear>(AccessTools.Method(typeof(GenPlace), "TryFindPlaceSpotNear"));

        /// <summary>
        /// Appends a switch for each weapon the pawn's inventory holds (inventory order), then, when a
        /// weapon lies spawned on the map, the pick-up.
        /// </summary>
        public static void Append(Pawn pawn, List<BrainUsable> output, bool ce = false)
        {
            ThingOwner<Thing> inventory = pawn.inventory?.innerContainer;
            if (inventory != null)
            {
                for (int i = 0; i < inventory.Count; i++)
                {
                    if (WeaponDescriptions.IsOrderWeapon(inventory[i]))
                    {
                        output.Add(BrainUsable.OfWeaponSwitch(inventory[i]));
                    }
                }
            }

            if (MapBuildingCache.OrderWeapons(pawn.Map).Count > 0)
            {
                output.Add(BrainUsable.OfOrder(UsableKind.Pickup));
                if (ce) output.Add(BrainUsable.OfOrder(UsableKind.PickupToInventory));
            }
        }

        // FloatMenuMakerMap.ShouldGenerateFloatMenuForPawn (downed, deathresting), Pawn.CanTakeOrder's
        // spawned and mental state rules, and the provider's SelectedPawnValid (no mechanoid).
        private static bool OrderTaker(Pawn pawn) =>
            !pawn.Dead && pawn.Spawned && !pawn.Downed && !pawn.Deathresting && !pawn.InMentalState && !pawn.RaceProps.IsMechanoid;

        /// <summary>The Equip order's checks of the pawn alone (rwsim equip_user_refusal): it takes orders and has equipment.</summary>
        public static bool PickupReady(Pawn pawn) => BrainControl.AutoEquipAllowed(pawn) && OrderTaker(pawn) && pawn.equipment != null;

        /// <summary>
        /// The Equip order on the weapon on the cell (rwsim equip_refusal): a spawned weapon with
        /// CompEquippable, then the option's checks where it lies.
        /// </summary>
        public static bool PickupLegal(Pawn pawn, IntVec3 cell) => PickupLegal(pawn, cell, null);

        internal static bool PickupLegal(Pawn pawn, IntVec3 cell, DecisionContext ctx)
        {
            Thing weapon = WeaponDescriptions.WeaponAt(pawn.Map, cell);
            if (weapon == null || !PickupReady(pawn) || !weapon.Spawned || weapon.TryGetComp<CompEquippable>() == null)
            {
                return false;
            }

            return EquipOptionLegal(pawn, weapon, weapon.Position, weapon.IsBurning(), ctx);
        }

        /// <summary>
        /// The switch (rwsim switch_weapon_refusal, vanilla): the gear tab's drop of a carried weapon
        /// that is not destroyed on drop, at the spot its Near placement finds, then the Equip
        /// option's checks for the weapon at that spot.
        /// </summary>
        public static bool SwitchLegal(Pawn pawn, Thing weapon)
        {
            if (!BrainControl.AutoEquipAllowed(pawn)) return false;
            if (CeDetector.CodeLoaded) return CeDetector.Api.CanSwitch(pawn, weapon);
            if (!OrderTaker(pawn) || pawn.equipment == null || weapon == null || !pawn.inventory.innerContainer.Contains(weapon))
            {
                return false;
            }

            if (weapon.TryGetComp<CompEquippable>() == null || weapon.def.destroyOnDrop)
            {
                return false;
            }

            if (!FindPlaceSpotNear(pawn.Position, weapon.def.defaultPlacingRot, pawn.Map, weapon, true, out IntVec3 spot, null))
            {
                return false;
            }

            return EquipOptionLegal(pawn, weapon, spot, FireUtility.ContainsStaticFire(spot, pawn.Map));
        }

        // FloatMenuOptionProvider_Equip.GetSingleOptionFor after its CompEquippable test, for the weapon at
        // the cell: violence, shooting for a ranged weapon, a path to touch it, Manipulation, no fire, the
        // quest lodger's rule, EquipmentUtility.CanEquip (biocode, no bond check), and no bonded weapon
        // already (whose option opens a dialog and equips nothing).
        private static bool EquipOptionLegal(Pawn pawn, Thing weapon, IntVec3 cell, bool burning, DecisionContext ctx = null)
        {
            if (weapon.def.IsWeapon && pawn.WorkTagIsDisabled(WorkTags.Violent))
            {
                return false;
            }

            if (weapon.def.IsRangedWeapon && pawn.WorkTagIsDisabled(WorkTags.Shooting))
            {
                return false;
            }

            bool reachable = (weapon.Spawned && ctx != null && ctx.TravelTicks(weapon.Position) >= 0);
            if (!reachable)
            {
                LocalTargetInfo target = weapon.Spawned ? new LocalTargetInfo(weapon) : new LocalTargetInfo(cell);
                reachable = MapGeometryMirror.For(pawn.Map)?.FastCanReach(pawn, target, PathEndMode.ClosestTouch,
                    TraverseParms.For(pawn, Danger.Deadly, TraverseMode.ByPawn, canBashDoors: false))
                    ?? pawn.CanReach(target, PathEndMode.ClosestTouch, Danger.Deadly);
            }

            if (!reachable || !pawn.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation))
            {
                return false;
            }

            if (burning || (pawn.IsQuestLodger() && !EquipmentUtility.QuestLodgerCanEquip(weapon, pawn)))
            {
                return false;
            }

            return EquipmentUtility.CanEquip(weapon, pawn, out _, checkBonded: false) && !EquipmentUtility.AlreadyBondedToWeapon(weapon, pawn);
        }

        /// <summary>The order's row (rwsim usable_mechanics): no warmup, range or charges; the switch shows its weapon.</summary>
        public static AbilityRowValues Row(Pawn pawn, BrainUsable usable)
        {
            var values = new AbilityRowValues();
            if (usable.Kind == UsableKind.SwitchWeapon)
            {
                values.Ready = SwitchLegal(pawn, usable.Weapon);
                values.TargetMode = TargetMode.Self;
                values.IsWeaponSwitch = true;
                values.Weapon = WeaponDescriptions.Describe(usable.Weapon);
            }
            else
            {
                bool inventory = usable.Kind == UsableKind.PickupToInventory;
                values.Ready = BrainControl.AutoEquipAllowed(pawn)
                    && (inventory ? CeDetector.Api.PickupReady(pawn) : PickupReady(pawn));
                values.TargetMode = TargetMode.Cell;
                values.IsWeaponPickup = !inventory;
                values.IsPickupToInventory = inventory;
            }

            return values;
        }
    }
}
