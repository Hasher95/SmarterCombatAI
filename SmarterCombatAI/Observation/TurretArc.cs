using RimWorld;
using SmarterCombatAI.Control;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>One firing arc per active turret, shared by movement and ability cells.</summary>
    internal readonly struct TurretArc
    {
        private readonly Building_Turret gun;
        private readonly Verb verb;
        private readonly CellRect rect;
        private readonly float minRangeSq;
        private readonly bool fastVanilla;

        internal readonly IntVec3 Pos;
        internal readonly StructureRelation Relation;
        internal readonly float RangeSq;
        internal readonly float ReachPlus2Sq;

        internal TurretArc(Building_Turret gun, StructureRelation relation)
        {
            this.gun = gun;
            verb = gun.AttackVerb;
            rect = gun.OccupiedRect();
            Pos = gun.Position;
            Relation = relation;

            float range = MountOrders.TurretEffectiveRange(gun);
            float minimum = MountOrders.TurretEffectiveMinRange(gun);
            RangeSq = range * range;
            minRangeSq = minimum * minimum;
            ReachPlus2Sq = (range + 2f) * (range + 2f);
            fastVanilla = !CeDetector.CodeLoaded && !verb.verbProps.IsMeleeAttack && range > ShootTuning.MeleeRange
                && !verb.verbProps.mustCastOnOpenGround && !MapGeometryMirror.VerbOverridesCanHitTargetFrom(verb);
        }

        internal static bool CanFire(Building_Turret gun)
        {
            if (!gun.Spawned || gun.AttackVerb == null || !MountOrders.TurretActive(gun)
                || MountOrders.TurretStunned(gun) || gun.GetComp<CompMannable>()?.MannedNow == false)
            {
                return false;
            }

            // CE's Available() can start a reload. Observations must only read the gun.
            return CeDetector.Api?.TurretLoaded(gun) ?? gun.AttackVerb.Available();
        }

        internal static bool CanHit(Building_Turret gun, LocalTargetInfo target)
        {
            return CeDetector.Api?.WithinArc(gun, target) != false
                && gun.AttackVerb.CanHitTargetFrom(gun.Position, target);
        }

        internal bool Covers(IntVec3 cell, MapGeometryMirror mirror)
        {
            if (fastVanilla && mirror != null)
            {
                return mirror.CanHitVanillaTurretCell(Pos, in rect, RangeSq, minRangeSq,
                    verb.verbProps.requireLineOfSight, cell);
            }

            return cell.DistanceToSquared(Pos) <= RangeSq && CanHit(gun, cell);
        }
    }
}
