using SmarterCombatAI.Replay;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Observation;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace SmarterCombatAI.Control
{
    /// <summary>Applies the mod's Harmony patches once the game has loaded its defs.</summary>
    [StaticConstructorOnStartup]
    internal static class HarmonyPatches
    {
        internal const string PawnIntervals = "smartercombatai.replay.intervals";
        private static readonly Harmony Core = new Harmony("smartercombatai.core");
        private static bool recordingIntervals;

        static HarmonyPatches()
        {
            Core.PatchAllUncategorized(typeof(HarmonyPatches).Assembly);
            PatchFreeWillCompat(Core);
        }

        // Thing.DoTick runs for every ticking thing. Leave it alone outside recording.
        internal static void SetRecordingIntervals(bool enabled)
        {
            if (recordingIntervals == enabled)
                return;

            var assembly = typeof(HarmonyPatches).Assembly;
            if (enabled)
                Core.PatchCategory(assembly, PawnIntervals);
            else
                Core.UnpatchCategory(assembly, PawnIntervals);

            recordingIntervals = enabled;
        }

        // Prevent Free-ish Will from treating Smarter Combat AI's internal orders as manual player overrides.
        private static void PatchFreeWillCompat(Harmony harmony)
        {
            var target = AccessTools.Method("FreeWill.FreeWill_WorldComponent:FreeWillOverride");
            if (target == null)
            {
                return;
            }

            var prefix = AccessTools.Method(typeof(HarmonyPatches), nameof(FreeWillOverridePrefix));
            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
        }

        private static bool FreeWillOverridePrefix() => !BrainDirector.IsIssuingBrainOrder;
    }

    // Jobs from a tagged subtree save the main tree's name. RimWorld's normal
    // lookup only walks physical children, so it misses our tagged job giver.
    [HarmonyPatch(typeof(ThinkTreeDef), nameof(ThinkTreeDef.TryGetThinkNodeWithSaveKey))]
    internal static class Patch_CombatJobSource
    {
        private static void Postfix(ThinkTreeDef __instance, int key, ref ThinkNode outNode, ref bool __result)
        {
            if (__result || key == -1 || !ThinkNode_ConditionalBrainControlled.Supports(__instance))
                return;

            ThinkTreeDef combat = DefDatabase<ThinkTreeDef>.GetNamed("SCA_BrainControl");
            foreach (ThinkNode node in combat.thinkRoot.ChildrenRecursive)
            {
                if (node is JobGiver_BrainIntent && node.UniqueSaveKey == key)
                {
                    outNode = node;
                    __result = true;
                    return;
                }
            }
        }
    }

    // Idle is a deliberate decision to hold fire. Leave ordinary waits alone.
    [HarmonyPatch(typeof(JobDriver_Wait), "CheckForAutoAttack")]
    internal static class Patch_JobDriverWait_CheckForAutoAttack
    {
        private static bool Prefix(JobDriver_Wait __instance) =>
            !(__instance.job.jobGiver is JobGiver_BrainIntent && BrainDirector.HoldsIdle(__instance.pawn));
    }

    // Leave emergency jobs (fleeing danger, finding oxygen) to the constant think tree.
    [HarmonyPatch(typeof(JobGiver_ConfigurableHostilityResponse), "TryGiveJob")]
    internal static class Patch_ConfigurableHostilityResponse
    {
        private static bool Prefix(Pawn pawn) =>
            pawn.Drafted || pawn.Faction?.IsPlayer != true || !BrainDirector.DrivesNow(pawn);
    }

    [HarmonyPatch(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted), MethodType.Setter)]
    internal static class Patch_DraftController_Drafted
    {
        private static void Postfix(Pawn_DraftController __instance)
        {
            if (__instance.Drafted)
            {
                BrainDirector.Instance?.ReleaseColonist(__instance.pawn, "paused while drafted");
            }
        }
    }

    /// <summary>Block unsafe exits only for colonists doing sheltered work.</summary>
    [HarmonyPatch(typeof(ForbidUtility), nameof(ForbidUtility.IsForbiddenToPass))]
    internal static class Patch_ForbidUtility_IsForbiddenToPass
    {
        private static void Postfix(Building_Door t, Pawn pawn, ref bool __result)
        {
            if (!__result && ShelteredWork.IsDoorForbidden(pawn, t))
            {
                __result = true;
            }
        }
    }

    /// <summary>
    /// Lets player right-click float menus inspect outdoor work options normally while a colonist
    /// is yielding to sheltered peacetime work (issuing a player order immediately supersedes yield).
    /// </summary>
    [HarmonyPatch(typeof(FloatMenuMakerMap), nameof(FloatMenuMakerMap.GetOptions))]
    internal static class Patch_FloatMenuMakerMap_GetOptions
    {
        private static void Prefix() => ShelteredWork.PushUiBypass();
        private static void Finalizer() => ShelteredWork.PopUiBypass();
    }

    /// <summary>
    /// The pawn arrived (Pawn_PathFollower.PatherArrived): a decision event. A gear job's walk is part of
    /// the job, which wakes the pawn when it ends (rwsim pather_arrived).
    /// </summary>
    [HarmonyPatch(typeof(Pawn_PathFollower), "PatherArrived")]
    internal static class Patch_PathFollower_PatherArrived
    {
        private static void Postfix(Pawn ___pawn)
        {
            if (!GearOrders.OnGearJob(___pawn) && !ShelteredWork.IsActive(___pawn))
            {
                BrainDirector.NotifyEvent(___pawn, DecisionEvent.Arrived);
            }
        }
    }

    /// <summary>The pawn's path failed (Pawn_PathFollower.PatherFailed): a decision event, and a walking intent fails.</summary>
    [HarmonyPatch(typeof(Pawn_PathFollower), "PatherFailed")]
    internal static class Patch_PathFollower_PatherFailed
    {
        private static void Postfix(Pawn ___pawn) => BrainDirector.NotifyPathFailed(___pawn);
    }

    /// <summary>The pawn was hit: damage that harms health dealt it something.</summary>
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.PostApplyDamage))]
    internal static class Patch_Pawn_PostApplyDamage
    {
        private static void Postfix(Pawn __instance, DamageInfo dinfo, float totalDamageDealt)
        {
            if (totalDamageDealt > 0f && dinfo.Def != null && dinfo.Def.harmsHealth)
            {
                BrainDirector.NotifyEvent(__instance, DecisionEvent.Hit);
            }
            if (LiveCombatReplay.Enabled)
            {
                ReplayHooks.RecordDamage(__instance, dinfo, totalDamageDealt);
            }
        }
    }

    /// <summary>Record building HP/destruction outcomes for stochastic-locked live replays.</summary>
    [HarmonyPatch(typeof(Building), nameof(Building.PostApplyDamage))]
    internal static class Patch_Building_PostApplyDamage
    {
        private static void Postfix(Building __instance, DamageInfo dinfo, float totalDamageDealt)
        {
            if (LiveCombatReplay.Enabled)
            {
                ReplayHooks.RecordBuildingDamage(__instance, dinfo, totalDamageDealt);
            }
        }
    }

    /// <summary>The pawn's burst ended: its stance went from Stance_Cooldown to Stance_Mobile.</summary>
    [HarmonyPatch(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.SetStance))]
    internal static class Patch_StanceTracker_SetStance
    {
        private static void Prefix(Pawn_StanceTracker __instance, out bool __state) => __state = __instance.curStance is Stance_Cooldown;

        private static void Postfix(Pawn_StanceTracker __instance, Stance newStance, bool __state)
        {
            if (__state && newStance is Stance_Mobile)
            {
                BrainDirector.NotifyEvent(__instance.pawn, DecisionEvent.BurstEnded);
            }
        }
    }

    /// <summary>An enemy entered the map. A pawn landing from a jump does not enter it.</summary>
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.SpawnSetup))]
    internal static class Patch_Pawn_SpawnSetup
    {
        private static void Postfix(Pawn __instance, Map map, bool respawningAfterLoad)
        {
            map.GetComponent<CombatMap>()?.PawnsChanged();
            if (BrainDirector.Flying.Remove(__instance) || respawningAfterLoad)
            {
                return;
            }

            BrainDirector.NotifyEnemiesOf(__instance, map, DecisionEvent.EnemyEntered);
            if (LiveCombatReplay.Enabled) LiveCombatReplay.PawnEntered(map);
        }
    }

    /// <summary>An enemy is leaving the map. A pawn taking off for a jump does not leave it.</summary>
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.DeSpawn))]
    internal static class Patch_Pawn_DeSpawn
    {
        private static void Prefix(Pawn __instance)
        {
            __instance.MapHeld?.GetComponent<CombatMap>()?.PawnsChanged();
            BrainDirector.NotifyEnemiesOf(__instance, __instance.MapHeld, DecisionEvent.EnemyLeft);
        }
    }

    /// <summary>A pawn takes off for a jump: it stays driven while in flight.</summary>
    [HarmonyPatch(typeof(PawnFlyer), nameof(PawnFlyer.MakeFlyer))]
    internal static class Patch_PawnFlyer_MakeFlyer
    {
        private static void Prefix(Pawn pawn)
        {
            if (pawn != null && pawn.Spawned)
            {
                BrainDirector.Flying.Add(pawn);
            }
        }
    }

    /// <summary>The pawn's Lord moved to another toil: its squad's plan changed.</summary>
    [HarmonyPatch(typeof(Lord), nameof(Lord.GotoToil))]
    internal static class Patch_Lord_GotoToil
    {
        private static void Postfix(Lord __instance) => BrainDirector.NotifyPlanChanged(__instance);
    }

    /// <summary>The game warned the pawn of a dangerous exploder about to go off near it.</summary>
    [HarmonyPatch(typeof(Pawn_MindState), "Notify_DangerousExploderAboutToExplode")]
    internal static class Patch_MindState_DangerousExploder
    {
        private static void Postfix(Pawn_MindState __instance, Thing exploder) => BrainDirector.NotifyExploder(__instance.pawn, exploder);
    }

    /// <summary>A fire started near a driven pawn.</summary>
    [HarmonyPatch(typeof(Fire), nameof(Fire.SpawnSetup))]
    internal static class Patch_Fire_SpawnSetup
    {
        private static void Postfix(Fire __instance, bool respawningAfterLoad)
        {
            if (!respawningAfterLoad)
            {
                BrainDirector.NotifyFire(__instance);
            }
        }
    }

    /// <summary>Capture ShotReport aim/cover probabilities right before a ranged shot rolls RNG.</summary>
    [HarmonyPatch(typeof(Verb_LaunchProjectile), "TryCastShot")]
    internal static class Patch_VerbLaunchProjectile_TryCastShot
    {
        private static void Prefix(Verb_LaunchProjectile __instance)
        {
            if (LiveCombatReplay.Enabled)
            {
                ReplayHooks.CaptureShotReport(__instance);
            }
        }

        private static void Postfix()
        {
            if (LiveCombatReplay.Enabled)
            {
                ReplayHooks.ClearShotReport();
            }
        }
    }

    /// <summary>The trace's record of a driven pawn's shot: the projectile, the target it was fired at, and the pawn's intent and job then.</summary>
    [HarmonyPatch(typeof(Projectile), nameof(Projectile.Launch), typeof(Thing), typeof(Vector3), typeof(LocalTargetInfo), typeof(LocalTargetInfo),
        typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef))]
    internal static class Patch_Projectile_Launch
    {
        internal static string ShooterState(Pawn pawn)
        {
            BrainIntent intent = BrainControl.Intent(pawn);
            int target = intent.Target.HasThing ? intent.Target.Thing.thingIDNumber : -1;
            return "intent=" + intent.Kind + ":" + target + " job=" + (pawn.CurJob?.def?.defName ?? "none");
        }

        private static void Postfix(Projectile __instance, Thing launcher, Vector3 origin, LocalTargetInfo usedTarget,
            LocalTargetInfo intendedTarget, ProjectileHitFlags hitFlags)
        {
            ReplayHooks.RecordProjectile(__instance, launcher, origin, usedTarget, intendedTarget, hitFlags);
            if (BrainTrace.Enabled && launcher is Pawn pawn && BrainControl.IsControlled(pawn))
            {
                BrainTrace.Simple(TraceKind.Shot, pawn, __instance.def.defName, intendedTarget.Thing, ShooterState(pawn));
            }
        }
    }

    /// <summary>Record exact projectile impact cell, hit thing, and shield block before Destroy().</summary>
    [HarmonyPatch(typeof(Projectile), "Impact", typeof(Thing), typeof(bool))]
    internal static class Patch_Projectile_Impact
    {
        private static void Prefix(Projectile __instance, Thing hitThing, bool blockedByShield)
        {
            if (LiveCombatReplay.Enabled && __instance is not Projectile_Explosive)
            {
                ReplayHooks.RecordProjectileImpact(__instance, hitThing, blockedByShield);
            }
        }
    }

    /// <summary>
    /// Projectile_Explosive overrides Impact without calling base.Impact when explosionDelay > 0
    /// (e.g. frag grenades), so patch it separately to capture landing cell and tick once.
    /// </summary>
    [HarmonyPatch(typeof(Projectile_Explosive), "Impact", typeof(Thing), typeof(bool))]
    internal static class Patch_Projectile_Explosive_Impact
    {
        private static void Prefix(Projectile_Explosive __instance, Thing hitThing, bool blockedByShield)
        {
            if (LiveCombatReplay.Enabled)
            {
                ReplayHooks.RecordProjectileImpact(__instance, hitThing, blockedByShield);
            }
        }
    }

    /// <summary>Record natural injury healing for stochastic-locked live replays.</summary>
    [HarmonyPatch(typeof(Hediff_Injury), nameof(Hediff_Injury.Heal))]
    internal static class Patch_HediffInjury_Heal
    {
        private static void Postfix(Hediff_Injury __instance, float amount)
        {
            if (LiveCombatReplay.Enabled)
            {
                ReplayHooks.RecordNaturalHeal(__instance, amount);
            }
        }
    }

    /// <summary>Record rare mid-fight skill level-ups so replay accuracy matches live RimWorld.</summary>
    [HarmonyPatch(typeof(SkillRecord), nameof(SkillRecord.Learn))]
    internal static class Patch_SkillRecord_Learn
    {
        private static void Prefix(SkillRecord __instance, out int __state) =>
            __state = LiveCombatReplay.Enabled ? __instance.Level : -1;

        private static void Postfix(SkillRecord __instance, int __state)
        {
            if (__state >= 0 && __instance.Level != __state)
            {
                ReplayHooks.RecordSkillLevel(__instance, __instance.Level);
            }
        }
    }

    /// <summary>
    /// Treats a brain-controlled turret crew as the forced-target owner during turret ticks so
    /// non-player factions driven by SCA keep their forcedTarget (both vanilla and CE turrets)
    /// without exposing player-only gizmos on enemy turrets.
    /// </summary>
    internal static class Patch_TurretForcedTarget
    {
        private static int tickDepth;

        internal static void TickPrefix() => tickDepth++;

        internal static void TickFinalizer()
        {
            if (tickDepth > 0)
            {
                tickDepth--;
            }
        }

        internal static void CanSetForcedTargetPostfix(Building_Turret __instance, ref bool __result)
        {
            if (!__result && tickDepth > 0 && BrainDirector.ControlsTurretCrew(__instance))
            {
                __result = true;
            }
        }
    }

    [HarmonyPatch(typeof(Building_TurretGun), "Tick")]
    internal static class Patch_BuildingTurretGun_Tick
    {
        private static void Prefix() => Patch_TurretForcedTarget.TickPrefix();
        private static void Finalizer() => Patch_TurretForcedTarget.TickFinalizer();
    }

    [HarmonyPatch(typeof(Building_TurretGun), "CanSetForcedTarget", MethodType.Getter)]
    internal static class Patch_BuildingTurretGun_CanSetForcedTarget
    {
        private static void Postfix(Building_TurretGun __instance, ref bool __result) =>
            Patch_TurretForcedTarget.CanSetForcedTargetPostfix(__instance, ref __result);
    }

    /// <summary>The trace's record of a driven pawn's melee blow.</summary>
    [HarmonyPatch(typeof(Verb_MeleeAttack), "TryCastShot")]
    internal static class Patch_MeleeAttack_TryCastShot
    {
        private static void Postfix(Verb_MeleeAttack __instance)
        {
            if (BrainTrace.Enabled && __instance.CasterPawn is Pawn pawn && BrainControl.IsControlled(pawn))
            {
                BrainTrace.Simple(TraceKind.MeleeBlow, pawn, __instance.verbProps.label ?? "melee", __instance.CurrentTarget.Thing,
                    Patch_Projectile_Launch.ShooterState(pawn));
            }
        }
    }

    /// <summary>Updates the flat map geometry mirror in O(1) per dirty cell when cover, edifices or doors change.</summary>
    [HarmonyPatch(typeof(CoverGrid), nameof(CoverGrid.Register))]
    internal static class Patch_CoverGrid_Register
    {
        private static void Postfix(Map ___map, Thing t)
        {
            if (t != null && t.def.Fillage != FillCategory.None)
            {
                MapGeometryMirror.OnCoverChanged(___map, t);
            }
        }
    }

    [HarmonyPatch(typeof(CoverGrid), nameof(CoverGrid.DeRegister))]
    internal static class Patch_CoverGrid_DeRegister
    {
        private static void Postfix(Map ___map, Thing t)
        {
            if (t != null && t.def.Fillage != FillCategory.None)
            {
                MapGeometryMirror.OnCoverChanged(___map, t);
            }
        }
    }

    [HarmonyPatch(typeof(EdificeGrid), nameof(EdificeGrid.Register))]
    internal static class Patch_EdificeGrid_Register
    {
        private static void Postfix(Map ___map, Building ed)
        {
            MapGeometryMirror.OnEdificeChanged(___map, ed);
            MapBuildingCache.Invalidate();
            ShelteredWork.InvalidateMap(___map);
        }
    }

    [HarmonyPatch(typeof(EdificeGrid), nameof(EdificeGrid.DeRegister))]
    internal static class Patch_EdificeGrid_DeRegister
    {
        private static void Postfix(Map ___map, Building ed)
        {
            MapGeometryMirror.OnEdificeChanged(___map, ed);
            MapBuildingCache.Invalidate();
            ShelteredWork.InvalidateMap(___map);
        }
    }

    [HarmonyPatch(typeof(Building_Door), "DoorOpen")]
    internal static class Patch_BuildingDoor_DoorOpen
    {
        private static void Prefix(Building_Door __instance, out bool __state) => __state = !__instance.Open;

        private static void Postfix(Building_Door __instance, bool __state)
        {
            if (__state && __instance.Open)
            {
                MapGeometryMirror.OnDoorToggled(__instance);
                ShelteredWork.InvalidateMap(__instance.Map);
            }
        }
    }

    [HarmonyPatch(typeof(Building_Door), "DoorTryClose")]
    internal static class Patch_BuildingDoor_DoorTryClose
    {
        private static void Postfix(Building_Door __instance, bool __result)
        {
            if (__result)
            {
                MapGeometryMirror.OnDoorToggled(__instance);
                ShelteredWork.InvalidateMap(__instance.Map);
            }
        }
    }

    [HarmonyPatch(typeof(ThingGrid), nameof(ThingGrid.Register))]
    internal static class Patch_ThingGrid_Register
    {
        private static void Postfix(Map ___map, Thing t)
        {
            if (t == null)
            {
                return;
            }

            MapBuildingCache.OnThingGridChanged(t);
            if (!(t is Pawn) && t.def.passability != Traversability.Standable)
            {
                MapGeometryMirror.OnNonStandableThingChanged(___map, t);
            }
        }
    }

    [HarmonyPatch(typeof(ThingGrid), nameof(ThingGrid.Deregister))]
    internal static class Patch_ThingGrid_Deregister
    {
        private static void Postfix(Map ___map, Thing t)
        {
            if (t == null)
            {
                return;
            }

            MapBuildingCache.OnThingGridChanged(t);
            if (!(t is Pawn) && t.def.passability != Traversability.Standable)
            {
                MapGeometryMirror.OnNonStandableThingChanged(___map, t);
            }
        }
    }

    /// <summary>Bumps MapGeometryMirror path/avoid grid versions so MapTickSnapshot skips 562 KB/tick copies on quiet ticks.</summary>
    [HarmonyPatch(typeof(PathGrid), nameof(PathGrid.RecalculatePerceivedPathCostAt),
        new[] { typeof(IntVec3), typeof(bool) }, new[] { ArgumentType.Normal, ArgumentType.Ref })]
    internal static class Patch_PathGrid_RecalculatePerceivedPathCostAt
    {
        private static void Postfix(PathGrid __instance) => MapGeometryMirror.OnPathGridChanged(__instance.map);
    }

    [HarmonyPatch(typeof(PathGrid), nameof(PathGrid.ReEnableIncrementalDirtying))]
    internal static class Patch_PathGrid_ReEnableIncrementalDirtying
    {
        private static void Postfix(PathGrid __instance) => MapGeometryMirror.OnPathGridChanged(__instance.map);
    }

    [HarmonyPatch(typeof(AvoidGrid), nameof(AvoidGrid.Regenerate))]
    internal static class Patch_AvoidGrid_Regenerate
    {
        private static void Postfix(AvoidGrid __instance) => MapGeometryMirror.OnAvoidGridChanged(__instance.map);
    }

    /// <summary>Discard shared routes when RimWorld clears its own path cache.</summary>
    [HarmonyPatch(typeof(ReachabilityCache), nameof(ReachabilityCache.CachedResultFor))]
    internal static class Patch_ReachabilityCache_CachedResultFor
    {
        private static bool Prefix(TraverseParms __2, ref BoolUnknown __result)
        {
            if (__2.pawn != null && ShelteredWork.IsActive(__2.pawn))
            {
                __result = BoolUnknown.Unknown;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(Reachability), nameof(Reachability.ClearCache))]
    internal static class Patch_Reachability_ClearCache
    {
        private static void Postfix(Map ___map) => MapGeometryMirror.TryGet(___map)?.Reachability.Clear();
    }

    [HarmonyPatch(typeof(Reachability), nameof(Reachability.ClearCacheFor))]
    internal static class Patch_Reachability_ClearCacheFor
    {
        private static void Postfix(Map ___map) => MapGeometryMirror.TryGet(___map)?.Reachability.Clear();
    }

    [HarmonyPatch(typeof(Reachability), nameof(Reachability.ClearCacheForHostile))]
    internal static class Patch_Reachability_ClearCacheForHostile
    {
        private static void Postfix(Map ___map) => MapGeometryMirror.TryGet(___map)?.Reachability.Clear();
    }

    /// <summary>Marks a pawn's ability cooldown state dirty so PollAbilities skips scanning when nothing is cooling.</summary>
    [HarmonyPatch(typeof(Ability), nameof(Ability.StartCooldown))]
    internal static class Patch_Ability_StartCooldown
    {
        private static void Postfix(Ability __instance) => BrainDirector.NotifyAbilityCooldownStarted(__instance?.pawn);
    }
}
