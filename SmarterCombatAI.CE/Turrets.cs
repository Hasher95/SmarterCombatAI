using CombatExtended;
using CombatExtended.CombatExtended.Jobs.Utils;
using RimWorld;
using Verse;

namespace SmarterCombatAI.CombatExtended
{
    internal sealed partial class CombatExtendedAdapter
    {
        public Thing TurretGun(Building_Turret turret) => (turret as Building_TurretGunCE)?.Gun;

        public bool? ProjectileOverhead(Building_Turret turret) =>
            (turret as Building_TurretGunCE)?.Projectile?.projectile?.flyOverhead;

        public bool TurretActive(Building_Turret turret) => (turret as Building_TurretGunCE)?.Active ?? true;

        public bool TurretLoaded(Building_Turret turret) =>
            turret is not Building_TurretGunCE { isReloading: true } && TurretAmmo(turret)?.CanBeFiredNow != false;

        public int WarmupLeft(Building_Turret turret) => (turret as Building_TurretGunCE)?.burstWarmupTicksLeft ?? 0;

        public int CooldownLeft(Building_Turret turret) => (turret as Building_TurretGunCE)?.burstCooldownTicksLeft ?? 0;

        private static CompAmmoUser TurretAmmo(Building_Turret turret)
        {
            if (turret is Building_TurretGunCE ce) return ce.CompAmmo ?? ce.Gun?.TryGetComp<CompAmmoUser>();
            return (turret as Building_TurretGun)?.gun?.TryGetComp<CompAmmoUser>();
        }

        public float? AmmoFraction(Building_Turret turret)
        {
            var ammo = TurretAmmo(turret);
            if (ammo == null) return null;
            int capacity = ammo.MagSize;
            return capacity > 0 ? (float)ammo.CurMagCount / capacity : 1f;
        }

        public bool? HasSupply(Pawn pawn, Building_Turret turret)
        {
            var ammo = TurretAmmo(turret);
            if (ammo == null) return null;
            return ammo.CanBeFiredNow || turret is Building_TurretGunCE { isReloading: true }
                || JobGiverUtils_Reload.CanReload(pawn, turret);
        }

        public bool WithinArc(Building_Turret turret, LocalTargetInfo target) =>
            (turret as Building_TurretGunCE)?.CompFireArc?.WithinFireArc(target) ?? true;
    }
}
