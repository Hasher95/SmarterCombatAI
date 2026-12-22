using System.Collections.Generic;
using CombatExtended;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using Verse;

namespace SmarterCombatAI.CombatExtended
{
    internal sealed partial class CombatExtendedAdapter
    {
        public float EffectiveRange(Verb verb) => CeVerbCache.Range(verb);

        public void ClearVerbCache() => CeVerbCache.Clear();

        internal static CompFireModes Modes(Verb verb) => verb?.EquipmentSource?.TryGetComp<CompFireModes>();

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

        // Availability can change between decisions in the same tick, even when geometry is unchanged.
        public CeAimMask AvailableModes(Verb verb)
        {
            if (verb is not Verb_LaunchProjectileCE || !CanBeFiredFast(verb.EquipmentSource?.TryGetComp<CompAmmoUser>()))
                return CeAimMask.None;

            CompFireModes modes = Modes(verb);
            if (modes == null)
                return verb.Available() ? CeAimMask.Snapshot : CeAimMask.None;

            CeAimMask supported = CeAimMask.None;
            foreach (AimMode mode in modes.AvailableAimModes)
                supported |= ModeMask(mode);

            if (CeVerbProfile.Classify(verb.GetType()) == CeVerbKind.Custom)
                return CheckCustomModes(verb, modes, supported);

            return verb.Available() ? supported : CeAimMask.None;
        }

        private static CeAimMask ModeMask(AimMode mode) => mode switch
        {
            AimMode.AimedShot => CeAimMask.AimedShot,
            AimMode.Snapshot => CeAimMask.Snapshot,
            AimMode.SuppressFire => CeAimMask.SuppressFire,
            _ => CeAimMask.None,
        };

        public bool CanHit(Verb verb, CeAimMode mode, IntVec3 origin, LocalTargetInfo target)
        {
            CeAimMask ready = AvailableModes(verb) & CeAimModes.Mask(mode);
            return CanHitModes(verb, origin, target, ready) != CeAimMask.None;
        }

        public CeAimMask CanHitModes(Verb verb, IntVec3 origin, LocalTargetInfo target, CeAimMask supported)
        {
            if (supported == CeAimMask.None || verb is not Verb_LaunchProjectileCE launchVerb)
            {
                return CeAimMask.None;
            }

            int tick = Find.TickManager?.TicksGame ?? -1;
            CeVerbProfile info = CeVerbCache.Profile(launchVerb, tick);
            if (info.Kind == CeVerbKind.Custom)
            {
                return info.Modes == null
                    ? (verb.CanHitTargetFrom(origin, target) ? CeAimMask.Snapshot : CeAimMask.None)
                    : CheckCustomModes(verb, info.Modes, supported, origin, target);
            }
            return AllowedByGeometry(launchVerb, in info, tick, origin, target, supported);
        }

        // RimWorld also asks whether a turret covers a cell, independently of current readiness.
        public bool CanHitTargetFrom(Verb verb, IntVec3 origin, LocalTargetInfo target)
        {
            if (verb is not Verb_LaunchProjectileCE launchVerb)
            {
                return verb.CanHitTargetFrom(origin, target);
            }

            int tick = Find.TickManager?.TicksGame ?? -1;
            CeVerbProfile info = CeVerbCache.Profile(launchVerb, tick);
            if (info.Kind == CeVerbKind.Custom)
            {
                return verb.CanHitTargetFrom(origin, target);
            }

            CeAimMask mode = info.Modes?.CurrentAimMode == AimMode.SuppressFire
                ? CeAimMask.SuppressFire : CeAimMask.Snapshot;
            return AllowedByGeometry(launchVerb, in info, tick, origin, target, mode) != CeAimMask.None;
        }

