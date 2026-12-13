using SmarterCombatAI.Control;
using SmarterCombatAI.CombatExtended;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using Verse;

namespace SmarterCombatAI.Observation.Families
{
    /// <summary>
    /// The structure rows (rwsim observation.cpp structure_row): the first 16 relevant structures, each
    /// with its relation, hit points, what makes it relevant, its fill and passability, its door's state
    /// (Building_Door Open, TicksToOpenNow, PawnCanOpen, FreePassage) or its turret's (it shoots now, its
    /// range, warmup and cooldown, whether it can hit the pawn), and the Attack mask's verdicts on it.
    /// </summary>
    internal sealed class StructureFamily
    {
        private static readonly AccessTools.FieldRef<Building_TurretGun, int> WarmupLeft =
            AccessTools.FieldRefAccess<Building_TurretGun, int>("burstWarmupTicksLeft");

        private static readonly AccessTools.FieldRef<Building_TurretGun, int> CooldownLeft =
            AccessTools.FieldRefAccess<Building_TurretGun, int>("burstCooldownTicksLeft");

        private readonly FieldSlot pos;
        private readonly FieldSlot relation;
        private readonly FieldSlot hpFraction;
        private readonly FieldSlot maxHp;
        private readonly FieldSlot turret;
        private readonly FieldSlot door;
        private readonly FieldSlot wall;
        private readonly FieldSlot cover;
        private readonly FieldSlot powerOrExplosive;
        private readonly FieldSlot flammable;
        private readonly FieldSlot highValue;
        private readonly FieldSlot pathBlocker;
        private readonly FieldSlot fillPercent;
        private readonly FieldSlot impassable;
        private readonly FieldSlot doorOpen;
        private readonly FieldSlot ticksToOpen;
        private readonly FieldSlot canOpenDoor;
        private readonly FieldSlot freePassage;
        private readonly FieldSlot turretActive;
        private readonly FieldSlot turretRange;
        private readonly FieldSlot turretWarmup;
        private readonly FieldSlot turretCooldown;
        private readonly FieldSlot turretCanHitMe;
        private readonly FieldSlot canShootNow;
        private readonly FieldSlot canMeleeNow;
        private readonly FieldSlot coverHeight;
        private readonly FieldSlot embrasure;
        private readonly FieldSlot blocksStandingOnly;
        private readonly FieldSlot oxygenPump;
        private readonly FieldSlot vacuumBarrier;
        private readonly FieldSlot lifeSupportPowered;
        private readonly FieldSlot powerRole;
        private readonly FieldSlot poweredDefenses;

        public StructureFamily(SchemaBinding binding)
        {
            FamilyBinding f = binding.Claim("structure");
            pos = f.RelPos("pos");
            relation = f.OneHot("relation", Labels.Relation);
            hpFraction = f.Linear("hp_fraction");
            maxHp = f.Log1p("max_hp");
            turret = f.Flag("turret");
            door = f.Flag("door");
            wall = f.Flag("wall");
            cover = f.Flag("cover");
            powerOrExplosive = f.Flag("power_or_explosive");
            flammable = f.Flag("flammable");
            highValue = f.Flag("high_value");
            pathBlocker = f.Flag("path_blocker");
            fillPercent = f.Linear("fill_percent");
            impassable = f.Flag("impassable");
            doorOpen = f.Flag("door_open");
            ticksToOpen = f.Ticks("ticks_to_open");
            canOpenDoor = f.Flag("can_open_door");
            freePassage = f.Flag("free_passage");
            turretActive = f.Flag("turret_active");
            turretRange = f.Linear("turret_range");
            turretWarmup = f.Ticks("turret_warmup_ticks_left");
            turretCooldown = f.Ticks("turret_cooldown_ticks_left");
            turretCanHitMe = f.Flag("turret_can_hit_me");
            canShootNow = f.Flag("can_shoot_now");
            canMeleeNow = f.Flag("can_melee_now");
            coverHeight = f.Linear("cover_height");
            embrasure = f.Flag("is_embrasure");
            blocksStandingOnly = f.Flag("blocks_standing_only");
            oxygenPump = f.Flag("oxygen_pump");
            vacuumBarrier = f.Flag("vacuum_barrier");
            lifeSupportPowered = f.Flag("life_support_powered");
            powerRole = f.OneHot("power_role", new[] { "producer", "battery", "transmitter" });
            poweredDefenses = f.Log1p("powered_defenses");
        }

