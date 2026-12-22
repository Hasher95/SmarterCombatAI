using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using SmarterCombatAI.Replay;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    // Mods can change an item's quality or material while the pawn still wears or holds it.
    internal readonly record struct ItemCondition(int Id, int HitPoints, QualityCategory Quality, ThingDef Material)
    {
        public static ItemCondition Of(Thing item)
        {
            if (item == null)
            {
                return default;
            }

            item.TryGetQuality(out QualityCategory quality);
            return new ItemCondition(item.thingIDNumber, item.HitPoints, quality, item.Stuff);
        }
    }

    /// <summary>
    /// Reuses expensive pawn stats between ticks. Current pain, shield charge, CE ammunition
    /// and other rapidly changing values are still read on each frame.
    /// </summary>
    internal sealed class PawnStatsCache
    {
        internal const int MaxAgeTicks = 2 * GenTicks.TicksPerRealSecond;
        private const int ReadyAbilitiesMaxAgeTicks = GenTicks.TicksPerRealSecond / 4;
        private const int StatCacheMaxEntries = 1024;

        private readonly Dictionary<int, CachedPawnWeapon> weaponCache = new Dictionary<int, CachedPawnWeapon>(256);
        private readonly Dictionary<int, CachedPawnArmor> armorCache = new Dictionary<int, CachedPawnArmor>(256);
        private readonly Dictionary<int, CachedPawnBody> bodyCache = new Dictionary<int, CachedPawnBody>(256);
        private readonly Dictionary<int, CachedReadyAbilities> readyAbilitiesCache = new Dictionary<int, CachedReadyAbilities>(256);
        private Map statCacheMap;

        private int tick;
        private bool enabled;

        public void Sync(Map currentMap, int currentTick, bool batchActive)
        {
            enabled = batchActive && !LiveCombatReplay.Enabled;
            tick = currentTick;
            if (statCacheMap != currentMap
                || weaponCache.Count > StatCacheMaxEntries
                || armorCache.Count > StatCacheMaxEntries
                || bodyCache.Count > StatCacheMaxEntries
                || readyAbilitiesCache.Count > StatCacheMaxEntries)
            {
                Clear();
                statCacheMap = currentMap;
            }
        }

        public void Clear()
        {
            weaponCache.Clear();
            armorCache.Clear();
            bodyCache.Clear();
            readyAbilitiesCache.Clear();
            statCacheMap = null;
        }

        public void Read(Pawn pawn, bool combatExtended, List<Hediff> hediffs, ref PawnSnapshot snapshot)
        {
            List<Apparel> worn = pawn.apparel?.WornApparel;
            var key = enabled ? new BodyKey(ComputeApparelHash(worn), ComputeNonInjuryHediffHash(hediffs)) : default;
            ReadBody(pawn, worn, key, ref snapshot);
            ReadArmor(pawn, worn, combatExtended, key, ref snapshot);
            ReadWeapon(pawn, combatExtended, key, ref snapshot);
        }

        private void ReadBody(Pawn pawn, List<Apparel> worn, BodyKey key, ref PawnSnapshot snapshot)
        {
            int id = pawn.thingIDNumber;
            if (enabled && bodyCache.TryGetValue(id, out CachedPawnBody cachedBody)
                && tick >= cachedBody.Tick && tick - cachedBody.Tick < MaxAgeTicks
                && cachedBody.Key == key
                && cachedBody.Downed == pawn.Downed)
            {
                snapshot.Shield = cachedBody.Shield;
                snapshot.ShieldMaxEnergy = cachedBody.ShieldMaxEnergy;
                snapshot.HasPackOwner = cachedBody.HasPackOwner;
                snapshot.Psychic = ReadDynamicPsychic(pawn, cachedBody.PsychicSensitivity, cachedBody.PsylinkLevel);
                snapshot.DownStats = BuildDownStats(pawn, snapshot.Shield, cachedBody.CanPainShock,
                    cachedBody.HealthScale, cachedBody.PainFactorProduct, cachedBody.PainShockThreshold);
            }
            else
            {
                CompShield shield = PawnReader.Shield(pawn);
                float shieldMax = shield != null ? shield.parent.GetStatValue(StatDefOf.EnergyShieldEnergyMax) : 0f;
                bool hasPackOwner = Usables.WornHasPackOwner(worn);
                snapshot.Shield = shield;
                snapshot.ShieldMaxEnergy = shieldMax;
                snapshot.HasPackOwner = hasPackOwner;
                snapshot.Psychic = PawnReader.Psychic(pawn);
                snapshot.DownStats = PawnReader.ReadDownStats(pawn, shield);
                if (enabled)
                {
                    bodyCache[id] = new CachedPawnBody
                    {
                        Tick = tick,
                        Key = key,
                        Downed = pawn.Downed,
                        Shield = shield,
                        ShieldMaxEnergy = shieldMax,
                        HasPackOwner = hasPackOwner,
                        PsychicSensitivity = snapshot.Psychic.Sensitivity,
                        PsylinkLevel = snapshot.Psychic.PsylinkLevel,
                        CanPainShock = snapshot.DownStats.CanPainShock,
                        HealthScale = snapshot.DownStats.HealthScale,
                        PainFactorProduct = snapshot.DownStats.PainFactorProduct,
                        PainShockThreshold = snapshot.DownStats.PainShockThreshold,
                    };
                }
            }
        }

        private void ReadArmor(Pawn pawn, List<Apparel> worn, bool combatExtended, BodyKey key, ref PawnSnapshot snapshot)
        {
            int id = pawn.thingIDNumber;
            CachedPawnArmor cachedArmor = default;
            if (enabled && armorCache.TryGetValue(id, out cachedArmor)
                && tick >= cachedArmor.Tick && tick - cachedArmor.Tick < MaxAgeTicks
                && cachedArmor.Key == key)
            {
                snapshot.Armor = cachedArmor.Armor;
                snapshot.CeArmor = cachedArmor.CeArmor;
            }
            else
            {
                if (combatExtended)
                {
                    snapshot.CeArmor = cachedArmor.CeArmor ?? new CeArmorProfile();
                    snapshot.Armor = CeDetector.Api.ReadArmor(pawn, worn, snapshot.CeArmor);
                }
                else
                {
                    snapshot.Armor = PawnReader.Armor(pawn, worn);
                }

                if (enabled)
                {
                    armorCache[id] = new CachedPawnArmor
                    {
                        Tick = tick,
                        Key = key,
                        Armor = snapshot.Armor,
                        CeArmor = snapshot.CeArmor,
                    };
                }
            }
        }

        private void ReadWeapon(Pawn pawn, bool combatExtended, BodyKey key, ref PawnSnapshot snapshot)
        {
            int id = pawn.thingIDNumber;
            WeaponFingerprint fingerprint = default;
            if (enabled)
            {
                Thing primary = pawn.equipment?.Primary;
                int ceWeaponKey = combatExtended ? CeDetector.Api.WeaponCacheKey(pawn, snapshot.PrimarySlot.Verb) : 0;
                fingerprint = new WeaponFingerprint
                {
                    Primary = ItemCondition.Of(primary),
                    CeWeaponKey = ceWeaponKey,
                    Key = key,
                    ManipBits = BitConverter.SingleToInt32Bits(snapshot.Health.Manipulation),
                    SightBits = BitConverter.SingleToInt32Bits(snapshot.Health.Sight),
                    ConscBits = BitConverter.SingleToInt32Bits(snapshot.Health.Consciousness),
                };
                if (weaponCache.TryGetValue(id, out CachedPawnWeapon cachedWeapon)
                    && tick >= cachedWeapon.Tick && tick - cachedWeapon.Tick < MaxAgeTicks
                    && cachedWeapon.Fingerprint.Equals(fingerprint))
                {
                    snapshot.Weapon = cachedWeapon.Weapon;
                    snapshot.CePenetration = cachedWeapon.CePenetration;
                    snapshot.ShotProfile = cachedWeapon.ShotProfile;
                    return;
                }
            }

            snapshot.Weapon = PawnReader.Weapon(pawn);
            if (combatExtended)
            {
                snapshot.Weapon = CeDetector.Api.Weapon(snapshot.PrimarySlot.Verb, snapshot.Weapon);
                snapshot.CePenetration = CeDetector.Api.Penetration(snapshot.PrimarySlot.Verb ?? DecisionContext.FirstMeleeVerb(pawn));
            }

            if (enabled)
            {
                weaponCache[id] = new CachedPawnWeapon
                {
                    Tick = tick,
                    Fingerprint = fingerprint,
                    Weapon = snapshot.Weapon,
                    CePenetration = snapshot.CePenetration,
                    ShotProfile = default,
                };
            }
        }

        // CellShots builds the profile lazily. Most teammates never need one.
        public void StoreShotProfile(Pawn pawn, in CellShots.ShooterProfile profile)
        {
            if (!enabled || !profile.Initialized)
            {
                return;
            }

            int id = pawn.thingIDNumber;
            if (weaponCache.TryGetValue(id, out CachedPawnWeapon cached))
            {
                cached.ShotProfile = profile;
                weaponCache[id] = cached;
            }
        }

        internal WeaponSummary WeaponForPrep(Pawn pawn, bool combatExtended)
        {
            int id = pawn.thingIDNumber;
            if (enabled && weaponCache.TryGetValue(id, out CachedPawnWeapon cached)
                && tick >= cached.Tick && tick - cached.Tick < MaxAgeTicks)
            {
                Thing primary = pawn.equipment?.Primary;
                Verb primaryVerb = pawn.equipment?.PrimaryEq?.PrimaryVerb;
                if (primaryVerb != null && primaryVerb.IsMeleeAttack)
                {
                    primaryVerb = null;
                }

                if (cached.Fingerprint.Primary == ItemCondition.Of(primary))
                {
                    int ceWeaponKey = combatExtended ? CeDetector.Api.WeaponCacheKey(pawn, primaryVerb) : 0;
                    if (cached.Fingerprint.CeWeaponKey == ceWeaponKey)
                    {
                        return cached.Weapon;
                    }
                }
            }

            WeaponSummary weapon = PawnReader.Weapon(pawn);
            if (combatExtended)
            {
                Verb primaryVerb = DecisionContext.PrimarySlot(pawn).Verb;
                weapon = CeDetector.Api.Weapon(primaryVerb, weapon);
            }

            return weapon;
        }

        public int GetReadyAbilities(ref PawnSnapshot s, Pawn pawn, ObservationBuilder builder)
        {
            if (!s.HasReadyAbilities)
            {
                if (!s.HasPackOwner && s.CarriedCombatDrugs == 0 && !Usables.HasCoveredAbility(pawn, UsableSet.Base))
                {
                    s.ReadyAbilities = builder.UsesCombatExtended ? CeDetector.Api.CountReadyAmmo(pawn) : 0;
                }
                else if (enabled)
                {
                    ReadyAbilitiesKey key = ComputeReadyAbilitiesKey(pawn, in s, builder.UsesCombatExtended);
                    int id = pawn.thingIDNumber;
                    if (readyAbilitiesCache.TryGetValue(id, out CachedReadyAbilities cached)
                        && tick >= cached.Tick && tick - cached.Tick < ReadyAbilitiesMaxAgeTicks
                        && cached.Key.Equals(key))
                    {
                        s.ReadyAbilities = cached.Count;
                    }
                    else
                    {
                        int ready = Usables.CountReady(pawn, builder.UsableScratch, builder.UsesCombatExtended);
                        s.ReadyAbilities = ready;
                        readyAbilitiesCache[id] = new CachedReadyAbilities { Tick = tick, Key = key, Count = ready };
                    }
                }
                else
                {
                    s.ReadyAbilities = Usables.CountReady(pawn, builder.UsableScratch, builder.UsesCombatExtended);
                }

                s.HasReadyAbilities = true;
            }

            return s.ReadyAbilities;
        }

        private static ReadyAbilitiesKey ComputeReadyAbilitiesKey(Pawn pawn, in PawnSnapshot s, bool ce)
        {
            int abilityState = 0;
            List<Ability> abilities = pawn.abilities?.AllAbilitiesForReading;
            if (abilities != null)
            {
                abilityState = abilities.Count * 1000003;
                for (int i = 0; i < abilities.Count; i++)
                {
                    Ability a = abilities[i];
                    unchecked
                    {
                        abilityState = (abilityState * 31) ^ (a.OnCooldown ? 1 : 0);
                        abilityState = (abilityState * 31) ^ a.RemainingCharges;
                    }
                }
            }

            int psyHash = 0;
            if (s.Psychic.PsylinkLevel > 0 && pawn.psychicEntropy != null)
            {
                unchecked
                {
                    psyHash = ((int)(s.Psychic.Psyfocus * 1000f) * 31) ^ (int)(s.Psychic.EntropyFraction * 1000f);
                }
            }

            int invCount = pawn.inventory?.innerContainer?.Count ?? 0;
            Job cur = pawn.jobs?.curJob;
            int jobHash = cur == null ? 0 : (cur.def?.shortHash ?? -1);
            int ceHash = 0;
            if (ce)
            {
                unchecked
                {
                    ceHash = (BitConverter.SingleToInt32Bits(s.CeState.Magazine) * 31) ^ (s.CeState.Reloading ? 1 : 0);
                    ceHash = (ceHash * 31) ^ (pawn.equipment?.Primary?.thingIDNumber ?? 0);
                }
            }

            return new ReadyAbilitiesKey
            {
                Downed = pawn.Downed,
                InMentalState = pawn.InMentalState,
                CarriedCombatDrugs = s.CarriedCombatDrugs,
                InventoryCount = invCount,
                JobHash = jobHash,
                AbilityState = abilityState,
                PsyHash = psyHash,
                CeHash = ceHash,
            };
        }

        private static PsychicState ReadDynamicPsychic(Pawn pawn, float sensitivity, int psylinkLevel)
        {
            var state = new PsychicState();
            Pawn_PsychicEntropyTracker entropy = pawn.psychicEntropy;
            if (entropy == null)
            {
                return state;
            }

            state.Sensitivity = sensitivity;
            state.EntropyFraction = entropy.EntropyRelativeValue;
            state.PsylinkLevel = psylinkLevel;
            if (psylinkLevel > 0)
            {
                state.Psyfocus = UnityEngine.Mathf.Clamp01(entropy.CurrentPsyfocus);
                state.MaxEntropy = entropy.MaxEntropy;
            }

            return state;
        }

        private static PawnReader.DownStats BuildDownStats(Pawn victim, CompShield shield,
            bool canPainShock, float healthScale, float painFactorProduct, float painShockThreshold)
        {
            var stats = new PawnReader.DownStats
            {
                DownedOrDead = victim.Downed || victim.Dead,
            };
            if (stats.DownedOrDead)
            {
                return stats;
            }

            stats.CanPainShock = canPainShock;
            if (canPainShock)
            {
                stats.HealthScale = healthScale;
                stats.PainFactorProduct = painFactorProduct;
                stats.PainShockThreshold = painShockThreshold;
                stats.PainMargin = painShockThreshold - victim.health.hediffSet.PainTotal;
            }

            if (shield != null && PawnReader.ShieldResetTicks(shield) <= 0)
            {
                stats.ShieldActive = true;
                stats.ShieldEnergy = shield.Energy;
                stats.ShieldEnergyLossPerDamage = ((CompProperties_Shield)shield.props).energyLossPerDamage;
            }

            return stats;
        }

        private static int ComputeApparelHash(List<Apparel> worn)
        {
            if (worn == null || worn.Count == 0)
            {
                return 0;
            }

            var hash = new HashCode();
            foreach (Apparel item in worn)
            {
                hash.Add(ItemCondition.Of(item));
            }
            return hash.ToHashCode();
        }

        private static int ComputeNonInjuryHediffHash(List<Hediff> hediffs)
        {
            int count = hediffs.Count;
            if (count == 0)
            {
                return 0;
            }

            int h = 17;
            for (int i = 0; i < count; i++)
            {
                Hediff hediff = hediffs[i];
                if (hediff is Hediff_Injury)
                {
                    continue;
                }

                unchecked
                {
                    h = (h * 31) ^ hediff.def.shortHash;
                    h = (h * 31) ^ hediff.CurStageIndex;
                }
            }

            return h;
        }

        private readonly record struct BodyKey(int ApparelHash, int NonInjuryHediffHash);

        private record struct WeaponFingerprint
        {
            public ItemCondition Primary;
            public int CeWeaponKey;
            public BodyKey Key;
            public int ManipBits;
            public int SightBits;
            public int ConscBits;
        }

        private struct CachedPawnWeapon
        {
            public int Tick;
            public WeaponFingerprint Fingerprint;
            public WeaponSummary Weapon;
            public CePenetration CePenetration;
            public CellShots.ShooterProfile ShotProfile;
        }

        private struct CachedPawnArmor
        {
            public int Tick;
            public BodyKey Key;
            public ArmorRatings Armor;
            public CeArmorProfile CeArmor;
        }

        private record struct ReadyAbilitiesKey
        {
            public bool Downed;
            public bool InMentalState;
            public int CarriedCombatDrugs;
            public int InventoryCount;
            public int JobHash;
            public int AbilityState;
            public int PsyHash;
            public int CeHash;
        }

        private struct CachedReadyAbilities
        {
            public int Tick;
            public ReadyAbilitiesKey Key;
            public int Count;
        }

        private struct CachedPawnBody
        {
            public int Tick;
            public BodyKey Key;
            public bool Downed;
            public CompShield Shield;
            public float ShieldMaxEnergy;
            public bool HasPackOwner;
            public float PsychicSensitivity;
            public int PsylinkLevel;
            public bool CanPainShock;
            public float HealthScale;
            public float PainFactorProduct;
            public float PainShockThreshold;
        }
    }
}
