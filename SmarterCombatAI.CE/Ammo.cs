using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CombatExtended;
using CombatExtended.AI;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.CombatExtended
{
    internal sealed partial class CombatExtendedAdapter
    {
        private static CompAmmoUser Ammo(Pawn pawn) => pawn.equipment?.Primary?.TryGetComp<CompAmmoUser>();

        private static int Reserve(CompAmmoUser ammo) => ammo?.CurAmmoSet == null ? 0 : ammo.MagsLeftReadOnly;

        public ThingDef SelectedAmmo(Pawn pawn) => Ammo(pawn)?.SelectedAmmo;

        public bool Reloading(Pawn pawn) => pawn.CurJobDef == CE_JobDefOf.ReloadWeapon;

        public bool TryDescribeCePack(VerbProperties props, out ushort effects, out float effectRadius)
        {
            effects = 0;
            effectRadius = 0f;
            Type verbClass = props?.verbClass;
            if (verbClass != typeof(Verb_LaunchProjectileStaticCE) && verbClass != typeof(Verb_ShootCEOneUseStatic))
            {
                return false;
            }

            ThingDef projectile = props.defaultProjectile;
            if (projectile?.projectile == null)
            {
                return false;
            }

            if (typeof(ProjectileCE_SpawnsThing).IsAssignableFrom(projectile.thingClass))
            {
                ThingDef spawned = projectile.projectile.spawnsThingDef;
                if (spawned == null)
                {
                    return false;
                }

                if (typeof(Building_TurretGun).IsAssignableFrom(spawned.thingClass)
                    || typeof(Building_TurretGunCE).IsAssignableFrom(spawned.thingClass))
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

            if (projectile.projectile.damageDef != null)
            {
                effects = EffectFamilies.Bit(EffectFamily.Damage);
                effectRadius = projectile.projectile.explosionRadius;
                return true;
            }

            return false;
        }

        public void AppendAmmoOrders(Pawn pawn, List<BrainUsable> output)
        {
            var ammo = Ammo(pawn);
            if (ammo == null) return;
            if (ammo.HasMagazine) output.Add(BrainUsable.OfOrder(UsableKind.Reload));
            List<AmmoLink> ammoTypes = ammo.UseAmmo ? ammo.CurAmmoSet?.ammoTypes : null;
            if (ammoTypes == null) return;

            ThingOwner<Thing> inv = pawn.inventory?.innerContainer;
            if (inv == null || inv.Count == 0) return;
            AmmoDef selected = ammo.SelectedAmmo;
            for (int i = 0; i < ammoTypes.Count; i++)
            {
                AmmoDef def = ammoTypes[i].ammo;
                if (def != null && def != selected && HasItem(inv, def))
                {
                    output.Add(new BrainUsable { Kind = UsableKind.SwitchAmmo, Ammo = def });
                }
            }
        }

        public int CountReadyAmmo(Pawn pawn)
        {
            Job current = pawn.jobs?.curJob;
            if (current != null && current.def == null)
            {
                return 0;
            }

            var ammo = Ammo(pawn);
            if (ammo == null || !pawn.Spawned || pawn.Downed || pawn.Dead || Reloading(pawn)
                || pawn.jobs.curDriver is IJobDriver_Tactical || ammo.Wielder != pawn)
            {
                return 0;
            }

            int ready = 0;
            if (ammo.HasMagazine && LastReloadTick(ammo) != Find.TickManager.TicksGame)
            {
                if (!ammo.UseAmmo)
                {
                    ready++;
                }
                else
                {
                    bool oneAtATime = ammo.Props.reloadOneAtATime && ammo.SelectedAmmo == ammo.CurrentAmmo;
                    if ((!oneAtATime || !ammo.FullMagazine) && (HasAmmoFast(ammo) || (!oneAtATime && ammo.CurMagCount > 0)))
                    {
                        ready++;
                    }
                }
            }

            List<AmmoLink> ammoTypes = ammo.UseAmmo ? ammo.CurAmmoSet?.ammoTypes : null;
            if (ammoTypes != null)
            {
                ThingOwner<Thing> inv = pawn.inventory?.innerContainer;
                if (inv != null && inv.Count > 0)
                {
                    AmmoDef selected = ammo.SelectedAmmo;
                    for (int i = 0; i < ammoTypes.Count; i++)
                    {
                        AmmoLink link = ammoTypes[i];
                        if (link.ammo != null && link.ammo != selected && link.projectile != null && HasItem(inv, link.ammo))
                        {
                            ready++;
                        }
                    }
                }
            }

            return ready;
        }

        // Match CE's same-tick guard without calling TryStartReload while building the action mask.
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lastReloadJobTick")]
        private static extern ref int LastReloadTick(CompAmmoUser ammo);

        public bool AmmoReady(Pawn pawn, BrainUsable usable)
        {
            var ammo = Ammo(pawn);
            if (ammo == null || !pawn.Spawned || pawn.Downed || pawn.Dead || Reloading(pawn)
                || pawn.jobs.curDriver is IJobDriver_Tactical || ammo.Wielder != pawn)
            {
                return false;
            }

            if (usable.Kind == UsableKind.SwitchAmmo)
            {
                return ammo.UseAmmo && usable.Ammo is AmmoDef choice && choice != ammo.SelectedAmmo
                    && HasItem(pawn, choice) && ProjectileFor(ammo, choice) != null;
            }

            if (!ammo.HasMagazine || LastReloadTick(ammo) == Find.TickManager.TicksGame) return false;
            if (!ammo.UseAmmo) return true;
            bool oneAtATime = ammo.Props.reloadOneAtATime && ammo.SelectedAmmo == ammo.CurrentAmmo;
            return (!oneAtATime || !ammo.FullMagazine) && (HasAmmoFast(ammo) || !oneAtATime && ammo.CurMagCount > 0);
        }

        public string OrderAmmo(Pawn pawn, BrainUsable usable)
        {
            if (!AmmoReady(pawn, usable)) return "the weapon cannot reload or switch ammunition now";
            var ammo = Ammo(pawn);
            if (usable.Kind == UsableKind.SwitchAmmo)
            {
                ammo.SelectedAmmo = (AmmoDef)usable.Ammo;
                if (ammo.SelectedAmmo != usable.Ammo) return "Combat Extended refused the ammunition selection";
            }

            if (!ammo.HasMagazine) return null;
            ammo.TryStartReload();
            InvalidatePerTickVerbCaches();
            return Reloading(pawn) ? null : "Combat Extended did not start reloading";
        }

        public AbilityRowValues AmmoRow(Pawn pawn, BrainUsable usable)
        {
            var ammo = Ammo(pawn);
            bool reload = usable.Kind == UsableKind.Reload;
            ThingDef projectile = reload ? ammo.SelectedAmmoProjectile : ProjectileFor(ammo, usable.Ammo);
            var penetration = RoundPenetration(projectile, ammo.parent);
            int ticks = 0;
            if (ammo.HasMagazine)
            {
                float seconds = ammo.Props.reloadTime;
                if (pawn.equipment.PrimaryEq?.PrimaryVerb?.verbProps is VerbPropertiesCE { useEquipmentStatValues: true })
                    seconds = ammo.parent.GetStatValue(CE_StatDefOf.ReloadTime);
                float factor = ammo.parent.GetStatValue(CE_StatDefOf.CE_RangedWeapon_ReloadFactor);
                float speed = pawn.GetStatValue(CE_StatDefOf.ReloadSpeed);
                if (speed > 0f) ticks = Mathf.CeilToInt(Mathf.RoundToInt(seconds * 60f) * factor / speed);
            }

            return new AbilityRowValues
            {
                Ready = AmmoReady(pawn, usable),
                TargetMode = TargetMode.Self,
                WarmupTicks = ticks,
                IsReload = reload,
                IsAmmoSwitch = !reload,
                AltPenetrationSharp = penetration.Sharp,
                AltPenetrationBlunt = penetration.Blunt,
            };
        }

        private static ThingDef ProjectileFor(CompAmmoUser ammo, ThingDef choice)
        {
            List<AmmoLink> ammoTypes = ammo.CurAmmoSet?.ammoTypes;
            if (ammoTypes == null) return null;
            for (int i = 0; i < ammoTypes.Count; i++)
            {
                if (ammoTypes[i].ammo == choice) return ammoTypes[i].projectile;
            }
            return null;
        }

        private static bool HasItem(Pawn pawn, ThingDef choice)
        {
            ThingOwner<Thing> inv = pawn.inventory?.innerContainer;
            return inv != null && HasItem(inv, choice);
        }

        /// <summary>
        /// Zero-allocation exact equivalent of CompAmmoUser.HasAmmo (avoids CE's nested LINQ closure).
        /// </summary>
        private static bool HasAmmoFast(CompAmmoUser ammo)
        {
            CompInventory compInv = ammo.CompInventory;
            if (compInv == null) return false;
            List<Thing> ammoList = compInv.ammoList;
            if (ammoList == null || ammoList.Count == 0) return false;
            List<AmmoLink> ammoTypes = ammo.CurAmmoSet?.ammoTypes;
            if (ammoTypes == null || ammoTypes.Count == 0) return false;
            for (int i = 0; i < ammoList.Count; i++)
            {
                ThingDef def = ammoList[i].def;
                for (int j = 0; j < ammoTypes.Count; j++)
                {
                    if (ammoTypes[j].ammo == def) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Zero-allocation exact equivalent of CompAmmoUser.CanBeFiredNow.
        /// </summary>
        internal static bool CanBeFiredFast(CompAmmoUser ammo)
        {
            if (ammo == null) return true;
            if (ammo.GetType() != typeof(CompAmmoUser)) return ammo.CanBeFiredNow;
            if (ammo.HasMagazine) return ammo.CurMagCount > 0;
            return !ammo.UseAmmo || HasAmmoFast(ammo);
        }

        private static bool HasItem(ThingOwner<Thing> inv, ThingDef choice)
        {
            for (int i = 0; i < inv.Count; i++)
            {
                Thing item = inv[i];
                if (item.def == choice && item.stackCount > 0) return true;
            }
            return false;
        }
    }
}