        public void Write(ObservationBuilder builder)
        {
            Pawn pawn = builder.Context.Pawn;
            FamilySlots<Thing> rows = builder.Frame.Structures;
            for (int row = 0; row < rows.Count; row++)
            {
                StructureInfo info = builder.Targets.Structures[row];
                Thing thing = info.Thing;
                RowWriter w = rows.Writer(row);
                w.RelPos(pos, thing.Position.x - pawn.Position.x, thing.Position.z - pawn.Position.z);
                w.OneHot(relation, (int)info.Relation);
                float max = thing.GetStatValue(StatDefOf.MaxHitPoints, applyPostProcess: true, cacheStaleAfterTicks: 10);
                w.Linear(hpFraction, max > 0f ? UnityEngine.Mathf.Clamp01(thing.HitPoints / max) : 0f);
                w.Log1p(maxHp, max);
                w.Flag(turret, info.Turret);
                w.Flag(door, info.Door);
                w.Flag(wall, info.Wall);
                w.Flag(cover, info.Cover);
                w.Flag(powerOrExplosive, info.PowerOrExplosive);
                w.Flag(flammable, info.Flammable);
                w.Flag(highValue, info.HighValue);
                w.Flag(pathBlocker, info.PathBlocker);
                w.OneHot(powerRole, (int)info.PowerRole - 1);
                w.Log1p(poweredDefenses, info.PoweredDefenses);
                if (oxygenPump.Present && PawnReader.InVacuum(builder.Context.Map))
                {
                    bool pump = thing.TryGetComp<CompOxygenPusher>() != null;
                    bool barrier = thing is Building_VacBarrier;
                    w.Flag(oxygenPump, pump);
                    w.Flag(vacuumBarrier, barrier);
                    w.Flag(lifeSupportPowered, (pump || barrier) && thing.TryGetComp<CompPowerTrader>()?.PowerOn == true);
                }
                w.Linear(fillPercent, thing.def.fillPercent);
                w.Flag(impassable, thing.def.passability == Traversability.Impassable);
                if (thing is Building_Door buildingDoor)
                {
                    w.Flag(doorOpen, buildingDoor.Open);
                    w.Ticks(ticksToOpen, buildingDoor.Open ? 0 : buildingDoor.TicksToOpenNow);
                    w.Flag(canOpenDoor, buildingDoor.PawnCanOpen(pawn));
                    w.Flag(freePassage, buildingDoor.FreePassage);
                }

                if (info.Turret && thing is Building_TurretGun gun && gun.AttackVerb != null)
                {
                    w.Flag(turretActive, TurretCanFire(gun));
                    w.Linear(turretRange, gun.AttackVerb.EffectiveRange);
                    w.Ticks(turretWarmup, WarmupLeft(gun));
                    w.Ticks(turretCooldown, CooldownLeft(gun));
                    w.Flag(turretCanHitMe, pawn.Spawned && gun.AttackVerb.CanHitTargetFrom(gun.Position, pawn));
                }

                w.Flag(canShootNow, AttackMask.AllowsPrimary(builder.Frame, "structure", row));
                w.Flag(canMeleeNow, AttackMask.Allows(builder.Frame, "structure", row, "melee"));
                if (builder.UsesCombatExtended)
                {
                    float height = CeCover.CoverHeight(thing);
                    w.Linear(coverHeight, height);
                    w.Flag(embrasure, CeCover.Embrasure(thing));
                    w.Flag(blocksStandingOnly, thing.def.Fillage == FillCategory.Partial
                        && height < CeDetector.Api.StandingShotHeight(pawn));
                }
            }
        }

        /// <summary>Building_TurretGun.Tick's gates: spawned, Active, not stunned, manned when it has a CompMannable.</summary>
        public static bool TurretCanFire(Building_TurretGun gun)
        {
            CompMannable mannable = gun.GetComp<CompMannable>();
            bool stunned = gun.GetComp<CompStunnable>()?.StunHandler?.Stunned ?? false;
            return gun.Spawned && gun.Active && !stunned && (mannable == null || mannable.MannedNow);
        }
    }

    /// <summary>
    /// The cell target rows (rwsim observation.cpp, cell_target): a standing enemy's cell for a primary verb
    /// that targets cells, with its blast radius, the standing enemies and allies within it, and whether
    /// the Attack mask lets the primary verb hit it now.
    /// </summary>
    internal sealed class CellTargetFamily
    {
        private readonly FieldSlot pos;
        private readonly FieldSlot blastRadius;
        private readonly FieldSlot enemiesInBlast;
        private readonly FieldSlot alliesInBlast;
        private readonly FieldSlot canHitNow;

        public CellTargetFamily(SchemaBinding binding)
        {
            FamilyBinding f = binding.Claim("cell_target");
            pos = f.RelPos("pos");
            blastRadius = f.Linear("blast_radius");
            enemiesInBlast = f.Linear("enemies_in_blast");
            alliesInBlast = f.Linear("allies_in_blast");
            canHitNow = f.Flag("can_hit_now");
        }

        public void Write(ObservationBuilder builder)
        {
            Pawn pawn = builder.Context.Pawn;
            FamilySlots<IntVec3> rows = builder.Frame.CellTargets;
            for (int row = 0; row < rows.Count; row++)
            {
                CellTarget target = builder.Targets.Cells[row];
                RowWriter w = rows.Writer(row);
                w.RelPos(pos, target.Cell.x - pawn.Position.x, target.Cell.z - pawn.Position.z);
                w.Linear(blastRadius, builder.Targets.CellBlastRadius);
                w.Linear(enemiesInBlast, target.EnemiesInBlast);
                w.Linear(alliesInBlast, target.AlliesInBlast);
                w.Flag(canHitNow, AttackMask.AllowsPrimary(builder.Frame, "cell_target", row));
            }
        }
    }
}
