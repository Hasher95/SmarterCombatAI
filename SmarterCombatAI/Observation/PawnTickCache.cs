using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using SmarterCombatAI.Replay;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Reusable per-pawn observation snapshot shared within one <see cref="ObservationBuilder.Build"/>
    /// call and across decisions in the same tick batch (when no orders are applied between reads).
    /// During live play, slow stats are split across independent weapon, armor, and body caches
    /// (up to 120 ticks) so continuous bleeding/pain changes never thrash unrelated stat lookups.
    /// CE ammunition, firing mode and suppression are read each tick.
    /// </summary>
    internal sealed class PawnTickCache
    {
        private const int StatCacheMaxAgeTicks = 120;
        private const int ReadyAbilitiesMaxAgeTicks = 15;
        private const int StatCacheMaxEntries = 1024;

        private static readonly AccessTools.FieldRef<PawnDestinationReservationManager, Dictionary<Faction, PawnDestinationReservationManager.PawnDestinationSet>> ReservedDestinationsRef =
            AccessTools.FieldRefAccess<PawnDestinationReservationManager, Dictionary<Faction, PawnDestinationReservationManager.PawnDestinationSet>>("reservedDestinations");
        private static readonly Dictionary<ThingDef, bool> CauseGameConditionDefCache = new Dictionary<ThingDef, bool>(64);

        private readonly Dictionary<int, int> indexById = new Dictionary<int, int>(64);
        private PawnSnapshot[] slots = new PawnSnapshot[64];
        private int count;
        private Map map;
        private int tick = -1;
        private bool batchActive;
        private bool mapHasFire;
        private bool mapFireChecked;
        private bool mapHasInterceptors;
        private bool mapInterceptorsChecked;

        public bool BatchActive => batchActive;

        private readonly Dictionary<int, CachedPawnWeapon> weaponCache = new Dictionary<int, CachedPawnWeapon>(256);
        private readonly Dictionary<int, CachedPawnArmor> armorCache = new Dictionary<int, CachedPawnArmor>(256);
        private readonly Dictionary<int, CachedPawnBody> bodyCache = new Dictionary<int, CachedPawnBody>(256);
        private readonly Dictionary<int, CachedReadyAbilities> readyAbilitiesCache = new Dictionary<int, CachedReadyAbilities>(256);
        private Map statCacheMap;

        // Per-map, per-tick pre-read summary of AllPawnsSpawned for DecisionContext.CollectPawns
        // and active destination reservations for CandidateStage.Features.
        private readonly List<SpawnedPawnEntry> spawnedPawns = new List<SpawnedPawnEntry>(256);
        private readonly Dictionary<IntVec3, int> activeReservationsByCell = new Dictionary<IntVec3, int>(256);
        private Map spawnedMap;
        private int spawnedTick = -1;

        // Per-tick tiny flat cache of (FactionA, FactionB) -> (Allied, Hostile) for DecisionContext.CollectPawns.
        private struct FactionPairEntry
        {
            public int A;
            public int B;
            public bool Allied;
            public bool Hostile;
        }

        private readonly FactionPairEntry[] factionPairs = new FactionPairEntry[32];
        private int factionPairCount;

        public void BeginTickBatch(int currentTick)
        {
            if (tick != currentTick)
            {
                ClearTick();
                tick = currentTick;
            }

            batchActive = true;
        }

        public void EndTickBatch()
        {
            batchActive = false;
            ClearTick();
        }

        public void BeginBuild(Map currentMap, int currentTick)
        {
            if (batchActive && tick == currentTick && map == null)
            {
                map = currentMap;
            }
            else if (!batchActive || map != currentMap || tick != currentTick)
            {
                ClearTick();
                map = currentMap;
                tick = currentTick;
            }

            if (statCacheMap != currentMap
                || weaponCache.Count > StatCacheMaxEntries
                || armorCache.Count > StatCacheMaxEntries
                || bodyCache.Count > StatCacheMaxEntries
                || readyAbilitiesCache.Count > StatCacheMaxEntries)
            {
                weaponCache.Clear();
                armorCache.Clear();
                bodyCache.Clear();
                readyAbilitiesCache.Clear();
                statCacheMap = currentMap;
            }
        }

        public void Clear()
        {
            ClearTick();
            weaponCache.Clear();
            armorCache.Clear();
            bodyCache.Clear();
            readyAbilitiesCache.Clear();
            statCacheMap = null;
        }

        private void ClearTick()
        {
            for (int i = 0; i < count; i++)
            {
                slots[i] = default;
            }

            count = 0;
            indexById.Clear();
            map = null;
            tick = -1;
            mapHasFire = false;
            mapFireChecked = false;
            mapHasInterceptors = false;
            mapInterceptorsChecked = false;
            spawnedPawns.Clear();
            activeReservationsByCell.Clear();
            spawnedMap = null;
            spawnedTick = -1;
            factionPairCount = 0;
        }

        internal List<SpawnedPawnEntry> GetSpawnedPawns(Map currentMap, int currentTick, int engagementMemoryTicks)
        {
            if (batchActive && spawnedMap == currentMap && spawnedTick == currentTick)
            {
                return spawnedPawns;
            }

            spawnedPawns.Clear();
            activeReservationsByCell.Clear();
            spawnedMap = currentMap;
            spawnedTick = currentTick;
            if (currentMap == null)
            {
                return spawnedPawns;
            }

            // Single O(R) pass over active faction reservations instead of O(N*R) MostRecentReservationFor per pawn.
            PawnDestinationReservationManager resMgr = currentMap.pawnDestinationReservationManager;
            Dictionary<Faction, PawnDestinationReservationManager.PawnDestinationSet> byFaction = ReservedDestinationsRef(resMgr);
            if (byFaction != null)
            {
                foreach (KeyValuePair<Faction, PawnDestinationReservationManager.PawnDestinationSet> kv in byFaction)
                {
                    List<PawnDestinationReservationManager.PawnDestinationReservation> list = kv.Value?.list;
                    if (list == null)
                    {
                        continue;
                    }

                    for (int r = 0; r < list.Count; r++)
                    {
                        PawnDestinationReservationManager.PawnDestinationReservation res = list[r];
                        if (res.obsolete || res.claimant == null || res.job != res.claimant.CurJob)
                        {
                            continue;
                        }

                        int cid = res.claimant.thingIDNumber;
                        if (activeReservationsByCell.TryGetValue(res.target, out int existingId))
                        {
                            if (existingId != cid)
                            {
                                activeReservationsByCell[res.target] = -1;
                            }
                        }
                        else
                        {
                            activeReservationsByCell[res.target] = cid;
                        }
                    }
                }
            }

            IReadOnlyList<Pawn> pawns = currentMap.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn other = pawns[i];
                if (other.Dead || !other.Spawned)
                {
                    continue;
                }

                Faction fac = other.Faction;
                bool isHumanlike = other.RaceProps.Humanlike;
                bool trackedRace = Coverage.TrackedRace(other.def);
                bool inMental = other.InMentalState;
                bool isPrisoner = isHumanlike && other.IsPrisoner;
                bool peaceful = fac != null && fac.IsPlayer && !isHumanlike
                    && CombatSense.IsPeacefulColonyNonCombatant(other, currentTick, engagementMemoryTicks);
                spawnedPawns.Add(new SpawnedPawnEntry
                {
                    Pawn = other,
                    Faction = fac,
                    Position = other.Position,
                    ThingId = other.thingIDNumber,
                    Downed = other.Downed,
                    InMentalState = inMental,
                    TrackedRace = trackedRace,
                    IsPrisoner = isPrisoner,
                    Fogged = other.Fogged(),
                    Invisible = other.health.hediffSet.hediffs.Count > 0 && other.IsPsychologicallyInvisible(),
                    PeacefulNonCombatant = peaceful,
                    SimpleHostility = IsSimpleHostilityPawn(other, fac, isHumanlike, inMental, isPrisoner),
                });
            }

            return spawnedPawns;
        }

        private static bool DefHasCauseGameCondition(ThingDef def)
        {
            if (CauseGameConditionDefCache.TryGetValue(def, out bool has))
            {
                return has;
            }

            has = def.HasComp(typeof(CompCauseGameCondition));
            CauseGameConditionDefCache[def] = has;
            return has;
        }

        /// <summary>
        /// True when none of the pawn-specific overrides in RimWorld's <see cref="GenHostility.HostileTo(Thing, Thing)"/>
        /// apply to <paramref name="p"/>, so hostility between two simple pawns reduces identically to
        /// <c>a.Faction != null &amp;&amp; b.Faction != null &amp;&amp; a.Faction.HostileTo(b.Faction)</c>.
        /// </summary>
        internal static bool IsSimpleHostilityPawn(Pawn p) =>
            IsSimpleHostilityPawn(p, p.Faction, p.RaceProps.Humanlike, p.InMentalState, p.RaceProps.Humanlike && p.IsPrisoner);

        private static bool IsSimpleHostilityPawn(Pawn p, Faction fac, bool isHumanlike, bool inMental, bool isPrisoner)
        {
            if (p.Destroyed || inMental || p.kindDef.hostileToAll)
            {
                return false;
            }

            if (p.RaceProps.predator || p.CurJobDef == JobDefOf.PredatorHunt)
            {
                return false;
            }

            if (p.needs != null && p.activity != null && p.activity.IsDormant)
            {
                CompCanBeDormant dormant = p.canBeDormant;
                if (dormant == null || dormant.Awake)
                {
                    return false;
                }
            }

            if (fac == null)
            {
                if (isHumanlike || DefHasCauseGameCondition(p.def) || p.IsShambler)
                {
                    return false;
                }

                // Factionless non-humanlike, non-predator, non-mental, non-shambler wildlife:
                // GenHostility.HostileTo always reaches `a.Faction == null || b.Faction == null` -> false.
                return p.HostFaction == null && (p.mindState == null || !p.mindState.WillJoinColonyIfRescued);
            }

            if (p.HostFaction != null || isPrisoner || (isHumanlike && p.IsSlave) || p.IsShambler)
            {
                return false;
            }

            if (p.RaceProps.Roamer)
            {
                return false;
            }

            if (p.mindState != null && p.mindState.WillJoinColonyIfRescued)
            {
                return false;
            }

            if (p.RaceProps.IsMechanoid && fac.IsPlayer
                && MechanitorUtility.IsPlayerOverseerSubject(p) && !p.IsColonyMechPlayerControlled)
            {
                return false;
            }

            List<Trait> traits = p.story?.traits?.allTraits;
            if (traits != null)
            {
                for (int i = 0; i < traits.Count; i++)
                {
                    Trait t = traits[i];
                    if (!t.Suppressed && (t.def.disableHostilityFromFaction != null || t.def.disableHostilityFromAnimalType.HasValue))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        internal void GetFactionRelation(Faction mine, Faction theirs, out bool allied, out bool hostile)
        {
            int a = mine.loadID;
            int b = theirs.loadID;
            for (int i = 0; i < factionPairCount; i++)
            {
                if (factionPairs[i].A == a && factionPairs[i].B == b)
                {
                    allied = factionPairs[i].Allied;
                    hostile = factionPairs[i].Hostile;
                    return;
                }
            }

            FactionRelationKind kind = mine.RelationKindWith(theirs);
            allied = kind == FactionRelationKind.Ally;
            hostile = kind == FactionRelationKind.Hostile;
            if (factionPairCount < factionPairs.Length)
            {
                factionPairs[factionPairCount++] = new FactionPairEntry
                {
                    A = a,
                    B = b,
                    Allied = allied,
                    Hostile = hostile,
                };
            }
        }

        /// <summary>O(1) per-tick check matching CandidateStage's active reservation rule across all spawned map pawns.</summary>
        internal bool IsActivelyReservedByOther(Map currentMap, int currentTick, IntVec3 cell, Pawn me)
        {
            if (spawnedMap == currentMap && spawnedTick == currentTick)
            {
                return activeReservationsByCell.TryGetValue(cell, out int claimantId) && claimantId != me.thingIDNumber;
            }

            PawnDestinationReservationManager mgr = currentMap.pawnDestinationReservationManager;
            if (mgr.IsReserved(cell, out Pawn claimant) && claimant != null && claimant != me)
            {
                PawnDestinationReservationManager.PawnDestinationReservation recent = mgr.MostRecentReservationFor(claimant);
                if (recent != null && !recent.obsolete && recent.job == claimant.CurJob && recent.target == cell)
                {
                    return true;
                }
            }

            return false;
        }

        public ref PawnSnapshot Get(Pawn pawn, ObservationBuilder builder, bool isSelf)
        {
            int id = pawn.thingIDNumber;
            if (indexById.TryGetValue(id, out int idx))
            {
                if (isSelf && builder.UsesCombatExtended && !slots[idx].HasCeSelf)
                {
                    ref PawnSnapshot existing = ref slots[idx];
                    existing.CeState = CeDetector.Api.PawnState(pawn, existing.PrimarySlot.Verb, true, existing.Armor);
                    existing.HasCeSelf = true;
                }

                return ref slots[idx];
            }

            if (count == slots.Length)
            {
                Array.Resize(ref slots, slots.Length * 2);
            }

            idx = count++;
            indexById[id] = idx;
            ref PawnSnapshot s = ref slots[idx];
            s = default;

            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            int hediffCount = hediffs.Count;
            s.Health = PawnReader.Health(pawn);
            s.PrimarySlot = DecisionContext.PrimarySlot(pawn);
            s.Stance = PawnReader.Stance(pawn);

            ReadStats(pawn, builder.UsesCombatExtended, hediffs, ref s);

            s.ShieldFraction = PawnReader.ShieldFraction(s.Shield, s.ShieldMaxEnergy);
            s.ShieldResetTicks = PawnReader.ShieldResetTicks(s.Shield);
            ThingOwner<Thing> inv = pawn.inventory?.innerContainer;
            s.CarriedCombatDrugs = inv != null && inv.Count > 0 ? PawnReader.CarriedCombatDrugs(pawn) : 0;
            s.Fleeing = PawnReader.Fleeing(pawn);
            s.Berserk = pawn.MentalStateDef != null && PawnReader.Berserk(pawn);
            if (hediffCount > 0)
            {
                s.Invisible = pawn.IsPsychologicallyInvisible();
                s.DrugBuffTicks = PawnReader.DrugBuffTicksLeft(pawn);
                PawnReader.EffectTicks(pawn, out s.BuffTicks, out s.DebuffTicks);
            }

            s.InSmoke = PawnReader.InSmoke(pawn);
            if (!mapInterceptorsChecked && map != null)
            {
                mapHasInterceptors = map.listerThings.ThingsInGroup(ThingRequestGroup.ProjectileInterceptor).Count > 0;
                mapInterceptorsChecked = true;
            }

            if (mapHasInterceptors)
            {
                PawnReader.ShieldCover(pawn, out s.InsideShieldAny, out s.InsideShieldFriendly, out s.InsideShieldHostile);
            }

            if (!mapFireChecked && map != null)
            {
                mapHasFire = map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count > 0;
                mapFireChecked = true;
            }

            s.OnFire = mapHasFire && pawn.GetAttachment(ThingDefOf.Fire) != null;
            s.AimTarget = PawnReader.AimTarget(pawn);

            if (builder.UsesCombatExtended)
            {
                s.CeState = CeDetector.Api.PawnState(pawn, s.PrimarySlot.Verb, isSelf, s.Armor);
                s.HasCeSelf = isSelf;
            }

            return ref s;
        }

        private void ReadStats(Pawn pawn, bool combatExtended, List<Hediff> hediffs, ref PawnSnapshot snapshot)
        {
            bool cache = batchActive && !LiveCombatReplay.Enabled;
            int id = pawn.thingIDNumber;
            int apparelHash = 0;
            int nonInjuryHediffHash = 0;
            List<Apparel> worn = pawn.apparel?.WornApparel;

            if (cache)
            {
                apparelHash = ComputeApparelHash(worn);
                nonInjuryHediffHash = ComputeNonInjuryHediffHash(hediffs);
            }

            // 1. Body cache: shield ref/max energy, pack-owner flag, psychic sensitivity/level, pain-shock stats.
            if (cache && bodyCache.TryGetValue(id, out CachedPawnBody cachedBody)
                && tick >= cachedBody.Tick && tick - cachedBody.Tick < StatCacheMaxAgeTicks
                && cachedBody.ApparelHash == apparelHash
                && cachedBody.NonInjuryHediffHash == nonInjuryHediffHash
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
                if (cache)
                {
                    bodyCache[id] = new CachedPawnBody
                    {
                        Tick = tick,
                        ApparelHash = apparelHash,
                        NonInjuryHediffHash = nonInjuryHediffHash,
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

            // 2. Armor cache: depends only on worn apparel and non-injury hediffs.
            CachedPawnArmor cachedArmor = default;
            if (cache && armorCache.TryGetValue(id, out cachedArmor)
                && tick >= cachedArmor.Tick && tick - cachedArmor.Tick < StatCacheMaxAgeTicks
                && cachedArmor.ApparelHash == apparelHash
                && cachedArmor.NonInjuryHediffHash == nonInjuryHediffHash)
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

                if (cache)
                {
                    armorCache[id] = new CachedPawnArmor
                    {
                        Tick = tick,
                        ApparelHash = apparelHash,
                        NonInjuryHediffHash = nonInjuryHediffHash,
                        Armor = snapshot.Armor,
                        CeArmor = snapshot.CeArmor,
                    };
                }
            }

            // 3. Weapon + CE penetration cache: immune to continuous bleeding/pain changes until capacities shift.
            WeaponFingerprint wfp = default;
            if (cache)
            {
                Thing primary = pawn.equipment?.Primary;
                int ceWeaponKey = combatExtended ? CeDetector.Api.WeaponCacheKey(pawn, snapshot.PrimarySlot.Verb) : 0;
                wfp = new WeaponFingerprint
                {
                    PrimaryId = primary?.thingIDNumber ?? 0,
                    PrimaryHp = primary?.HitPoints ?? 0,
                    CeWeaponKey = ceWeaponKey,
                    ApparelHash = apparelHash,
                    NonInjuryHediffHash = nonInjuryHediffHash,
                    ManipBits = BitConverter.SingleToInt32Bits(snapshot.Health.Manipulation),
                    SightBits = BitConverter.SingleToInt32Bits(snapshot.Health.Sight),
                    ConscBits = BitConverter.SingleToInt32Bits(snapshot.Health.Consciousness),
                };
                if (weaponCache.TryGetValue(id, out CachedPawnWeapon cachedWeapon)
                    && tick >= cachedWeapon.Tick && tick - cachedWeapon.Tick < StatCacheMaxAgeTicks
                    && cachedWeapon.Fingerprint.Equals(wfp))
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

            if (snapshot.PrimarySlot.Present && snapshot.Weapon.Ranged)
            {
                // Leave ShotProfile lazy until CellShots actually needs it (teammates never call CellShots);
                // StoreShotProfile writes it back into weaponCache so hit-chance queries reuse it for 120 ticks.
                snapshot.ShotProfile = default;
            }

            if (cache)
            {
                weaponCache[id] = new CachedPawnWeapon
                {
                    Tick = tick,
                    Fingerprint = wfp,
                    Weapon = snapshot.Weapon,
                    CePenetration = snapshot.CePenetration,
                    ShotProfile = default,
                };
            }
        }

        /// <summary>Persists a lazily built ShooterProfile back into weaponCache for 120-tick reuse.</summary>
        public void StoreShotProfile(Pawn pawn, in CellShots.ShooterProfile profile)
        {
            if (!batchActive || LiveCombatReplay.Enabled || !profile.Initialized)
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

        /// <summary>Fast weapon-summary lookup for background prep packing without building a full PawnSnapshot.</summary>
        internal WeaponSummary GetWeaponSummary(Pawn pawn, bool combatExtended)
        {
            int id = pawn.thingIDNumber;
            if (indexById.TryGetValue(id, out int idx))
            {
                return slots[idx].Weapon;
            }

            if (batchActive && !LiveCombatReplay.Enabled && weaponCache.TryGetValue(id, out CachedPawnWeapon cached)
                && tick >= cached.Tick && tick - cached.Tick < StatCacheMaxAgeTicks)
            {
                Thing primary = pawn.equipment?.Primary;
                Verb primaryVerb = pawn.equipment?.PrimaryEq?.PrimaryVerb;
                if (primaryVerb != null && primaryVerb.IsMeleeAttack)
                {
                    primaryVerb = null;
                }

                int primaryId = primary?.thingIDNumber ?? 0;
                int primaryHp = primary?.HitPoints ?? 0;
                if (cached.Fingerprint.PrimaryId == primaryId && cached.Fingerprint.PrimaryHp == primaryHp)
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
                bool useCache = batchActive && !LiveCombatReplay.Enabled;
                if (!s.HasPackOwner && s.CarriedCombatDrugs == 0 && !Usables.HasCoveredAbility(pawn, UsableSet.Base))
                {
                    s.ReadyAbilities = builder.UsesCombatExtended ? CeDetector.Api.CountReadyAmmo(pawn) : 0;
                }
                else if (useCache)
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

            int h = worn.Count * 1000003;
            for (int i = 0; i < worn.Count; i++)
            {
                unchecked
                {
                    h = (h * 31) ^ worn[i].thingIDNumber;
                    h = (h * 31) ^ worn[i].HitPoints;
                }
            }

            return h;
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

        internal struct SpawnedPawnEntry
        {
            public Pawn Pawn;
            public Faction Faction;
            public IntVec3 Position;
            public int ThingId;
            public bool Downed;
            public bool InMentalState;
            public bool TrackedRace;
            public bool IsPrisoner;
            public bool Fogged;
            public bool Invisible;
            public bool PeacefulNonCombatant;
            public bool SimpleHostility;
        }

        private struct WeaponFingerprint : IEquatable<WeaponFingerprint>
        {
            public int PrimaryId;
            public int PrimaryHp;
            public int CeWeaponKey;
            public int ApparelHash;
            public int NonInjuryHediffHash;
            public int ManipBits;
            public int SightBits;
            public int ConscBits;

            public bool Equals(WeaponFingerprint o) =>
                PrimaryId == o.PrimaryId
                && PrimaryHp == o.PrimaryHp
                && CeWeaponKey == o.CeWeaponKey
                && ApparelHash == o.ApparelHash
                && NonInjuryHediffHash == o.NonInjuryHediffHash
                && ManipBits == o.ManipBits
                && SightBits == o.SightBits
                && ConscBits == o.ConscBits;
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
            public int ApparelHash;
            public int NonInjuryHediffHash;
            public ArmorRatings Armor;
            public CeArmorProfile CeArmor;
        }

        private struct ReadyAbilitiesKey : IEquatable<ReadyAbilitiesKey>
        {
            public bool Downed;
            public bool InMentalState;
            public int CarriedCombatDrugs;
            public int InventoryCount;
            public int JobHash;
            public int AbilityState;
            public int PsyHash;
            public int CeHash;

            public bool Equals(ReadyAbilitiesKey o) =>
                Downed == o.Downed
                && InMentalState == o.InMentalState
                && CarriedCombatDrugs == o.CarriedCombatDrugs
                && InventoryCount == o.InventoryCount
                && JobHash == o.JobHash
                && AbilityState == o.AbilityState
                && PsyHash == o.PsyHash
                && CeHash == o.CeHash;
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
            public int ApparelHash;
            public int NonInjuryHediffHash;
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

    internal struct PawnSnapshot
    {
        public HealthSummary Health;
        public VerbSlot PrimarySlot;
        public WeaponSummary Weapon;
        public CePenetration CePenetration;
        public ArmorRatings Armor;
        public CeArmorProfile CeArmor;
        public CePawnValues CeState;
        public bool HasCeSelf;
        public StanceState Stance;
        public CompShield Shield;
        public float ShieldMaxEnergy;
        public bool HasPackOwner;
        public float ShieldFraction;
        public int ShieldResetTicks;
        public int CarriedCombatDrugs;
        public bool Fleeing;
        public bool Invisible;
        public int DrugBuffTicks;
        public bool Berserk;
        public bool InSmoke;
        public int BuffTicks;
        public int DebuffTicks;
        public bool InsideShieldAny;
        public bool InsideShieldFriendly;
        public bool InsideShieldHostile;
        public PsychicState Psychic;
        public PawnReader.DownStats DownStats;
        public bool OnFire;
        public Thing AimTarget;
        public bool HasReadyAbilities;
        public int ReadyAbilities;
        public CellShots.ShooterProfile ShotProfile;
    }
}
