using System;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Control;
using Verse;

namespace SmarterCombatAI.Interface
{
    internal static class TacticalLabels
    {
        private const int RecentUseDisplayTicks = 58;

        internal static string TierName(TierPreset preset) => preset switch
        {
            TierPreset.Low => "SCALow".Translate(),
            TierPreset.Medium => "SCAMedium".Translate(),
            TierPreset.High => "SCAHigh".Translate(),
            TierPreset.Unshackled => "SCAUnshackled".Translate(),
            _ => throw new ArgumentOutOfRangeException(nameof(preset))
        };

        internal static string Intent(Pawn pawn, BrainPawnState state, TacticalControl control, int now, out string equipment)
        {
            equipment = null;
            if (control == TacticalControl.Downed)
                return "SCAUnable".Translate();
            if (control == TacticalControl.Idle)
                return "SCAWaitingContact".Translate();
            if (CeDetector.Api?.Reloading(pawn) == true)
            {
                string ammo = CeDetector.Api.SelectedAmmo(pawn)?.label;
                return ammo == null ? "SCAReloading".Translate() : "SCAReloadingAmmo".Translate(ammo);
            }
            if (control != TacticalControl.Active)
                return pawn.CurJob?.GetReport(pawn).CapitalizeFirst() ?? "SCAHolding".Translate();

            if (state.RecentUseTick >= 0 && state.RecentUseTick >= state.Intent.ChangedTick
                && now - state.RecentUseTick < RecentUseDisplayTicks)
                return Option(state.RecentUse, pawn, true);
            if (state.IntentFailed || state.Intent.Kind == IntentKind.Idle)
                return "SCAHolding".Translate();

            switch (state.Intent.Kind)
            {
                case IntentKind.Move: return Option(BrainDecision.Move(state.Intent.Target.Cell), pawn, true);
                case IntentKind.Attack:
                    equipment = state.Intent.Verb?.EquipmentSource?.LabelShort;
                    return Option(BrainDecision.Attack(state.Intent.Target, state.Intent.Verb), pawn, true);
                case IntentKind.ManTurret:
                    string mount = state.Intent.Target.HasThing ? state.Intent.Target.Thing.LabelShort : "SCAEmplacement".Translate();
                    return "SCAManning".Translate(mount);
                default: return "SCAWatching".Translate();
            }
        }

        internal static string Option(BrainDecision decision, Pawn pawn, bool inProgress = false)
        {
            switch (decision.Kind)
            {
                case ActionKind.Continue:
                    return "SCAContinueAction".Translate();
                case ActionKind.Idle:
                    return "SCAHold".Translate();
                case ActionKind.Move:
                    string cover = CoverAt(decision.Cell, pawn);
                    if (cover == null)
                        return (inProgress ? "SCARepositioning" : "SCARepositionOpen").Translate();
                    return (inProgress ? "SCAMovingTo" : "SCARepositionTo").Translate(cover);
                case ActionKind.Attack:
                    string target = Target(decision.Target, pawn);
                    if (inProgress)
                        return "SCAEngaging".Translate(target);
                    if (decision.Verb?.verbProps.IsMeleeAttack == true)
                        return "SCAStrike".Translate(target);

                    Thing weapon = decision.Verb?.EquipmentSource;
                    bool grenade = weapon?.def.defName.StartsWith("Weapon_Grenade", StringComparison.Ordinal) == true;
                    return (grenade ? "SCAThrow" : "SCAShoot").Translate(target);
                case ActionKind.UseAbility:
                    return Use(decision, pawn, inProgress);
                default:
                    return "SCAAssessing".Translate();
            }
        }

