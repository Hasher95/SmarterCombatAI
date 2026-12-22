using System;
using System.Collections.Generic;
using CombatExtended;
using RimWorld;
using Verse;

namespace SmarterCombatAI.CombatExtended
{
    internal enum CeVerbKind
    {
        Custom,
        Launch,
        Shoot,
        Grenade,
    }

    /// <summary>Shared geometry and caster restrictions for the targets considered by one verb.</summary>
    internal readonly struct CeVerbProfile
    {
        public readonly CeVerbKind Kind;
        public readonly Thing Caster;
        public readonly Pawn ShooterPawn;
        public readonly Faction ShooterFaction;
        public readonly CompFireModes Modes;
        public readonly float EffectiveRange;
        public readonly float ShotHeight;
        public readonly float ShooterMaxY;
        public readonly bool BlockedByCaster;
        public readonly bool BlindAndDeaf;
        public readonly bool BlindNeedsGlow;
        public readonly bool CasterIsTurret;
        public readonly bool CasterIsPawn;
        public readonly bool CanTargetSelf;
        public readonly bool FlyOverhead;
        public readonly bool IsInstant;
        public readonly bool IgnorePartial;
        public readonly bool RequireLos;
        public readonly bool MustOpenGround;

        internal CeVerbProfile(Verb_LaunchProjectileCE verb)
        {
            Kind = Classify(verb.GetType());
            Modes = CombatExtendedAdapter.Modes(verb);
            if (Kind == CeVerbKind.Custom)
            {
                return;
            }

            Caster = verb.caster;
            CasterIsPawn = verb.CasterIsPawn;
            CasterIsTurret = Caster?.def.building?.IsTurret ?? false;
            ShooterPawn = verb.ShooterPawn;
            ShooterFaction = ShooterPawn?.Faction;
            BlockedByCaster = PreventsCast(verb, ShooterPawn, CasterIsTurret);

            if ((Kind == CeVerbKind.Shoot || Kind == CeVerbKind.Grenade) && ShooterPawn != null
                && !ShooterPawn.health.capacities.CapableOf(PawnCapacityDefOf.Sight))
            {
                BlindNeedsGlow = ShooterPawn.health.capacities.CapableOf(PawnCapacityDefOf.Hearing);
                BlindAndDeaf = !BlindNeedsGlow;
            }

            CanTargetSelf = verb.verbProps.targetParams.canTargetSelf;
            ProjectileProperties projectile = verb.Projectile?.projectile;
            FlyOverhead = projectile?.flyOverhead == true;
            IsInstant = projectile is ProjectilePropertiesCE properties && properties.isInstant;
            IgnorePartial = verb.VerbPropsCE.ignorePartialLoSBlocker;
            RequireLos = verb.verbProps.requireLineOfSight;
            MustOpenGround = verb.verbProps.mustCastOnOpenGround;
            EffectiveRange = CeVerbCache.Range(verb);
            ShotHeight = Caster == null ? 0f : verb.ShotHeight;
            ShooterMaxY = CeVerbCache.CollisionHeight(Caster);
        }

        private static bool PreventsCast(Verb verb, Pawn pawn, bool turret)
        {
            if (pawn?.story != null && pawn.WorkTagIsDisabled(WorkTags.Violent))
            {
                return true;
            }
            if (pawn?.apparel == null)
            {
                return false;
            }

            foreach (Apparel item in pawn.apparel.WornApparel)
            {
                if (!item.AllowVerbCast(verb) && !(turret && item.TryGetComp<CompShield>() != null))
                {
                    return true;
                }
            }
            return false;
        }

        // A modded subclass may override targeting. Let its own methods handle those checks.
        internal static CeVerbKind Classify(Type verbType)
        {
            if (verbType == typeof(Verb_ShootCE)
                || verbType == typeof(Verb_ShootCEOneUse)
                || verbType == typeof(Verb_ShootCEOneUseStatic))
            {
                return CeVerbKind.Shoot;
            }

            if (verbType == typeof(Verb_LaunchProjectileCE)
                || verbType == typeof(Verb_LaunchProjectileStaticCE))
            {
                return CeVerbKind.Launch;
            }

            if (verbType == typeof(Verb_ThrowGrenade))
            {
                return CeVerbKind.Grenade;
            }

            return CeVerbKind.Custom;
        }
    }

    internal static class CeVerbCache
    {
        private static readonly Dictionary<Verb, float> Ranges = new(64);
        private static readonly Dictionary<int, float> Heights = new(256);
        private static readonly Dictionary<Verb, CeVerbProfile> Profiles = new(64);
        private static int cacheTick = -1;

        internal static void Clear()
        {
            Profiles.Clear();
            Ranges.Clear();
            Heights.Clear();
        }

        private static void Sync(int tick)
        {
            if (cacheTick != tick)
            {
                Clear();
                cacheTick = tick;
            }
        }

        internal static CeVerbProfile Profile(Verb_LaunchProjectileCE verb, int tick)
        {
            Sync(tick);
            if (!Profiles.TryGetValue(verb, out CeVerbProfile profile))
            {
                profile = new CeVerbProfile(verb);
                Profiles.Add(verb, profile);
            }
            return profile;
        }

        internal static float Range(Verb verb)
        {
            if (verb == null)
            {
                return 0f;
            }
            Sync(Find.TickManager?.TicksGame ?? -1);
            if (!Ranges.TryGetValue(verb, out float range))
            {
                range = verb.EffectiveRange;
                Ranges[verb] = range;
            }
            return range;
        }

        internal static float CollisionHeight(Thing thing)
        {
            if (thing == null)
            {
                return 0f;
            }
            Sync(Find.TickManager?.TicksGame ?? -1);
            if (!Heights.TryGetValue(thing.thingIDNumber, out float height))
            {
                height = new CollisionVertical(thing).Max;
                Heights[thing.thingIDNumber] = height;
            }
            return height;
        }
    }
}
