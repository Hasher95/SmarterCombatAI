using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using SmarterCombatAI.Settings;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// One of the Attack's verb slots (rwsim env/context.hpp VerbSlot): the pawn's verb in it, whether it
    /// is a melee verb, and whether it takes cell targets (targetParams.canTargetLocations).
    /// </summary>
    public struct VerbSlot
    {
        public Verb Verb;
        public bool Melee;
        public bool CanTargetLocations;

        public bool Present => Verb != null;

        public static VerbSlot Of(Verb verb) => verb == null
            ? default(VerbSlot)
            : new VerbSlot { Verb = verb, Melee = verb.IsMeleeAttack, CanTargetLocations = verb.verbProps.targetParams.canTargetLocations };
    }

    /// <summary>
    /// What one deciding pawn works from at one tick (rwsim env/context.hpp DecisionContext), shared by
    /// every stage of the observation: who its teammates and enemies are, its verbs, its travel flood,
    /// its role in the fight and the cells its team fights toward. Reused between decisions.
    /// </summary>
    /// <remarks>
    /// Teams: the game has none, so a pawn's teammates are the spawned, living humanlike pawns of its
    /// faction or of a faction allied to it (FactionRelationKind.Ally), prisoners excluded. Enemies are
    /// the simulator's rule: every spawned, living pawn GenHostility.HostileTo the pawn that its
    /// psychological invisibility does not hide from it, animals and mechanoids included.
    /// </remarks>
    public sealed class DecisionContext : IDisposable
    {
        public const int MaxTeammates = 15;
        public const int MaxEnemies = 16;

        private readonly int[] mateDistSq = new int[MaxTeammates];
        private readonly int[] mateId = new int[MaxTeammates];
        private readonly bool[] enemyDowned = new bool[MaxEnemies];
        private readonly int[] enemyDistSq = new int[MaxEnemies];
        private readonly int[] enemyId = new int[MaxEnemies];

        public DecisionContext()
        {
        }

        public Pawn Pawn { get; private set; }

        public Map Map { get; private set; }

        public int Tick { get; private set; }

        /// <summary>Spawned, neither dead nor downed: the pawn can take an action other than Continue.</summary>
        public bool CanAct { get; private set; }

        /// <summary>The pawn's teammates on the map, nearest first (ties by thingIDNumber), the first 15: the teammate rows.</summary>
        public List<Pawn> Teammates { get; } = new List<Pawn>(64);

        /// <summary>
        /// The pawn's enemies, standing ones nearest first, then downed ones nearest first (ties by
        /// thingIDNumber), the first the tier's attention allows (at most 16): the enemy rows.
        /// </summary>
        public List<Pawn> Enemies { get; } = new List<Pawn>(64);

        /// <summary>The team's pawns on the map that are not downed, the pawn included, before any cap.</summary>
        public int StandingTeammates { get; private set; }

        /// <summary>The enemies that are not downed, before the attention cap.</summary>
        public int StandingEnemies { get; private set; }

        /// <summary>
        /// The primary weapon's primary verb (VerbTracker.PrimaryVerb of the primary equipment) when it is
        /// not a melee verb: the Attack's "primary" slot.
        /// </summary>
        public VerbSlot Primary { get; private set; }

        /// <summary>
        /// The verb standing for the pawn's melee attack (the "melee" slot): its first melee verb in
        /// VerbTracker order, its own (race tools) first, then each equipment's; none for a pawn kind
        /// that cannot melee attack.
        /// </summary>
        public VerbSlot Melee { get; private set; }

        public TravelFlood Travel { get; } = new TravelFlood();

        /// <summary>The verb slot of a schema's verb slot name ("primary", "melee"); none for another name.</summary>
        public VerbSlot SlotNamed(string name)
        {
            if (name == "primary") return Primary;
            if (name == "melee") return Melee;
            CeAimMode mode = CeAimModes.OfSlot(name);
            return CeDetector.Api?.SupportsMode(Primary.Verb, mode) == true ? Primary : default(VerbSlot);
        }

        public TierSettings Tier { get; private set; }

        /// <summary>The pawn's role in the fight: a raid's attacker or defender, or a skirmisher.</summary>
        public TeamRole Role { get; private set; }

        public FightClock Fight { get; private set; }

        /// <summary>
        /// The cells the team fights toward (rwsim objective_cells): in a raid the colony centre, in a
        /// skirmish the nearest standing enemy's cell; empty without either.
        /// </summary>
        public List<IntVec3> Objectives { get; } = new List<IntVec3>(1);

        internal List<Building> PathBlockers { get; } = new List<Building>(2);

        /// <summary>The travel flood's cost to the cell, -1 where unreached.</summary>
        public int TravelTicks(IntVec3 cell) => Travel.Cost(cell);

        /// <summary>
        /// The game's VIP value of a pawn for the context and teammate rows: the game has no VIP, so 0
        /// for every pawn, the value training saw on all but one colonist.
        /// </summary>
        public static float VipValue(Pawn pawn) => 0f;

        /// <summary>
        /// Whether the pawn carries the fight's objective (a kidnapped colonist, stolen goods): 0 for
        /// every pawn, as in training, since the brain never drives the kidnap and steal toils.
        /// </summary>
        public static bool CarriesObjective(Pawn pawn) => false;

        /// <summary>Fills the context for the pawn at the current tick.</summary>
        public void Build(Pawn pawn) => Build(pawn, null, null);

        internal void Build(Pawn pawn, PawnTickCache cache) => Build(pawn, cache, null);

        internal void BuildWithoutTravel(Pawn pawn, PawnTickCache cache)
        {
            Pawn = pawn;
            Map = pawn.MapHeld;
            Tick = Find.TickManager.TicksGame;
            CanAct = pawn.Spawned && !pawn.Dead && !pawn.Downed;
            Tier = BrainControl.IsControlled(pawn) ? BrainControl.StateOf(pawn).Tier : BrainControl.Tier(pawn);
            Fight = Map != null ? FightClock.Of(Map) : null;
            CollectPawns(cache);
            Primary = PrimarySlot(pawn);
            Melee = pawn.kindDef.canMeleeAttack ? VerbSlot.Of(FirstMeleeVerb(pawn)) : default(VerbSlot);
            Role = RoleOf(pawn, Fight);
            Objectives.Clear();
            PathBlockers.Clear();
            if (Role != TeamRole.Skirmisher)
            {
                Objectives.Add(Fight.ColonyCenter);
            }
            else
            {
                for (int i = 0; i < Enemies.Count; i++)
                {
                    if (!Enemies[i].Downed)
                    {
                        Objectives.Add(Enemies[i].Position);
                        break;
                    }
                }
            }
        }

        internal void Build(Pawn pawn, PawnTickCache cache, PrepWorkerSlot prep)
        {
            BuildWithoutTravel(pawn, cache);

            if (CanAct)
            {
                if (prep != null && prep.CanUseTravel(pawn))
                {
                    Travel.AdoptPrepared(prep);
                }
                else
                {
                    Travel.Build(pawn);
                }
            }
            else
            {
                Travel.Clear(Map);
            }
        }

        public void Dispose()
        {
            Travel.Dispose();
        }

        /// <summary>
        /// The pawn's role from its map's owner: on a map whose owner has buildings (a raid), the owner's
        /// faction and those not hostile to it defend and the rest attack; anywhere else every pawn
        /// skirmishes.
        /// </summary>
        public static TeamRole RoleOf(Pawn pawn, FightClock fight)
        {
            Faction owner = FightClock.OwnerOf(pawn.MapHeld);
            if (owner == null || fight == null || !fight.ColonyCenter.IsValid)
            {
                return TeamRole.Skirmisher;
            }

            return pawn.Faction == owner || !pawn.HostileTo(owner) ? TeamRole.Defender : TeamRole.Attacker;
        }

        /// <summary>Whether the other pawn is on the pawn's team (the remarks' rule).</summary>
        public static bool IsTeammate(Pawn pawn, Pawn other)
        {
            if (other == pawn || other.Dead || !other.Spawned || !Coverage.TrackedRace(other.def) || other.IsPrisoner)
            {
                return false;
            }

            Faction mine = pawn.Faction;
            Faction theirs = other.Faction;
            if (mine == null || theirs == null)
            {
                return false;
            }

            return theirs == mine || mine.RelationKindWith(theirs) == FactionRelationKind.Ally;
        }

        /// <summary>The observation's enemy rule: hostile, spawned, living and not hidden by invisibility.</summary>
        public static bool IsEnemy(Pawn pawn, Pawn other)
        {
            // An enemy's invisibility hides it (rwsim world hidden_by_invisibility: invisible and the
            // observer hostile to it, which this pawn is). Fogged pawns and peaceful unengaged colony
            // animals or non-combat worker mechanoids are excluded.
            if (other == pawn || !other.Spawned || other.Dead || other.Fogged()
                || !pawn.HostileTo(other) || other.IsPsychologicallyInvisible())
            {
                return false;
            }

            int tick = Find.TickManager?.TicksGame ?? 0;
            int memory = BrainControl.Settings?.EngagementMemoryTicks ?? InCombatRule.DefaultEngagementMemoryTicks;
            return !CombatSense.IsPeacefulColonyNonCombatant(other, tick, memory);
        }

        /// <summary>VerbTracker.PrimaryVerb of the pawn's primary equipment, when it does not melee.</summary>
        public static VerbSlot PrimarySlot(Pawn pawn)
        {
            Verb verb = pawn.equipment?.PrimaryEq?.PrimaryVerb;
            return verb == null || verb.IsMeleeAttack ? default(VerbSlot) : VerbSlot.Of(verb);
        }

        /// <summary>The pawn's first melee verb, its own first (race tools), then each equipment's.</summary>
        public static Verb FirstMeleeVerb(Pawn pawn)
        {
            Verb own = FirstMelee(pawn.verbTracker?.AllVerbs);
            if (own != null)
            {
                return own;
            }

            List<ThingWithComps> equipment = pawn.equipment?.AllEquipmentListForReading;
            if (equipment == null)
            {
                return null;
            }

            for (int i = 0; i < equipment.Count; i++)
            {
                Verb held = FirstMelee(equipment[i].GetComp<CompEquippable>()?.AllVerbs);
                if (held != null)
                {
                    return held;
                }
            }

            return null;
        }

        private static Verb FirstMelee(List<Verb> verbs)
        {
            if (verbs == null)
            {
                return null;
            }

            for (int i = 0; i < verbs.Count; i++)
            {
                if (verbs[i].IsMeleeAttack)
                {
                    return verbs[i];
                }
            }

            return null;
        }

        private void CollectPawns(PawnTickCache cache)
        {
            Teammates.Clear();
            Enemies.Clear();
            StandingTeammates = Pawn.Spawned && !Pawn.Downed && !Pawn.Dead ? 1 : 0;
            StandingEnemies = 0;
            if (Map == null)
            {
                return;
            }

            bool pawnSpawned = Pawn.Spawned;
            Faction mine = Pawn.Faction;
            bool meMental = Pawn.InMentalState;
            bool mePrisoner = Pawn.IsPrisoner;
            IntVec3 origin = Pawn.Position;
            int ox = origin.x;
            int oz = origin.z;
            int attention = Math.Max(0, Math.Min(Tier.MaxEnemies, MaxEnemies));
            int tick = Tick;
            int memory = BrainControl.Settings?.EngagementMemoryTicks ?? InCombatRule.DefaultEngagementMemoryTicks;
            if (cache != null)
            {
                List<PawnTickCache.SpawnedPawnEntry> entries = cache.GetSpawnedPawns(Map, tick, memory);
                bool meSimple = PawnTickCache.IsSimpleHostilityPawn(Pawn);
                for (int i = 0; i < entries.Count; i++)
                {
                    PawnTickCache.SpawnedPawnEntry e = entries[i];
                    Pawn other = e.Pawn;
                    if (other == Pawn)
                    {
                        continue;
                    }

                    Faction theirs = e.Faction;
                    bool sameFaction = mine != null && theirs == mine;
                    bool allied = false;
                    bool facHostile = false;
                    if (mine != null && theirs != null && !sameFaction)
                    {
                        cache.GetFactionRelation(mine, theirs, out allied, out facHostile);
                    }

                    if (mine != null && theirs != null && !e.IsPrisoner && e.TrackedRace && (sameFaction || allied))
                    {
                        if (!e.Downed)
                        {
                            StandingTeammates++;
                        }

                        int dx = e.Position.x - ox;
                        int dz = e.Position.z - oz;
                        OfferTeammate(other, dx * dx + dz * dz, e.ThingId);
                    }

                    if (pawnSpawned && !e.Fogged && !e.Invisible && !e.PeacefulNonCombatant)
                    {
                        bool isHostile = meSimple && e.SimpleHostility
                            ? facHostile
                            : Pawn.HostileTo(other);

                        if (isHostile)
                        {
                            if (!e.Downed)
                            {
                                StandingEnemies++;
                            }

                            if (attention > 0)
                            {
                                int dx = e.Position.x - ox;
                                int dz = e.Position.z - oz;
                                OfferEnemy(other, e.Downed, dx * dx + dz * dz, e.ThingId, attention);
                            }
                        }
                    }
                }
            }
            else
            {
                IReadOnlyList<Pawn> pawns = Map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn other = pawns[i];
                    if (other == Pawn || other.Dead || !other.Spawned)
                    {
                        continue;
                    }

                    Faction theirs = other.Faction;
                    bool sameFaction = mine != null && theirs == mine;
                    if (mine != null && theirs != null && !other.IsPrisoner && Coverage.TrackedRace(other.def)
                        && (sameFaction || mine.RelationKindWith(theirs) == FactionRelationKind.Ally))
                    {
                        if (!other.Downed)
                        {
                            StandingTeammates++;
                        }

                        IntVec3 pos = other.Position;
                        int dx = pos.x - ox;
                        int dz = pos.z - oz;
                        OfferTeammate(other, dx * dx + dz * dz, other.thingIDNumber);
                    }

                    if (pawnSpawned && !other.Fogged()
                        && !(sameFaction && !meMental && !other.InMentalState && !mePrisoner && !other.IsPrisoner)
                        && Pawn.HostileTo(other) && !other.IsPsychologicallyInvisible()
                        && !CombatSense.IsPeacefulColonyNonCombatant(other, tick, memory))
                    {
                        if (!other.Downed)
                        {
                            StandingEnemies++;
                        }

                        if (attention > 0)
                        {
                            IntVec3 pos = other.Position;
                            int dx = pos.x - ox;
                            int dz = pos.z - oz;
                            OfferEnemy(other, other.Downed, dx * dx + dz * dz, other.thingIDNumber, attention);
                        }
                    }
                }
            }
        }

        private void OfferTeammate(Pawn mate, int distSq, int id)
        {
            int count = Teammates.Count;
            if (count == MaxTeammates)
            {
                int last = count - 1;
                if (distSq > mateDistSq[last] || (distSq == mateDistSq[last] && id >= mateId[last]))
                {
                    return;
                }
            }

            int pos = count;
            if (count < MaxTeammates)
            {
                Teammates.Add(mate);
            }
            else
            {
                pos = count - 1;
            }

            while (pos > 0 && (distSq < mateDistSq[pos - 1] || (distSq == mateDistSq[pos - 1] && id < mateId[pos - 1])))
            {
                Teammates[pos] = Teammates[pos - 1];
                mateDistSq[pos] = mateDistSq[pos - 1];
                mateId[pos] = mateId[pos - 1];
                pos--;
            }

            Teammates[pos] = mate;
            mateDistSq[pos] = distSq;
            mateId[pos] = id;
        }

        private void OfferEnemy(Pawn enemy, bool downed, int distSq, int id, int limit)
        {
            int count = Enemies.Count;
            if (count == limit)
            {
                int last = count - 1;
                if (!EnemyBefore(downed, distSq, id, enemyDowned[last], enemyDistSq[last], enemyId[last]))
                {
                    return;
                }
            }

            int pos = count;
            if (count < limit)
            {
                Enemies.Add(enemy);
            }
            else
            {
                pos = count - 1;
            }

            while (pos > 0 && EnemyBefore(downed, distSq, id, enemyDowned[pos - 1], enemyDistSq[pos - 1], enemyId[pos - 1]))
            {
                Enemies[pos] = Enemies[pos - 1];
                enemyDowned[pos] = enemyDowned[pos - 1];
                enemyDistSq[pos] = enemyDistSq[pos - 1];
                enemyId[pos] = enemyId[pos - 1];
                pos--;
            }

            Enemies[pos] = enemy;
            enemyDowned[pos] = downed;
            enemyDistSq[pos] = distSq;
            enemyId[pos] = id;
        }

        private static bool EnemyBefore(bool aDowned, int aDistSq, int aId, bool bDowned, int bDistSq, int bId)
        {
            if (aDowned != bDowned)
            {
                return !aDowned;
            }

            return aDistSq != bDistSq ? aDistSq < bDistSq : aId < bId;
        }
    }
}
