using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CombatExtended;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Observation;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.CombatExtended
{
    internal sealed partial class CombatExtendedAdapter
    {
        private const byte ModeAimedBit = 1;
        private const byte ModeSnapshotBit = 2;
        private const byte ModeSuppressBit = 4;

        private const byte FastFallback = 0;
        private const byte FastLaunch = 1;
        private const byte FastShoot = 2;
        private const byte FastGrenade = 3;

        private readonly struct CachedVerbInfo
        {
            public readonly byte FastKind;
            public readonly byte SupportedModes;
            public readonly bool CanFire;
            public readonly bool Available;
            public readonly bool BlockedByCaster;
            public readonly bool BlindAndDeaf;
            public readonly bool BlindNeedsGlow;
            public readonly bool FlyOverhead;
            public readonly bool IgnorePartial;
            public readonly bool RequireLos;
            public readonly bool MustOpenGround;
            public readonly bool IsInstant;
            public readonly bool CasterIsTurret;
            public readonly bool CasterIsPawn;
            public readonly bool CanTargetSelf;
            public readonly float EffectiveRange;
            public readonly float ShotHeight;
            public readonly float ShooterMaxY;
            public readonly Thing Caster;
            public readonly Pawn ShooterPawn;
            public readonly Faction ShooterFaction;
            public readonly CompFireModes Modes;

            public CachedVerbInfo(
                byte fastKind, byte supportedModes, bool canFire, bool available,
                bool blockedByCaster, bool blindAndDeaf, bool blindNeedsGlow,
                bool flyOverhead, bool ignorePartial, bool requireLos, bool mustOpenGround,
                bool isInstant, bool casterIsTurret, bool casterIsPawn, bool canTargetSelf,
                float effectiveRange, float shotHeight, float shooterMaxY,
                Thing caster, Pawn shooterPawn, Faction shooterFaction, CompFireModes modes)
            {
                FastKind = fastKind;
                SupportedModes = supportedModes;
                CanFire = canFire;
                Available = available;
                BlockedByCaster = blockedByCaster;
                BlindAndDeaf = blindAndDeaf;
                BlindNeedsGlow = blindNeedsGlow;
                FlyOverhead = flyOverhead;
                IgnorePartial = ignorePartial;
                RequireLos = requireLos;
                MustOpenGround = mustOpenGround;
                IsInstant = isInstant;
                CasterIsTurret = casterIsTurret;
                CasterIsPawn = casterIsPawn;
                CanTargetSelf = canTargetSelf;
                EffectiveRange = effectiveRange;
                ShotHeight = shotHeight;
                ShooterMaxY = shooterMaxY;
                Caster = caster;
                ShooterPawn = shooterPawn;
                ShooterFaction = shooterFaction;
                Modes = modes;
            }
        }

        private static Map lastLightingMap;
        private static LightingTracker lastLightingTracker;
        private static readonly Dictionary<Verb, float> EffectiveRangeByVerb = new(64);
        private static readonly Dictionary<int, float> CollisionMaxYByThingId = new(256);
        private static readonly Dictionary<Verb, CachedVerbInfo> VerbInfoByVerb = new(64);
        private static int effectiveRangeTick = -1;

        private static void EnsurePerTickCaches(int tick)
        {
            if (tick != effectiveRangeTick)
            {
                EffectiveRangeByVerb.Clear();
                CollisionMaxYByThingId.Clear();
                VerbInfoByVerb.Clear();
                effectiveRangeTick = tick;
            }
        }

        private static void InvalidatePerTickVerbCaches()
        {
            EffectiveRangeByVerb.Clear();
            VerbInfoByVerb.Clear();
        }

        private static byte ClassifyFastKind(Type verbType)
        {
            if (verbType == typeof(Verb_ShootCE)
                || verbType == typeof(Verb_ShootCEOneUse)
                || verbType == typeof(Verb_ShootCEOneUseStatic))
            {
                return FastShoot;
            }

            if (verbType == typeof(Verb_LaunchProjectileCE)
                || verbType == typeof(Verb_LaunchProjectileStaticCE))
            {
                return FastLaunch;
            }

            if (verbType == typeof(Verb_ThrowGrenade))
            {
                return FastGrenade;
            }

            return FastFallback;
        }

        private static CachedVerbInfo GetVerbInfo(Verb_LaunchProjectileCE launchVerb, int tick)
        {
            EnsurePerTickCaches(tick);
            if (VerbInfoByVerb.TryGetValue(launchVerb, out CachedVerbInfo cached))
            {
                return cached;
            }

            byte fastKind = ClassifyFastKind(launchVerb.GetType());
            CompFireModes modes = Modes(launchVerb);
            byte supported = 0;
            if (modes == null)
            {
                supported = ModeSnapshotBit;
            }
            else
            {
                List<AimMode> avail = modes.AvailableAimModes;
                for (int i = 0; i < avail.Count; i++)
                {
                    switch (avail[i])
                    {
                        case AimMode.AimedShot: supported |= ModeAimedBit; break;
                        case AimMode.Snapshot: supported |= ModeSnapshotBit; break;
                        case AimMode.SuppressFire: supported |= ModeSuppressBit; break;
                    }
                }
            }

            bool canFire = CanBeFiredFast(launchVerb.EquipmentSource?.TryGetComp<CompAmmoUser>());
            bool available = launchVerb.Available();
            Thing caster = launchVerb.caster;
            Pawn shooterPawn = launchVerb.ShooterPawn;
            Faction shooterFaction = shooterPawn?.Faction;
            bool casterIsTurret = caster?.def.building?.IsTurret ?? false;
            bool casterIsPawn = launchVerb.CasterIsPawn;
            bool canTargetSelf = launchVerb.verbProps.targetParams.canTargetSelf;

            bool blindAndDeaf = false;
            bool blindNeedsGlow = false;
            if (fastKind >= FastShoot && shooterPawn != null
                && !shooterPawn.health.capacities.CapableOf(PawnCapacityDefOf.Sight))
            {
                if (!shooterPawn.health.capacities.CapableOf(PawnCapacityDefOf.Hearing))
                {
                    blindAndDeaf = true;
                }
                else
                {
                    blindNeedsGlow = true;
                }
            }

            bool blockedByCaster = false;
            if (shooterPawn != null)
            {
                if (shooterPawn.story != null && shooterPawn.WorkTagIsDisabled(WorkTags.Violent))
                {
                    blockedByCaster = true;
                }
                else if (shooterPawn.apparel != null)
                {
                    List<Apparel> wornApparel = shooterPawn.apparel.WornApparel;
                    for (int i = 0; i < wornApparel.Count; i++)
                    {
                        Apparel current = wornApparel[i];
                        if (!current.AllowVerbCast(launchVerb)
                            && !(current.TryGetComp<CompShield>() != null && casterIsTurret))
                        {
                            blockedByCaster = true;
                            break;
                        }
                    }
                }
            }

            ThingDef projDef = launchVerb.Projectile;
            bool flyOverhead = projDef?.projectile != null && projDef.projectile.flyOverhead;
            bool isInstant = projDef?.projectile is ProjectilePropertiesCE pprop && pprop.isInstant;
            VerbPropertiesCE vpce = launchVerb.VerbPropsCE;
            bool ignorePartial = vpce.ignorePartialLoSBlocker;
            bool requireLos = launchVerb.verbProps.requireLineOfSight;
            bool mustOpenGround = launchVerb.verbProps.mustCastOnOpenGround;

            float effRange;
            if (!EffectiveRangeByVerb.TryGetValue(launchVerb, out effRange))
            {
                effRange = launchVerb.EffectiveRange;
                EffectiveRangeByVerb[launchVerb] = effRange;
            }

            float shotHeight = caster != null && fastKind != FastFallback ? launchVerb.ShotHeight : 0f;
            float shooterMaxY = caster != null && fastKind != FastFallback ? GetCollisionMaxYCached(caster) : 0f;

            var info = new CachedVerbInfo(
                fastKind, supported, canFire, available,
                blockedByCaster, blindAndDeaf, blindNeedsGlow,
                flyOverhead, ignorePartial, requireLos, mustOpenGround,
                isInstant, casterIsTurret, casterIsPawn, canTargetSelf,
                effRange, shotHeight, shooterMaxY,
                caster, shooterPawn, shooterFaction, modes);
            VerbInfoByVerb[launchVerb] = info;
            return info;
        }

        public float EffectiveRange(Verb verb)
        {
            if (verb == null) return 0f;
            EnsurePerTickCaches(Find.TickManager?.TicksGame ?? -1);

            if (EffectiveRangeByVerb.TryGetValue(verb, out float cached))
            {
                return cached;
            }

            float range = verb.EffectiveRange;
            EffectiveRangeByVerb[verb] = range;
            return range;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float GetCollisionMaxYCached(Thing thing)
        {
            if (thing == null)
            {
                return 0f;
            }

            EnsurePerTickCaches(Find.TickManager?.TicksGame ?? -1);
            int id = thing.thingIDNumber;
            if (CollisionMaxYByThingId.TryGetValue(id, out float cached))
            {
                return cached;
            }

            float maxY = new CollisionVertical(thing).Max;
            CollisionMaxYByThingId[id] = maxY;
            return maxY;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool OutOfRangeFast(IntVec3 root, LocalTargetInfo targ, CellRect cellRect, Verb verb, float effRange)
        {
            float minRange = verb.verbProps.EffectiveMinRange(targ, verb.caster);
            float distSq = cellRect.ClosestDistSquaredTo(root);
            return distSq > effRange * effRange || distSq < minRange * minRange;
        }

        private static LightingTracker GetLightingTrackerCached(Map map)
        {
            if (!ReferenceEquals(map, lastLightingMap))
            {
                lastLightingMap = map;
                lastLightingTracker = map != null ? map.GetLightingTracker() : null;
            }

            return lastLightingTracker;
        }

        private static CompFireModes Modes(Verb verb) => verb?.EquipmentSource?.TryGetComp<CompFireModes>();

        private static AimMode? GameMode(Verb verb, CeAimMode mode)
        {
            if (verb is not Verb_LaunchProjectileCE) return null;

            AimMode requested;
            switch (mode)
            {
                case CeAimMode.AimedShot: requested = AimMode.AimedShot; break;
                case CeAimMode.SuppressFire: requested = AimMode.SuppressFire; break;
                case CeAimMode.Snapshot: requested = AimMode.Snapshot; break;
                default: return null;
            }

            var modes = Modes(verb);
            if (modes == null) return mode == CeAimMode.Snapshot ? AimMode.Snapshot : null;
            return modes.AvailableAimModes.Contains(requested) ? requested : null;
        }

        public bool SupportsMode(Verb verb, CeAimMode mode) => GameMode(verb, mode).HasValue;

        public bool CanFire(Verb verb) => CanBeFiredFast(verb.EquipmentSource?.TryGetComp<CompAmmoUser>());

        public bool CanHit(Verb verb, CeAimMode mode, IntVec3 origin, LocalTargetInfo target)
        {
            byte bit = mode == CeAimMode.AimedShot ? ModeAimedBit
                : mode == CeAimMode.Snapshot ? ModeSnapshotBit
                : mode == CeAimMode.SuppressFire ? ModeSuppressBit
                : (byte)0;
            if (bit == 0) return false;
            return (CanHitModes(verb, origin, target, bit) & bit) != 0;
        }

        /// <summary>
        /// Evaluates up to all 3 CE aim modes (AimedShot=1, Snapshot=2, SuppressFire=4) in a single
        /// zero-allocation pass matching Verb_ShootCE.CanHitTargetFrom / Verb_LaunchProjectileCE.CanHitTargetFrom.
        /// AimedShot and Snapshot share identical LOS; SuppressFire only relaxes partial-cover checks,
        /// so a successful normal LOS pass immediately validates all supported modes.
        /// </summary>
        public byte CanHitModes(Verb verb, IntVec3 origin, LocalTargetInfo target, byte requestedMask)
        {
            if (requestedMask == 0 || verb is not Verb_LaunchProjectileCE launchVerb)
            {
                return 0;
            }

            int tick = Find.TickManager?.TicksGame ?? -1;
            CachedVerbInfo info = GetVerbInfo(launchVerb, tick);
            if (!info.CanFire)
            {
                return 0;
            }

            byte supported = (byte)(info.SupportedModes & requestedMask);
            if (supported == 0)
            {
                return 0;
            }

            if (info.FastKind == FastFallback)
            {
                return CanHitModesFallback(verb, info.Modes, origin, target, supported);
            }

            if (!info.Available || info.BlindAndDeaf)
            {
                return 0;
            }

            if (info.BlindNeedsGlow)
            {
                float dist = target.Cell.DistanceTo(origin);
                if (dist >= 5f)
                {
                    LightingTracker tracker = GetLightingTrackerCached(info.ShooterPawn.Map);
                    if (tracker != null && tracker.GetGlowForCell(target.Cell) / dist < 0.1f)
                    {
                        return 0;
                    }
                }
            }

            Thing caster = info.Caster;
            if (caster is Building_TurretGunCE turret && turret.targetingWorldMap && turret.globalTargetInfo.IsValid)
            {
                return supported;
            }

            Map map = caster?.Map;
            if (map == null || !target.Cell.InBounds(map) || !origin.InBounds(map))
            {
                return 0;
            }

            if (target.Thing != null && target.Thing == caster)
            {
                return info.CanTargetSelf ? supported : (byte)0;
            }

            if (info.FlyOverhead)
            {
                RoofDef roofDef = map.roofGrid.RoofAt(target.Cell);
                if (roofDef != null && roofDef.isThickRoof)
                {
                    return 0;
                }
            }

            if (info.BlockedByCaster)
            {
                return 0;
            }

            bool needNormal = (supported & (ModeAimedBit | ModeSnapshotBit)) != 0;
            bool needSuppress = (supported & ModeSuppressBit) != 0;
            bool ignorePartial = info.IgnorePartial;
            float effRange = info.EffectiveRange;

            if (needNormal || ignorePartial)
            {
                if (TryFindCeShootLineFast(launchVerb, in info, map, tick, origin, target, suppressFire: false, out ShootLine line, out bool outOfRange))
                {
                    return supported;
                }

                if (info.FastKind == FastGrenade)
                {
                    line = new ShootLine(origin, target.Cell);
                }

                if (CheckMinRangeInCover(launchVerb, map, origin, target, effRange, in line))
                {
                    return supported;
                }

                if (!needSuppress || ignorePartial || outOfRange)
                {
                    return 0;
                }

                return TryFindCeShootLineFast(launchVerb, in info, map, tick, origin, target, suppressFire: true, out _, out _)
                    ? ModeSuppressBit
                    : (byte)0;
            }

            // Only SuppressFire requested.
            if (TryFindCeShootLineFast(launchVerb, in info, map, tick, origin, target, suppressFire: true, out ShootLine supLine, out _))
            {
                return ModeSuppressBit;
            }

            if (info.FastKind == FastGrenade)
            {
                supLine = new ShootLine(origin, target.Cell);
            }

            return CheckMinRangeInCover(launchVerb, map, origin, target, effRange, in supLine) ? ModeSuppressBit : (byte)0;
        }

        /// <summary>
        /// Zero-allocation exact port of Verb_LaunchProjectileCE.CanHitTargetFrom / Verb_ShootCE.CanHitTargetFrom
        /// (for turret arc checks in CandidateStage.Breach and Features).
        /// </summary>
        public bool CanHitTargetFrom(Verb verb, IntVec3 origin, LocalTargetInfo target)
        {
            if (verb is not Verb_LaunchProjectileCE launchVerb)
            {
                return verb.CanHitTargetFrom(origin, target);
            }

            int tick = Find.TickManager?.TicksGame ?? -1;
            CachedVerbInfo info = GetVerbInfo(launchVerb, tick);
            if (info.FastKind == FastFallback)
            {
                return verb.CanHitTargetFrom(origin, target);
            }

            if (info.BlindAndDeaf)
            {
                return false;
            }

            if (info.BlindNeedsGlow)
            {
                float dist = target.Cell.DistanceTo(origin);
                if (dist >= 5f)
                {
                    LightingTracker tracker = GetLightingTrackerCached(info.ShooterPawn.Map);
                    if (tracker != null && tracker.GetGlowForCell(target.Cell) / dist < 0.1f)
                    {
                        return false;
                    }
                }
            }

            Thing caster = info.Caster;
            if (caster is Building_TurretGunCE turret && turret.targetingWorldMap && turret.globalTargetInfo.IsValid)
            {
                return true;
            }

            Map map = caster?.Map;
            if (map == null || !target.Cell.InBounds(map) || !origin.InBounds(map))
            {
                return false;
            }

            if (target.Thing != null && target.Thing == caster)
            {
                return info.CanTargetSelf;
            }

            if (info.FlyOverhead)
            {
                RoofDef roofDef = map.roofGrid.RoofAt(target.Cell);
                if (roofDef != null && roofDef.isThickRoof)
                {
                    return false;
                }
            }

            if (info.BlockedByCaster)
            {
                return false;
            }

            bool suppress = info.Modes?.CurrentAimMode == AimMode.SuppressFire;
            if (TryFindCeShootLineFast(launchVerb, in info, map, tick, origin, target, suppress, out ShootLine line, out _))
            {
                return true;
            }

            if (info.FastKind == FastGrenade)
            {
                line = new ShootLine(origin, target.Cell);
            }

            return CheckMinRangeInCover(launchVerb, map, origin, target, info.EffectiveRange, in line);
        }

        private static byte CanHitModesFallback(Verb verb, CompFireModes modes, IntVec3 origin, LocalTargetInfo target, byte supported)
        {
            if (modes == null)
            {
                return (supported & ModeSnapshotBit) != 0 && verb.Available() && verb.CanHitTargetFrom(origin, target)
                    ? ModeSnapshotBit
                    : (byte)0;
            }

            AimMode saved = modes.CurrentAimMode;
            byte result = 0;
            try
            {
                if ((supported & ModeAimedBit) != 0)
                {
                    modes.CurrentAimMode = AimMode.AimedShot;
                    if (verb.Available() && verb.CanHitTargetFrom(origin, target)) result |= ModeAimedBit;
                }

                if ((supported & ModeSnapshotBit) != 0)
                {
                    modes.CurrentAimMode = AimMode.Snapshot;
                    if (verb.Available() && verb.CanHitTargetFrom(origin, target)) result |= ModeSnapshotBit;
                }

                if ((supported & ModeSuppressBit) != 0)
                {
                    modes.CurrentAimMode = AimMode.SuppressFire;
                    if (verb.Available() && verb.CanHitTargetFrom(origin, target)) result |= ModeSuppressBit;
                }
            }
            finally
            {
                modes.CurrentAimMode = saved;
            }

            return result;
        }

        private static bool CheckMinRangeInCover(Verb_LaunchProjectileCE verb, Map map, IntVec3 root, LocalTargetInfo target, float effRange, in ShootLine shootLine)
        {
            int distSq = (root - target.Cell).LengthHorizontalSquared;
            if (distSq > effRange * effRange)
            {
                return false;
            }

            float minRange = verb.verbProps.minRange;
            if (distSq >= minRange * minRange)
            {
                return false;
            }

            VerbPropertiesCE vpce = verb.VerbPropsCE;
            float mric = vpce.minRangeInCover;
            if (mric <= -1f || distSq < mric * mric)
            {
                return false;
            }

            // Walk interior cells of GenSight.PointsOnLineOfSight(shootLine.Source, shootLine.Dest).
            IntVec3 start = shootLine.Source;
            IntVec3 end = shootLine.Dest;
            bool sideOnEqual = start.x != end.x ? start.x < end.x : start.z < end.z;
            int dx = end.x - start.x;
            int dz = end.z - start.z;
            int absDx = dx >= 0 ? dx : -dx;
            int absDz = dz >= 0 ? dz : -dz;
            int x = start.x;
            int z = start.z;
            int n = 1 + absDx + absDz;
            int stepX = dx > 0 ? 1 : -1;
            int stepZ = dz > 0 ? 1 : -1;
            int error = absDx - absDz;
            int dx2 = absDx << 1;
            int dz2 = absDz << 1;

            int index = 0;
            int lastIndex = n - 1;
            while (n > 0)
            {
                if (index > 0 && index < lastIndex)
                {
                    var ivc = new IntVec3(x, 0, z);
                    Thing cover = ivc.GetFirstPawn(map) ?? ivc.GetCover(map);
                    if (cover != null && CE_Utility.GetBoundsFor(cover).size.y >= vpce.minCoverHeight)
                    {
                        return true;
                    }
                }

                if (error > 0 || (error == 0 && sideOnEqual))
                {
                    x += stepX;
                    error -= dz2;
                }
                else
                {
                    z += stepZ;
                    error += dx2;
                }

                index++;
                n--;
            }

            return false;
        }

        /// <summary>
        /// Zero-allocation exact port of Verb_LaunchProjectileCE.TryFindCEShootLineFromTo (matching
        /// CE's Verb.TryFindShootLineFromTo Harmony prefix, which always checks range).
        /// </summary>
        public bool TryFindShootLine(Verb verb, IntVec3 root, LocalTargetInfo target, bool ignoreRange, out ShootLine line)
        {
            if (verb is not Verb_LaunchProjectileCE launchVerb)
            {
                return verb.TryFindShootLineFromTo(root, target, out line, ignoreRange);
            }

            int tick = Find.TickManager?.TicksGame ?? -1;
            CachedVerbInfo info = GetVerbInfo(launchVerb, tick);
            if (info.FastKind == FastFallback)
            {
                return verb.TryFindShootLineFromTo(root, target, out line, ignoreRange);
            }

            Map map = info.Caster?.Map;
            if (map == null)
            {
                line = default;
                return false;
            }

            bool suppress = info.Modes?.CurrentAimMode == AimMode.SuppressFire;
            bool ok = TryFindCeShootLineFast(launchVerb, in info, map, tick, root, target, suppress, out line, out _);
            if (info.FastKind == FastGrenade)
            {
                line = new ShootLine(root, target.Cell);
            }

            return ok;
        }

        private static bool TryFindCeShootLineFast(Verb_LaunchProjectileCE verb, in CachedVerbInfo info, Map map, int tick,
            IntVec3 root, LocalTargetInfo targ, bool suppressFire, out ShootLine resultingLine, out bool outOfRange)
        {
            outOfRange = false;
            Vector3 targetPos = targ.Thing is Pawn ? targ.Thing.TrueCenter() : targ.Cell.ToVector3Shifted();
            if (targ.HasThing && targ.Thing.Map != map)
            {
                resultingLine = default;
                return false;
            }

            float effRange = info.EffectiveRange;
            if (effRange <= ShootTuning.MeleeRange)
            {
                resultingLine = new ShootLine(root, targetPos.ToIntVec3());
                return ReachabilityImmediate.CanReachImmediate(root, targ, map, PathEndMode.Touch, null);
            }

            CellRect cellRect = !targ.HasThing ? CellRect.SingleCell(targ.Cell) : targ.Thing.OccupiedRect();
            if (OutOfRangeFast(root, targ, cellRect, verb, effRange))
            {
                outOfRange = true;
                resultingLine = new ShootLine(root, targetPos.ToIntVec3());
                return false;
            }

            if (info.FlyOverhead)
            {
                resultingLine = new ShootLine(root, targetPos.ToIntVec3());
                return true;
            }

            Thing caster = info.Caster;
            Vector3 shotSource = root.ToVector3Shifted();
            shotSource.y = info.ShotHeight;
            if (info.CasterIsTurret)
            {
                Vector3 casterPos = caster.DrawPos;
                shotSource = new Vector3(casterPos.x, shotSource.y, casterPos.z);
            }

            // Precompute per-target invariants once outside the lean & cell loops.
            MapGeometryMirror mirror = MapGeometryMirror.For(map);
            mirror.SyncStandingPawns(tick);
            IntVec3 targCell = targ.Cell;
            Thing targThing = targ.Thing;
            Vector3 rayTargetPos;
            float adjustedShotHeight = shotSource.y;
            if (targThing != null)
            {
                float targetMaxY = GetCollisionMaxYCached(targThing);
                AdjustShotHeightFast(info.IsInstant, info.ShooterMaxY, map, mirror, caster, targThing, targCell, targetMaxY, ref adjustedShotHeight);
                Vector3 targDrawPos = targThing.DrawPos;
                rayTargetPos = new Vector3(targDrawPos.x, targetMaxY, targDrawPos.z);
                if (targThing is Pawn targPawn)
                {
                    rayTargetPos += targPawn.Drawer.leaner.LeanOffset * 0.6f;
                }
            }
            else
            {
                rayTargetPos = targCell.ToVector3Shifted();
            }

            Pawn shooterPawn = info.ShooterPawn;
            Faction shooterFaction = info.ShooterFaction;
            bool skipPartial = info.IgnorePartial || suppressFire;
            bool requireLos = info.RequireLos;
            bool mustOpenGround = info.MustOpenGround;
            Vector3 targetCellCenter = targCell.ToVector3Shifted();

            Vector3 directSource = new Vector3(shotSource.x, adjustedShotHeight, shotSource.z);
            if (CanHitCellFast(map, mirror, caster, shooterPawn, shooterFaction, directSource,
                targCell, targThing, rayTargetPos, targetCellCenter, requireLos, mustOpenGround, skipPartial))
            {
                resultingLine = new ShootLine(root, targCell);
                return true;
            }

            if (info.CasterIsPawn)
            {
                IntVec3 closest = cellRect.ClosestCellTo(root);
                Span<int> leanX = stackalloc int[9];
                Span<int> leanZ = stackalloc int[9];
                Span<int> leanDistSq = stackalloc int[9];
                int leanCount = mirror.FillLeanSources(root.x, root.z, closest.x, closest.z, leanX, leanZ);

                // Exact OrderBy(c => c.DistanceTo(targ.Cell)) via stable insertion sort on DistanceToSquared.
                for (int i = 0; i < leanCount; i++)
                {
                    int ddx = leanX[i] - targCell.x;
                    int ddz = leanZ[i] - targCell.z;
                    leanDistSq[i] = ddx * ddx + ddz * ddz;
                }

                for (int i = 1; i < leanCount; i++)
                {
                    int keyD = leanDistSq[i];
                    int keyX = leanX[i];
                    int keyZ = leanZ[i];
                    int j = i - 1;
                    while (j >= 0 && leanDistSq[j] > keyD)
                    {
                        leanDistSq[j + 1] = leanDistSq[j];
                        leanX[j + 1] = leanX[j];
                        leanZ[j + 1] = leanZ[j];
                        j--;
                    }

                    leanDistSq[j + 1] = keyD;
                    leanX[j + 1] = keyX;
                    leanZ[j + 1] = keyZ;
                }

                const float leanOffset = 0.5f - 0.001f;
                for (int i = 0; i < leanCount; i++)
                {
                    int lx = leanX[i];
                    int lz = leanZ[i];
                    if (lx == root.x && lz == root.z)
                    {
                        continue; // Identical to directSource tested above.
                    }

                    Vector3 leanedSource = new Vector3(
                        shotSource.x + (lx - root.x) * leanOffset,
                        adjustedShotHeight,
                        shotSource.z + (lz - root.z) * leanOffset);
                    if (CanHitCellFast(map, mirror, caster, shooterPawn, shooterFaction, leanedSource,
                        targCell, targThing, rayTargetPos, targetCellCenter, requireLos, mustOpenGround, skipPartial))
                    {
                        resultingLine = new ShootLine(new IntVec3(lx, 0, lz), targCell);
                        return true;
                    }
                }
            }

            resultingLine = new ShootLine(root, targCell);
            return false;
        }

        // Exact zero-allocation port of Verb_LaunchProjectileCE.AdjustShotHeight + GetHighestCoverAndSmokeForTarget.
        private static void AdjustShotHeightFast(bool isInstant, float shooterHeight, Map map, MapGeometryMirror mirror,
            Thing caster, Thing targetThing, IntVec3 targetCell, float targetMaxY, ref float shotHeight)
        {
            IntVec3 casterPos = caster.Position;
            int sx = targetCell.x;
            int sz = targetCell.z;
            int ex = casterPos.x;
            int ez = casterPos.z;
            int absDx = ex >= sx ? ex - sx : sx - ex;
            int absDz = ez >= sz ? ez - sz : sz - ez;
            int totalCells = 1 + absDx + absDz;
            Thing highestCover = null;
            float highestCoverHeight = 0f;
            if (totalCells >= 3)
            {
                int endCell = isInstant ? totalCells : totalCells / 2;
                bool sideOnEqual = sx != ex ? sx < ex : sz < ez;
                int stepX = ex > sx ? 1 : -1;
                int stepZ = ez > sz ? 1 : -1;
                int error = absDx - absDz;
                int dx2 = absDx << 1;
                int dz2 = absDz << 1;
                int x = sx;
                int z = sz;
                int w = mirror.SizeX;
                int h = mirror.SizeZ;
                byte[] hasCov = mirror.HasCover;
                byte[] anyPawn = mirror.AnyPawnCount;

                for (int i = 0; i < endCell; i++)
                {
                    if ((uint)x < (uint)w && (uint)z < (uint)h)
                    {
                        int cdx = x - ex;
                        int cdz = z - ez;
                        bool adj8 = cdx >= -1 && cdx <= 1 && cdz >= -1 && cdz <= 1 && (cdx != 0 || cdz != 0);
                        if (!adj8)
                        {
                            int idx = z * w + x;
                            if (hasCov[idx] != 0 && anyPawn[idx] == 0)
                            {
                                Thing newCover = map.coverGrid[idx];
                                if (newCover != null
                                    && (targetThing == null || !newCover.Equals(targetThing))
                                    && newCover.def.Fillage == FillCategory.Partial
                                    && !newCover.IsPlant()
                                    && newCover is not Building_TrapExplosive)
                                {
                                    float newCoverHeight = GetCollisionMaxYCached(newCover);
                                    if (highestCover == null || highestCoverHeight < newCoverHeight)
                                    {
                                        highestCover = newCover;
                                        highestCoverHeight = newCoverHeight;
                                    }
                                }
                            }
                        }
                    }

                    if (error > 0 || (error == 0 && sideOnEqual))
                    {
                        x += stepX;
                        error -= dz2;
                    }
                    else
                    {
                        z += stepZ;
                        error += dx2;
                    }
                }
            }

            float coverHeight = highestCover != null ? highestCoverHeight : 0f;
            float centerOfVisibleTarget = (targetMaxY - coverHeight) / 2f + coverHeight;
            if (centerOfVisibleTarget > shotHeight)
            {
                if (centerOfVisibleTarget > shooterHeight)
                {
                    centerOfVisibleTarget = shooterHeight;
                }

                shotHeight = centerOfVisibleTarget;
            }
        }

        // Exact zero-allocation inline port of Verb_LaunchProjectileCE.CanHitCellFromCellIgnoringRange + GenSightCE.PointsOnLineOfSight.
        private static bool CanHitCellFast(Map map, MapGeometryMirror mirror, Thing caster, Pawn shooterPawn, Faction shooterFaction,
            Vector3 shotSource, IntVec3 targetLoc, Thing targetThing, Vector3 rayTargetPos, Vector3 endPos,
            bool requireLos, bool mustOpenGround, bool skipPartial)
        {
            if (mustOpenGround && (!targetLoc.Standable(map) || mirror.AnyPawnCount[targetLoc.z * mirror.SizeX + targetLoc.x] != 0))
            {
                return false;
            }

            if (!requireLos)
            {
                return true;
            }

            Ray shotLine = new Ray(shotSource, rayTargetPos - shotSource);
            IntVec3 sourceCell = shotSource.ToIntVec3();

            // Straight-line fast path matching GenSightCE.PointsOnStraightLineOfSight.
            if (shotSource.x == endPos.x)
            {
                int stepZ = endPos.z - shotSource.z >= 0f ? 1 : -1;
                float currentZ = shotSource.z;
                int x = sourceCell.x;
                while (stepZ > 0 ? currentZ <= endPos.z : currentZ >= endPos.z)
                {
                    int z = (int)currentZ;
                    if ((x != sourceCell.x || z != sourceCell.z) && (x != targetLoc.x || z != targetLoc.z))
                    {
                        if (!CanShootThroughCellFast(map, mirror, caster, shooterPawn, shooterFaction,
                            shotSource, sourceCell, targetLoc, targetThing, in shotLine, skipPartial, new IntVec3(x, 0, z)))
                        {
                            return false;
                        }
                    }

                    currentZ += stepZ;
                }

                return true;
            }

            if (shotSource.z == endPos.z)
            {
                int stepX = endPos.x - shotSource.x >= 0f ? 1 : -1;
                float currentX = shotSource.x;
                int z = sourceCell.z;
                while (stepX > 0 ? currentX <= endPos.x : currentX >= endPos.x)
                {
                    int x = (int)currentX;
                    if ((x != sourceCell.x || z != sourceCell.z) && (x != targetLoc.x || z != targetLoc.z))
                    {
                        if (!CanShootThroughCellFast(map, mirror, caster, shooterPawn, shooterFaction,
                            shotSource, sourceCell, targetLoc, targetThing, in shotLine, skipPartial, new IntVec3(x, 0, z)))
                        {
                            return false;
                        }
                    }

                    currentX += stepX;
                }

                return true;
            }

            // Diagonal DDA matching GenSightCE.PointsOnLineOfSight bit-for-bit without iterator or Math.Pow.
            float losX = endPos.x - shotSource.x;
            float losZ = endPos.z - shotSource.z;
            float curX = shotSource.x;
            float curZ = shotSource.z;
            int dStepX = losX >= 0f ? 1 : -1;
            int dStepZ = losZ >= 0f ? 1 : -1;
            float xzRatio = losX / losZ;

            while (IsWithinVector(curX, curZ, endPos.x, endPos.z, dStepX, dStepZ))
            {
                float nextXDist = dStepX;
                float fracX = curX % 1f;
                if (!NearlyEqual(fracX, 0f) && !NearlyEqual(MathF.Abs(fracX), 1f))
                {
                    nextXDist = (fracX >= 0.5f ? 1f - fracX : fracX) * dStepX;
                }

                float nxX = curX + nextXDist;
                float nxZ = curZ + (nextXDist / xzRatio);

                float nextZDist = dStepZ;
                float fracZ = curZ % 1f;
                if (!NearlyEqual(fracZ, 0f) && !NearlyEqual(MathF.Abs(fracZ), 1f))
                {
                    nextZDist = (fracZ >= 0.5f ? 1f - fracZ : fracZ) * dStepZ;
                }

                float nzX = curX + nextZDist * xzRatio;
                float nzZ = curZ + nextZDist;

                double dx1 = (double)nxX - curX;
                double dz1 = (double)nxZ - curZ;
                double dx2 = (double)nzX - curX;
                double dz2 = (double)nzZ - curZ;
                if (dx1 * dx1 + dz1 * dz1 < dx2 * dx2 + dz2 * dz2)
                {
                    curX = nxX;
                    curZ = nxZ;
                }
                else
                {
                    curX = nzX;
                    curZ = nzZ;
                }

                if (IsWithinVector(curX, curZ, endPos.x, endPos.z, dStepX, dStepZ))
                {
                    int cx = (int)(curX + 0.0001f * dStepX);
                    int cz = (int)(curZ + 0.0001f * dStepZ);
                    if ((cx != sourceCell.x || cz != sourceCell.z) && (cx != targetLoc.x || cz != targetLoc.z))
                    {
                        if (!CanShootThroughCellFast(map, mirror, caster, shooterPawn, shooterFaction,
                            shotSource, sourceCell, targetLoc, targetThing, in shotLine, skipPartial, new IntVec3(cx, 0, cz)))
                        {
                            return false;
                        }
                    }

                    if (NearlyEqual(curX, Mathf.RoundToInt(curX)) && NearlyEqual(curZ, Mathf.RoundToInt(curZ)))
                    {
                        int c1x = (int)(curX + (0.0001f * dStepX) - dStepX);
                        if ((c1x != sourceCell.x || cz != sourceCell.z) && (c1x != targetLoc.x || cz != targetLoc.z))
                        {
                            if (!CanShootThroughCellFast(map, mirror, caster, shooterPawn, shooterFaction,
                                shotSource, sourceCell, targetLoc, targetThing, in shotLine, skipPartial, new IntVec3(c1x, 0, cz)))
                            {
                                return false;
                            }
                        }

                        int c2z = (int)(curZ + (0.0001f * dStepZ) - dStepZ);
                        if ((cx != sourceCell.x || c2z != sourceCell.z) && (cx != targetLoc.x || c2z != targetLoc.z))
                        {
                            if (!CanShootThroughCellFast(map, mirror, caster, shooterPawn, shooterFaction,
                                shotSource, sourceCell, targetLoc, targetThing, in shotLine, skipPartial, new IntVec3(cx, 0, c2z)))
                            {
                                return false;
                            }
                        }
                    }
                }
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsWithinVector(float cx, float cz, float ex, float ez, int stepX, int stepZ)
        {
            if ((stepX > 0 && cx >= ex) || (stepX < 0 && cx <= ex))
            {
                return false;
            }

            if ((stepZ > 0 && cz >= ez) || (stepZ < 0 && cz <= ez))
            {
                return false;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool NearlyEqual(float a, float b) => a == b || MathF.Abs(a - b) < 0.0001f;

        private static bool CanShootThroughCellFast(Map map, MapGeometryMirror mirror, Thing caster, Pawn shooterPawn,
            Faction shooterFaction, Vector3 shotSource, IntVec3 sourceCell, IntVec3 targetLoc, Thing targetThing,
            in Ray shotLine, bool skipPartial, IntVec3 cell)
        {
            if ((uint)cell.x >= (uint)mirror.SizeX || (uint)cell.z >= (uint)mirror.SizeZ)
            {
                return true;
            }

            int idx = cell.z * mirror.SizeX + cell.x;
            bool hasCov = mirror.HasCover[idx] != 0;
            bool hasPawn = mirror.AnyPawnCount[idx] != 0;
            if (!hasCov && !hasPawn)
            {
                return true;
            }

            Thing pawn = hasPawn ? cell.GetFirstPawn(map) : null;
            Thing coverThing = hasCov ? map.coverGrid[idx] : null;
            float pawnHeight = pawn == null ? 0f : GetCollisionMaxYCached(pawn);
            float coverHeight = coverThing == null ? 0f : GetCollisionMaxYCached(coverThing);
            if ((pawnHeight > coverHeight ? pawnHeight : coverHeight) < shotSource.y)
            {
                return true;
            }

            Thing cover = pawn ?? coverThing;
            if (cover == null || cover == shooterPawn || cover == caster || cover == targetThing
                || cover.IsPlant() || (cover is Pawn && cover.HostileTo(caster)))
            {
                return true;
            }

            if (cover is Pawn { Downed: false, Faction: not null } cellPawn && shooterFaction != null
                && (shooterFaction == cellPawn.Faction || shooterFaction.RelationKindWith(cellPawn.Faction) == FactionRelationKind.Ally)
                && !cellPawn.AdjacentTo8WayOrInside(caster))
            {
                return false;
            }

            if (skipPartial && cover.def.Fillage != FillCategory.Full)
            {
                return true;
            }

            Bounds bounds = CE_Utility.GetBoundsFor(cover);
            if (cover.def.Fillage != FillCategory.Full && cover.AdjacentTo8WayOrInside(caster))
            {
                if (sourceCell.DistanceToSquared(targetLoc) > cell.DistanceToSquared(targetLoc))
                {
                    return cover is Pawn || bounds.size.y < shotSource.y;
                }
            }

            return !bounds.IntersectRay(shotLine);
        }

        public bool ApplyMode(Verb verb, CeAimMode mode)
        {
            if (mode == CeAimMode.None) return true;
            if (GameMode(verb, mode) is not AimMode selection) return false;

            var modes = Modes(verb);
            if (modes != null) modes.CurrentAimMode = selection;
            return true;
        }

        public bool CanDamageZeroFill(Verb verb)
        {
            ThingDef projectile = Projectile(verb);
            if (projectile?.projectile == null) return false;
            if (projectile.projectile.explosionRadius > 0f) return true;
            List<CompProperties> comps = projectile.comps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i] is CompProperties_ExplosiveCE or CompProperties_Fragments) return true;
                }
            }

            return false;
        }
    }
}
