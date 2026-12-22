using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>Shares one snapshot per pawn between decisions made before the next order is applied.</summary>
    internal sealed class PawnTickCache
    {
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

        public PawnStatsCache Stats { get; } = new PawnStatsCache();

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

            Stats.Sync(currentMap, currentTick, batchActive);
        }

        public void Clear()
        {
            ClearTick();
            Stats.Clear();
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

            Stats.Read(pawn, builder.UsesCombatExtended, hediffs, ref s);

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

        internal WeaponSummary GetWeaponSummary(Pawn pawn, bool combatExtended)
        {
            if (indexById.TryGetValue(pawn.thingIDNumber, out int index))
            {
                return slots[index].Weapon;
            }

            // Preparation runs before the observation builder opens its first frame.
            Stats.Sync(pawn.MapHeld, tick, batchActive);
            return Stats.WeaponForPrep(pawn, combatExtended);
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
