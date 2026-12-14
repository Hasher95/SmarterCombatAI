using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// The ability rows, the ability cells their targets need, and the Use ability part of the action
    /// mask (rwsim env/mask.cpp build_ability_rows). The pawn's usables are <see cref="Usables"/>'
    /// (abilities, packs, drugs) and, in schemas v4 and v4_ce, the drafted orders and the weapon orders;
    /// each row's legal first targets (the pawn itself, a teammate row, an enemy row, an ability cell
    /// row) and, for a dual-target row, its destinations are the usable's own legality query. The rows
    /// are those with a legal use first, then the available, then the rest, the first eight. A pawn that
    /// cannot act has none; a stunned pawn's rows show and its uses stay masked. Made once per schema
    /// with the observation builder; reused.
    /// </summary>
    internal sealed class AbilityRowStage
    {
        private const int MaxTargets = 64;

        private readonly AbilityFields fields;
        private readonly AbilityCellStage cells;
        private readonly List<BrainUsable> usables = new List<BrainUsable>(16);
        private readonly List<AbilityRowValues> values = new List<AbilityRowValues>(16);
        private readonly List<bool> dual = new List<bool>(16);
        private readonly List<bool> ready = new List<bool>(16);
        private readonly List<bool> priority = new List<bool>(16);
        private readonly List<bool> legal = new List<bool>(16);
        private readonly List<ulong> firstTargets = new List<ulong>(16);
        private readonly List<uint> destinations = new List<uint>(16);
        private readonly List<int> order = new List<int>(8);
        private readonly LocalTargetInfo[] slotTargets = new LocalTargetInfo[MaxTargets];
        private readonly uint[] allowed = new uint[MaxTargets];
        private readonly bool[] chosen = new bool[MaxTargets];
        private int selfSlot;
        private int teammateFirst;
        private int teammateEnd;
        private int enemyFirst;
        private int cellFirst;
        private int cellEnd;
        private int slotCount;

        public AbilityRowStage(SchemaBinding binding, SightCache sight)
        {
            fields = new AbilityFields(binding);
            cells = new AbilityCellStage(binding, sight);
        }

        /// <summary>Fills the ability rows, the ability cells and the Use ability part of the mask with its kind flag.</summary>
        public void Build(ObservationBuilder builder)
        {
            DecisionContext context = builder.Context;
            ObservationFrame frame = builder.Frame;
            Pawn pawn = context.Pawn;
            ActionLayout layout = frame.Schema.Actions;
            if (!context.CanAct || !layout.HasAbilities)
            {
                return;
            }

            Usables.Enumerate(pawn, builder.UsableSet, usables);
            if (builder.UsesCombatExtended) CeDetector.Api.AppendAmmoOrders(pawn, usables);
            if (builder.UsableSet == UsableSet.V4)
            {
                DraftedOrders.Append(pawn, context.Teammates, usables);
                if (BrainControl.AutoEquipAllowed(pawn))
                {
                    WeaponOrders.Append(pawn, usables, builder.UsesCombatExtended);
                }
            }

            DutyControl dutyControl = ControlTable.ForPawn(pawn);
            if (builder.SupportsManning)
            {
                if (MountOrders.Ready(pawn, UsableKind.TargetTurret))
                {
                    usables.Add(BrainUsable.OfOrder(UsableKind.TargetTurret));
                }

                if (dutyControl.AllowManTurret)
                {
                    usables.Add(BrainUsable.OfOrder(UsableKind.ManTurret));
                }
            }

            if (builder.SupportsGear && BrainControl.AutoEquipAllowed(pawn))
            {
                GearOrders.Append(pawn, usables);
            }

            if (usables.Count == 0)
            {
                return;
            }

            values.Clear();
            dual.Clear();
            ready.Clear();
            priority.Clear();
            var needs = new AbilityCellNeeds();
            for (int i = 0; i < usables.Count; i++)
            {
                BrainUsable usable = usables[i];
                AbilityRowValues row = RowOf(pawn, usable);
                bool isDual = usable.Kind == UsableKind.Carry || (usable.Kind == UsableKind.Ability && UsableQueries.NeedsDestination(usable.Ability));
                if (row.TargetMode == TargetMode.Cell || row.TargetMode == TargetMode.DualPawnToCell)
                {
                    needs.Add(row.Effects, row.EffectRadius, row.Range, isDual, row.IsWeaponPickup || row.IsPickupToInventory,
                        row.IsManTurret, row.IsTargetTurret, row.IsWearApparel || row.IsUseOutfitStand);
                }

                values.Add(row);
                dual.Add(isDual);
                ready.Add(row.Ready);
                priority.Add(row.IsManTurret || row.IsTargetTurret || row.IsWearApparel || row.IsUseOutfitStand);
            }

            cells.Build(builder, needs);
            MapSlots(layout, pawn, frame);
            bool canUse = !ActionMasks.Stunned(pawn);
            legal.Clear();
            firstTargets.Clear();
            destinations.Clear();
            for (int i = 0; i < usables.Count; i++)
            {
                ulong targets = 0;
                uint ends = 0;
                if (canUse && values[i].Ready)
                {
                    if (dual[i])
                    {
                        DualUses(pawn, usables[i], frame, context, out targets, out ends);
                    }
                    else
                    {
                        targets = Uses(pawn, usables[i], values[i].TargetMode, dutyControl, context);
                    }
                }

                legal.Add(targets != 0);
                firstTargets.Add(targets);
                destinations.Add(ends);
            }

            UseAbilityMask.OrderRows(legal, ready, priority, frame.Abilities.Capacity, order);
            byte[] mask = frame.ActionMask;
            bool any = false;
            for (int r = 0; r < order.Count; r++)
            {
                int i = order[r];
                int row = frame.Abilities.Add(usables[i]);
                AbilityRowValues rowValues = values[i];
                rowValues.HasLegalUse = legal[i];
                fields.Write(frame.Abilities.Writer(row), rowValues);
                if (!legal[i])
                {
                    continue;
                }

                any = true;
                mask[layout.AbilityOffset + row] = 1;
                for (int slot = 0; slot < layout.AbilityTarget1Size && slot < MaxTargets; slot++)
                {
                    if ((firstTargets[i] & (1UL << slot)) != 0)
                    {
                        mask[layout.AbilityTarget1Offset + row * layout.AbilityTarget1Size + slot] = 1;
                    }
                }

                for (int c = 0; c < layout.AbilityTarget2Size && c < 32; c++)
                {
                    if ((destinations[i] & (1u << c)) != 0)
                    {
                        mask[layout.AbilityTarget2Offset + row * layout.AbilityTarget2Size + c] = 1;
                    }
                }
            }

            mask[ActionKinds.MaskIndex(layout, ActionKind.UseAbility)] = any ? (byte)1 : (byte)0;
        }

        private static AbilityRowValues RowOf(Pawn pawn, BrainUsable usable)
        {
            switch (usable.Kind)
            {
                case UsableKind.Reload:
                case UsableKind.SwitchAmmo:
                    return CeDetector.Api.AmmoRow(pawn, usable);
                case UsableKind.FieldTend:
                case UsableKind.BeatFire:
                case UsableKind.Carry:
                    return DraftedOrders.Row(pawn, usable.Kind);
                case UsableKind.SwitchWeapon:
                case UsableKind.Pickup:
                case UsableKind.PickupToInventory:
                    return WeaponOrders.Row(pawn, usable);
                case UsableKind.ManTurret:
                case UsableKind.TargetTurret:
                    return MountOrders.Row(pawn, usable.Kind);
                case UsableKind.WearApparel:
                case UsableKind.UseOutfitStand:
                    return GearOrders.Row(pawn, usable.Kind);
                default:
                    return UsableQueries.Row(pawn, usable, Usables.IsReady(pawn, usable));
            }
        }

        // The target of each first-target slot, by the schema's ability_target1_slots: the pawn itself,
        // the teammate rows, the enemy rows and the ability cell rows; invalid for an empty row.
        private void MapSlots(ActionLayout layout, Pawn pawn, ObservationFrame frame)
        {
            slotCount = Math.Min(layout.AbilityTarget1Size, MaxTargets);
            for (int i = 0; i < MaxTargets; i++)
            {
                slotTargets[i] = LocalTargetInfo.Invalid;
            }

            selfSlot = -1;
            teammateFirst = teammateEnd = enemyFirst = cellFirst = cellEnd = 0;
            foreach (TargetSlotRange range in layout.AbilityTarget1Slots)
            {
                int end = Math.Min(range.FirstSlot + range.Rows, slotCount);
                for (int slot = range.FirstSlot; slot < end; slot++)
                {
                    int row = slot - range.FirstSlot;
                    slotTargets[slot] = frame.Target(range.Family, row);
                }

                switch (range.Family)
                {
                    case "self":
                        selfSlot = range.FirstSlot;
                        break;
                    case "teammate":
                        teammateFirst = range.FirstSlot;
                        teammateEnd = end;
                        break;
                    case "enemy":
                        enemyFirst = range.FirstSlot;
                        break;
                    case "ability_cell":
                        cellFirst = range.FirstSlot;
                        cellEnd = end;
                        break;
                }
            }
        }

        // The first-target slots a usable's query is asked about (rwsim mask.cpp first_target_slots): the
        // field tend the pawn itself and its teammate rows; beating a fire and carrying the teammate rows;
        // a pick-up, ManTurret, Wear or outfit swap the ability cell rows; TargetTurret the enemy and ability cell rows;
        // a usable without a target the self slot; any other every slot.
        private void SlotRange(UsableKind kind, TargetMode mode, out int first, out int end)
        {
            switch (kind)
            {
                case UsableKind.FieldTend:
                    first = selfSlot >= 0 ? Math.Min(selfSlot, teammateFirst) : teammateFirst;
                    end = teammateEnd;
                    return;
                case UsableKind.BeatFire:
                case UsableKind.Carry:
                    first = teammateFirst;
                    end = teammateEnd;
                    return;
                case UsableKind.Pickup:
                case UsableKind.PickupToInventory:
                case UsableKind.ManTurret:
                case UsableKind.WearApparel:
                case UsableKind.UseOutfitStand:
                    first = cellFirst;
                    end = cellEnd;
                    return;
                case UsableKind.TargetTurret:
                    first = enemyFirst;
                    end = cellEnd;
                    return;
                default:
                    first = mode == TargetMode.Self ? Math.Max(selfSlot, 0) : 0;
                    end = mode == TargetMode.Self ? selfSlot + 1 : slotCount;
                    return;
            }
        }

        private ulong Uses(Pawn pawn, BrainUsable usable, TargetMode mode, DutyControl dutyControl, DecisionContext context)
        {
            SlotRange(usable.Kind, mode, out int first, out int end);
            ulong targets = 0;
            for (int slot = first; slot < end; slot++)
            {
                LocalTargetInfo target = slotTargets[slot];
                if (!target.IsValid)
                {
                    continue;
                }

                if (usable.Kind == UsableKind.ManTurret)
                {
                    Building_Turret turret = dutyControl.AllowManTurret ? MountOrders.MannableAt(pawn, target.Cell) : null;
                    if (turret == null || !dutyControl.AreaContains(turret.InteractionCell))
                    {
                        continue;
                    }
                }

                if (Legal(pawn, usable, target, context))
                {
                    targets |= 1UL << slot;
                }
            }

            return targets;
        }

        // A dual-target usable (rwsim mask.cpp legal_uses): each first target the query accepts up to its
        // destination, the destinations it accepts with that target, then the one destination set the
        // mask can hold (UseAbilityMask.ChooseDestinations).
        private void DualUses(Pawn pawn, BrainUsable usable, ObservationFrame frame, DecisionContext context, out ulong targets, out uint ends)
        {
            SlotRange(usable.Kind, TargetMode.DualPawnToCell, out int first, out int end);
            Array.Clear(allowed, 0, allowed.Length);
            int cellCount = Math.Min(frame.AbilityCells.Count, 32);
            uint carryCells = 0;
            if (usable.Kind == UsableKind.Carry)
            {
                // The drafted move's checks read no takee: one pass over the cells serves every takee.
                for (int c = 0; c < cellCount; c++)
                {
                    if (DraftedOrders.CarryDestinationLegal(pawn, frame.AbilityCells[c]))
                    {
                        carryCells |= 1u << c;
                    }
                }
            }

            for (int slot = first; slot < end; slot++)
            {
                LocalTargetInfo target = slotTargets[slot];
                if (!target.IsValid)
                {
                    continue;
                }

                if (usable.Kind == UsableKind.Carry)
                {
                    if (target.Thing is Pawn takee && DraftedOrders.CarryTakeeLegal(pawn, takee, context))
                    {
                        allowed[slot] = carryCells;
                    }

                    continue;
                }

                if (!UsableQueries.TargetLegal(pawn, usable, target))
                {
                    continue;
                }

                for (int c = 0; c < cellCount; c++)
                {
                    if (UsableQueries.DestinationLegal(pawn, usable.Ability, target, frame.AbilityCells[c]))
                    {
                        allowed[slot] |= 1u << c;
                    }
                }
            }

            targets = 0;
            if (!UseAbilityMask.ChooseDestinations(allowed, chosen, out ends))
            {
                return;
            }

            for (int slot = 0; slot < MaxTargets; slot++)
            {
                if (chosen[slot])
                {
                    targets |= 1UL << slot;
                }
            }
        }

        // The usable's own legality query at a first target (rwsim usable_legal), past its user's checks.
        private static bool Legal(Pawn pawn, BrainUsable usable, LocalTargetInfo target, DecisionContext context)
        {
            switch (usable.Kind)
            {
                case UsableKind.FieldTend: return target.Thing is Pawn patient && DraftedOrders.FieldTendLegal(pawn, patient, context);
                case UsableKind.BeatFire: return target.Thing is Pawn burning && DraftedOrders.BeatFireLegal(pawn, burning, context);
                case UsableKind.Reload:
                case UsableKind.SwitchAmmo: return target.Thing == pawn && CeDetector.Api.AmmoReady(pawn, usable);
                case UsableKind.SwitchWeapon: return target.Thing == pawn && WeaponOrders.SwitchLegal(pawn, usable.Weapon);
                case UsableKind.Pickup: return !target.HasThing && WeaponOrders.PickupLegal(pawn, target.Cell, context);
                case UsableKind.PickupToInventory:
                    return !target.HasThing && CeDetector.Api.CanPickup(pawn, WeaponDescriptions.WeaponAt(pawn.Map, target.Cell));
                case UsableKind.ManTurret: return MountOrders.ManTurretLegal(pawn, target);
                case UsableKind.TargetTurret: return MountOrders.TargetTurretLegal(pawn, target);
                case UsableKind.WearApparel: return !target.HasThing && GearOrders.WearLegal(pawn, target.Cell, context);
                case UsableKind.UseOutfitStand: return !target.HasThing && GearOrders.SwapLegal(pawn, target.Cell, context);
                default: return UsableQueries.TargetLegal(pawn, usable, target);
            }
        }
    }
}
