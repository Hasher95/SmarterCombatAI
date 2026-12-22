using SmarterCombatAI.Control;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using Verse;

namespace SmarterCombatAI.Observation.Families
{
    /// <summary>
    /// The verb rows (rwsim observation.cpp verb_row): one per present Attack verb slot, at the slot's row
    /// ("primary", "melee"). Each shows the verb's range, warmup and cooldown; the primary row the
    /// main ranged attack's burst, damage, armor penetration, DPS and accuracy; the melee row its first
    /// verb's damage and the pawn's MeleeArmorPenetration and MeleeDPS.
    /// </summary>
    internal sealed class VerbFamily
    {
        private readonly FieldSlot slot;
        private readonly CeVerbFields ce;
        private readonly FieldSlot melee;
        private readonly FieldSlot available;
        private readonly FieldSlot range;
        private readonly FieldSlot minRange;
        private readonly FieldSlot warmup;
        private readonly FieldSlot cooldown;
        private readonly FieldSlot burstShots;
        private readonly FieldSlot burstInterval;
        private readonly FieldSlot damage;
        private readonly FieldSlot armorPenetration;
        private readonly FieldSlot dps;
        private readonly FieldSlot stoppingPower;
        private readonly FieldSlot explosionRadius;
        private readonly FieldSlot targetsCells;
        private readonly FieldSlot accuracyTouch;
        private readonly FieldSlot accuracyShort;
        private readonly FieldSlot accuracyMedium;
        private readonly FieldSlot accuracyLong;

        public VerbFamily(SchemaBinding binding)
        {
            FamilyBinding f = binding.Claim("verb");
            slot = f.OneHot("slot", Labels.VerbSlot);
            ce = new CeVerbFields(f);
            melee = f.Flag("melee");
            available = f.Flag("available");
            range = f.Linear("range");
            minRange = f.Linear("min_range");
            warmup = f.Ticks("warmup");
            cooldown = f.Ticks("cooldown");
            burstShots = f.Linear("burst_shots");
            burstInterval = f.Ticks("burst_interval");
            damage = f.Log1p("damage");
            armorPenetration = f.Linear("armor_penetration");
            dps = f.Log1p("dps");
            stoppingPower = f.Linear("stopping_power");
            explosionRadius = f.Linear("explosion_radius");
            targetsCells = f.Flag("targets_cells");
            accuracyTouch = f.Linear("accuracy_touch");
            accuracyShort = f.Linear("accuracy_short");
            accuracyMedium = f.Linear("accuracy_medium");
            accuracyLong = f.Linear("accuracy_long");
        }

        public void Write(ObservationBuilder builder)
        {
            DecisionContext context = builder.Context;
            FamilySlots<Verb> verbs = builder.Frame.Verbs;
            Verb cachedVerb = null;
            CeVerbValues cachedCeState = default;
            bool cachedVerbAvail = false;
            CeAimMask availableModes = CeAimMask.None;
            float cachedVerbRange = 0f;
            float cachedVerbMinRange = 0f;
            int cachedVerbCooldown = 0;
            bool usesCe = builder.UsesCombatExtended;
            Pawn pawn = context.Pawn;
            for (int row = 0; row < verbs.Capacity; row++)
            {
                if (!verbs.Has(row))
                {
                    continue;
                }

                string name = builder.Schema.Actions.VerbSlots[row];
                VerbSlot verb = context.SlotNamed(name);
                RowWriter writer = verbs.Writer(row);
                WeaponSummary weapon = builder.MyWeapon;
                if (!ReferenceEquals(verb.Verb, cachedVerb))
                {
                    cachedVerb = verb.Verb;
                    if (usesCe && !verb.Melee)
                        availableModes = context.CanAct ? CeDetector.Api.AvailableModes(cachedVerb) : CeAimMask.None;
                    else
                        cachedVerbAvail = context.CanAct && cachedVerb.Available();
                    cachedVerbRange = usesCe ? CeDetector.Api.EffectiveRange(cachedVerb) : cachedVerb.EffectiveRange;
                    cachedVerbMinRange = verb.Melee
                        ? cachedVerb.verbProps.EffectiveMinRange(LocalTargetInfo.Invalid, pawn)
                        : weapon.MinRange;
                    cachedVerbCooldown = verb.Melee
                        ? cachedVerb.verbProps.AdjustedCooldownTicks(cachedVerb, pawn)
                        : weapon.CooldownTicks;
                    if (usesCe)
                    {
                        cachedCeState = CeDetector.Api.VerbState(pawn, cachedVerb);
                    }
                }

                if (usesCe)
                {
                    ce.Write(writer, row, cachedCeState);
                    if (!verb.Melee)
                    {
                        CeAimMode mode = CeAimModes.OfSlot(name);
                        cachedVerbAvail = (availableModes & CeAimModes.Mask(mode)) != CeAimMask.None;
                        weapon = CeDetector.Api.ForMode(pawn, verb.Verb, mode, weapon, cachedCeState.Recoil);
                    }
                }

                WriteRow(writer, verb, context, weapon, cachedVerbAvail, cachedVerbRange, cachedVerbMinRange, cachedVerbCooldown);
            }
        }

        private void WriteRow(RowWriter w, VerbSlot verbSlot, DecisionContext context, WeaponSummary weapon,
            bool isAvailable, float effRange, float effMinRange, int cooldownTicks)
        {
            Pawn pawn = context.Pawn;
            Verb verb = verbSlot.Verb;
            w.OneHot(slot, verbSlot.Melee ? 1 : 0);
            w.Flag(melee, verbSlot.Melee);
            w.Flag(available, isAvailable);
            w.Linear(range, effRange);
            w.Linear(minRange, effMinRange);
            w.Ticks(warmup, verbSlot.Melee ? PawnReader.WarmupTicks(verb, pawn) : weapon.WarmupTicks);
            w.Ticks(cooldown, cooldownTicks);
            if (verbSlot.Melee)
            {
                w.Linear(burstShots, 0f);
                w.Ticks(burstInterval, 0);
                w.Log1p(damage, verb.verbProps.AdjustedMeleeDamageAmount(verb, pawn));
                w.Linear(armorPenetration, weapon.MeleeArmorPenetration);
                w.Log1p(dps, weapon.MeleeDps);
                return;
            }

            w.Linear(burstShots, weapon.BurstShots);
            w.Ticks(burstInterval, weapon.BurstIntervalTicks);
            w.Log1p(damage, weapon.Damage);
            w.Linear(armorPenetration, weapon.ArmorPenetration);
            w.Log1p(dps, weapon.RangedDps);
            w.Linear(stoppingPower, weapon.StoppingPower);
            w.Linear(explosionRadius, weapon.ExplosionRadius);
            w.Flag(targetsCells, weapon.CanTargetLocations);
            w.Linear(accuracyTouch, weapon.AccuracyTouch);
            w.Linear(accuracyShort, weapon.AccuracyShort);
            w.Linear(accuracyMedium, weapon.AccuracyMedium);
            w.Linear(accuracyLong, weapon.AccuracyLong);
        }
    }
}
