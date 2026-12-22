using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation.Families
{
    /// <summary>What teammate and enemy rows both compute of the row's pawn (rwsim pawn_suite_row).</summary>
    internal static class PawnRows
    {
        /// <summary>The v2 fields of the row's pawn, with the down model both ways between it and the deciding pawn.</summary>
        public static PawnSuite Suite(ObservationBuilder builder, Pawn other, ref PawnSnapshot snap)
        {
            return new PawnSuite
            {
                Invisible = snap.Invisible,
                DrugBuffTicks = snap.DrugBuffTicks,
                Berserk = snap.Berserk,
                InSmoke = snap.InSmoke,
                ReadyAbilities = builder.PawnCache.Stats.GetReadyAbilities(ref snap, other, builder),
                ShotsToDownThem = PawnReader.ShotsToDown(builder.MyWeapon, in snap.DownStats, snap.Armor),
                ShotsToDownMe = PawnReader.ShotsToDown(snap.Weapon, builder.MyDownStats, builder.MyArmor),
                BuffTicks = snap.BuffTicks,
                DebuffTicks = snap.DebuffTicks,
                InsideShield = snap.InsideShieldAny,
                Psyfocus = snap.Psychic.Psyfocus,
                EntropyFraction = snap.Psychic.EntropyFraction,
            };
        }

        internal static float PawnCoverFrom(SightCache sight, Map map, Pawn target, IntVec3 shooterLoc)
        {
            if (!target.def.CanBenefitFromCover)
            {
                return 0f;
            }

            if (target.def.size.x == 1 && target.def.size.z == 1)
            {
                return sight.CoverFrom(shooterLoc, target.Position);
            }

            return CoverUtility.CalculateOverallBlockChance(target, shooterLoc, map);
        }
    }

    /// <summary>
    /// The teammate rows (rwsim observation.cpp teammate_row): position, health, flight, main attack,
    /// shield, carried drugs, its cover from the nearest standing enemy, who controls it and, when the
    /// tier lets the team see intents, its intent under the brain; its stance; the v2 suite; v4's fire.
    /// </summary>
    internal sealed class TeammateFamily
    {
        private readonly FieldSlot pos;
        private readonly HealthFields health;
        private readonly CePawnFields ce;
        private readonly FieldSlot downed;
        private readonly FieldSlot fleeing;
        private readonly WeaponFields weapon;
        private readonly FieldSlot shieldEnergy;
        private readonly FieldSlot hasShield;
        private readonly FieldSlot combatDrugs;
        private readonly FieldSlot cover;
        private readonly FieldSlot vipValue;
        private readonly FieldSlot carryingObjective;
        private readonly FieldSlot controller;
        private readonly FieldSlot intentKnown;
        private readonly FieldSlot intent;
        private readonly FieldSlot intentHasTarget;
        private readonly FieldSlot intentTarget;
        private readonly FieldSlot intentAge;
        private readonly StanceFields stance;
        private readonly PawnSuiteFields suite;
        private readonly VacuumPawnFields vacuum;
        private readonly FieldSlot isOnFire;

        public TeammateFamily(SchemaBinding binding)
        {
            FamilyBinding f = binding.Claim("teammate");
            vacuum = new VacuumPawnFields(f);
            pos = f.RelPos("pos");
            health = new HealthFields(f);
            ce = new CePawnFields(f);
            downed = f.Flag("downed");
            fleeing = f.Flag("fleeing");
            weapon = new WeaponFields(f);
            shieldEnergy = f.Linear("shield_energy");
            hasShield = f.Flag("has_shield");
            combatDrugs = f.Linear("combat_drugs");
            cover = f.Linear("cover");
            vipValue = f.Linear("vip_value");
            carryingObjective = f.Flag("is_carrying_objective");
            controller = f.OneHot("controller", Labels.Controller);
            intentKnown = f.Flag("intent_known");
            intent = f.OneHot("intent", Labels.Intent);
            intentHasTarget = f.Flag("intent_has_target");
            intentTarget = f.RelPos("intent_target");
            intentAge = f.Ticks("intent_age");
            stance = new StanceFields(f);
            suite = new PawnSuiteFields(f);
            isOnFire = f.Flag("is_on_fire");
        }

        public void Write(ObservationBuilder builder)
        {
            FamilySlots<Pawn> rows = builder.Frame.Teammates;
            for (int row = 0; row < rows.Count; row++)
            {
                WriteRow(builder, rows.Writer(row), rows[row]);
            }
        }

        private void WriteRow(ObservationBuilder builder, RowWriter w, Pawn mate)
        {
            DecisionContext context = builder.Context;
            Pawn pawn = context.Pawn;
            ref PawnSnapshot snap = ref builder.PawnCache.Get(mate, builder, isSelf: false);
            vacuum.Write(w, mate);
            w.RelPos(pos, mate.Position.x - pawn.Position.x, mate.Position.z - pawn.Position.z);
            health.Write(w, snap.Health);
            w.Flag(downed, mate.Downed);
            w.Flag(fleeing, snap.Fleeing);
            if (builder.UsesCombatExtended)
            {
                ce.Write(w, snap.CeState);
            }

            weapon.Write(w, snap.Weapon);
            w.Linear(shieldEnergy, snap.ShieldFraction);
            w.Flag(hasShield, snap.Shield != null);
            w.Linear(combatDrugs, snap.CarriedCombatDrugs);
            w.Linear(cover, CoverFromNearestStandingEnemy(builder, context, mate));
            w.Linear(vipValue, DecisionContext.VipValue(mate));
            w.Flag(carryingObjective, DecisionContext.CarriesObjective(mate));

            bool controlled = BrainControl.IsControlled(mate);
            w.OneHot(controller, controlled ? 1 : 0);
            bool known = controlled && context.Tier.SeeIntents;
            w.Flag(intentKnown, known);
            if (known)
            {
                BrainIntent theirs = BrainControl.Intent(mate);
                w.OneHot(intent, (int)(theirs.Kind == IntentKind.ManTurret ? IntentKind.Idle : theirs.Kind));
                IntVec3 cell = theirs.Target.IsValid ? theirs.Target.Cell : IntVec3.Invalid;
                w.Flag(intentHasTarget, cell.IsValid);
                w.RelPos(intentTarget, cell.IsValid ? cell.x - pawn.Position.x : 0, cell.IsValid ? cell.z - pawn.Position.z : 0);
                w.Ticks(intentAge, theirs.ChangedTick >= 0 ? context.Tick - theirs.ChangedTick : 0);
            }
            else
            {
                w.OneHot(intent, -1);
                w.Flag(intentHasTarget, false);
                w.RelPos(intentTarget, 0, 0);
                w.Ticks(intentAge, 0);
            }

            stance.Write(w, snap.Stance);
            suite.Write(w, PawnRows.Suite(builder, mate, ref snap));
            w.Flag(isOnFire, snap.OnFire);
        }

        // The teammate's cover from the first standing enemy row (CoverUtility.CalculateOverallBlockChance).
        private static float CoverFromNearestStandingEnemy(ObservationBuilder builder, DecisionContext context, Pawn mate)
        {
            for (int i = 0; i < context.Enemies.Count; i++)
            {
                if (!context.Enemies[i].Downed)
                {
                    return PawnRows.PawnCoverFrom(builder.Sight, context.Map, mate, context.Enemies[i].Position);
                }
            }

            return 0f;
        }
    }

    /// <summary>
    /// The enemy rows (rwsim observation.cpp enemy_row): position, health, flight, main attack, armor,
    /// shield, stance; the pair features (hit chance each way by ShotReport.HitReportFor, cover each way
    /// by CoverUtility.CalculateOverallBlockChance, DPS after armor each way, time to reach it in melee,
    /// a teammate in the line of fire), the Attack mask's verdicts on it, whether it sees the pawn
    /// (AttackTargetFinder.CanSee) and aims at it, how many teammates target it; and the v2 suite.
    /// </summary>
    internal sealed class EnemyFamily
    {
        private readonly FieldSlot pos;
        private readonly HealthFields health;
        private readonly CePawnFields ce;
        private readonly FieldSlot downed;
        private readonly FieldSlot fleeing;
        private readonly WeaponFields weapon;
        private readonly FieldSlot armorSharp;
        private readonly FieldSlot armorBlunt;
        private readonly FieldSlot armorHeat;
        private readonly FieldSlot shieldEnergy;
        private readonly FieldSlot hasShield;
        private readonly StanceFields stance;
        private readonly FieldSlot myHitChance;
        private readonly FieldSlot theirHitChance;
        private readonly FieldSlot myCover;
        private readonly FieldSlot theirCover;
        private readonly FieldSlot myDps;
        private readonly FieldSlot theirDps;
        private readonly FieldSlot meleeReachable;
        private readonly FieldSlot meleeEta;
        private readonly FieldSlot allyInLineOfFire;
        private readonly FieldSlot canShootNow;
        private readonly FieldSlot penetrateThemSharp;
        private readonly FieldSlot penetrateThemBlunt;
        private readonly FieldSlot penetrateMeSharp;
        private readonly FieldSlot penetrateMeBlunt;
        private readonly FieldSlot canMeleeNow;
        private readonly FieldSlot seesMe;
        private readonly FieldSlot aimingAtMe;
        private readonly FieldSlot teammatesTargeting;
        private readonly PawnSuiteFields suite;
        private readonly VacuumPawnFields vacuum;
        private readonly LineOfFire lineOfFire = new LineOfFire();

        public EnemyFamily(SchemaBinding binding)
        {
            FamilyBinding f = binding.Claim("enemy");
            vacuum = new VacuumPawnFields(f);
            pos = f.RelPos("pos");
            health = new HealthFields(f);
            ce = new CePawnFields(f);
            downed = f.Flag("downed");
            fleeing = f.Flag("fleeing");
            weapon = new WeaponFields(f);
            armorSharp = f.Linear("armor_sharp");
            armorBlunt = f.Linear("armor_blunt");
            armorHeat = f.Linear("armor_heat");
            shieldEnergy = f.Linear("shield_energy");
            hasShield = f.Flag("has_shield");
            stance = new StanceFields(f);
            myHitChance = f.Linear("my_hit_chance");
            theirHitChance = f.Linear("their_hit_chance");
            myCover = f.Linear("my_cover");
            theirCover = f.Linear("their_cover");
            myDps = f.Log1p("my_dps");
            theirDps = f.Log1p("their_dps");
            meleeReachable = f.Flag("melee_reachable");
            meleeEta = f.Ticks("melee_eta");
            allyInLineOfFire = f.Flag("ally_in_line_of_fire");
            canShootNow = f.Flag("can_shoot_now");
            penetrateThemSharp = f.Linear("can_penetrate_them_sharp");
            penetrateThemBlunt = f.Linear("can_penetrate_them_blunt");
            penetrateMeSharp = f.Linear("they_can_penetrate_me_sharp");
            penetrateMeBlunt = f.Linear("they_can_penetrate_me_blunt");
            canMeleeNow = f.Flag("can_melee_now");
            seesMe = f.Flag("sees_me");
            aimingAtMe = f.Flag("aiming_at_me");
            teammatesTargeting = f.Linear("teammates_targeting");
            suite = new PawnSuiteFields(f);
        }

        public void Write(ObservationBuilder builder)
        {
            FamilySlots<Pawn> rows = builder.Frame.Enemies;
            CePenetration myPenetration = default;
            if (builder.UsesCombatExtended && rows.Count > 0)
            {
                myPenetration = CeDetector.Api.Penetration(builder.Context.Primary.Verb ?? builder.Context.Melee.Verb);
            }

            for (int row = 0; row < rows.Count; row++)
            {
                WriteRow(builder, rows.Writer(row), row, rows[row], myPenetration);
            }
        }

        /// <summary>
        /// The chance a shot of the shooter's verb from where it stands hits the target there:
        /// ShotReport.HitReportFor's TotalEstimatedHitChance, 0 without a shoot line.
        /// </summary>
        public static float HitChance(Thing shooter, Verb verb, Pawn target)
        {
            ShotReport report = ShotReport.HitReportFor(shooter, verb, target);
            return report.ShootLine.Source.IsValid ? report.TotalEstimatedHitChance : 0f;
        }

        /// <summary>
        /// rwsim dps_after_armor (vanilla): the ranged DPS at the hit chance against the victim's armor of
        /// the damage's category, else the melee DPS against sharp armor.
        /// </summary>
        public static float DpsAfterArmor(WeaponSummary weapon, float hitChance, ArmorRatings victim)
        {
            if (weapon.Ranged)
            {
                float rating = weapon.ArmorStat == null ? 0f : victim.Of(weapon.ArmorStat);
                return weapon.RangedDps * hitChance * PawnReader.ArmorDamageFactor(rating, weapon.ArmorPenetration);
            }

            return weapon.MeleeDps * PawnReader.ArmorDamageFactor(victim.Sharp, weapon.MeleeArmorPenetration);
        }

        private void WriteRow(ObservationBuilder builder, RowWriter w, int row, Pawn enemy, CePenetration myPenetration)
        {
            DecisionContext context = builder.Context;
            Pawn pawn = context.Pawn;
            ref PawnSnapshot snap = ref builder.PawnCache.Get(enemy, builder, isSelf: false);
            vacuum.Write(w, enemy);
            w.RelPos(pos, enemy.Position.x - pawn.Position.x, enemy.Position.z - pawn.Position.z);
            health.Write(w, snap.Health);
            w.Flag(downed, enemy.Downed);
            w.Flag(fleeing, snap.Fleeing);
            Verb theirVerb = snap.PrimarySlot.Verb;
            WeaponSummary theirWeapon = snap.Weapon;
            ArmorRatings armor = snap.Armor;
            if (builder.UsesCombatExtended)
            {
                ce.Write(w, snap.CeState);
            }

            weapon.Write(w, theirWeapon);
            w.Linear(armorSharp, armor.Sharp);
            w.Linear(armorBlunt, armor.Blunt);
            w.Linear(armorHeat, armor.Heat);
            w.Linear(shieldEnergy, snap.ShieldFraction);
            w.Flag(hasShield, snap.Shield != null);
            stance.Write(w, snap.Stance);
            suite.Write(w, PawnRows.Suite(builder, enemy, ref snap));
            if (!pawn.Spawned)
            {
                return;
            }

            Map map = context.Map;
            float myCov = PawnRows.PawnCoverFrom(builder.Sight, map, pawn, enemy.Position);
            float theirCov = PawnRows.PawnCoverFrom(builder.Sight, map, enemy, pawn.Position);
            bool useWeaponAcc = !builder.UsesCombatExtended;

            float mine = 0f;
            if (context.Primary.Present && !context.Primary.Melee)
            {
                ref PawnSnapshot selfSnap = ref builder.PawnCache.Get(pawn, builder, isSelf: true);
                bool wasInit = selfSnap.ShotProfile.Initialized;
                mine = CellShots.CurrentHitChance(pawn, context.Primary.Verb, enemy, theirCov,
                    ref selfSnap.ShotProfile, builder.MyWeapon, useWeaponAcc);
                if (!wasInit && selfSnap.ShotProfile.Initialized)
                {
                    builder.PawnCache.Stats.StoreShotProfile(pawn, in selfSnap.ShotProfile);
                }
            }

            float theirs = 0f;
            if (theirVerb != null && theirWeapon.Ranged)
            {
                bool wasInit = snap.ShotProfile.Initialized;
                theirs = CellShots.CurrentHitChance(enemy, theirVerb, pawn, myCov,
                    ref snap.ShotProfile, theirWeapon, useWeaponAcc);
                if (!wasInit && snap.ShotProfile.Initialized)
                {
                    builder.PawnCache.Stats.StoreShotProfile(enemy, in snap.ShotProfile);
                }
            }

            w.Linear(myHitChance, mine);
            w.Linear(theirHitChance, theirs);
            w.Linear(myCover, myCov);
            w.Linear(theirCover, theirCov);
            w.Log1p(myDps, DpsAfterArmor(builder.MyWeapon, mine, armor));
            w.Log1p(theirDps, DpsAfterArmor(theirWeapon, theirs, builder.MyArmor));

            int eta = -1;
            for (int i = 0; i < GenAdj.AdjacentCellsAndInside.Length; i++)
            {
                int ticks = context.TravelTicks(enemy.Position + GenAdj.AdjacentCellsAndInside[i]);
                if (ticks >= 0 && (eta < 0 || ticks < eta))
                {
                    eta = ticks;
                }
            }

            w.Flag(meleeReachable, eta >= 0);
            w.Ticks(meleeEta, eta > 0 ? eta : 0);
            w.Flag(allyInLineOfFire, lineOfFire.HasStandingTeammate(context, enemy));
            if (builder.UsesCombatExtended)
            {
                var againstThem = snap.CeArmor.DamageShares(myPenetration);
                var againstMe = builder.MyCeArmor.DamageShares(snap.CePenetration);
                w.Linear(penetrateThemSharp, againstThem.Sharp);
                w.Linear(penetrateThemBlunt, againstThem.Blunt);
                w.Linear(penetrateMeSharp, againstMe.Sharp);
                w.Linear(penetrateMeBlunt, againstMe.Blunt);
            }

            w.Flag(canShootNow, AttackMask.AllowsPrimary(builder.Frame, "enemy", row));
            w.Flag(canMeleeNow, AttackMask.Allows(builder.Frame, "enemy", row, "melee"));
            MapGeometryMirror mirror = builder.Sight.Mirror;
            bool enemyCanSeeOver = mirror != null
                ? mirror.Sight.CanSeeOver[enemy.Position.z * mirror.SizeX + enemy.Position.x] != 0
                : enemy.Position.CanBeSeenOver(map);
            bool selfCanSeeOver = mirror != null
                ? mirror.Sight.CanSeeOver[pawn.Position.z * mirror.SizeX + pawn.Position.x] != 0
                : pawn.Position.CanBeSeenOver(map);
            bool enemySeesMe = enemyCanSeeOver && selfCanSeeOver
                ? builder.Sight.SeesFrom(enemy.Position, pawn.Position)
                : enemy.CanSee(pawn);
            w.Flag(seesMe, enemySeesMe);
            w.Flag(aimingAtMe, snap.AimTarget == pawn);
            int targeting = 0;
            Thing[] mateAims = builder.TeammateAims;
            int mateCount = context.Teammates.Count < mateAims.Length ? context.Teammates.Count : mateAims.Length;
            for (int i = 0; i < mateCount; i++)
            {
                if (mateAims[i] == enemy)
                {
                    targeting++;
                }
            }

            w.Linear(teammatesTargeting, targeting);
        }

        /// <summary>
        /// A standing teammate on the line of sight from the pawn to the enemy (the ends left out) where a
        /// shot could hit it (VerbUtility.InterceptChanceFactorFromDistance above 0). One visitor, reused.
        /// </summary>
        private sealed class LineOfFire
        {
            private readonly Action<IntVec3> visit;
            private DecisionContext context;
            private IntVec3 start;
            private IntVec3 end;
            private Vector3 origin;
            private bool found;

            public LineOfFire()
            {
                visit = Visit;
            }

            public bool HasStandingTeammate(DecisionContext decision, Pawn enemy)
            {
                List<Pawn> mates = decision.Teammates;
                int mateCount = mates.Count;
                if (mateCount == 0)
                {
                    return false;
                }

                IntVec3 s = decision.Pawn.Position;
                IntVec3 e = enemy.Position;
                int minX = s.x < e.x ? s.x : e.x;
                int maxX = s.x > e.x ? s.x : e.x;
                int minZ = s.z < e.z ? s.z : e.z;
                int maxZ = s.z > e.z ? s.z : e.z;
                bool anyInBox = false;
                for (int i = 0; i < mateCount; i++)
                {
                    Pawn mate = mates[i];
                    if (mate.Downed)
                    {
                        continue;
                    }

                    IntVec3 mp = mate.Position;
                    if (mp.x >= minX && mp.x <= maxX && mp.z >= minZ && mp.z <= maxZ && mp != s && mp != e)
                    {
                        anyInBox = true;
                        break;
                    }
                }

                if (!anyInBox)
                {
                    return false;
                }

                context = decision;
                start = s;
                end = e;
                origin = s.ToVector3Shifted();
                found = false;
                GenSight.PointsOnLineOfSight(start, end, visit);
                context = null;
                return found;
            }

            private void Visit(IntVec3 cell)
            {
                if (found || cell == start || cell == end)
                {
                    return;
                }

                List<Pawn> mates = context.Teammates;
                for (int i = 0; i < mates.Count; i++)
                {
                    if (!mates[i].Downed && mates[i].Position == cell && VerbUtility.InterceptChanceFactorFromDistance(origin, cell) > 0f)
                    {
                        found = true;
                        return;
                    }
                }
            }
        }
    }
}
