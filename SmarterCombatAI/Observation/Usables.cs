using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// What a pawn can use through the Use ability action (rwsim env/usable.hpp), in the game: the
    /// enumeration of usable_things and the readiness of usable_ready, each through the game's own
    /// functions. The observation's teammate and enemy rows count the ready ones
    /// (ready_abilities_count); the ability rows list them (sca-obs-actions adds their mechanics,
    /// legality and the v4 orders).
    /// </summary>
    public static class Usables
    {
        private static readonly Dictionary<ThingDef, bool> PackOwnerDefCache = new Dictionary<ThingDef, bool>();

        internal static bool HasCoveredAbility(Pawn pawn, UsableSet set)
        {
            List<Ability> abilities = pawn.abilities?.AllAbilitiesForReading;
            if (abilities == null || abilities.Count == 0)
            {
                return false;
            }

            for (int i = 0; i < abilities.Count; i++)
            {
                if (IsCovered(abilities[i].def, set))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool WornHasPackOwner(List<Apparel> worn)
        {
            if (worn == null || worn.Count == 0)
            {
                return false;
            }

            for (int i = 0; i < worn.Count; i++)
            {
                if (DefHasPackVerbOwner(worn[i].def))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool DefHasPackVerbOwner(ThingDef def)
        {
            if (def == null)
            {
                return false;
            }

            if (PackOwnerDefCache.TryGetValue(def, out bool cached))
            {
                return cached;
            }

            bool has = false;
            List<CompProperties> comps = def.comps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    Type compClass = comps[i]?.compClass;
                    if (compClass != null && typeof(CompApparelVerbOwner).IsAssignableFrom(compClass))
                    {
                        has = true;
                        break;
                    }
                }
            }

            PackOwnerDefCache[def] = has;
            return has;
        }

        /// <summary>
        /// rwsim env::usable_things for the game's vanilla ruleset: the pawn's covered abilities in
        /// Pawn_AbilityTracker.AllAbilitiesForReading order, then its pack verbs (worn order, then each
        /// pack's verb order), then its combat drugs (inventory order, one per def). Covered is the
        /// coverage list's set for <paramref name="set"/> (rwsim env::ability_covered). The v4 orders
        /// are not listed here.
        /// </summary>
        public static void Enumerate(Pawn pawn, UsableSet set, List<BrainUsable> output)
        {
            output.Clear();
            List<Ability> abilities = pawn.abilities?.AllAbilitiesForReading;
            if (abilities != null)
            {
                for (int i = 0; i < abilities.Count; i++)
                {
                    if (IsCovered(abilities[i].def, set))
                    {
                        output.Add(BrainUsable.OfAbility(abilities[i]));
                    }
                }
            }

            List<Apparel> worn = pawn.apparel?.WornApparel;
            if (worn != null)
            {
                for (int i = 0; i < worn.Count; i++)
                {
                    if (!DefHasPackVerbOwner(worn[i].def))
                    {
                        continue;
                    }

                    List<ThingComp> comps = worn[i].AllComps;
                    for (int c = 0; c < comps.Count; c++)
                    {
                        if (!(comps[c] is CompApparelVerbOwner owner))
                        {
                            continue;
                        }

                        List<Verb> verbs = owner.AllVerbs;
                        for (int v = 0; v < verbs.Count; v++)
                        {
                            if (IsPackVerb(verbs[v].verbProps))
                            {
                                output.Add(BrainUsable.OfPack(verbs[v]));
                            }
                        }
                    }
                }
            }

            ThingOwner<Thing> inventory = pawn.inventory?.innerContainer;
            if (inventory != null)
            {
                int firstDrug = output.Count;
                for (int i = 0; i < inventory.Count; i++)
                {
                    Thing thing = inventory[i];
                    if (thing.Destroyed || thing.stackCount <= 0 || !IsCombatDrug(thing.def) || ListsDrug(output, firstDrug, thing.def))
                    {
                        continue;
                    }

                    output.Add(BrainUsable.OfDrug(thing.def));
                }
            }
        }

        /// <summary>
        /// rwsim env::usable_ready: every check of the use path that reads only the user passes now.
        /// An ability takes the player's command checks (Psycast.GizmoDisabled and
        /// Ability.GizmoDisabled) without the lord's ritual rule and the undrafted rule, which the
        /// player's command bar applies and a controller bypasses (rwsim combat cast_refusal); a pack
        /// its gizmo's (violence, charges) and, when it aims, Verb.Available; a drug the gear tab's
        /// consume order (FoodUtility.WillIngestFromInventoryNow).
        /// </summary>
        public static bool IsReady(Pawn pawn, BrainUsable usable)
        {
            // A pawn whose current job is a cleared, pooled job takes no order (rwsim orders_nothing).
            Job current = pawn.jobs?.curJob;
            if (current != null && current.def == null)
            {
                return false;
            }

            switch (usable.Kind)
            {
                case UsableKind.Ability: return AbilityReady(pawn, usable.Ability);
                case UsableKind.Pack: return PackReady(pawn, usable.Verb);
                case UsableKind.Drug: return DrugReady(pawn, usable.Drug);
                case UsableKind.Reload:
                case UsableKind.SwitchAmmo: return CeDetector.Api.AmmoReady(pawn, usable);
                default: throw new ArgumentOutOfRangeException(nameof(usable), usable.Kind, "readiness of a v4 order or a Combat Extended usable");
            }
        }

        /// <summary>
        /// The pawn's usables of the base set that are ready: schema v2's ready_abilities_count, which
        /// v4 keeps at its base definition. <paramref name="scratch"/> is overwritten.
        /// </summary>
        public static int CountReady(Pawn pawn, List<BrainUsable> scratch, bool ce = false)
        {
            Enumerate(pawn, UsableSet.Base, scratch);
            if (ce) CeDetector.Api.AppendAmmoOrders(pawn, scratch);
            int ready = 0;
            for (int i = 0; i < scratch.Count; i++)
            {
                if (IsReady(pawn, scratch[i]))
                {
                    ready++;
                }
            }

            return ready;
        }

        /// <summary>Whether the brain can use the ability in schemas of the set (the coverage list).</summary>
        public static bool IsCovered(AbilityDef def, UsableSet set)
        {
            CoverageKind kind = set == UsableSet.V4 ? CoverageKind.CoveredAbilityV4 : CoverageKind.CoveredAbility;
            return CoverageList.Embedded.Has(kind, def.defName);
        }

        /// <summary>
        /// A pack verb whose use the simulator runs (rwsim combat pack_effect, vanilla): the smokepop
        /// belt, the low-shield pack's broadshield, the firefoam pop, the jump pack, and a launcher whose
        /// Projectile_SpawnsThing capsule spawns a turret (the turret pack).
        /// </summary>
        public static bool IsPackVerb(VerbProperties props)
        {
            Type verbClass = props.verbClass;
            if (verbClass == typeof(Verb_SmokePop) || verbClass == typeof(Verb_DeployBroadshield)
                || verbClass == typeof(Verb_FirefoamPop) || verbClass == typeof(Verb_Jump))
            {
                return true;
            }

            if (verbClass != typeof(Verb_LaunchProjectileStatic) && verbClass != typeof(Verb_LaunchProjectileStaticOneUse))
            {
                return false;
            }

            ThingDef projectile = props.defaultProjectile;
            if (projectile?.projectile == null || !typeof(Projectile_SpawnsThing).IsAssignableFrom(projectile.thingClass))
            {
                return false;
            }

            ThingDef spawned = projectile.projectile.spawnsThingDef;
            return spawned != null && typeof(Building_TurretGun).IsAssignableFrom(spawned.thingClass);
        }

        /// <summary>A combat enhancing drug (CompProperties_Drug.isCombatEnhancingDrug) that can be ingested.</summary>
        public static bool IsCombatDrug(ThingDef def) => def != null && def.ingestible != null && PawnReader.IsCombatEnhancingDrugDef(def);

        private static bool AbilityReady(Pawn pawn, Ability ability)
        {
            if (ability == null || pawn.Dead || pawn.Downed || !pawn.Spawned)
            {
                return false;
            }

            AbilityDef def = ability.def;
            if (def.IsPsycast)
            {
                Pawn_PsychicEntropyTracker entropy = pawn.psychicEntropy;
                if (entropy == null || entropy.PsychicSensitivity < float.Epsilon)
                {
                    return false;
                }

                float queuedCost = PsycastUtility.TotalPsyfocusCostOfQueuedPsycasts(pawn);
                if (def.level > 0 && pawn.GetPsylinkLevel() < def.level)
                {
                    return false;
                }

                if (def.PsyfocusCost + queuedCost > entropy.CurrentPsyfocus + 0.0005f || def.level > entropy.MaxAbilityLevel)
                {
                    return false;
                }

                if (def.EntropyGain > float.Epsilon
                    && entropy.WouldOverflowEntropy(def.EntropyGain + PsycastUtility.TotalEntropyFromQueuedPsycasts(pawn)))
                {
                    return false;
                }
            }

            if (ability.CanCooldown && ability.OnCooldown && (!def.cooldownPerCharge || ability.RemainingCharges == 0))
            {
                return false;
            }

            if (ability.UsesCharges && ability.RemainingCharges <= 0)
            {
                return false;
            }

            List<AbilityComp> comps = ability.comps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i].GizmoDisabled(out _))
                    {
                        return false;
                    }
                }
            }

            if (!ability.CanCast.Accepted || pawn.DevelopmentalStage.Baby() || pawn.Deathresting)
            {
                return false;
            }

            if (def.casterMustBeCapableOfViolence && pawn.WorkTagIsDisabled(WorkTags.Violent))
            {
                return false;
            }

            return ability.CanQueueCast;
        }

        private static bool PackReady(Pawn pawn, Verb verb)
        {
            if (verb == null || pawn.Dead || pawn.Downed || !pawn.Spawned)
            {
                return false;
            }

            if (!(verb.DirectOwner is CompApparelVerbOwner owner) || !(owner.parent is Apparel apparel) || apparel.Wearer != pawn
                || !IsPackVerb(verb.verbProps))
            {
                return false;
            }

            if (verb.verbProps.violent && pawn.WorkTagIsDisabled(WorkTags.Violent))
            {
                return false;
            }

            if (!owner.CanBeUsed(out _))
            {
                return false;
            }

            // A self pop that cannot be aimed is refused only by its target; one that aims needs its verb available.
            return !verb.verbProps.targetable || verb.Available();
        }

        private static bool DrugReady(Pawn pawn, ThingDef drug)
        {
            if (drug == null || pawn.Dead || pawn.Downed || !pawn.Spawned || pawn.InMentalState || !IsCombatDrug(drug))
            {
                return false;
            }

            Thing stack = FirstStack(pawn, drug);
            return stack != null && FoodUtility.WillIngestFromInventoryNow(pawn, stack);
        }

        private static Thing FirstStack(Pawn pawn, ThingDef drug)
        {
            ThingOwner<Thing> inventory = pawn.inventory?.innerContainer;
            if (inventory == null)
            {
                return null;
            }

            for (int i = 0; i < inventory.Count; i++)
            {
                Thing thing = inventory[i];
                if (thing.def == drug && !thing.Destroyed && thing.stackCount > 0)
                {
                    return thing;
                }
            }

            return null;
        }

        private static bool ListsDrug(List<BrainUsable> output, int from, ThingDef drug)
        {
            for (int i = from; i < output.Count; i++)
            {
                if (output[i].Drug == drug)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
