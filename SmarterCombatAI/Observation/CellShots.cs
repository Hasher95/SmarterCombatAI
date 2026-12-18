using RimWorld;
using SmarterCombatAI.Control;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Hit chances between cells a pawn could stand on (rwsim sight/shot_report.cpp hit_report_for with
    /// cells), for the candidate rows' my_hit_chance and their_hit_chance.
    /// </summary>
    internal static class CellShots
    {
        /// <summary>
        /// Pre-read caster + verb accuracy stats reused across repeated hit-chance queries for the same
        /// decision (avoids re-running GetStatValue on every candidate cell and every enemy row).
        /// </summary>
        internal struct ShooterProfile
        {
            public bool Initialized;
            public Thing Caster;
            public Verb Verb;
            public bool IsPawn;
            public bool CanGoWild;
            public bool IgnoreMaluses;
            public float ShooterAcc;
            public float AccFactorTouch;
            public float AccFactorShort;
            public float AccFactorMedium;
            public float AccFactorLong;
            public float EquipTouch;
            public float EquipShort;
            public float EquipMedium;
            public float EquipLong;
            public float EffectiveRange;
            public bool HasAnyDarknessOffset;
            private float darkOutLit;
            private float darkOutDark;
            private float darkInDark;
            private float darkInLit;

            public static ShooterProfile Create(Thing caster, Verb verb, in WeaponSummary weapon, bool hasWeaponSummary)
            {
                var p = new ShooterProfile
                {
                    Initialized = true,
                    Caster = caster,
                    Verb = verb,
                    IsPawn = caster is Pawn,
                    CanGoWild = verb.verbProps.canGoWild,
                    IgnoreMaluses = verb.EquipmentSource != null
                        && verb.EquipmentSource.TryGetComp(out CompUniqueWeapon unique)
                        && unique.IgnoreAccuracyMaluses,
                    EffectiveRange = CeDetector.CodeLoaded && CeDetector.Api != null
                        ? CeDetector.Api.EffectiveRange(verb)
                        : verb.EffectiveRange,
                };
                if (p.CanGoWild)
                {
                    if (p.IsPawn)
                    {
                        p.ShooterAcc = StatDefOf.ShootingAccuracyPawn.Worker.IsDisabledFor(caster)
                            ? StatDefOf.ShootingAccuracyPawn.valueIfMissing
                            : caster.GetStatValue(StatDefOf.ShootingAccuracyPawn);
                        p.AccFactorTouch = caster.GetStatValue(StatDefOf.ShootingAccuracyFactor_Touch);
                        p.AccFactorShort = caster.GetStatValue(StatDefOf.ShootingAccuracyFactor_Short);
                        p.AccFactorMedium = caster.GetStatValue(StatDefOf.ShootingAccuracyFactor_Medium);
                        p.AccFactorLong = caster.GetStatValue(StatDefOf.ShootingAccuracyFactor_Long);
                    }
                    else
                    {
                        p.ShooterAcc = caster?.GetStatValue(StatDefOf.ShootingAccuracyTurret) ?? 1f;
                    }
                }

                if (hasWeaponSummary && weapon.Ranged)
                {
                    p.EquipTouch = weapon.AccuracyTouch;
                    p.EquipShort = weapon.AccuracyShort;
                    p.EquipMedium = weapon.AccuracyMedium;
                    p.EquipLong = weapon.AccuracyLong;
                }
                else
                {
                    Thing eq = verb.EquipmentSource;
                    VerbProperties props = verb.verbProps;
                    p.EquipTouch = eq != null ? eq.GetStatValue(StatDefOf.AccuracyTouch) : props.accuracyTouch;
                    p.EquipShort = eq != null ? eq.GetStatValue(StatDefOf.AccuracyShort) : props.accuracyShort;
                    p.EquipMedium = eq != null ? eq.GetStatValue(StatDefOf.AccuracyMedium) : props.accuracyMedium;
                    p.EquipLong = eq != null ? eq.GetStatValue(StatDefOf.AccuracyLong) : props.accuracyLong;
                }

                if (ModsConfig.IdeologyActive && caster != null)
                {
                    p.darkOutLit = caster.GetStatValue(StatDefOf.ShootingAccuracyOutdoorsLitOffset);
                    p.darkOutDark = caster.GetStatValue(StatDefOf.ShootingAccuracyOutdoorsDarkOffset);
                    p.darkInDark = caster.GetStatValue(StatDefOf.ShootingAccuracyIndoorsDarkOffset);
                    p.darkInLit = caster.GetStatValue(StatDefOf.ShootingAccuracyIndoorsLitOffset);
                    p.HasAnyDarknessOffset = p.darkOutLit != 0f || p.darkOutDark != 0f || p.darkInDark != 0f || p.darkInLit != 0f;
                }

                return p;
            }

            public float HitFactorFromShooter(float distance)
            {
                if (!CanGoWild)
                {
                    return 1f;
                }

                float num = Mathf.Pow(ShooterAcc, distance);
                if (IsPawn)
                {
                    if (distance <= 3f)
                    {
                        num *= AccFactorTouch;
                    }
                    else if (distance <= 12f)
                    {
                        num *= Mathf.Lerp(AccFactorTouch, AccFactorShort, (distance - 3f) / 9f);
                    }
                    else if (distance <= 25f)
                    {
                        num *= Mathf.Lerp(AccFactorShort, AccFactorMedium, (distance - 12f) / 13f);
                    }
                    else if (distance <= 40f)
                    {
                        num *= Mathf.Lerp(AccFactorMedium, AccFactorLong, (distance - 25f) / 15f);
                    }
                    else
                    {
                        num *= AccFactorLong;
                    }
                }

                return Mathf.Max(num, 0.0201f);
            }

            public float EquipmentHitChanceFactor(float distance)
            {
                float value;
                if (distance <= 3f)
                {
                    value = EquipTouch;
                }
                else if (distance <= 12f)
                {
                    value = Mathf.Lerp(EquipTouch, EquipShort, (distance - 3f) / 9f);
                }
                else if (distance <= 25f)
                {
                    value = Mathf.Lerp(EquipShort, EquipMedium, (distance - 12f) / 13f);
                }
                else if (distance <= 40f)
                {
                    value = Mathf.Lerp(EquipMedium, EquipLong, (distance - 25f) / 15f);
                }
                else
                {
                    value = EquipLong;
                }

                return Mathf.Clamp(value, 0.01f, 1f);
            }

            public float DarknessOffset(Thing target)
            {
                if (!HasAnyDarknessOffset)
                {
                    return 0f;
                }

                if (DarknessCombatUtility.IsOutdoorsAndLit(target))
                {
                    return darkOutLit;
                }

                if (DarknessCombatUtility.IsOutdoorsAndDark(target))
                {
                    return darkOutDark;
                }

                if (DarknessCombatUtility.IsIndoorsAndDark(target))
                {
                    return darkInDark;
                }

                if (DarknessCombatUtility.IsIndoorsAndLit(target))
                {
                    return darkInLit;
                }

                return 0f;
            }
        }

        /// <summary>
        /// Exact equivalent of <see cref="ShotReport.HitReportFor"/>'s TotalEstimatedHitChance when a shoot line
        /// exists, checking <see cref="Verb.TryFindShootLineFromTo"/> first so out-of-range/blocked pairs exit
        /// immediately with zero stat lookups or List allocations, and reusing cached cover and shooter stats.
        /// </summary>
        public static float CurrentHitChance(Thing caster, Verb verb, Pawn target, float precomputedCover,
            ref ShooterProfile profile, in WeaponSummary weapon, bool hasWeaponSummary)
        {
            float effRange = profile.Initialized
                ? profile.EffectiveRange
                : (verb != null ? (CeDetector.CodeLoaded && CeDetector.Api != null ? CeDetector.Api.EffectiveRange(verb) : verb.EffectiveRange) : 0f);
            if (verb == null || !TryFindShootLineFast(caster, verb, verb.caster.Position, new LocalTargetInfo(target), ignoreRange: false, sight: null, effRange, out ShootLine line))
            {
                return 0f;
            }

            if (!profile.Initialized)
            {
                profile = ShooterProfile.Create(caster, verb, weapon, hasWeaponSummary);
            }

            return ComputeChance(ref profile, caster.Map, caster.Position, target, target.Position, line, precomputedCover);
        }

        public static bool TryHitChance(ref ShooterProfile profile, Thing caster, Verb verb, IntVec3 casterCell,
            Thing target, IntVec3 targetCell, in WeaponSummary weapon, bool hasWeaponSummary, SightCache sight, out float chance)
        {
            chance = 0f;
            Map map = caster.Map;
            LocalTargetInfo placed = targetCell == target.Position ? new LocalTargetInfo(target) : new LocalTargetInfo(targetCell);
            float effRange = profile.Initialized
                ? profile.EffectiveRange
                : (CeDetector.CodeLoaded && CeDetector.Api != null ? CeDetector.Api.EffectiveRange(verb) : verb.EffectiveRange);
            ShootLine line;
            if (verb.verbProps.IsMeleeAttack || effRange <= ShootTuning.MeleeRange)
            {
                if (!TryFindShootLineFast(caster, verb, casterCell, placed, ignoreRange: false, sight, effRange, out line))
                {
                    return false;
                }
            }
            else
            {
                CellRect rect = placed.HasThing ? placed.Thing.OccupiedRect() : CellRect.SingleCell(placed.Cell);
                float minRange = verb.verbProps.EffectiveMinRange(new LocalTargetInfo(target), caster);
                float distSq = rect.ClosestDistSquaredTo(casterCell);
                if (distSq > effRange * effRange || distSq < minRange * minRange
                    || !TryFindShootLineFast(caster, verb, casterCell, placed, ignoreRange: true, sight, effRange, out line))
                {
                    return false;
                }
            }

            if (!profile.Initialized)
            {
                profile = ShooterProfile.Create(caster, verb, weapon, hasWeaponSummary);
            }

            float cover;
            if (sight != null && target is Pawn && target.def.size.x == 1 && target.def.size.z == 1)
            {
                cover = target.def.CanBenefitFromCover ? sight.CoverFrom(casterCell, targetCell) : 0f;
            }
            else
            {
                cover = CoverUtility.CalculateOverallBlockChance(placed, casterCell, map);
            }

            chance = ComputeChance(ref profile, map, casterCell, target, targetCell, line, cover);
            return true;
        }

        private static bool TryFindShootLineFast(Thing caster, Verb verb, IntVec3 root, LocalTargetInfo target,
            bool ignoreRange, SightCache sight, float effRange, out ShootLine line)
        {
            if (CeDetector.CodeLoaded && CeDetector.Api != null)
            {
                return CeDetector.Api.TryFindShootLine(verb, root, target, ignoreRange, out line);
            }

            // Vanilla zero-allocation path via MapGeometryMirror for 1x1 pawn/cell targets.
            VerbProperties props = verb.verbProps;
            if (caster is Pawn && !props.IsMeleeAttack && effRange > ShootTuning.MeleeRange && !props.mustCastOnOpenGround)
            {
                if (target.HasThing && target.Thing.Map != caster.Map)
                {
                    line = default;
                    return false;
                }

                if (!ignoreRange)
                {
                    CellRect rect = target.HasThing ? target.Thing.OccupiedRect() : CellRect.SingleCell(target.Cell);
                    float minRange = props.EffectiveMinRange(target, caster);
                    float distSq = rect.ClosestDistSquaredTo(root);
                    if (distSq > effRange * effRange || distSq < minRange * minRange)
                    {
                        line = new ShootLine(root, target.Cell);
                        return false;
                    }
                }

                if (!props.requireLineOfSight)
                {
                    line = new ShootLine(root, target.Cell);
                    return true;
                }

                if (!target.HasThing || (target.Thing is Pawn && target.Thing.def.size.x == 1 && target.Thing.def.size.z == 1))
                {
                    MapGeometryMirror mirror = sight?.Mirror ?? MapGeometryMirror.For(caster.Map);
                    if (mirror != null)
                    {
                        return mirror.TryFindVanillaPawnShootLine(root, target.Cell, target.HasThing, out line);
                    }
                }
            }

            return verb.TryFindShootLineFromTo(root, target, out line, ignoreRange);
        }

        private static float ComputeChance(ref ShooterProfile profile, Map map, IntVec3 casterCell,
            Thing target, IntVec3 targetCell, in ShootLine line, float cover)
        {
            float distance = (targetCell - casterCell).LengthHorizontal;
            float shooter = profile.HitFactorFromShooter(distance);
            float equipment = profile.EquipmentHitChanceFactor(distance);
            float gas = !profile.IgnoreMaluses && MapGeometryMirror.HasBlindSmokeOnLine(map, line.Source, line.Dest)
                ? 0.7f
                : 1f;

            float weather = !profile.IgnoreMaluses && (!casterCell.Roofed(map) || !targetCell.Roofed(map))
                ? map.weatherManager.CurWeatherAccuracyMultiplier
                : 1f;
            float size;
            float posture = 1f;
            float execution = 1f;
            if (target is Pawn pawn)
            {
                size = pawn.BodySize;
                bool lying = pawn.GetPosture() != PawnPosture.Standing;
                if (distance >= 4.5f && lying)
                {
                    posture = 0.5f;
                }

                if (distance <= 3.9f && lying)
                {
                    execution = 7.5f;
                }
            }
            else
            {
                size = target.def.fillPercent * target.def.size.x * target.def.size.z * 2.5f;
            }

            size = Mathf.Clamp(size, 0.5f, 2f);
            float standard = shooter * equipment * weather * gas * execution + profile.DarknessOffset(target);
            if (standard < 0.0201f)
            {
                standard = 0.0201f;
            }

            return Mathf.Clamp01(standard * size * posture * (1f - cover));
        }

        /// <summary>
        /// ShotReport.HitReportFor with the caster standing on <paramref name="casterCell"/> and the
        /// target on <paramref name="targetCell"/> (rwsim sight/shot_report.cpp hit_report_for with
        /// cells): the caster's and the target's own stats, size and posture, and the geometry of
        /// the two cells (distance, cover, weather, the shot line and blind smoke on it). Returns
        /// false when the verb has no shot line between the cells: Verb.TryFindShootLineFromTo at the
        /// target itself where it stands, else at its cell, within the verb's range and the target
        /// thing's minimum range (VerbProperties.EffectiveMinRange: a standing hostile pawn is never
        /// shot from beside it). The chance is TotalEstimatedHitChance.
        /// </summary>
        public static bool TryHitChance(Thing caster, Verb verb, IntVec3 casterCell, Thing target, IntVec3 targetCell, out float chance)
        {
            chance = 0f;
            Map map = caster.Map;
            LocalTargetInfo placed = targetCell == target.Position ? new LocalTargetInfo(target) : new LocalTargetInfo(targetCell);
            ShootLine line;
            if (verb.verbProps.IsMeleeAttack || verb.EffectiveRange <= ShootTuning.MeleeRange)
            {
                if (!verb.TryFindShootLineFromTo(casterCell, placed, out line))
                {
                    return false;
                }
            }
            else
            {
                CellRect rect = placed.HasThing ? placed.Thing.OccupiedRect() : CellRect.SingleCell(placed.Cell);
                if (verb.OutOfRange(casterCell, new LocalTargetInfo(target), rect)
                    || !verb.TryFindShootLineFromTo(casterCell, placed, out line, ignoreRange: true))
                {
                    return false;
                }
            }

            float distance = (targetCell - casterCell).LengthHorizontal;
            bool ignoreMaluses = verb.EquipmentSource != null && verb.EquipmentSource.TryGetComp(out CompUniqueWeapon unique)
                && unique.IgnoreAccuracyMaluses;
            float shooter = verb.verbProps.canGoWild ? ShotReport.HitFactorFromShooter(caster, distance) : 1f;
            float equipment = verb.verbProps.GetHitChanceFactor(verb.EquipmentSource, distance);
            float cover = CoverUtility.CalculateOverallBlockChance(placed, casterCell, map);
            float gas = 1f;
            if (!ignoreMaluses && map.gasGrid.CalculateGasEffects)
            {
                foreach (IntVec3 point in line.Points())
                {
                    if (point.AnyGas(map, GasType.BlindSmoke))
                    {
                        gas = 0.7f;
                        break;
                    }
                }
            }

            float weather = !ignoreMaluses && (!casterCell.Roofed(map) || !targetCell.Roofed(map))
                ? map.weatherManager.CurWeatherAccuracyMultiplier
                : 1f;
            float size;
            float posture = 1f;
            float execution = 1f;
            if (target is Pawn pawn)
            {
                size = pawn.BodySize;
                bool lying = pawn.GetPosture() != PawnPosture.Standing;
                if (distance >= 4.5f && lying)
                {
                    posture = 0.5f;
                }

                if (distance <= 3.9f && lying)
                {
                    execution = 7.5f;
                }
            }
            else
            {
                size = target.def.fillPercent * target.def.size.x * target.def.size.z * 2.5f;
            }

            size = Mathf.Clamp(size, 0.5f, 2f);
            float standard = shooter * equipment * weather * gas * execution + DarknessOffset(caster, target);
            if (standard < 0.0201f)
            {
                standard = 0.0201f;
            }

            chance = Mathf.Clamp01(standard * size * posture * (1f - cover));
            return true;
        }

        // ShotReport.HitReportFor's offsetFromDarkness (Ideology): the caster's accuracy offset for
        // the light the target thing stands in.
        private static float DarknessOffset(Thing caster, Thing target)
        {
            if (!ModsConfig.IdeologyActive)
            {
                return 0f;
            }

            if (DarknessCombatUtility.IsOutdoorsAndLit(target))
            {
                return caster.GetStatValue(StatDefOf.ShootingAccuracyOutdoorsLitOffset);
            }

            if (DarknessCombatUtility.IsOutdoorsAndDark(target))
            {
                return caster.GetStatValue(StatDefOf.ShootingAccuracyOutdoorsDarkOffset);
            }

            if (DarknessCombatUtility.IsIndoorsAndDark(target))
            {
                return caster.GetStatValue(StatDefOf.ShootingAccuracyIndoorsDarkOffset);
            }

            if (DarknessCombatUtility.IsIndoorsAndLit(target))
            {
                return caster.GetStatValue(StatDefOf.ShootingAccuracyIndoorsLitOffset);
            }

            return 0f;
        }
    }
}
