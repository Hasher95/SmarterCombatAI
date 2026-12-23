using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation.Families
{
    /// <summary>
    /// The self row (formats.md, rwsim-obs-schema-2 "The v2 fields" and schema 4's healing fields; rwsim
    /// observation.cpp self_row): the deciding pawn's health, stance, shield, armor, carried drugs, its
    /// intent under the brain, harm, the full suite's state, and in v4 its medicine, Medicine skill, fire
    /// and hemogen.
    /// </summary>
    internal sealed class SelfFamily
    {
        /// <summary>Schema v2 shows a hostile shot at the pawn as incoming fire for this long.</summary>
        public const int IncomingFireTicks = 300;

        private readonly HealthFields health;
        private readonly CePawnFields ce;
        private readonly FieldSlot painShockMargin;
        private readonly StanceFields stance;
        private readonly FieldSlot shieldEnergy;
        private readonly FieldSlot hasShield;
        private readonly FieldSlot shieldResetTicks;
        private readonly FieldSlot armorSharp;
        private readonly FieldSlot armorBlunt;
        private readonly FieldSlot armorHeat;
        private readonly FieldSlot combatDrugs;
        private readonly FieldSlot intent;
        private readonly FieldSlot intentHasTarget;
        private readonly FieldSlot intentTarget;
        private readonly FieldSlot intentAge;
        private readonly FieldSlot jobMatchesIntent;
        private readonly FieldSlot ticksSinceHarm;
        private readonly FieldSlot ticksSinceRangedHarm;
        private readonly FieldSlot meleeLocked;
        private readonly FieldSlot drafted;
        private readonly FieldSlot downed;
        private readonly FieldSlot ticksPerMove;
        private readonly FieldSlot bodySize;
        private readonly FieldSlot psylinkLevel;
        private readonly FieldSlot psyfocus;
        private readonly FieldSlot entropyFraction;
        private readonly FieldSlot maxEntropy;
        private readonly FieldSlot psychicSensitivity;
        private readonly FieldSlot isInvisible;
        private readonly FieldSlot drugBuffTicks;
        private readonly FieldSlot buffTicks;
        private readonly FieldSlot debuffTicks;
        private readonly FieldSlot inSmoke;
        private readonly FieldSlot insideFriendlyShield;
        private readonly FieldSlot insideHostileShield;
        private readonly FieldSlot incomingFireDx;
        private readonly FieldSlot incomingFireDz;
        private readonly FieldSlot medicineCount;
        private readonly FieldSlot medicinePotency;
        private readonly FieldSlot medicalTendSkill;
        private readonly FieldSlot isOnFire;
        private readonly VacuumPawnFields vacuum;
        private readonly FieldSlot hemogen;
        private readonly SelfMountFields mount;
        private readonly SelfGearFields gear;

        public SelfFamily(SchemaBinding binding)
        {
            FamilyBinding f = binding.Claim("self");
            vacuum = new VacuumPawnFields(f);
            health = new HealthFields(f);
            ce = new CePawnFields(f);
            painShockMargin = f.Linear("pain_shock_margin");
            stance = new StanceFields(f);
            shieldEnergy = f.Linear("shield_energy");
            hasShield = f.Flag("has_shield");
            shieldResetTicks = f.Ticks("shield_reset_ticks");
            armorSharp = f.Linear("armor_sharp");
            armorBlunt = f.Linear("armor_blunt");
            armorHeat = f.Linear("armor_heat");
            combatDrugs = f.Linear("combat_drugs");
            intent = f.OneHot("intent", Labels.Intent);
            intentHasTarget = f.Flag("intent_has_target");
            intentTarget = f.RelPos("intent_target");
            intentAge = f.Ticks("intent_age");
            jobMatchesIntent = f.Flag("job_matches_intent");
            ticksSinceHarm = f.Ticks("ticks_since_harm");
            ticksSinceRangedHarm = f.Ticks("ticks_since_ranged_harm");
            meleeLocked = f.Flag("melee_locked");
            drafted = f.Flag("drafted");
            downed = f.Flag("downed");
            ticksPerMove = f.Log1p("ticks_per_move");
            bodySize = f.Linear("body_size");
            psylinkLevel = f.Linear("psylink_level");
            psyfocus = f.Linear("psyfocus");
            entropyFraction = f.Linear("entropy_fraction");
            maxEntropy = f.Linear("max_entropy");
            psychicSensitivity = f.Linear("psychic_sensitivity");
            isInvisible = f.Flag("is_invisible");
            drugBuffTicks = f.Ticks("drug_buff_ticks_left");
            buffTicks = f.Ticks("buff_ticks_left");
            debuffTicks = f.Ticks("debuff_ticks_left");
            inSmoke = f.Flag("in_smoke");
            insideFriendlyShield = f.Flag("inside_friendly_shield");
            insideHostileShield = f.Flag("inside_hostile_shield");
            incomingFireDx = f.Linear("incoming_fire_dx");
            incomingFireDz = f.Linear("incoming_fire_dz");
            medicineCount = f.Linear("medicine_count");
            medicinePotency = f.Linear("medicine_potency");
            medicalTendSkill = f.Linear("medical_tend_skill");
            isOnFire = f.Flag("is_on_fire");
            hemogen = f.Linear("hemogen");
            mount = new SelfMountFields(f);
            gear = new SelfGearFields(f);
        }

        public void Write(ObservationBuilder builder)
        {
            DecisionContext context = builder.Context;
            Pawn pawn = context.Pawn;
            int tick = context.Tick;
            RowWriter w = builder.Frame.Self.Writer(0);
            vacuum.Write(w, pawn);

            ref PawnSnapshot snap = ref builder.PawnCache.Get(pawn, builder, isSelf: true);
            HealthSummary h = snap.Health;
            health.Write(w, h);
            float painShock = snap.DownStats.CanPainShock
                ? snap.DownStats.PainShockThreshold
                : pawn.GetStatValue(StatDefOf.PainShockThreshold);
            w.Linear(painShockMargin, painShock - h.Pain);
            stance.Write(w, snap.Stance);
            w.Linear(shieldEnergy, snap.ShieldFraction);
            w.Flag(hasShield, snap.Shield != null);
            w.Ticks(shieldResetTicks, snap.ShieldResetTicks);
            w.Linear(armorSharp, builder.MyArmor.Sharp);
            w.Linear(armorBlunt, builder.MyArmor.Blunt);
            w.Linear(armorHeat, builder.MyArmor.Heat);
            if (builder.UsesCombatExtended)
                ce.Write(w, builder.MyCeState);
            w.Linear(combatDrugs, snap.CarriedCombatDrugs);

            BrainIntent current = BrainControl.Intent(pawn);
            w.OneHot(intent, (int)(current.Kind == IntentKind.ManTurret ? IntentKind.Idle : current.Kind));
            IntVec3 target = current.Target.IsValid ? current.Target.Cell : IntVec3.Invalid;
            w.Flag(intentHasTarget, target.IsValid);
            w.RelPos(intentTarget, target.IsValid ? target.x - pawn.Position.x : 0, target.IsValid ? target.z - pawn.Position.z : 0);
            w.Ticks(intentAge, current.ChangedTick >= 0 ? tick - current.ChangedTick : 0);
            w.Flag(jobMatchesIntent, JobMatchesIntent(pawn, current));
            w.Ticks(ticksSinceHarm, tick - pawn.mindState.lastHarmTick);
            w.Ticks(ticksSinceRangedHarm, tick - pawn.mindState.lastRangedHarmTick);
            w.Flag(meleeLocked, pawn.Faction != Faction.OfPlayerSilentFail && pawn.Spawned && pawn.mindState.MeleeThreatStillThreat
                && pawn.mindState.meleeThreat.Position.AdjacentTo8WayOrInside(pawn.Position));
            w.Flag(drafted, pawn.Drafted || (pawn.Faction?.IsPlayer == true && BrainDirector.DrivesNow(pawn)));
            w.Flag(downed, pawn.Downed);
            w.Log1p(ticksPerMove, pawn.TicksPerMoveCardinal);
            w.Linear(bodySize, RaceObservationRules.BodySize(pawn.BodySize));

            PsychicState psychic = snap.Psychic;
            w.Linear(psylinkLevel, psychic.PsylinkLevel);
            w.Linear(psyfocus, psychic.Psyfocus);
            w.Linear(entropyFraction, psychic.EntropyFraction);
            w.Linear(maxEntropy, psychic.MaxEntropy);
            w.Linear(psychicSensitivity, psychic.Sensitivity);
            w.Flag(isInvisible, snap.Invisible);
            w.Ticks(drugBuffTicks, snap.DrugBuffTicks);
            w.Ticks(buffTicks, snap.BuffTicks);
            w.Ticks(debuffTicks, snap.DebuffTicks);
            w.Flag(inSmoke, snap.InSmoke);
            w.Flag(insideFriendlyShield, snap.InsideShieldFriendly);
            w.Flag(insideHostileShield, snap.InsideShieldHostile);
            float fireDx = 0f;
            float fireDz = 0f;
            IncomingFire fire = IncomingFire.Current;
            if (fire != null && fire.TryGetLast(pawn, out int shotTick, out IntVec3 from) && tick - shotTick <= IncomingFireTicks)
            {
                float dx = from.x - pawn.Position.x;
                float dz = from.z - pawn.Position.z;
                float distance = (float)System.Math.Sqrt(dx * dx + dz * dz);
                if (distance > 0f)
                {
                    fireDx = dx / distance;
                    fireDz = dz / distance;
                }
            }

            w.Linear(incomingFireDx, fireDx);
            w.Linear(incomingFireDz, fireDz);

            if (medicineCount.Present || medicinePotency.Present)
            {
                w.Linear(medicineCount, PawnReader.CarriedMedicine(pawn, out float potency));
                w.Linear(medicinePotency, potency);
            }

            SkillRecord medicine = pawn.skills?.GetSkill(SkillDefOf.Medicine);
            w.Linear(medicalTendSkill, medicine == null || medicine.TotallyDisabled ? 0 : medicine.GetLevel());
            w.Flag(isOnFire, snap.OnFire);
            w.Linear(hemogen, pawn.genes?.GetFirstGeneOfType<Gene_Hemogen>()?.Value ?? 0f);
            if (builder.SupportsManning)
            {
                mount.Write(w, MountOrders.SelfState(pawn));
            }

            if (builder.SupportsGear)
            {
                gear.Write(w, GearOrders.SelfState(pawn));
            }
        }

        /// <summary>
        /// rwsim job_matches_intent: the pawn's current job carries out its intent. Idle: a Wait or
        /// Wait_Combat. Move: a Goto to the intent's cell, or a wait on it. Attack: AttackStatic,
        /// AttackMelee or UseVerbOnThing on the intent's target. Never for Native.
        /// </summary>
        public static bool JobMatchesIntent(Pawn pawn, BrainIntent intent)
        {
            Job job = pawn.CurJob;
            JobDef def = job?.def;
            if (def == null)
            {
                return false;
            }

            bool waiting = def == JobDefOf.Wait || def == JobDefOf.Wait_Combat || def.defName == "CM_FightInPlace";
            switch (intent.Kind)
            {
                case IntentKind.Idle:
                    return waiting;
                case IntentKind.Move:
                    return (def == JobDefOf.Goto && job.targetA.Cell == intent.Target.Cell) || (waiting && pawn.Position == intent.Target.Cell);
                case IntentKind.Attack:
                    return (def == JobDefOf.AttackStatic || def == JobDefOf.AttackMelee || def == JobDefOf.UseVerbOnThing) && job.targetA == intent.Target;
                case IntentKind.ManTurret:
                    return (def == JobDefOf.ManTurret || def.defName == "ReloadTurret") && job.targetA == intent.Target;
                default:
                    return false;
            }
        }
    }
}
