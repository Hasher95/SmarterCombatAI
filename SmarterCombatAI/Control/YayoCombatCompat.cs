using System;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace SmarterCombatAI.Control
{
    /// <summary>
    /// Optional reflection bridge for Yayo's Combat 3 (and its Addon): allows undrafted player
    /// colonists driven by Smarter Combat AI to auto-reload ammo-bearing weapons during combat,
    /// since Yayo's <c>Pawn_Tick</c> patch skips undrafted player-faction pawns.
    /// </summary>
    internal static class YayoCombatCompat
    {
        private static bool initialized;
        private static FieldInfo ammoField;
        private static Action<CompApparelReloadable> tryAutoReload;

        private static void EnsureInitialized()
        {
            if (initialized)
            {
                return;
            }

            initialized = true;
            try
            {
                Type coreType = AccessTools.TypeByName("yayoCombat.YayoCombatCore");
                MethodInfo reloadMethod = AccessTools.Method("yayoCombat.reloadUtility:TryAutoReload", new[] { typeof(CompApparelReloadable) });
                if (coreType == null || reloadMethod == null)
                {
                    return;
                }

                ammoField = AccessTools.Field(coreType, "ammo");
                if (ammoField == null || ammoField.FieldType != typeof(bool))
                {
                    ammoField = null;
                    return;
                }

                tryAutoReload = (Action<CompApparelReloadable>)Delegate.CreateDelegate(typeof(Action<CompApparelReloadable>), reloadMethod);
            }
            catch (Exception e)
            {
                Log.WarningOnce("[SmarterCombatAI] Could not bind Yayo's Combat 3 auto-reload bridge: " + e.Message, 0x5CA0C03);
                ammoField = null;
                tryAutoReload = null;
            }
        }

        internal static void TryAutoReloadForControlled(Pawn pawn)
        {
            if (pawn == null || pawn.Drafted || pawn.Faction?.IsPlayer != true
                || !pawn.Spawned || pawn.Dead || pawn.Downed || pawn.equipment == null)
            {
                return;
            }

            EnsureInitialized();
            if (ammoField == null || tryAutoReload == null)
            {
                return;
            }

            if (!(ammoField.GetValue(null) is bool ammoEnabled) || !ammoEnabled)
            {
                return;
            }

            JobDef jobDef = pawn.CurJobDef;
            if (jobDef == JobDefOf.Reload)
            {
                return;
            }

            if (jobDef != JobDefOf.Wait_Combat && jobDef != JobDefOf.AttackStatic
                && jobDef != JobDefOf.AttackMelee && jobDef?.defName != "CM_FightInPlace")
            {
                return;
            }

            var equipment = pawn.equipment.AllEquipmentListForReading;
            for (int i = 0; i < equipment.Count; i++)
            {
                CompApparelReloadable reloadable = equipment[i].TryGetComp<CompApparelReloadable>();
                if (reloadable == null || reloadable.RemainingCharges > 0)
                {
                    continue;
                }

                BrainDirector.PushBrainOrder();
                try
                {
                    tryAutoReload(reloadable);
                }
                finally
                {
                    BrainDirector.PopBrainOrder();
                }

                break;
            }
        }
    }
}