        private static string Use(BrainDecision decision, Pawn pawn, bool inProgress)
        {
            BrainUsable usable = decision.Usable;
            switch (usable.Kind)
            {
                case UsableKind.Reload:
                    return (inProgress ? "SCAReloading" : "SCAReload").Translate();
                case UsableKind.SwitchAmmo:
                    string ammo = usable.Ammo?.label ?? "SCADifferentAmmo".Translate();
                    return (inProgress ? "SCALoading" : "SCALoad").Translate(ammo);
                case UsableKind.Ability:
                    string ability = usable.Ability?.def?.label ?? "SCAAbility".Translate();
                    if (decision.Destination.IsValid)
                    {
                        string destination = CoverAt(decision.Destination.Cell, pawn) ?? "SCANewPosition".Translate();
                        return (inProgress ? "SCACastingTo" : "SCACastTo").Translate(ability, destination);
                    }
                    if (decision.Target.Thing == pawn)
                        return (inProgress ? "SCACasting" : "SCACast").Translate(ability);
                    return (inProgress ? "SCACastingAt" : "SCACastAt").Translate(ability, Target(decision.Target, pawn));
                case UsableKind.Pack:
                    string pack = usable.Verb?.EquipmentSource?.LabelShort ?? "SCAUtilityPack".Translate();
                    return (inProgress ? "SCAUsing" : "SCAUse").Translate(pack);
                case UsableKind.Drug:
                    string drug = usable.Drug?.label ?? "SCACombatDrug".Translate();
                    return (inProgress ? "SCATaking" : "SCATake").Translate(drug);
                case UsableKind.SwitchWeapon:
                    string weapon = usable.Weapon?.LabelShort ?? "SCAWeapon".Translate();
                    return (inProgress ? "SCAEquipping" : "SCAEquip").Translate(weapon);
                case UsableKind.FieldTend:
                    return (inProgress ? "SCATending" : "SCATend").Translate(Target(decision.Target, pawn));
                case UsableKind.BeatFire:
                    return (inProgress ? "SCAPuttingOut" : "SCAPutOut").Translate(Target(decision.Target, pawn));
                case UsableKind.Carry:
                    return (inProgress ? "SCACarrying" : "SCACarry").Translate(Target(decision.Target, pawn));
                case UsableKind.ManTurret:
                    return (inProgress ? "SCAManning" : "SCAMan").Translate(Target(decision.Target, pawn));
                case UsableKind.TargetTurret:
                    return (inProgress ? "SCADirecting" : "SCADirect").Translate(Target(decision.Target, pawn));
                case UsableKind.WearApparel:
                    return (inProgress ? "SCASuitingUp" : "SCASuitUp").Translate(Target(decision.Target, pawn));
                case UsableKind.UseOutfitStand:
                    return (inProgress ? "SCASwapping" : "SCASwap").Translate(Target(decision.Target, pawn));
                case UsableKind.Pickup:
                case UsableKind.PickupToInventory:
                    return (inProgress ? "SCAPickingUp" : "SCAPickUp").Translate();
                default:
                    return "SCAAssessing".Translate();
            }
        }

        private static string Target(LocalTargetInfo target, Pawn pawn)
        {
            if (!InspectionActions.IsVisible(target, pawn.MapHeld))
                return "SCAUnknownTarget".Translate();
            return target.HasThing ? target.Thing.LabelShort : CoverAt(target.Cell, pawn) ?? "SCATargetCell".Translate();
        }

        private static string CoverAt(IntVec3 cell, Pawn pawn)
        {
            Map map = pawn.MapHeld;
            if (map == null || !cell.InBounds(map) || cell.Fogged(map))
                return null;

            Thing strongest = null;
            float score = 0f;
            foreach (IntVec3 direction in GenAdj.CardinalDirections)
            {
                IntVec3 next = cell + direction;
                if (!next.InBounds(map) || next.Fogged(map))
                    continue;
                Thing cover = next.GetCover(map);
                float coverScore = cover?.BaseBlockChance() ?? 0f;
                if (coverScore > score)
                {
                    strongest = cover;
                    score = coverScore;
                }
            }
            return strongest?.def.label;
        }
    }
}