        private static CeAimMask AllowedByGeometry(Verb_LaunchProjectileCE launchVerb, in CeVerbProfile info,
            int tick, IntVec3 origin, LocalTargetInfo target, CeAimMask supported)
        {
            if (info.BlindAndDeaf)
            {
                return CeAimMask.None;
            }

            if (info.BlindNeedsGlow)
            {
                float dist = target.Cell.DistanceTo(origin);
                if (dist >= 5f)
                {
                    LightingTracker tracker = info.ShooterPawn.Map?.GetLightingTracker();
                    if (tracker != null && tracker.GetGlowForCell(target.Cell) / dist < 0.1f)
                    {
                        return CeAimMask.None;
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
                return CeAimMask.None;
            }

            if (target.Thing != null && target.Thing == caster)
            {
                return info.CanTargetSelf ? supported : CeAimMask.None;
            }

            if (info.FlyOverhead)
            {
                RoofDef roofDef = map.roofGrid.RoofAt(target.Cell);
                if (roofDef != null && roofDef.isThickRoof)
                {
                    return CeAimMask.None;
                }
            }

            if (info.BlockedByCaster)
            {
                return CeAimMask.None;
            }

            // Aimed and snapshot share a line. Suppression can allow partial cover.
            bool needNormal = (supported & (CeAimMask.AimedShot | CeAimMask.Snapshot)) != 0;
            bool needSuppress = (supported & CeAimMask.SuppressFire) != 0;
            bool ignorePartial = info.IgnorePartial;
            float effRange = info.EffectiveRange;

            if (needNormal || ignorePartial)
            {
                if (CeSight.TryFindLine(launchVerb, in info, map, tick, origin, target, suppressFire: false, out ShootLine line, out bool outOfRange))
                {
                    return supported;
                }

                if (info.Kind == CeVerbKind.Grenade)
                {
                    line = new ShootLine(origin, target.Cell);
                }

                if (CeSight.CheckMinRangeInCover(launchVerb, map, origin, target, effRange, in line))
                {
                    return supported;
                }

                if (!needSuppress || ignorePartial || outOfRange)
                {
                    return CeAimMask.None;
                }

                return CeSight.TryFindLine(launchVerb, in info, map, tick, origin, target, suppressFire: true, out _, out _)
                    ? CeAimMask.SuppressFire
                    : CeAimMask.None;
            }

            // Only SuppressFire requested.
            if (CeSight.TryFindLine(launchVerb, in info, map, tick, origin, target, suppressFire: true, out ShootLine supLine, out _))
            {
                return CeAimMask.SuppressFire;
            }

            if (info.Kind == CeVerbKind.Grenade)
            {
                supLine = new ShootLine(origin, target.Cell);
            }

            return CeSight.CheckMinRangeInCover(launchVerb, map, origin, target, effRange, in supLine) ? CeAimMask.SuppressFire : CeAimMask.None;
        }

        // A custom verb may depend on the selected mode in both Available and CanHitTargetFrom.
        private static CeAimMask CheckCustomModes(Verb verb, CompFireModes modes, CeAimMask requested,
            IntVec3 origin = default, LocalTargetInfo? target = null)
        {
            AimMode saved = modes.CurrentAimMode;
            CeAimMask result = CeAimMask.None;
            try
            {
                foreach (AimMode mode in modes.AvailableAimModes)
                {
                    CeAimMask bit = ModeMask(mode);
                    if ((requested & bit) == CeAimMask.None)
                        continue;

                    modes.CurrentAimMode = mode;
                    bool allowed = target.HasValue ? verb.CanHitTargetFrom(origin, target.Value) : verb.Available();
                    if (allowed)
                        result |= bit;
                }
            }
            finally
            {
                modes.CurrentAimMode = saved;
            }
            return result;
        }

        // CE's launch verbs enforce range even when the vanilla caller passes ignoreRange.
        public bool TryFindShootLine(Verb verb, IntVec3 root, LocalTargetInfo target, bool ignoreRange, out ShootLine line)
        {
            if (verb is not Verb_LaunchProjectileCE launchVerb)
            {
                return verb.TryFindShootLineFromTo(root, target, out line, ignoreRange);
            }

            int tick = Find.TickManager?.TicksGame ?? -1;
            CeVerbProfile info = CeVerbCache.Profile(launchVerb, tick);
            if (info.Kind == CeVerbKind.Custom)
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
            bool ok = CeSight.TryFindLine(launchVerb, in info, map, tick, root, target, suppress, out line, out _);
            if (info.Kind == CeVerbKind.Grenade)
            {
                line = new ShootLine(root, target.Cell);
            }

            return ok;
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
