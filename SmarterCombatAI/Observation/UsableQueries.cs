using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// The ability rows of the base usables (sca-obs-entities' <see cref="Usables"/> lists them and
    /// checks their readiness): each row's mechanics (rwsim env/usable.cpp usable_mechanics) and the
    /// legality of a use at a target (combat's cast_refusal and pack_use_refusal, ai's
    /// drug_use_refusal) past the user's checks, which the row's readiness already holds. A target is
    /// legal when the player's own path accepts it: what the targeter lets the player pick
    /// (TargetingParameters.CanTarget, GenUI.TargetsAt's invisibility rule, the self rule), the verb's
    /// ValidateTarget, a non-pawn target the verb can hit now, and the order's own checks
    /// (Ability.QueueCastingJob's CanQueueCast and CanApplyOn; a self pop's TryStartCastOn; the
    /// verb's OrderForceTarget).
    /// </summary>
    public static class UsableQueries
    {
        // Verb_CastAbility.ValidateTarget called non-virtually: Verb_CastPsycast's override posts its
        // messages even with showMessages off, so a psycast's own checks follow it here quietly.
        private static readonly Func<Verb_CastAbility, LocalTargetInfo, bool, bool> CastAbilityValidate =
            BindBaseTargetValidator<Verb_CastAbility>();

        // Verb_LaunchProjectileStatic.ValidateTarget called non-virtually: the turret pack's one-use
        // override reads Find.CurrentMap, which this reads on the pawn's own map instead.
        private static readonly Func<Verb_LaunchProjectileStatic, LocalTargetInfo, bool, bool> StaticLaunchValidate =
            BindBaseTargetValidator<Verb_LaunchProjectileStatic>();

        private static readonly AccessTools.FieldRef<CompAbilityEffect_WithDest, LocalTargetInfo> SelectedTarget =
            AccessTools.FieldRefAccess<CompAbilityEffect_WithDest, LocalTargetInfo>("selectedTarget");

        private static readonly Dictionary<Type, AbilityComp> CompKinds = new Dictionary<Type, AbilityComp>();

        private static Func<TVerb, LocalTargetInfo, bool, bool> BindBaseTargetValidator<TVerb>() where TVerb : Verb
        {
            // Harmony on Mono needs the full open delegate signature, including the receiver.
            return AccessTools.MethodDelegate<Func<TVerb, LocalTargetInfo, bool, bool>>(
                AccessTools.Method(typeof(TVerb), nameof(Verb.ValidateTarget), new[] { typeof(LocalTargetInfo), typeof(bool) }),
                virtualCall: false, delegateArgs: new[] { typeof(TVerb), typeof(LocalTargetInfo), typeof(bool) });
        }

        private enum AbilityComp : byte
        {
            Other,
            Stun,
            GiveHediff,
            GiveMentalState,
            Teleport,
            ForceJob,
            Wallraise,
            Smokepop,
            Spawn,
            Damage,
            SprayLiquid,
            HemogenCost,
            Coagulate,
        }

        // ---- rows ----------------------------------------------------------------------------------

        /// <summary>The row of an ability, a pack or a drug; <paramref name="ready"/> is Usables.IsReady.</summary>
        public static AbilityRowValues Row(Pawn pawn, BrainUsable usable, bool ready)
        {
            switch (usable.Kind)
            {
                case UsableKind.Ability: return AbilityRow(pawn, usable.Ability, ready);
                case UsableKind.Pack: return PackRow(pawn, usable.Verb, ready);
                case UsableKind.Drug: return DrugRow(pawn, usable.Drug, ready);
                default: throw new ArgumentOutOfRangeException(nameof(usable), usable.Kind, "not a base usable");
            }
        }

        private static AbilityRowValues AbilityRow(Pawn pawn, Ability ability, bool ready)
        {
            AbilityDef def = ability.def;
            var values = new AbilityRowValues
            {
                Ready = ready,
                CooldownTicksLeft = ability.OnCooldown ? ability.CooldownTicksRemaining : 0,
                UsesCharges = ability.UsesCharges,
                Charges = ability.RemainingCharges,
                MaxCharges = ability.maxCharges,
                WarmupTicks = PawnReader.WarmupTicks(ability.verb, pawn),
                Range = ability.verb.EffectiveRange,
                EffectRadius = def.EffectRadius,
                NeedsLineOfSight = def.verbProperties.requireLineOfSight,
                PsyfocusCost = ability.FinalPsyfocusCost(LocalTargetInfo.Invalid),
                EntropyGain = def.EntropyGain,
                EffectDurationTicks = Mathf.RoundToInt(def.EffectDuration(pawn) * GenTicks.TicksPerRealSecond),
                TargetMode = TargetModeOf(def),
                Effects = EffectsOf(def),
            };
            foreach (AbilityCompProperties comp in def.comps)
            {
                if (comp is CompProperties_AbilityHemogenCost cost && Kind(comp) == AbilityComp.HemogenCost)
                {
                    values.HemogenCost += cost.hemogenCost;
                }
            }

            return values;
        }

        internal static bool TryDescribePack(VerbProperties props, Thing apparel, out ushort effects, out float effectRadius)
        {
            effects = 0;
            effectRadius = 0f;
            Type verbClass = props?.verbClass;
            if (verbClass == null)
            {
                return false;
            }

            if (verbClass == typeof(Verb_SmokePop))
            {
                effects = EffectFamilies.Bit(EffectFamily.Smoke);
                effectRadius = apparel != null ? apparel.GetStatValue(StatDefOf.PackRadius) : 0f;
                return true;
            }

            if (verbClass == typeof(Verb_DeployBroadshield))
            {
                effects = EffectFamilies.Bit(EffectFamily.ShieldBubble);
                effectRadius = ThingDefOf.BroadshieldProjector?.GetCompProperties<CompProperties_ProjectileInterceptor>()?.radius ?? 0f;
                return true;
            }

            if (verbClass == typeof(Verb_FirefoamPop))
            {
                effects = EffectFamilies.Bit(EffectFamily.Firefoam);
                effectRadius = apparel?.TryGetComp<CompExplosive>()?.ExplosiveRadius() ?? 0f;
                return true;
            }

            if (verbClass == typeof(Verb_DeployToxPack))
            {
                effects = (ushort)(EffectFamilies.Bit(EffectFamily.Damage) | EffectFamilies.Bit(EffectFamily.Debuff));
                CompProperties_ReleaseGas releaseGas = apparel?.def.GetCompProperties<CompProperties_ReleaseGas>();
                effectRadius = releaseGas != null && releaseGas.cellsToFill > 0f
                    ? Mathf.Sqrt(releaseGas.cellsToFill / Mathf.PI)
                    : 0f;
                return true;
            }

            if (verbClass == typeof(Verb_Jump))
            {
                effects = EffectFamilies.Bit(EffectFamily.TeleportOrJump);
                return true;
            }

            if (verbClass == typeof(Verb_LaunchProjectileStatic)
                || verbClass == typeof(Verb_LaunchProjectileStaticOneUse)
                || verbClass == typeof(Verb_LaunchProjectileStaticPsychic))
            {
                ThingDef projectile = props.defaultProjectile;
                if (projectile?.projectile == null)
                {
                    return false;
                }

                if (typeof(Projectile_SpawnsThing).IsAssignableFrom(projectile.thingClass))
                {
                    ThingDef spawned = projectile.projectile.spawnsThingDef;
                    if (spawned == null)
                    {
                        return false;
                    }

                    if (typeof(Building_TurretGun).IsAssignableFrom(spawned.thingClass))
                    {
                        effects = EffectFamilies.Bit(EffectFamily.SpawnTurret);
                        effectRadius = projectile.projectile.explosionRadius;
                        return true;
                    }

                    CompProperties_DisruptorFlare flare = spawned.GetCompProperties<CompProperties_DisruptorFlare>();
                    if (flare != null)
                    {
                        effects = (ushort)(EffectFamilies.Bit(EffectFamily.Stun) | EffectFamilies.Bit(EffectFamily.Debuff));
                        effectRadius = flare.radius;
                        return true;
                    }

                    return false;
                }

                if (typeof(Projectile_SpawnsPawn).IsAssignableFrom(projectile.thingClass)
                    || typeof(Projectile_SpawnsPawnZeroAge).IsAssignableFrom(projectile.thingClass))
                {
                    PawnKindDef kind = projectile.projectile.spawnsPawnKind;
                    CompProperties_HunterDrone drone = kind?.race?.GetCompProperties<CompProperties_HunterDrone>();
                    if (drone != null)
                    {
                        effects = (ushort)(EffectFamilies.Bit(EffectFamily.SpawnTurret) | EffectFamilies.Bit(EffectFamily.Damage));
                        effectRadius = drone.explosionRadius;
                        return true;
                    }

                    return false;
                }

                return false;
            }

            return CeDetector.CodeLoaded && CeDetector.Api.TryDescribeCePack(props, out effects, out effectRadius);
        }

        private static AbilityRowValues PackRow(Pawn pawn, Verb verb, bool ready)
        {
            VerbProperties props = verb.verbProps;
            Thing apparel = verb.EquipmentSource;
            var values = new AbilityRowValues { Ready = ready, WarmupTicks = PawnReader.WarmupTicks(verb, pawn) };
            if (apparel.TryGetComp<CompApparelVerbOwner_Charged>() is CompApparelVerbOwner_Charged charged)
            {
                values.UsesCharges = charged.MaxCharges > 0;
                values.Charges = charged.RemainingCharges;
                values.MaxCharges = charged.MaxCharges;
            }

            if (!props.targetable)
            {
                values.TargetMode = TargetMode.Self;
            }
            else
            {
                values.TargetMode = props.targetParams.canTargetLocations ? TargetMode.Cell : TargetMode.PawnAny;
                values.Range = CeDetector.CodeLoaded ? CeDetector.Api.EffectiveRange(verb) : verb.EffectiveRange;
                values.NeedsLineOfSight = props.requireLineOfSight;
            }

            TryDescribePack(props, apparel, out values.Effects, out values.EffectRadius);
            return values;
        }

        private static AbilityRowValues DrugRow(Pawn pawn, ThingDef drug, bool ready)
        {
            int carried = 0;
            ThingOwner<Thing> inventory = pawn.inventory.innerContainer;
            for (int i = 0; i < inventory.Count; i++)
            {
                if (inventory[i].def == drug && !inventory[i].Destroyed)
                {
                    carried += inventory[i].stackCount;
                }
            }

            // JobDriver_Ingest.ChewDurationMultiplier and Toils_Ingest.ChewIngestible: one dose's chew.
            float multiplier = drug.ingestible.useEatingSpeedStat ? 1f / pawn.GetStatValue(StatDefOf.EatingSpeed) : 1f;
            return new AbilityRowValues
            {
                Ready = ready,
                UsesCharges = true,
                Charges = carried,
                MaxCharges = carried,
                WarmupTicks = Mathf.RoundToInt(drug.ingestible.baseIngestTicks * multiplier),
                IsDrug = true,
                TargetMode = TargetMode.Self,
                Effects = EffectFamilies.Bit(EffectFamily.Buff),
            };
        }

        // ---- the effect families and target modes of an ability --------------------------------------

        /// <summary>
        /// The ability's effect families from its comps (rwsim usable.cpp ability_effects, every family):
        /// stun; a given hediff's invisibility, else debuff for a bad one, else buff; a forced mental state's
        /// berserk; a teleport, which also stuns with stunTicks; a forced job's debuff; wallraise; smoke; a
        /// spawned interceptor's shield bubble or turret; flashstorm, projectiles, fire spew and fire burst as
        /// damage; a liquid spray's firefoam when its projectile extinguishes, else damage; Coagulate's
        /// heal_or_tend; and a jump verb's teleport_or_jump.
        /// </summary>
        public static ushort EffectsOf(AbilityDef def)
        {
            ushort effects = def.verbProperties != null && def.verbProperties.verbClass == typeof(Verb_CastAbilityJump)
                ? EffectFamilies.Bit(EffectFamily.TeleportOrJump)
                : (ushort)0;
            foreach (AbilityCompProperties comp in def.comps)
            {
                switch (Kind(comp))
                {
                    case AbilityComp.Stun: effects |= EffectFamilies.Bit(EffectFamily.Stun); break;
                    case AbilityComp.GiveHediff: effects |= HediffEffect(((CompProperties_AbilityGiveHediff)comp).hediffDef); break;
                    case AbilityComp.GiveMentalState: effects |= EffectFamilies.Bit(EffectFamily.Berserk); break;
                    case AbilityComp.Teleport:
                        effects |= EffectFamilies.Bit(EffectFamily.TeleportOrJump);
                        if (((CompProperties_AbilityTeleport)comp).stunTicks.max > 0)
                        {
                            effects |= EffectFamilies.Bit(EffectFamily.Stun);
                        }

                        break;
                    case AbilityComp.ForceJob: effects |= EffectFamilies.Bit(EffectFamily.Debuff); break;
                    case AbilityComp.Wallraise: effects |= EffectFamilies.Bit(EffectFamily.Wallraise); break;
                    case AbilityComp.Smokepop: effects |= EffectFamilies.Bit(EffectFamily.Smoke); break;
                    case AbilityComp.Spawn: effects |= SpawnEffect(((CompProperties_AbilitySpawn)comp).thingDef); break;
                    case AbilityComp.Damage: effects |= EffectFamilies.Bit(EffectFamily.Damage); break;
                    case AbilityComp.SprayLiquid: effects |= SprayEffect(((CompProperties_AbilitySprayLiquid)comp).projectileDef); break;
                    case AbilityComp.Coagulate: effects |= EffectFamilies.Bit(EffectFamily.HealOrTend); break;
                }
            }

            return effects;
        }

        /// <summary>
        /// The ability's target mode (rwsim ability_target_mode): self without a target; dual for a WithDest
        /// comp whose destination is Selected; cell for a verb that targets locations (or no pawns and not
        /// itself); else by its effects, all harmful pawn_enemy, all helpful pawn_ally, otherwise pawn_any.
        /// </summary>
        public static TargetMode TargetModeOf(AbilityDef def)
        {
            if (!def.targetRequired)
            {
                return TargetMode.Self;
            }

            if (SelectedDestination(def))
            {
                return TargetMode.DualPawnToCell;
            }

            TargetingParameters targeting = def.verbProperties.targetParams;
            if (targeting.canTargetLocations)
            {
                return TargetMode.Cell;
            }

            if (!targeting.canTargetPawns)
            {
                return targeting.canTargetSelf ? TargetMode.Self : TargetMode.Cell;
            }

            ushort effects = EffectsOf(def);
            if (effects != 0 && (effects & ~EffectFamilies.Harmful) == 0)
            {
                return TargetMode.PawnEnemy;
            }

            return effects != 0 && (effects & ~EffectFamilies.Helpful) == 0 ? TargetMode.PawnAlly : TargetMode.PawnAny;
        }

        /// <summary>Whether the ability takes a destination the caster chooses (Verb_CastAbility.DestinationSelector).</summary>
        public static bool NeedsDestination(Ability ability) => DestinationComp(ability) != null;

        private static bool SelectedDestination(AbilityDef def)
        {
            foreach (AbilityCompProperties comp in def.comps)
            {
                if (comp is CompProperties_EffectWithDest dest && dest.destination == AbilityEffectDestination.Selected)
                {
                    return true;
                }
            }

            return false;
        }

        private static CompAbilityEffect_WithDest DestinationComp(Ability ability)
        {
            CompAbilityEffect_WithDest comp = ability.CompOfType<CompAbilityEffect_WithDest>();
            return comp != null && comp.Props.destination == AbilityEffectDestination.Selected ? comp : null;
        }

        private static ushort HediffEffect(HediffDef hediff)
        {
            if (hediff == null)
            {
                return 0;
            }

            if (hediff.comps != null)
            {
                foreach (HediffCompProperties comp in hediff.comps)
                {
                    if (comp.compClass == typeof(HediffComp_Invisibility))
                    {
                        return EffectFamilies.Bit(EffectFamily.Invisibility);
                    }
                }
            }

            return EffectFamilies.Bit(hediff.isBad ? EffectFamily.Debuff : EffectFamily.Buff);
        }

        private static ushort SpawnEffect(ThingDef thing)
        {
            if (thing == null)
            {
                return 0;
            }

            if (thing.GetCompProperties<CompProperties_ProjectileInterceptor>() != null)
            {
                return EffectFamilies.Bit(EffectFamily.ShieldBubble);
            }

            return thing.building != null && thing.building.IsTurret ? EffectFamilies.Bit(EffectFamily.SpawnTurret) : (ushort)0;
        }

        private static ushort SprayEffect(ThingDef projectile)
        {
            DamageDef damage = projectile?.projectile?.damageDef;
            return damage != null && damage.workerClass == typeof(DamageWorker_Extinguish)
                ? EffectFamilies.Bit(EffectFamily.Firefoam)
                : EffectFamilies.Bit(EffectFamily.Damage);
        }

        // The comp by its exact class name, as the simulator's data reads it (rwsim AbilityCompClass).
        private static AbilityComp Kind(AbilityCompProperties comp)
        {
            Type type = comp.compClass;
            if (type == null)
            {
                return AbilityComp.Other;
            }

            if (!CompKinds.TryGetValue(type, out AbilityComp kind))
            {
                kind = KindOfName(type.Name);
                CompKinds[type] = kind;
            }

            return kind;
        }

        private static AbilityComp KindOfName(string name)
        {
            switch (name)
            {
                case "CompAbilityEffect_Stun": return AbilityComp.Stun;
                case "CompAbilityEffect_GiveHediff": return AbilityComp.GiveHediff;
                case "CompAbilityEffect_GiveMentalState": return AbilityComp.GiveMentalState;
                case "CompAbilityEffect_Teleport": return AbilityComp.Teleport;
                case "CompAbilityEffect_ForceJob": return AbilityComp.ForceJob;
                case "CompAbilityEffect_Wallraise": return AbilityComp.Wallraise;
                case "CompAbilityEffect_Smokepop": return AbilityComp.Smokepop;
                case "CompAbilityEffect_Spawn": return AbilityComp.Spawn;
                case "CompAbilityEffect_Flashstorm":
                case "CompAbilityEffect_LaunchProjectile":
                case "CompAbilityEffect_FireSpew":
                case "CompAbilityEffect_FireBurst":
                    return AbilityComp.Damage;
                case "CompAbilityEffect_SprayLiquid": return AbilityComp.SprayLiquid;
                case "CompAbilityEffect_HemogenCost": return AbilityComp.HemogenCost;
                case "CompAbilityEffect_Coagulate": return AbilityComp.Coagulate;
                default: return AbilityComp.Other;
            }
        }

        // ---- legality past the user's checks ---------------------------------------------------------

        /// <summary>
        /// Whether a use of a ready ability, pack or drug at the target is legal now; for a dual-target
        /// ability, whether the first target passes every check that reads no destination.
        /// </summary>
        public static bool TargetLegal(Pawn pawn, BrainUsable usable, LocalTargetInfo target)
        {
            switch (usable.Kind)
            {
                case UsableKind.Ability: return AbilityTargetLegal(pawn, usable.Ability, target);
                case UsableKind.Pack: return PackTargetLegal(pawn, usable.Verb, target);
                case UsableKind.Drug: return target.Thing == pawn;
                default: throw new ArgumentOutOfRangeException(nameof(usable), usable.Kind, "not a base usable");
            }
        }

        // Command_Ability.ProcessInput: an ability that needs no target is queued on the caster; any other
        // goes through the targeter and its verb's OrderForceTarget.
        private static bool AbilityTargetLegal(Pawn pawn, Ability ability, LocalTargetInfo target)
        {
            AbilityDef def = ability.def;
            if (!def.targetRequired)
            {
                return target.Thing == pawn && ability.CanQueueCast && ability.CanApplyOn(new LocalTargetInfo(pawn));
            }

            Verb verb = ability.verb;
            if (!ability.CanQueueCast || !Pickable(pawn, verb.targetParams, target, verb) || !ValidateTarget(ability, verb, target))
            {
                return false;
            }

            if (!(target.Thing is Pawn) && !verb.IsMeleeAttack && !verb.CanHitTarget(target))
            {
                return false;
            }

            // A jump's order is JumpUtility.OrderJump, with no QueueCastingJob; a WithDest cast waits for
            // its destination; any other cast is queued here.
            if (verb is Verb_CastAbilityJump || NeedsDestination(ability))
            {
                return true;
            }

            return ability.CanApplyOn(target);
        }

        /// <summary>
        /// A dual-target ability's destination for a first target that passed: the WithDest comp as the
        /// targeter's source (its targeting parameters, its ValidateTarget and CanHitTarget with the first
        /// target selected), then QueueCastingJob's checks.
        /// </summary>
        public static bool DestinationLegal(Pawn pawn, Ability ability, LocalTargetInfo target, IntVec3 destination)
        {
            CompAbilityEffect_WithDest comp = DestinationComp(ability);
            if (comp == null || (target.HasThing && !target.Thing.Spawned))
            {
                return false;
            }

            TargetingParameters targeting = comp.targetParams;
            if (!destination.InBounds(pawn.Map, targeting.mapBoundsContractedBy)
                || !targeting.CanTarget(new TargetInfo(destination, pawn.Map), comp))
            {
                return false;
            }

            ref LocalTargetInfo selected = ref SelectedTarget(comp);
            LocalTargetInfo before = selected;
            selected = target;
            try
            {
                if (!comp.ValidateTarget(destination, showMessages: false) || !comp.CanHitTarget(destination))
                {
                    return false;
                }
            }
            finally
            {
                selected = before;
            }

            return ability.CanQueueCast && ability.CanApplyOn(target);
        }

        // Verb_CastAbility.ValidateTarget with each subclass's override, without messages: the jump's and
        // the touch's are called as they are; a psycast's base check runs non-virtually, then the
        // override's own (a boss for comps that cannot target one, psychic sensitivity, neural heat and
        // the psyfocus cost at the target, with the queued psycasts).
        private static bool ValidateTarget(Ability ability, Verb verb, LocalTargetInfo target)
        {
            if (!(verb is Verb_CastPsycast psycastVerb))
            {
                return verb.ValidateTarget(target, showMessages: false);
            }

            if (!CastAbilityValidate(psycastVerb, target, false))
            {
                return false;
            }

            Pawn caster = ability.pawn;
            List<CompAbilityEffect> comps = ability.EffectComps;
            bool allBosses = true;
            for (int i = 0; i < comps.Count; i++)
            {
                allBosses &= comps[i].Props.canTargetBosses;
            }

            if (!allBosses && target.Pawn != null && target.Pawn.kindDef.isBoss)
            {
                return false;
            }

            Pawn_PsychicEntropyTracker entropy = caster.psychicEntropy;
            if (entropy.PsychicSensitivity < float.Epsilon)
            {
                return false;
            }

            AbilityDef def = ability.def;
            if (def.EntropyGain > float.Epsilon && entropy.WouldOverflowEntropy(def.EntropyGain + PsycastUtility.TotalEntropyFromQueuedPsycasts(caster)))
            {
                return false;
            }

            float cost = ability.FinalPsyfocusCost(target);
            float queued = PsycastUtility.TotalPsyfocusCostOfQueuedPsycasts(caster);
            return !(cost > float.Epsilon && cost + queued > entropy.CurrentPsyfocus + 0.0005f);
        }

        // A pack: a self pop goes off at once through Verb.TryStartCastOn on its wearer (Targeter.
        // BeginTargeting of a verb that is not targetable); an aimed verb takes the targeter's checks
        // (its verb available, the target picked, ValidateTarget, a non-pawn target hittable now) and
        // its OrderForceTarget's (no ranged order at an adjacent target inside its minimum range).
        private static bool PackTargetLegal(Pawn pawn, Verb verb, LocalTargetInfo target)
        {
            if (!verb.verbProps.targetable)
            {
                if (target.Thing != pawn || !pawn.Spawned || verb.state == VerbState.Bursting || !verb.CanHitTarget(target))
                {
                    return false;
                }

                return !(verb.WarmupTime > 0f) || verb.TryFindShootLineFromTo(pawn.Position, target, out _);
            }

            if (!verb.Available() || !Pickable(pawn, verb.targetParams, target, verb))
            {
                return false;
            }

            // Jump packs cast immediately. The targeting UI also checks Shift for queued orders.
            if (verb is Verb_Jump)
                return verb.CanHitTarget(target) && JumpUtility.ValidJumpTarget(pawn, pawn.Map, target.Cell);

            bool valid = verb is Verb_LaunchProjectileStaticOneUse oneUse
                ? StaticLaunchValidate(oneUse, target, false) && target.Cell.GetFirstBuilding(pawn.Map) == null && target.Cell.Standable(pawn.Map)
                : verb.ValidateTarget(target, showMessages: false);
            bool canHit = CeDetector.CodeLoaded
                ? CeDetector.Api.CanHitTargetFrom(verb, pawn.Position, target)
                : verb.CanHitTarget(target);
            if (!valid || (!(target.Thing is Pawn) && !verb.IsMeleeAttack && !canHit))
            {
                return false;
            }

            if (verb.verbProps.IsMeleeAttack)
            {
                return true;
            }

            float minRange = verb.verbProps.EffectiveMinRange(target, pawn);
            return !(pawn.Position.DistanceToSquared(target.Cell) < minRange * minRange && pawn.Position.AdjacentTo8WayOrInside(target.Cell));
        }

        // Targeter.CurrentTargetUnderMouse (GenUI.TargetsAt): a spawned thing the targeting parameters
        // accept, a psychologically invisible pawn only to its own faction, the caster itself only when it
        // can target itself; or a cell inside the map's contracted bounds that the parameters accept.
        private static bool Pickable(Pawn caster, TargetingParameters targeting, LocalTargetInfo target, ITargetingSource source)
        {
            if (target.HasThing)
            {
                Thing thing = target.Thing;
                if (!thing.Spawned || thing.Map != caster.Map || !targeting.CanTarget(thing, source))
                {
                    return false;
                }

                if (thing is Pawn pawn && pawn.IsPsychologicallyInvisible() && caster.Faction != pawn.Faction)
                {
                    return false;
                }

                return thing != caster || targeting.canTargetSelf;
            }

            IntVec3 cell = target.Cell;
            return cell.InBounds(caster.Map, targeting.mapBoundsContractedBy) && targeting.CanTarget(new TargetInfo(cell, caster.Map), source);
        }
    }
}
