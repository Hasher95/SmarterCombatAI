using System;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Control
{
    /// <summary>
    /// Optional reflection bridge for Actual Sidearm Slot (SEB.ActualSidearmSlot): allows undrafted
    /// player colonists driven by Smarter Combat AI to auto-draw a melee sidearm when an enemy closes
    /// into melee range and switch back to their ranged primary once melee threats clear.
    /// Does not touch CompSidearmSlot's private autoDrawn flag so Actual Sidearm Slot never immediately
    /// reverts the swap while the colonist is undrafted.
    /// </summary>
    internal static class SidearmSlotCompat
    {
        private const float CloseTargetingDistSq = 2.2f * 2.2f;
        private const float MeleeThreatDistSq = 2.5f * 2.5f;
        private const float HysteresisDistSq = 3.5f * 3.5f;

        private static bool initialized;
        private static bool available;
        private static FieldInfo settingsField;
        private static FieldInfo autoSwapField;
        private static PropertyInfo swapBackDelayProp;
        private static MethodInfo slotMethod;
        private static PropertyInfo sidearmProp;
        private static MethodInfo trySwapMethod;

        private static void EnsureInitialized()
        {
            if (initialized)
            {
                return;
            }

            initialized = true;
            try
            {
                Type modType = AccessTools.TypeByName("SEB.SidearmSlot.SidearmSlotMod");
                Type settingsType = AccessTools.TypeByName("SEB.SidearmSlot.SidearmSlotSettings");
                Type utilType = AccessTools.TypeByName("SEB.SidearmSlot.Util");
                Type compType = AccessTools.TypeByName("SEB.SidearmSlot.CompSidearmSlot");
                if (modType == null || settingsType == null || utilType == null || compType == null)
                {
                    return;
                }

                settingsField = AccessTools.Field(modType, "Settings");
                autoSwapField = AccessTools.Field(settingsType, "autoSwapMelee");
                swapBackDelayProp = AccessTools.Property(settingsType, "SwapBackDelayTicks");
                slotMethod = AccessTools.Method(utilType, "Slot", new[] { typeof(Pawn) });
                sidearmProp = AccessTools.Property(compType, "Sidearm");
                trySwapMethod = AccessTools.Method(compType, "TrySwap", new[] { typeof(string).MakeByRefType() });

                available = settingsField != null
                    && autoSwapField != null
                    && autoSwapField.FieldType == typeof(bool)
                    && swapBackDelayProp != null
                    && swapBackDelayProp.PropertyType == typeof(int)
                    && slotMethod != null
                    && sidearmProp != null
                    && trySwapMethod != null;
            }
            catch (Exception e)
            {
                Log.WarningOnce("[SmarterCombatAI] Could not bind Actual Sidearm Slot bridge: " + e.Message, 0x5CA0C04);
                available = false;
            }
        }

        internal static void TickForControlled(BrainPawnState state, int tick)
        {
            EnsureInitialized();
            if (!available || state == null || state.ShelteredWorkActive || state.GearJobId >= 0)
            {
                return;
            }

            Pawn pawn = state.Pawn;
            if (pawn == null || pawn.Drafted || pawn.Faction?.IsPlayer != true
                || !pawn.Spawned || pawn.Dead || pawn.Downed || pawn.InMentalState
                || pawn.equipment == null || pawn.Map == null)
            {
                return;
            }

            if (!TryGetSettings(out bool autoSwapEnabled, out int swapBackDelayTicks) || !autoSwapEnabled)
            {
                return;
            }

            object comp = slotMethod.Invoke(null, new object[] { pawn });
            if (comp == null)
            {
                return;
            }

            ThingWithComps sidearm = sidearmProp.GetValue(comp) as ThingWithComps;
            if (state.SidearmAutoSwapped && (sidearm == null || !sidearm.def.IsRangedWeapon))
            {
                state.SidearmAutoSwapped = false;
                state.SidearmLastThreatTick = -1;
                return;
            }

            ThingWithComps primary = pawn.equipment.Primary;
            bool primaryIsMelee = primary != null && primary.def.IsMeleeWeapon;
            bool primaryIsRanged = primary != null && primary.def.IsRangedWeapon;
            bool sidearmIsMelee = sidearm != null && sidearm.def.IsMeleeWeapon;
            bool sidearmIsRanged = sidearm != null && sidearm.def.IsRangedWeapon;

            if (!state.SidearmAutoSwapped && (primaryIsMelee || !sidearmIsMelee))
            {
                return;
            }

            bool closeMeleeThreat = HasCloseMeleeThreat(pawn, out bool hysteresisMeleeThreat);
            if (state.SidearmAutoSwapped && hysteresisMeleeThreat)
            {
                state.SidearmLastThreatTick = tick;
            }

            SidearmSwapAction action = SidearmSwapPolicy.Evaluate(
                state.SidearmAutoSwapped,
                primaryIsMelee,
                primaryIsRanged,
                sidearmIsMelee,
                sidearmIsRanged,
                closeMeleeThreat,
                hysteresisMeleeThreat,
                tick,
                state.SidearmLastThreatTick,
                swapBackDelayTicks);

            if (action == SidearmSwapAction.DrawMelee)
            {
                if (TrySwapWrapped(comp))
                {
                    state.SidearmAutoSwapped = true;
                    state.SidearmLastThreatTick = tick;
                    Actuator.FailIntent(state);
                    BrainDirector.NotifyEvent(pawn, DecisionEvent.GearDone);
                }
            }
            else if (action == SidearmSwapAction.RestoreRanged)
            {
                if (TrySwapWrapped(comp))
                {
                    state.SidearmAutoSwapped = false;
                    state.SidearmLastThreatTick = -1;
                    Actuator.FailIntent(state);
                    BrainDirector.NotifyEvent(pawn, DecisionEvent.GearDone);
                }
            }
        }

        internal static void TrySwapBackOnRelease(BrainPawnState state)
        {
            if (state == null || !state.SidearmAutoSwapped)
            {
                return;
            }

            try
            {
                EnsureInitialized();
                if (!available)
                {
                    return;
                }

                Pawn pawn = state.Pawn;
                if (pawn == null || pawn.Drafted || pawn.Faction?.IsPlayer != true
                    || !pawn.Spawned || pawn.Dead || pawn.Downed || pawn.equipment == null || pawn.Map == null)
                {
                    return;
                }

                if (!TryGetSettings(out bool autoSwapEnabled, out _) || !autoSwapEnabled)
                {
                    return;
                }

                if (HasCloseMeleeThreat(pawn, out _))
                {
                    return;
                }

                object comp = slotMethod.Invoke(null, new object[] { pawn });
                if (comp == null)
                {
                    return;
                }

                ThingWithComps sidearm = sidearmProp.GetValue(comp) as ThingWithComps;
                ThingWithComps primary = pawn.equipment.Primary;
                if (sidearm != null && sidearm.def.IsRangedWeapon && (primary == null || !primary.def.IsRangedWeapon))
                {
                    TrySwapWrapped(comp);
                }
            }
            finally
            {
                state.SidearmAutoSwapped = false;
                state.SidearmLastThreatTick = -1;
            }
        }

        private static bool TryGetSettings(out bool autoSwapEnabled, out int swapBackDelayTicks)
        {
            autoSwapEnabled = false;
            swapBackDelayTicks = 0;
            object settings = settingsField.GetValue(null);
            if (settings == null)
            {
                return false;
            }

            autoSwapEnabled = autoSwapField.GetValue(settings) is bool enabled && enabled;
            swapBackDelayTicks = swapBackDelayProp.GetValue(settings) is int delay ? delay : 0;
            return true;
        }

        private static bool TrySwapWrapped(object comp)
        {
            BrainDirector.PushBrainOrder();
            try
            {
                object[] args = new object[] { null };
                return trySwapMethod.Invoke(comp, args) is bool swapped && swapped;
            }
            finally
            {
                BrainDirector.PopBrainOrder();
            }
        }

        private static bool HasCloseMeleeThreat(Pawn pawn, out bool hysteresisMeleeThreat)
        {
            hysteresisMeleeThreat = false;
            Map map = pawn.Map;
            Faction faction = pawn.Faction;
            if (map == null || faction == null)
            {
                return false;
            }

            IntVec3 pos = pawn.Position;
            Pawn meleeThreat = pawn.mindState?.meleeThreat;
            if (meleeThreat != null && meleeThreat.Spawned && !meleeThreat.Dead && !meleeThreat.Downed
                && meleeThreat.Map == map && meleeThreat.HostileTo(pawn))
            {
                int distSq = (meleeThreat.Position - pos).LengthHorizontalSquared;
                if (distSq <= MeleeThreatDistSq)
                {
                    hysteresisMeleeThreat = true;
                    return true;
                }

                if (distSq <= HysteresisDistSq)
                {
                    hysteresisMeleeThreat = true;
                }
            }

            foreach (IAttackTarget target in map.attackTargetsCache.TargetsHostileToFaction(faction))
            {
                if (!(target.Thing is Pawn other) || !other.Spawned || other.Dead || other.Downed
                    || other.Map != map || !GenHostility.IsActiveThreatTo(target, faction))
                {
                    continue;
                }

                if (other.Position.AdjacentTo8WayOrInside(pos))
                {
                    hysteresisMeleeThreat = true;
                    return true;
                }

                int distSq = (other.Position - pos).LengthHorizontalSquared;
                if (distSq <= CloseTargetingDistSq && CombatSense.Targets(other, pawn))
                {
                    hysteresisMeleeThreat = true;
                    return true;
                }

                if (distSq <= HysteresisDistSq)
                {
                    hysteresisMeleeThreat = true;
                }
            }

            return false;
        }
    }
}
