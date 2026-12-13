using System;
using System.Collections.Generic;
using CombatExtended;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Observation;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.CombatExtended
{
    internal sealed partial class CombatExtendedAdapter : ICombatExtended
    {
        private static readonly Dictionary<BodyDef, OuterBodyCache> OuterBodyByDef = new();
        private static readonly Dictionary<BodyThingKey, DefCoverageCache> ApparelCoverageByDef = new();

        private static Map lastDangerMap;
        private static DangerTracker lastDangerTracker;

        private readonly struct BodyThingKey : IEquatable<BodyThingKey>
        {
            public readonly BodyDef Body;
            public readonly ThingDef Thing;

            public BodyThingKey(BodyDef body, ThingDef thing)
            {
                Body = body;
                Thing = thing;
            }

            public bool Equals(BodyThingKey other) => Body == other.Body && Thing == other.Thing;
            public override bool Equals(object obj) => obj is BodyThingKey other && Equals(other);
            public override int GetHashCode() => unchecked(((Body?.GetHashCode() ?? 0) * 397) ^ (Thing?.GetHashCode() ?? 0));
        }

        private sealed class OuterBodyCache
        {
            public readonly BodyPartRecord[] Parts;
            public readonly BodyPartDef[] PartDefs;
            public readonly float[] Coverages;
            public readonly int[] NaturalArmorIndices;

            public OuterBodyCache(BodyDef body)
            {
                var parts = new List<BodyPartRecord>(24);
                var natural = new List<int>(24);
                List<BodyPartRecord> all = body.AllParts;
                for (int i = 0; i < all.Count; i++)
                {
                    BodyPartRecord part = all[i];
                    if (part.depth != BodyPartDepth.Outside || (part.coverage < 0.1f
                        && !part.def.tags.Contains(BodyPartTagDefOf.BreathingPathway)
                        && !part.def.tags.Contains(BodyPartTagDefOf.SightSource)))
                    {
                        continue;
                    }

                    int idx = parts.Count;
                    parts.Add(part);
                    if (part.IsInGroup(CE_BodyPartGroupDefOf.CoveredByNaturalArmor))
                    {
                        natural.Add(idx);
                    }
                }

                Parts = parts.ToArray();
                PartDefs = new BodyPartDef[Parts.Length];
                Coverages = new float[Parts.Length];
                for (int i = 0; i < Parts.Length; i++)
                {
                    PartDefs[i] = Parts[i].def;
                    Coverages[i] = Parts[i].coverage;
                }

                NaturalArmorIndices = natural.ToArray();
            }
        }

        private sealed class DefCoverageCache
        {
            public readonly int[] CoveredIndices;
            public readonly PartialArmorExt PartialExt;

            public DefCoverageCache(OuterBodyCache body, ThingDef def)
            {
                PartialExt = def.GetModExtension<PartialArmorExt>();
                var indices = new List<int>(body.Parts.Length);
                ApparelProperties apparelProps = def.apparel;
                ShieldDefExtension shieldExt = def.GetModExtension<ShieldDefExtension>();
                for (int i = 0; i < body.Parts.Length; i++)
                {
                    BodyPartRecord part = body.Parts[i];
                    if ((apparelProps != null && apparelProps.CoversBodyPart(part))
                        || (shieldExt != null && shieldExt.PartIsCoveredByShield(part, true)))
                    {
                        indices.Add(i);
                    }
                }

                CoveredIndices = indices.Count == 0 ? Array.Empty<int>() : indices.ToArray();
            }
        }

        private static OuterBodyCache GetOuterBody(BodyDef body)
        {
            if (!OuterBodyByDef.TryGetValue(body, out OuterBodyCache cached))
            {
                cached = new OuterBodyCache(body);
                OuterBodyByDef[body] = cached;
            }

            return cached;
        }

        private static DefCoverageCache GetApparelCoverage(BodyDef body, OuterBodyCache bodyCache, ThingDef apparelDef)
        {
            var key = new BodyThingKey(body, apparelDef);
            if (!ApparelCoverageByDef.TryGetValue(key, out DefCoverageCache cached))
            {
                cached = new DefCoverageCache(bodyCache, apparelDef);
                ApparelCoverageByDef[key] = cached;
            }

            return cached;
        }

        private static float ApplyPartialExt(PartialArmorExt ext, StatDef stat, BodyPartDef outerPartDef, float value)
        {
            List<ApparelPartialStat> stats = ext.stats;
            for (int i = 0; i < stats.Count; i++)
            {
                ApparelPartialStat partial = stats[i];
                if (partial.stat == stat && partial.parts.Contains(outerPartDef))
                {
                    value = partial.GetStatValue(value);
                }
            }

            return value;
        }

        public int WeaponCacheKey(Pawn pawn, Verb primary)
        {
            CompAmmoUser ammo = Ammo(pawn);
            CompFireModes modes = Modes(primary);
            unchecked
            {
                int h = 17;
                if (ammo != null)
                {
                    h = h * 31 ^ (ammo.CurrentAmmo?.shortHash ?? 0);
                    h = h * 31 ^ (ammo.SelectedAmmo?.shortHash ?? 0);
                }

                if (modes != null)
                {
                    h = h * 31 ^ ((int)modes.CurrentFireMode * 16 + (int)modes.CurrentAimMode);
                }

                if (primary is Verb_LaunchProjectileCE ranged)
                {
                    h = h * 31 ^ (ranged.Projectile?.shortHash ?? 0);
                }

                return h;
            }
        }

        public CePawnValues PawnState(Pawn pawn, Verb primary, bool self, in ArmorRatings armor)
        {
            var suppressable = pawn.TryGetComp<CompSuppressable>();
            float suppression = suppressable?.CurrentSuppression ?? 0f;
            float threshold = suppressable?.SuppressionThreshold ?? 0f;
            var ammo = Ammo(pawn);
            int size = ammo?.MagSize ?? 0;
            bool reloading = Reloading(pawn);
            var values = new CePawnValues
            {
                Suppression = threshold > 0f ? Mathf.Min(suppression / threshold, 20f) : suppression > 0f ? 20f : 0f,
                Crouching = CE_Utility.IsCrouching(pawn),
                Hunkered = suppressable?.IsHunkering ?? false,
                Magazine = size > 0 ? (float)ammo.CurMagCount / size : 0f,
                Reloading = reloading,
                Sharp = armor.Sharp,
                Blunt = armor.Blunt,
            };
            if (self)
            {
                var inventory = pawn.TryGetComp<CompInventory>();
                float capacity = inventory?.capacityBulk ?? 0f;
                values.Reserve = (float)Reserve(ammo) / Math.Max(size, 1);
                values.Bulk = capacity > 0f ? inventory.currentBulk / capacity : 0f;
                if (reloading && pawn.jobs.curDriver?.CurToilIndex == 0)
                    values.ReloadTicks = Math.Max(0, pawn.jobs.curDriver.ticksLeftThisToil);
                values.Sway = (primary as Verb_LaunchProjectileCE)?.SwayAmplitude ?? 0f;
            }

            return values;
        }

        // Exact zero-allocation equivalent of summing ArmorUtilityCE.PartialStat over all qualifying
        // outer body parts, reading each pawn/apparel's armor stats once instead of once per body part.
        public ArmorRatings ReadArmor(Pawn pawn, IReadOnlyList<Apparel> worn, CeArmorProfile profile)
        {
            profile.Clear();
            BodyDef body = pawn.RaceProps.body;
            OuterBodyCache bodyCache = GetOuterBody(body);
            int partCount = bodyCache.Parts.Length;
            if (partCount == 0)
            {
                return default;
            }

            Span<float> pSharp = partCount <= 64 ? stackalloc float[partCount] : new float[partCount];
            Span<float> pBlunt = partCount <= 64 ? stackalloc float[partCount] : new float[partCount];
            Span<float> pHeat = partCount <= 64 ? stackalloc float[partCount] : new float[partCount];
            pSharp.Clear();
            pBlunt.Clear();
            pHeat.Clear();

            bool usePartial = Controller.settings.PartialStat;
            BodyPartDef[] partDefs = bodyCache.PartDefs;

            int[] natIndices = bodyCache.NaturalArmorIndices;
            if (natIndices.Length > 0)
            {
                float natSharp = pawn.GetStatValue(StatDefOf.ArmorRating_Sharp);
                float natBlunt = pawn.GetStatValue(StatDefOf.ArmorRating_Blunt);
                float natHeat = pawn.GetStatValue(StatDefOf.ArmorRating_Heat);
                PartialArmorExt pawnPartial = usePartial ? pawn.def.GetModExtension<PartialArmorExt>() : null;
                if (pawnPartial == null)
                {
                    if (natSharp != 0f || natBlunt != 0f || natHeat != 0f)
                    {
                        for (int k = 0; k < natIndices.Length; k++)
                        {
                            int idx = natIndices[k];
                            pSharp[idx] = natSharp;
                            pBlunt[idx] = natBlunt;
                            pHeat[idx] = natHeat;
                        }
                    }
                }
                else
                {
                    for (int k = 0; k < natIndices.Length; k++)
                    {
                        int idx = natIndices[k];
                        BodyPartDef pDef = partDefs[idx];
                        pSharp[idx] = ApplyPartialExt(pawnPartial, StatDefOf.ArmorRating_Sharp, pDef, natSharp);
                        pBlunt[idx] = ApplyPartialExt(pawnPartial, StatDefOf.ArmorRating_Blunt, pDef, natBlunt);
                        pHeat[idx] = ApplyPartialExt(pawnPartial, StatDefOf.ArmorRating_Heat, pDef, natHeat);
                    }
                }
            }

            if (worn != null && worn.Count > 0)
            {
                for (int i = 0; i < worn.Count; i++)
                {
                    Apparel item = worn[i];
                    DefCoverageCache cov = GetApparelCoverage(body, bodyCache, item.def);
                    int[] covered = cov.CoveredIndices;
                    if (covered.Length == 0)
                    {
                        continue;
                    }

                    float s = item.GetStatValue(StatDefOf.ArmorRating_Sharp);
                    float b = item.GetStatValue(StatDefOf.ArmorRating_Blunt);
                    float h = item.GetStatValue(StatDefOf.ArmorRating_Heat);
                    PartialArmorExt ext = usePartial ? cov.PartialExt : null;
                    if (ext == null)
                    {
                        if (s == 0f && b == 0f && h == 0f)
                        {
                            continue;
                        }

                        for (int k = 0; k < covered.Length; k++)
                        {
                            int idx = covered[k];
                            pSharp[idx] += s;
                            pBlunt[idx] += b;
                            pHeat[idx] += h;
                        }
                    }
                    else
                    {
                        for (int k = 0; k < covered.Length; k++)
                        {
                            int idx = covered[k];
                            BodyPartDef pDef = partDefs[idx];
                            pSharp[idx] += ApplyPartialExt(ext, StatDefOf.ArmorRating_Sharp, pDef, s);
                            pBlunt[idx] += ApplyPartialExt(ext, StatDefOf.ArmorRating_Blunt, pDef, b);
                            pHeat[idx] += ApplyPartialExt(ext, StatDefOf.ArmorRating_Heat, pDef, h);
                        }
                    }
                }
            }

            float[] coverages = bodyCache.Coverages;
            for (int i = 0; i < partCount; i++)
            {
                profile.Add(coverages[i], pSharp[i], pBlunt[i], pHeat[i]);
            }

            return new ArmorRatings { Sharp = profile.Sharp, Blunt = profile.Blunt, Heat = profile.Heat };
        }

        private static ThingDef Projectile(Verb verb) =>
            (verb as Verb_LaunchProjectileCE)?.Projectile ?? verb?.verbProps.defaultProjectile;

        private static CePenetration RoundPenetration(ThingDef projectile, Thing weapon)
        {
            if (projectile?.projectile is not ProjectilePropertiesCE props) return default;
            float multiplier = weapon?.GetStatValue(StatDefOf.RangedWeapon_ArmorPenetrationMultiplier) ?? 1f;
            return new CePenetration(props.armorPenetrationSharp * multiplier, props.armorPenetrationBlunt * multiplier);
        }

        public CePenetration Penetration(Verb verb)
        {
            if (verb == null) return default;
            if (verb is Verb_MeleeAttackCE melee)
                return new CePenetration(melee.ArmorPenetrationSharp, melee.ArmorPenetrationBlunt);
            return verb.verbProps.IsMeleeAttack ? default : RoundPenetration(Projectile(verb), verb.EquipmentSource);
        }

        public CeVerbValues VerbState(Pawn pawn, Verb verb)
        {
            var values = new CeVerbValues { Penetration = Penetration(verb), HasAmmoForBurst = true, Pellets = 1 };
            if (verb.verbProps.IsMeleeAttack) return values;
            ThingDef projectile = Projectile(verb);
            var props = projectile?.projectile as ProjectilePropertiesCE;
            int shots = Shots(verb);
            if (props != null)
            {
                values.Pellets = Math.Max(props.pelletCount, 1);
                float amount = props.GetDamageAmount(1f, null) * props.suppressionFactor * props.airborneSuppressionFactor;
                if (props.explosionRadius == 0f && projectile.comps != null)
                {
                    foreach (CompProperties comp in projectile.comps)
                    {
                        if (comp is CompProperties_ExplosiveCE explosive) amount = explosive.damageAmountBase;
                    }
                }

                values.SuppressionPower = Math.Max(0f, amount) * 2f * values.Pellets * shots;
                MarkDamage(props.damageDef, ref values);
                if (props.secondaryDamage != null)
                {
                    foreach (var damage in props.secondaryDamage) MarkDamage(damage.def, ref values);
                }
                if (projectile.comps != null)
                {
                    for (int i = 0; i < projectile.comps.Count; i++)
                    {
                        if (projectile.comps[i] is CompProperties_Fragments)
                        {
                            values.Shrapnel = true;
                            break;
                        }
                    }
                }
            }

            var verbProps = verb.verbProps as VerbPropertiesCE;
            float recoilFactor = (verb.EquipmentSource?.GetStatValue(CE_StatDefOf.CE_RangedWeapon_RecoilMultiplier) ?? 1f)
                + (props?.recoilMultiplier ?? 1f) - 1f;
            values.Recoil = Math.Max(0f, (verbProps?.recoilAmount ?? 0f) * recoilFactor + (props?.recoilOffset ?? 0f));
            if (verbProps?.useEquipmentStatValues == true)
            {
                float recoil = verb.EquipmentSource?.GetStatValue(CE_StatDefOf.Recoil) ?? 0f;
                if (recoil > 0f) values.Recoil = recoil;
            }

            var ammo = Ammo(pawn);
            if (ammo?.UseAmmo == true)
            {
                int perShot = ammo.CurAmmoSet.ammoConsumedPerShot * (verbProps?.ammoConsumedPerShotCount ?? 1);
                values.AmmoCost = shots * (ammo.HasMagazine ? Math.Max(1, perShot) : 1);
                values.HasAmmoForBurst = (ammo.HasMagazine ? ammo.CurMagCount : Reserve(ammo)) >= values.AmmoCost;
            }
            return values;
        }

        public WeaponSummary ForMode(Pawn pawn, Verb verb, CeAimMode mode, WeaponSummary values,
            float recoil)
        {
            if (verb is not Verb_LaunchProjectileCE ranged || GameMode(verb, mode) is not AimMode selection)
                return values;

            var shooter = verb as Verb_ShootCE;
            int aim = shooter?.ShouldAimFor(selection) == true ? (int)Mathf.Lerp(30f, 240f, EffectiveRange(verb) / 200f) : 0;
            float sway = shooter?.SwayAmplitudeFor(selection) ?? ranged.SwayAmplitude;
            var props = Projectile(verb)?.projectile as ProjectilePropertiesCE;
            bool spreads = props != null && (!props.isInstant || !props.damageFalloff);
            float spread = spreads ? (verb.EquipmentSource?.GetStatValue(CE_StatDefOf.ShotSpread) ?? 0f) * props.spreadMult : 0f;
            var shots = new CeShotNumbers(sway, spread, recoil, ranged.ShootingAccuracy, values.BurstShots);
            float share = shooter == null || Ammo(pawn)?.HasMagazine == false
                ? 1f : shots.WarmupShare(mode == CeAimMode.SuppressFire);
            int cycle = (int)(values.WarmupTicks * share) + (int)(aim * share) + values.CooldownTicks
                + (values.BurstShots - 1) * values.BurstIntervalTicks;
            values.WarmupTicks += aim;
            values.RangedDps = cycle > 0 ? values.Damage * values.BurstShots * 60f / cycle : 0f;
            values.AccuracyTouch = shots.Accuracy(3f);
            values.AccuracyShort = shots.Accuracy(12f);
            values.AccuracyMedium = shots.Accuracy(25f);
            values.AccuracyLong = shots.Accuracy(40f);
            return values;
        }

        public WeaponSummary Weapon(Verb verb, WeaponSummary values)
        {
            if (verb is not Verb_LaunchProjectileCE) return values;
            ThingDef projectile = Projectile(verb);
            ProjectileProperties props = projectile?.projectile;
            Thing gun = verb.EquipmentSource;
            CePenetration penetration = RoundPenetration(projectile, gun);
            values.BurstShots = Shots(verb);
            if (props != null)
            {
                values.Damage = props.GetDamageAmount(gun);
                values.StoppingPower = props.stoppingPower;
                values.ExplosionRadius = props.explosionRadius;
                values.HitDamageDef = props.damageDef;
                values.ArmorStat = props.damageDef?.armorCategory?.armorRatingStat;
                values.HitDamage = values.Damage;
                values.ArmorPenetration = values.ArmorStat == StatDefOf.ArmorRating_Blunt
                    ? penetration.Blunt : penetration.Sharp;
                values.HitArmorPenetration = values.ArmorPenetration;
            }
            int cycle = values.WarmupTicks + values.CooldownTicks + (values.BurstShots - 1) * values.BurstIntervalTicks;
            values.RangedDps = cycle > 0 ? values.Damage * values.BurstShots * 60f / cycle : 0f;
            return values;
        }

        private static int Shots(Verb verb) =>
            verb is Verb_LaunchProjectileCE ranged ? ranged.ShotsPerBurst : verb.verbProps.burstShotCount;

        public float StandingShotHeight(Pawn pawn) => CE_Utility.GetCollisionBodyFactors(pawn).y * 0.85f;

        private static DangerTracker GetDangerTrackerCached(Map map)
        {
            if (!ReferenceEquals(map, lastDangerMap))
            {
                lastDangerMap = map;
                lastDangerTracker = map != null ? CE_Utility.GetDangerTracker(map) : null;
            }

            return lastDangerTracker;
        }

        public void Candidate(Map map, IntVec3 cell, ref CandidateValues values)
        {
            for (int i = 0; i < 8; i++)
            {
                IntVec3 beside = cell + GenAdj.AdjacentCells[i];
                if (!beside.InBounds(map)) continue;
                Thing cover = beside.GetCover(map);
                if (cover != null && cover.def.Fillage == FillCategory.Partial && !(cover is Plant))
                    values.CrouchCoverHeight = Math.Max(values.CrouchCoverHeight, CeCover.CoverHeight(cover));
                values.EmbrasureFire |= CeCover.Embrasure(beside.GetEdifice(map));
            }

            values.SuppressionExposure = GetDangerTrackerCached(map)?.DangerAt(cell) ?? 0f;
            values.SafeReload = values.EnemyLos == 0 && values.SuppressionExposure == 0f;
        }

        private static void MarkDamage(DamageDef def, ref CeVerbValues values)
        {
            values.Emp |= def == DamageDefOf.EMP;
            values.Incendiary |= def?.armorCategory?.defName == "Heat";
        }
    }
}
