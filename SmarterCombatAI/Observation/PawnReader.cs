using System.Linq;
using SmarterCombatAI.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Replay;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>A pawn's health as the rows show it (rwsim env detail::HealthSummary).</summary>
    public struct HealthSummary
    {
        public float SummaryHealth;
        public float Pain;
        public float Consciousness;
        public float Moving;
        public float Manipulation;
        public float Sight;
        public float BleedRate;

        /// <summary>HealthUtility.TicksUntilDeathDueToBloodLoss; -1 when the pawn is not bleeding to death.</summary>
        public int TicksToDeathByBloodLoss;
    }

    /// <summary>A pawn's stance (rwsim observation StanceRow): kind (mobile, warmup, cooldown) and its timers.</summary>
    public struct StanceState
    {
        public int Kind;
        public int Warmup;
        public int Cooldown;
        public int BurstShotsLeft;
        public int Stun;
        public int Stagger;
        public float StaggerMoveSpeedFactor;
    }

    /// <summary>
    /// The stat row of a pawn's main attack (rwsim env detail::WeaponSummary): the primary weapon's primary
    /// verb when it shoots, else its melee attack, with the pawn's melee stats and one hit of the main
    /// attack for the down model.
    /// </summary>
    public struct WeaponSummary
    {
        public bool Ranged;
        public float Range;
        public float MinRange;
        public int WarmupTicks;
        public int CooldownTicks;
        public int BurstShots;
        public int BurstIntervalTicks;
        public float Damage;
        public float ArmorPenetration;
        public float StoppingPower;
        public float RangedDps;
        public float MeleeDps;
        public float MeleeArmorPenetration;
        public float ExplosionRadius;
        public bool CanTargetLocations;
        public float AccuracyTouch;
        public float AccuracyShort;
        public float AccuracyMedium;
        public float AccuracyLong;

        /// <summary>The armor stat of the ranged damage's category, null for none.</summary>
        public StatDef ArmorStat;

        public float HitDamage;
        public float HitArmorPenetration;
        public DamageDef HitDamageDef;
    }

    /// <summary>A pawn's overall armor per category (ITab_Pawn_Gear.TryDrawOverallArmor).</summary>
    public struct ArmorRatings
    {
        public float Sharp;
        public float Blunt;
        public float Heat;

        public float Of(StatDef stat)
        {
            if (stat == StatDefOf.ArmorRating_Sharp)
            {
                return Sharp;
            }

            if (stat == StatDefOf.ArmorRating_Blunt)
            {
                return Blunt;
            }

            return stat == StatDefOf.ArmorRating_Heat ? Heat : 0f;
        }
    }

    /// <summary>A pawn's psychic state as schema v2 shows it (rwsim env detail::Psychic).</summary>
    public struct PsychicState
    {
        public int PsylinkLevel;
        public float Psyfocus;
        public float EntropyFraction;
        public float MaxEntropy;
        public float Sensitivity;
    }

    /// <summary>
    /// Reads of pawn state that several families share (rwsim env/features.cpp), each through the game's
    /// own functions and stats. Every read is of live state and writes nothing.
    /// </summary>
    public static class PawnReader
    {
        internal static bool InVacuum(Map map) => ModsConfig.OdysseyActive && map?.Biome?.inVacuum == true;

        internal static float VacuumResistance(Pawn pawn) =>
            RaceObservationRules.ImmuneToVacuum(pawn.RaceProps.IsMechanoid, pawn.RaceProps.IsFlesh)
                ? 1f : pawn.GetStatValue(StatDefOf.VacuumResistance, applyPostProcess: true, cacheStaleAfterTicks: 60);

        internal static float VacuumExposure(Pawn pawn) =>
            pawn.health.hediffSet.GetFirstHediffOfDef(HediffDefOf.VacuumExposure)?.Severity ?? 0f;

        /// <summary>rwsim kMaxShotsToDown: the down model's cap.</summary>
        public const int MaxShotsToDown = 100;

        private const int SeverityUpdateInterval = 200;

        private static StatDef meleeArmorPenetration;
        private static readonly Dictionary<ApparelCoverageKey, int[]> ApparelCoverageCache = new Dictionary<ApparelCoverageKey, int[]>();
        private static readonly Dictionary<ThingDef, bool> CombatDrugDefCache = new Dictionary<ThingDef, bool>();
        private static readonly Dictionary<HediffDef, bool> HediffDisappearsDefCache = new Dictionary<HediffDef, bool>();
        private static readonly Dictionary<int, CachedApparelArmor> ApparelArmorCache = new Dictionary<int, CachedApparelArmor>(256);
        private const int ApparelArmorCacheTtlTicks = 120;
        private const int ApparelArmorCacheMaxEntries = 2048;
        private static ThingDef ceBlackSmokeDef;
        private static bool ceBlackSmokeDefResolved;

        internal struct PawnNaturalArmor
        {
            public float OneMinusSharp;
            public float OneMinusBlunt;
            public float OneMinusHeat;
        }

        private struct CachedApparelArmor
        {
            public int Tick;
            public int HitPoints;
            public float OneMinusSharp;
            public float OneMinusBlunt;
            public float OneMinusHeat;
        }

        internal static void ClearApparelStatCache() => ApparelArmorCache.Clear();

        private static readonly AccessTools.FieldRef<Verb, int> BurstShotsLeftRef = AccessTools.FieldRefAccess<Verb, int>("burstShotsLeft");
        private static readonly AccessTools.FieldRef<CompShield, int> TicksToResetRef = AccessTools.FieldRefAccess<CompShield, int>("ticksToReset");

        private readonly struct ApparelCoverageKey : System.IEquatable<ApparelCoverageKey>
        {
            public readonly BodyDef Body;
            public readonly ThingDef Apparel;

            public ApparelCoverageKey(BodyDef body, ThingDef apparel)
            {
                Body = body;
                Apparel = apparel;
            }

            public bool Equals(ApparelCoverageKey other) => Body == other.Body && Apparel == other.Apparel;

            public override bool Equals(object obj) => obj is ApparelCoverageKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    return ((Body?.GetHashCode() ?? 0) * 397) ^ (Apparel?.GetHashCode() ?? 0);
                }
            }
        }

        internal static bool IsCombatEnhancingDrugDef(ThingDef def)
        {
            if (def == null)
            {
                return false;
            }

            if (CombatDrugDefCache.TryGetValue(def, out bool cached))
            {
                return cached;
            }

            CompProperties_Drug drug = def.GetCompProperties<CompProperties_Drug>();
            bool result = drug != null && drug.isCombatEnhancingDrug;
            CombatDrugDefCache[def] = result;
            return result;
        }

        private static int[] CoveredPartIndices(BodyDef body, ThingDef apparelDef)
        {
            var key = new ApparelCoverageKey(body, apparelDef);
            if (ApparelCoverageCache.TryGetValue(key, out int[] cached))
            {
                return cached;
            }

            List<BodyPartRecord> parts = body.AllParts;
            ApparelProperties props = apparelDef.apparel;
            int count = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                if (props.CoversBodyPart(parts[i]))
                {
                    count++;
                }
            }

            int[] indices = count == 0 ? System.Array.Empty<int>() : new int[count];
            int write = 0;
            for (int i = 0; i < parts.Count && write < count; i++)
            {
                if (props.CoversBodyPart(parts[i]))
                {
                    indices[write++] = i;
                }
            }

            ApparelCoverageCache[key] = indices;
            return indices;
        }

        /// <summary>The MeleeArmorPenetration stat (StatWorker_MeleeArmorPenetration), which StatDefOf lacks.</summary>
        public static StatDef MeleeArmorPenetrationStat => meleeArmorPenetration ?? (meleeArmorPenetration = DefDatabase<StatDef>.GetNamed("MeleeArmorPenetration"));

        public static HealthSummary Health(Pawn pawn)
        {
            PawnCapacitiesHandler capacities = pawn.health.capacities;
            HediffSet hediffSet = pawn.health.hediffSet;
            bool isFlesh = pawn.RaceProps.IsFlesh;
            if (hediffSet.hediffs.Count == 0)
            {
                return new HealthSummary
                {
                    SummaryHealth = 1f,
                    Pain = 0f,
                    Consciousness = capacities.GetLevel(PawnCapacityDefOf.Consciousness),
                    Moving = capacities.GetLevel(PawnCapacityDefOf.Moving),
                    Manipulation = capacities.GetLevel(PawnCapacityDefOf.Manipulation),
                    Sight = capacities.GetLevel(PawnCapacityDefOf.Sight),
                    BleedRate = 0f,
                    TicksToDeathByBloodLoss = -1,
                };
            }

            float rawBleed = hediffSet.BleedRateTotal;
            int ticks = rawBleed < 0.0001f ? -1 : HealthUtility.TicksUntilDeathDueToBloodLoss(pawn);
            return new HealthSummary
            {
                SummaryHealth = pawn.health.summaryHealth.SummaryHealthPercent,
                Pain = RaceObservationRules.OrganicHealthValue(isFlesh, hediffSet.PainTotal),
                Consciousness = capacities.GetLevel(PawnCapacityDefOf.Consciousness),
                Moving = capacities.GetLevel(PawnCapacityDefOf.Moving),
                Manipulation = capacities.GetLevel(PawnCapacityDefOf.Manipulation),
                Sight = capacities.GetLevel(PawnCapacityDefOf.Sight),
                BleedRate = RaceObservationRules.OrganicHealthValue(isFlesh, rawBleed),
                TicksToDeathByBloodLoss = ticks == int.MaxValue ? -1 : ticks,
            };
        }

        public static StanceState Stance(Pawn pawn)
        {
            var state = new StanceState();
            Pawn_StanceTracker stances = pawn.stances;
            if (stances == null)
            {
                return state;
            }

            if (stances.curStance is Stance_Warmup warmup)
            {
                state.Kind = 1;
                state.Warmup = warmup.ticksLeft;
            }
            else if (stances.curStance is Stance_Cooldown cooldown)
            {
                state.Kind = 2;
                state.Cooldown = cooldown.ticksLeft;
            }

            // The burst shots left of the verb the stance casts.
            if (stances.curStance is Stance_Busy busy && busy.verb != null && busy.verb.Bursting)
            {
                state.BurstShotsLeft = BurstShotsLeftRef(busy.verb);
            }

            state.Stun = stances.stunner.StunTicksLeft;
            state.Stagger = stances.stagger.StaggerTicksLeft;
            state.StaggerMoveSpeedFactor = state.Stagger > 0 ? stances.stagger.StaggerMoveSpeedFactor : 0f;
            return state;
        }

        /// <summary>The pawn's integrated or worn CompShield, null without one.</summary>
        public static CompShield Shield(Pawn pawn)
        {
            CompShield integrated = pawn.GetComp<CompShield>();
            if (integrated != null)
            {
                return integrated;
            }

            List<Apparel> worn = pawn.apparel?.WornApparel;
            if (worn == null)
            {
                return null;
            }

            for (int i = 0; i < worn.Count; i++)
            {
                CompShield shield = worn[i].GetComp<CompShield>();
                if (shield != null)
                {
                    return shield;
                }
            }

            return null;
        }

        /// <summary>CompShield energy over its maximum (EnergyShieldEnergyMax), 0 without a shield belt.</summary>
        public static float ShieldFraction(CompShield shield)
        {
            if (shield == null)
            {
                return 0f;
            }

            float max = shield.parent.GetStatValue(StatDefOf.EnergyShieldEnergyMax);
            return max > 0f ? Mathf.Clamp01(shield.Energy / max) : 0f;
        }

        internal static float ShieldFraction(CompShield shield, float cachedMaxEnergy)
        {
            if (shield == null)
            {
                return 0f;
            }

            return cachedMaxEnergy > 0f ? Mathf.Clamp01(shield.Energy / cachedMaxEnergy) : 0f;
        }

        /// <summary>The ticks the shield belt takes to come back after breaking, 0 when it stands.</summary>
        public static int ShieldResetTicks(CompShield shield) => shield == null ? 0 : Mathf.Max(TicksToResetRef(shield), 0);

        /// <summary>Reads a pawn's natural (unarmored) armor factors once for repeated gear evaluations.</summary>
        internal static PawnNaturalArmor ReadNaturalArmor(Pawn pawn) => new PawnNaturalArmor
        {
            OneMinusSharp = 1f - Mathf.Clamp01(pawn.GetStatValue(StatDefOf.ArmorRating_Sharp) / 2f),
            OneMinusBlunt = 1f - Mathf.Clamp01(pawn.GetStatValue(StatDefOf.ArmorRating_Blunt) / 2f),
            OneMinusHeat = 1f - Mathf.Clamp01(pawn.GetStatValue(StatDefOf.ArmorRating_Heat) / 2f),
        };

        /// <summary>The overall armor of ITab_Pawn_Gear.TryDrawOverallArmor for the three armor stats.</summary>
        public static ArmorRatings Armor(Pawn pawn) => Armor(pawn, pawn.apparel?.WornApparel);

        /// <summary>The overall armor for all three stats in a single pass over <paramref name="worn"/>.</summary>
        public static ArmorRatings Armor(Pawn pawn, IReadOnlyList<Apparel> worn) =>
            Armor(pawn, worn, ReadNaturalArmor(pawn));

        /// <summary>The overall armor using pre-read natural pawn armor and cached per-apparel armor ratings.</summary>
        internal static ArmorRatings Armor(Pawn pawn, IReadOnlyList<Apparel> worn, in PawnNaturalArmor natural)
        {
            BodyDef body = pawn.RaceProps.body;
            List<BodyPartRecord> parts = body.AllParts;
            int partCount = parts.Count;

            float oneMinusNatSharp = natural.OneMinusSharp;
            float oneMinusNatBlunt = natural.OneMinusBlunt;
            float oneMinusNatHeat = natural.OneMinusHeat;

            if (worn == null || worn.Count == 0)
            {
                float s = 0f, b = 0f, h = 0f;
                float coverSharp = 1f - oneMinusNatSharp;
                float coverBlunt = 1f - oneMinusNatBlunt;
                float coverHeat = 1f - oneMinusNatHeat;
                for (int i = 0; i < partCount; i++)
                {
                    float cov = parts[i].coverageAbs;
                    s += cov * coverSharp;
                    b += cov * coverBlunt;
                    h += cov * coverHeat;
                }

                return new ArmorRatings
                {
                    Sharp = Mathf.Clamp(s * 2f, 0f, 2f),
                    Blunt = Mathf.Clamp(b * 2f, 0f, 2f),
                    Heat = Mathf.Clamp(h * 2f, 0f, 2f),
                };
            }

            System.Span<float> unbSharp = partCount <= 128 ? stackalloc float[partCount] : new float[partCount];
            System.Span<float> unbBlunt = partCount <= 128 ? stackalloc float[partCount] : new float[partCount];
            System.Span<float> unbHeat = partCount <= 128 ? stackalloc float[partCount] : new float[partCount];
            for (int i = 0; i < partCount; i++)
            {
                unbSharp[i] = oneMinusNatSharp;
                unbBlunt[i] = oneMinusNatBlunt;
                unbHeat[i] = oneMinusNatHeat;
            }

            bool useCache = !LiveCombatReplay.Enabled;
            int tick = useCache ? (Find.TickManager?.TicksGame ?? 0) : 0;
            if (useCache && ApparelArmorCache.Count > ApparelArmorCacheMaxEntries)
            {
                ApparelArmorCache.Clear();
            }

            for (int j = 0; j < worn.Count; j++)
            {
                Apparel item = worn[j];
                int[] covered = CoveredPartIndices(body, item.def);
                if (covered.Length == 0)
                {
                    continue;
                }

                float fSharp, fBlunt, fHeat;
                int id = item.thingIDNumber;
                int hp = item.HitPoints;
                if (useCache && ApparelArmorCache.TryGetValue(id, out CachedApparelArmor cached)
                    && cached.HitPoints == hp
                    && tick >= cached.Tick && tick - cached.Tick < ApparelArmorCacheTtlTicks)
                {
                    fSharp = cached.OneMinusSharp;
                    fBlunt = cached.OneMinusBlunt;
                    fHeat = cached.OneMinusHeat;
                }
                else
                {
                    fSharp = 1f - Mathf.Clamp01(item.GetStatValue(StatDefOf.ArmorRating_Sharp) / 2f);
                    fBlunt = 1f - Mathf.Clamp01(item.GetStatValue(StatDefOf.ArmorRating_Blunt) / 2f);
                    fHeat = 1f - Mathf.Clamp01(item.GetStatValue(StatDefOf.ArmorRating_Heat) / 2f);
                    if (useCache)
                    {
                        ApparelArmorCache[id] = new CachedApparelArmor
                        {
                            Tick = tick,
                            HitPoints = hp,
                            OneMinusSharp = fSharp,
                            OneMinusBlunt = fBlunt,
                            OneMinusHeat = fHeat,
                        };
                    }
                }

                for (int k = 0; k < covered.Length; k++)
                {
                    int idx = covered[k];
                    unbSharp[idx] *= fSharp;
                    unbBlunt[idx] *= fBlunt;
                    unbHeat[idx] *= fHeat;
                }
            }

            float totalSharp = 0f;
            float totalBlunt = 0f;
            float totalHeat = 0f;
            for (int i = 0; i < partCount; i++)
            {
                float cov = parts[i].coverageAbs;
                totalSharp += cov * (1f - unbSharp[i]);
                totalBlunt += cov * (1f - unbBlunt[i]);
                totalHeat += cov * (1f - unbHeat[i]);
            }

            return new ArmorRatings
            {
                Sharp = Mathf.Clamp(totalSharp * 2f, 0f, 2f),
                Blunt = Mathf.Clamp(totalBlunt * 2f, 0f, 2f),
                Heat = Mathf.Clamp(totalHeat * 2f, 0f, 2f),
            };
        }

        /// <summary>
        /// ITab_Pawn_Gear.TryDrawOverallArmor: over every body part, the chance a layer (the pawn's own
        /// rating, then each apparel covering the part) stops a hit, each rating halved and clamped to
        /// [0, 1], weighted by the part's absolute coverage, doubled and clamped to [0, 2].
        /// </summary>
        public static float OverallArmor(Pawn pawn, StatDef stat) => OverallArmor(pawn, stat, pawn.apparel?.WornApparel);

        /// <summary>
        /// <see cref="OverallArmor(Pawn, StatDef)"/> with <paramref name="worn"/> in place of the pawn's
        /// apparel (rwsim overall_armor over a worn list): the armor a wear or a swap would leave.
        /// </summary>
        public static float OverallArmor(Pawn pawn, StatDef stat, IReadOnlyList<Apparel> worn)
        {
            BodyDef body = pawn.RaceProps.body;
            List<BodyPartRecord> parts = body.AllParts;
            int partCount = parts.Count;
            float oneMinusNat = 1f - Mathf.Clamp01(pawn.GetStatValue(stat) / 2f);

            if (worn == null || worn.Count == 0)
            {
                float emptyTotal = 0f;
                float cover = 1f - oneMinusNat;
                for (int i = 0; i < partCount; i++)
                {
                    emptyTotal += parts[i].coverageAbs * cover;
                }

                return Mathf.Clamp(emptyTotal * 2f, 0f, 2f);
            }

            System.Span<float> unblocked = partCount <= 128 ? stackalloc float[partCount] : new float[partCount];
            for (int i = 0; i < partCount; i++)
            {
                unblocked[i] = oneMinusNat;
            }

            for (int j = 0; j < worn.Count; j++)
            {
                Apparel item = worn[j];
                int[] covered = CoveredPartIndices(body, item.def);
                if (covered.Length == 0)
                {
                    continue;
                }

                float factor = 1f - Mathf.Clamp01(item.GetStatValue(stat) / 2f);
                for (int k = 0; k < covered.Length; k++)
                {
                    unblocked[covered[k]] *= factor;
                }
            }

            float total = 0f;
            for (int i = 0; i < partCount; i++)
            {
                total += parts[i].coverageAbs * (1f - unblocked[i]);
            }

            return Mathf.Clamp(total * 2f, 0f, 2f);
        }

        /// <summary>rwsim detail::weapon_summary for the vanilla ruleset.</summary>
        public static WeaponSummary Weapon(Pawn pawn)
        {
            ReadMeleeStats(pawn, out float meleeDps, out float meleeAp);
            return Weapon(pawn, meleeDps, meleeAp);
        }

        internal static WeaponSummary Weapon(Pawn pawn, float meleeDps, float meleeAp)
        {
            var row = new WeaponSummary
            {
                MeleeDps = meleeDps,
                MeleeArmorPenetration = meleeAp,
            };
            Verb verb = pawn.equipment?.PrimaryEq?.PrimaryVerb;
            if (!Shoots(verb))
            {
                // The melee hit of a pawn without a ranged main attack: the melee slot's verb.
                Verb melee = pawn.kindDef.canMeleeAttack ? DecisionContext.FirstMeleeVerb(pawn) : null;
                if (melee != null)
                {
                    row.HitDamage = melee.verbProps.AdjustedMeleeDamageAmount(melee, pawn);
                    row.HitArmorPenetration = melee.verbProps.AdjustedArmorPenetration(melee, pawn);
                    row.HitDamageDef = melee.verbProps.meleeDamageDef;
                }

                return row;
            }

            VerbProperties props = verb.verbProps;
            Thing equipment = verb.EquipmentSource;
            row.Ranged = true;
            row.Range = verb.EffectiveRange;
            row.MinRange = props.EffectiveMinRange(LocalTargetInfo.Invalid, pawn);
            row.WarmupTicks = WarmupTicks(verb, pawn);
            row.CooldownTicks = props.AdjustedCooldownTicks(verb, pawn);
            row.BurstShots = verb.BurstShotCount;
            row.BurstIntervalTicks = verb.TicksBetweenBurstShots;
            ThingDef projectile = verb.GetProjectile();
            if (projectile?.projectile != null && projectile.projectile.damageDef != null)
            {
                row.Damage = projectile.projectile.GetDamageAmount(equipment);
                row.ArmorPenetration = projectile.projectile.GetArmorPenetration(equipment);
            }

            if (projectile?.projectile != null)
            {
                row.StoppingPower = projectile.projectile.stoppingPower;
                row.ExplosionRadius = projectile.projectile.explosionRadius;
                row.HitDamageDef = projectile.projectile.damageDef;
                row.ArmorStat = projectile.projectile.damageDef?.armorCategory?.armorRatingStat;
            }

            row.HitDamage = row.Damage;
            row.HitArmorPenetration = row.ArmorPenetration;
            row.CanTargetLocations = props.targetParams.canTargetLocations;
            int cycle = row.WarmupTicks + row.CooldownTicks + (row.BurstShots - 1) * row.BurstIntervalTicks;
            row.RangedDps = cycle > 0 ? row.Damage * row.BurstShots * (float)GenTicks.TicksPerRealSecond / cycle : 0f;
            row.AccuracyTouch = equipment != null ? equipment.GetStatValue(StatDefOf.AccuracyTouch) : props.accuracyTouch;
            row.AccuracyShort = equipment != null ? equipment.GetStatValue(StatDefOf.AccuracyShort) : props.accuracyShort;
            row.AccuracyMedium = equipment != null ? equipment.GetStatValue(StatDefOf.AccuracyMedium) : props.accuracyMedium;
            row.AccuracyLong = equipment != null ? equipment.GetStatValue(StatDefOf.AccuracyLong) : props.accuracyLong;
            return row;
        }

        private static void ReadMeleeStats(Pawn pawn, out float meleeDps, out float meleeAp)
        {
            StatDef dpsStat = StatDefOf.MeleeDPS;
            StatDef apStat = MeleeArmorPenetrationStat;
            if (dpsStat.Worker.GetType() != typeof(StatWorker_MeleeDPS)
                || apStat.Worker.GetType() != typeof(StatWorker_MeleeArmorPenetration))
            {
                meleeDps = pawn.GetStatValue(dpsStat);
                meleeAp = pawn.GetStatValue(apStat);
                return;
            }

            List<VerbEntry> verbs = pawn.meleeVerbs.GetUpdatedAvailableVerbsList(terrainTools: false);
            int count = verbs.Count;
            if (count == 0)
            {
                meleeDps = 0f;
                meleeAp = 0f;
            }
            else
            {
                System.Span<float> weights = count <= 32 ? stackalloc float[count] : new float[count];
                float totalWeight = 0f;
                for (int i = 0; i < count; i++)
                {
                    if (verbs[i].IsMeleeAttack)
                    {
                        float w = verbs[i].GetSelectionWeight(null);
                        weights[i] = w;
                        totalWeight += w;
                    }
                    else
                    {
                        weights[i] = 0f;
                    }
                }

                if (totalWeight == 0f)
                {
                    meleeDps = 0f;
                    meleeAp = 0f;
                }
                else
                {
                    float avgDamage = 0f;
                    float avgCooldownTicks = 0f;
                    float avgAp = 0f;
                    for (int i = 0; i < count; i++)
                    {
                        if (verbs[i].IsMeleeAttack)
                        {
                            float share = weights[i] / totalWeight;
                            Verb v = verbs[i].verb;
                            VerbProperties vp = v.verbProps;
                            avgDamage += share * vp.AdjustedMeleeDamageAmount(v, pawn);
                            avgCooldownTicks += share * vp.AdjustedCooldownTicks(v, pawn);
                            avgAp += share * vp.AdjustedArmorPenetration(v, pawn);
                        }
                    }

                    float hitChance = pawn.GetStatValue(StatDefOf.MeleeHitChance);
                    float cooldownSec = avgCooldownTicks / (float)GenTicks.TicksPerRealSecond;
                    meleeDps = avgDamage * hitChance / cooldownSec;
                    meleeAp = avgAp;
                }
            }

            StatRequest req = StatRequest.For(pawn);
            dpsStat.Worker.FinalizeValue(req, ref meleeDps, applyPostProcess: true);
            apStat.Worker.FinalizeValue(req, ref meleeAp, applyPostProcess: true);
        }

        /// <summary>Whether the pawn's main attack shoots (rwsim WeaponSummary.ranged): its primary weapon's primary verb launches projectiles.</summary>
        public static bool MainAttackShoots(Pawn pawn) => Shoots(pawn.equipment?.PrimaryEq?.PrimaryVerb);

        private static bool Shoots(Verb verb) => verb != null && !verb.IsMeleeAttack && verb.verbProps.LaunchesProjectile;

        /// <summary>The verb's warmup if a use started now: warmupTime times AimingDelayFactor, in ticks.</summary>
        public static int WarmupTicks(Verb verb, Pawn pawn)
        {
            return (verb.WarmupTime * pawn.GetStatValue(StatDefOf.AimingDelayFactor)).SecondsToTicks();
        }

        /// <summary>The pawn's flight: MentalState_PanicFlee, or a Flee or FleeAndCower job.</summary>
        public static bool Fleeing(Pawn pawn)
        {
            if (pawn.MentalState is MentalState_PanicFlee)
            {
                return true;
            }

            JobDef job = pawn.CurJob?.def;
            return job == JobDefOf.Flee || job == JobDefOf.FleeAndCower;
        }

        /// <summary>Carried things whose CompProperties_Drug marks a combat enhancing drug, counted.</summary>
        public static int CarriedCombatDrugs(Pawn pawn)
        {
            ThingOwner<Thing> inventory = pawn.inventory?.innerContainer;
            int count = 0;
            if (inventory == null)
            {
                return 0;
            }

            for (int i = 0; i < inventory.Count; i++)
            {
                if (IsCombatEnhancingDrugDef(inventory[i].def))
                {
                    count += inventory[i].stackCount;
                }
            }

            return count;
        }

        /// <summary>The medicine in the pawn's inventory (ThingDef.IsMedicine), counted, and its best MedicalPotency.</summary>
        public static int CarriedMedicine(Pawn pawn, out float bestPotency)
        {
            bestPotency = 0f;
            int count = 0;
            ThingOwner<Thing> inventory = pawn.inventory?.innerContainer;
            if (inventory == null)
            {
                return 0;
            }

            for (int i = 0; i < inventory.Count; i++)
            {
                Thing thing = inventory[i];
                if (thing.def.IsMedicine)
                {
                    count += thing.stackCount;
                    bestPotency = Mathf.Max(bestPotency, thing.GetStatValue(StatDefOf.MedicalPotency));
                }
            }

            return count;
        }

        /// <summary>The thing the pawn's stance or current attack job aims at, null for none.</summary>
        public static Thing AimTarget(Pawn pawn)
        {
            if (pawn.stances?.curStance is Stance_Busy busy && busy.focusTarg.HasThing)
            {
                return busy.focusTarg.Thing;
            }

            Job job = pawn.CurJob;
            if (job?.def != null && job.targetA.HasThing
                && (job.def == JobDefOf.AttackStatic || job.def == JobDefOf.AttackMelee || job.def == JobDefOf.UseVerbOnThing))
            {
                return job.targetA.Thing;
            }

            return null;
        }

        /// <summary>A berserk mental state (MentalState_Berserk or a class named after it).</summary>
        public static bool Berserk(Pawn pawn)
        {
            System.Type state = pawn.MentalStateDef?.stateClass;
            return state != null && state.Name.StartsWith("MentalState_Berserk", System.StringComparison.Ordinal);
        }

        public static PsychicState Psychic(Pawn pawn)
        {
            var state = new PsychicState();
            Pawn_PsychicEntropyTracker entropy = pawn.psychicEntropy;
            if (entropy == null)
            {
                return state;
            }

            state.Sensitivity = pawn.GetStatValue(StatDefOf.PsychicSensitivity);
            state.EntropyFraction = entropy.EntropyRelativeValue;
            state.PsylinkLevel = pawn.GetPsylinkLevel();
            if (state.PsylinkLevel > 0)
            {
                state.Psyfocus = Mathf.Clamp01(entropy.CurrentPsyfocus);
                state.MaxEntropy = entropy.MaxEntropy;
            }

            return state;
        }

        private static bool HediffDefHasDisappearsComp(HediffDef def)
        {
            if (def == null)
            {
                return false;
            }

            if (HediffDisappearsDefCache.TryGetValue(def, out bool cached))
            {
                return cached;
            }

            bool has = false;
            List<HediffCompProperties> comps = def.comps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    System.Type compClass = comps[i]?.compClass;
                    if (compClass != null && typeof(HediffComp_Disappears).IsAssignableFrom(compClass))
                    {
                        has = true;
                        break;
                    }
                }
            }

            HediffDisappearsDefCache[def] = has;
            return has;
        }

        /// <summary>
        /// The longest ticksToDisappear of the pawn's hediffs with a HediffComp_Disappears, split by whether
        /// the game marks the hediff bad (HediffDef.isBad): the buffs (Painblock, Focus, Invisibility) and
        /// the debuffs (Burden, blinding, vertigo).
        /// </summary>
        public static void EffectTicks(Pawn pawn, out int buff, out int debuff)
        {
            buff = 0;
            debuff = 0;
            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                Hediff h = hediffs[i];
                if (!HediffDefHasDisappearsComp(h.def))
                {
                    continue;
                }

                HediffComp_Disappears disappears = h.TryGetComp<HediffComp_Disappears>();
                if (disappears == null)
                {
                    continue;
                }

                if (h.def.isBad)
                {
                    debuff = Mathf.Max(debuff, disappears.ticksToDisappear);
                }
                else
                {
                    buff = Mathf.Max(buff, disappears.ticksToDisappear);
                }
            }
        }

        /// <summary>
        /// rwsim health drug_buff_ticks_left: over the pawn's drug highs (a Hediff_High with a
        /// HediffComp_SeverityPerDay), the ticks to the 200-tick hash interval update that brings the
        /// severity to 0, the most; each update adds the comp's change per day (with the stage's severity
        /// gain factor at that severity) over 300, through the severity's clamp.
        /// </summary>
        public static int DrugBuffTicksLeft(Pawn pawn)
        {
            int most = 0;
            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                if (!(hediffs[i] is Hediff_High high))
                {
                    continue;
                }

                HediffComp_SeverityPerDay perDay = high.TryGetComp<HediffComp_SeverityPerDay>();
                if (perDay == null)
                {
                    continue;
                }

                HediffCompProperties_SeverityPerDay props = (HediffCompProperties_SeverityPerDay)perDay.props;
                if (pawn.ageTracker.AgeBiologicalYearsFloat < props.minAge)
                {
                    continue;
                }

                float mechanitor = ModsConfig.BiotechActive && MechanitorUtility.IsMechanitor(pawn) ? props.mechanitorFactor : 1f;
                float severity = high.Severity;
                int updates = 0;
                while (severity > 0f && updates < 100000)
                {
                    float stageFactor = high.def.stages == null ? 1f : high.def.stages[high.def.StageAtSeverity(severity)].severityGainFactor;
                    float change = perDay.severityPerDay * stageFactor * mechanitor * 0.0033333334f;
                    if (!(change < 0f))
                    {
                        updates = 0;
                        break;
                    }

                    severity = Mathf.Clamp(severity + change, high.def.minSeverity, high.def.maxSeverity);
                    updates++;
                }

                if (updates == 0)
                {
                    continue;
                }

                int tick = Find.TickManager.TicksGame;
                int offset = pawn.thingIDNumber.HashOffset();
                int first = 1;
                while ((tick + first + offset) % SeverityUpdateInterval != 0)
                {
                    first++;
                }

                most = Mathf.Max(most, first + (updates - 1) * SeverityUpdateInterval);
            }

            return most;
        }

        public static bool InSmoke(Pawn pawn)
        {
            if (!pawn.Spawned)
            {
                return false;
            }

            Map map = pawn.Map;
            if (map.gasGrid.CalculateGasEffects && pawn.Position.AnyGas(map, GasType.BlindSmoke))
            {
                return true;
            }

            if (!CeDetector.Active)
            {
                return false;
            }

            if (!ceBlackSmokeDefResolved)
            {
                ceBlackSmokeDef = DefDatabase<ThingDef>.GetNamedSilentFail("Gas_BlackSmoke");
                ceBlackSmokeDefResolved = true;
            }

            if (ceBlackSmokeDef == null || map.listerThings.ThingsOfDef(ceBlackSmokeDef).Count == 0)
            {
                return false;
            }

            List<Thing> things = pawn.Position.GetThingList(map);
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i].def == ceBlackSmokeDef)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The active ground-shot interceptors whose radius holds the pawn's cell centre: any; one that
        /// stops the shots the pawn's enemies fire into it (factionless or not hostile to the pawn); one
        /// that also stops the pawn's own shots leaving it (interceptOutgoingProjectiles, factionless or
        /// hostile to the pawn).
        /// </summary>
        public static void ShieldCover(Pawn pawn, out bool any, out bool friendly, out bool hostile)
        {
            any = false;
            friendly = false;
            hostile = false;
            if (!pawn.Spawned)
            {
                return;
            }

            Vector3 at = pawn.Position.ToVector3Shifted();
            List<Thing> interceptors = pawn.Map.listerThings.ThingsInGroup(ThingRequestGroup.ProjectileInterceptor);
            for (int i = 0; i < interceptors.Count; i++)
            {
                Thing thing = interceptors[i];
                CompProjectileInterceptor comp = thing.TryGetComp<CompProjectileInterceptor>();
                if (!thing.Spawned || comp == null || !comp.Active || !comp.Props.interceptGroundProjectiles)
                {
                    continue;
                }

                Vector3 center = thing.Position.ToVector3Shifted();
                float dx = at.x - center.x;
                float dz = at.z - center.z;
                if (dx * dx + dz * dz > comp.Props.radius * comp.Props.radius)
                {
                    continue;
                }

                any = true;
                bool hostileBubble = thing.Faction != null && pawn.HostileTo(thing.Faction);
                if (!hostileBubble)
                {
                    friendly = true;
                }

                if (comp.Props.interceptOutgoingProjectiles && (thing.Faction == null || hostileBubble))
                {
                    hostile = true;
                }
            }
        }

        /// <summary>
        /// The share of a hit's damage that passes one layer of the armor rating with the penetration
        /// (ArmorUtility.ApplyArmor's expectation: deflected below half the effective rating, halved below
        /// the full rating, else whole).
        /// </summary>
        public static float ArmorDamageFactor(float armorRating, float armorPenetration)
        {
            float effective = Mathf.Max(armorRating - armorPenetration, 0f);
            float deflect = Mathf.Min(effective * 0.5f, 1f);
            float halve = Mathf.Min(effective, 1f) - deflect;
            return (1f - deflect - halve) + 0.5f * halve;
        }

        /// <summary>
        /// The product of the pain factors HediffSet.CalculatePain applies after the offsets: each
        /// hediff's, the genes', each trait's.
        /// </summary>
        public static float PainFactorProduct(Pawn pawn)
        {
            float factor = 1f;
            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                factor *= hediffs[i].PainFactor;
            }

            if (pawn.genes != null)
            {
                factor *= pawn.genes.PainFactor;
            }

            List<Trait> traits = pawn.story?.traits?.allTraits;
            if (traits != null)
            {
                for (int i = 0; i < traits.Count; i++)
                {
                    factor *= traits[i].CurrentData.painFactor;
                }
            }

            return factor;
        }

        /// <summary>Cached per-victim values for repeated <see cref="ShotsToDown(WeaponSummary, in DownStats, ArmorRatings)"/> calls.</summary>
        public struct DownStats
        {
            public bool DownedOrDead;
            public bool CanPainShock;
            public float HealthScale;
            public float PainFactorProduct;
            public float PainShockThreshold;
            public float PainMargin;
            public bool ShieldActive;
            public float ShieldEnergy;
            public float ShieldEnergyLossPerDamage;
        }

        /// <summary>Reads a victim's pain-shock and shield state once for repeated down-model queries.</summary>
        public static DownStats ReadDownStats(Pawn victim, CompShield shield)
        {
            var stats = new DownStats
            {
                DownedOrDead = victim.Downed || victim.Dead,
            };
            if (stats.DownedOrDead)
            {
                return stats;
            }

            stats.CanPainShock = !victim.kindDef.ignoresPainShock && victim.RaceProps.IsFlesh;
            if (stats.CanPainShock)
            {
                stats.HealthScale = victim.HealthScale;
                stats.PainFactorProduct = PainFactorProduct(victim);
                stats.PainShockThreshold = victim.GetStatValue(StatDefOf.PainShockThreshold);
                stats.PainMargin = stats.PainShockThreshold - victim.health.hediffSet.PainTotal;
            }

            if (shield != null && TicksToResetRef(shield) <= 0)
            {
                stats.ShieldActive = true;
                stats.ShieldEnergy = shield.Energy;
                stats.ShieldEnergyLossPerDamage = ((CompProperties_Shield)shield.props).energyLossPerDamage;
            }

            return stats;
        }

        /// <summary>Exact down model using pre-read victim stats (avoids repeated stat/hediff/shield lookups).</summary>
        public static int ShotsToDown(WeaponSummary attacker, in DownStats victim, ArmorRatings victimArmor)
        {
            if (victim.DownedOrDead)
            {
                return 0;
            }

            DamageDef def = attacker.HitDamageDef;
            if (def == null || !(attacker.HitDamage > 0f) || def.hediff == null || def.hediff.injuryProps == null)
            {
                return MaxShotsToDown;
            }

            if (!victim.CanPainShock)
            {
                return MaxShotsToDown;
            }

            float painPerDamage = def.hediff.injuryProps.painPerSeverity / victim.HealthScale * victim.PainFactorProduct;
            if (!(painPerDamage > 0f))
            {
                return MaxShotsToDown;
            }

            if (victim.PainMargin <= 0f)
            {
                return 0;
            }

            StatDef armorStat = def.armorCategory?.armorRatingStat;
            float hit = attacker.HitDamage * ArmorDamageFactor(armorStat == null ? 0f : victimArmor.Of(armorStat), attacker.HitArmorPenetration);
            if (!(hit > 0f))
            {
                return MaxShotsToDown;
            }

            int body = Mathf.CeilToInt(victim.PainMargin / painPerDamage / hit);
            int shieldHits = 0;
            if (victim.ShieldActive && !def.ignoreShields && (def.isRanged || def.isExplosive))
            {
                float perHit = attacker.HitDamage * victim.ShieldEnergyLossPerDamage;
                shieldHits = !(perHit > 0f) ? MaxShotsToDown : Mathf.FloorToInt(victim.ShieldEnergy / perHit) + 1;
            }

            return Mathf.Min(body + shieldHits, MaxShotsToDown);
        }

        /// <summary>
        /// The simulator's down model (rwsim env detail::shots_to_down): the hits of the attacker's main
        /// attack that bring the victim to pain shock (PainTotal at least PainShockThreshold). A hit's
        /// damage after the victim's overall armor of its category adds, as an injury of the damage def's
        /// hediff, its painPerSeverity over the victim's HealthScale times the product of the pain
        /// factors; a shield belt that takes the damage (ranged or explosive, not resetting) absorbs whole
        /// hits first: floor(energy / (damage * energyLossPerDamage)) + 1. 0 for a pawn already in pain
        /// shock or downed, 100 for an attack that cannot get there.
        /// </summary>
        public static int ShotsToDown(WeaponSummary attacker, Pawn victim, ArmorRatings victimArmor)
        {
            if (victim.Downed || victim.Dead)
            {
                return 0;
            }

            DamageDef def = attacker.HitDamageDef;
            if (def == null || !(attacker.HitDamage > 0f) || def.hediff == null || def.hediff.injuryProps == null)
            {
                return MaxShotsToDown;
            }

            if (victim.kindDef.ignoresPainShock || !victim.RaceProps.IsFlesh)
            {
                return MaxShotsToDown;
            }

            float painPerDamage = def.hediff.injuryProps.painPerSeverity / victim.HealthScale * PainFactorProduct(victim);
            if (!(painPerDamage > 0f))
            {
                return MaxShotsToDown;
            }

            float margin = victim.GetStatValue(StatDefOf.PainShockThreshold) - victim.health.hediffSet.PainTotal;
            if (margin <= 0f)
            {
                return 0;
            }

            StatDef armorStat = def.armorCategory?.armorRatingStat;
            float hit = attacker.HitDamage * ArmorDamageFactor(armorStat == null ? 0f : victimArmor.Of(armorStat), attacker.HitArmorPenetration);
            if (!(hit > 0f))
            {
                return MaxShotsToDown;
            }

            int body = Mathf.CeilToInt(margin / painPerDamage / hit);
            return Mathf.Min(body + ShieldHits(victim, attacker.HitDamage, def), MaxShotsToDown);
        }

        private static int ShieldHits(Pawn victim, float damage, DamageDef def)
        {
            CompShield shield = Shield(victim);
            if (shield == null || TicksToResetRef(shield) > 0 || def.ignoreShields || (!def.isRanged && !def.isExplosive))
            {
                return 0;
            }

            float perHit = damage * ((CompProperties_Shield)shield.props).energyLossPerDamage;
            if (!(perHit > 0f))
            {
                return MaxShotsToDown;
            }

            return Mathf.FloorToInt(shield.Energy / perHit) + 1;
        }
    }
}
