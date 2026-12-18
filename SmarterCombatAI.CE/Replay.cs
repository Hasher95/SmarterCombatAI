using CombatExtended;
using SmarterCombatAI.Replay;
using Verse;

namespace SmarterCombatAI.CombatExtended
{
    internal sealed partial class CombatExtendedAdapter
    {
        public object ProjectileReplay(Thing thing)
        {
            if (thing is not ProjectileCE projectile) return null;
            return ReplayState.ProjectileState(projectile, projectile.ExactPosition, projectile.launcher, projectile.intendedTarget);
        }

        public object PawnReplay(Pawn pawn, Verb primary)
        {
            var ammo = Ammo(pawn);
            var suppression = pawn.TryGetComp<CompSuppressable>();
            bool reloading = Reloading(pawn);
            return new
            {
                Ammo = ammo?.CurrentAmmo?.defName,
                SelectedAmmo = ammo?.SelectedAmmo?.defName,
                Magazine = ammo?.CurMagCount,
                MagazineSize = ammo?.MagSize,
                Reloading = reloading,
                ReloadTicks = reloading ? pawn.jobs.curDriver?.ticksLeftThisToil : null,
                Suppression = suppression == null ? null : ReplayState.Finite(suppression.CurrentSuppression),
                SuppressionThreshold = suppression == null ? null : ReplayState.Finite(suppression.SuppressionThreshold),
                Suppressed = suppression?.isSuppressed,
                Hunkered = Hunkering(suppression),
                AimMode = Modes(primary)?.CurrentAimMode.ToString(),
            };
        }
    }
}
