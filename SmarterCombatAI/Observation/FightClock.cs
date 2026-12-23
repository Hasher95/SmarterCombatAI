using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Control;
using SmarterCombatAI.Demos;
using SmarterCombatAI.Settings;
using UnityEngine;
using Verse;
using Verse.AI.Group;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// A map's fight, as the context row reads it in place of the simulator's episode:
    /// <list type="bullet">
    /// <item>the fight starts when a hostile active threat (GenHostility.AnyHostileActiveThreatTo) to a
    /// faction with supported combatants on the map appears on a map that had none, and ends after the quiet
    /// spell without one (checked every 30 ticks);</item>
    /// <item>a map whose combat owner has buildings on it is a raid: its colony centre, the
    /// rounded centroid of the owner's buildings fixed at the fight's start, is both sides' objective;
    /// any other map is a skirmish;</item>
    /// <item>the raid's progress is its attacking lords' own triggers (rwsim env refresh_episode).</item>
    /// </list>
    /// </summary>
    public sealed class FightClock : MapComponent
    {
        private const int CheckInterval = 30;

        private static readonly AccessTools.FieldRef<Trigger_TicksPassed, int> TicksDuration =
            AccessTools.FieldRefAccess<Trigger_TicksPassed, int>("duration");

        private static readonly AccessTools.FieldRef<Trigger_FractionColonyDamageTaken, float> DamageFraction =
            AccessTools.FieldRefAccess<Trigger_FractionColonyDamageTaken, float>("desiredColonyDamageFraction");

        private static readonly AccessTools.FieldRef<Trigger_FractionColonyDamageTaken, float> MinDamage =
            AccessTools.FieldRefAccess<Trigger_FractionColonyDamageTaken, float>("minDamage");

        private readonly List<Faction> factions = new List<Faction>();
        private int fightStartTick = -1;
        private int lastThreatTick = -1;
        private int lastCheckTick = -1;
        private IntVec3 colonyCenter = IntVec3.Invalid;
        private int progressTick = -1;
        private float giveUpProgress;
        private float colonyDamageProgress;

        public FightClock(Map map)
            : base(map)
        {
        }

        public bool InFight => fightStartTick >= 0;

        /// <summary>The tick the current fight started, -1 outside a fight.</summary>
        public int FightStartTick => fightStartTick;

        public static FightClock Of(Map map) => map.GetComponent<FightClock>();

        /// <summary>
        /// The raid's colony centre, fixed at the fight's start; outside a fight, the centroid now.
        /// Invalid when the map's owner has no buildings on it: the fight is a skirmish.
        /// </summary>
        public IntVec3 ColonyCenter
        {
            get
            {
                Refresh();
                return InFight ? colonyCenter : OwnerCentroid();
            }
        }

        /// <summary>Ticks since the fight started, 0 outside a fight.</summary>
        public int ElapsedTicks
        {
            get
            {
                Refresh();
                return InFight ? Find.TickManager.TicksGame - fightStartTick : 0;
            }
        }

        public override void MapComponentTick()
        {
            Refresh();
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref fightStartTick, "fightStartTick", -1);
            Scribe_Values.Look(ref lastThreatTick, "lastThreatTick", -1);
            Scribe_Values.Look(ref colonyCenter, "colonyCenter", IntVec3.Invalid);
        }

        /// <summary>
        /// The raid's progress from its attacking lords' transitions out of their current toils, the
        /// most advanced lord's, each in [0, 1]: a Trigger_TicksPassed into a leaving toil gives its ticks
        /// passed, capped at <paramref name="capTicks"/> as the fight clock is, over its duration; a
        /// Trigger_FractionColonyDamageTaken the colony damage since it started over the damage it needs.
        /// Both 0 on a map that is no raid.
        /// </summary>
        public void RaidProgress(int capTicks, out float giveUp, out float colonyDamage)
        {
            int now = Find.TickManager.TicksGame;
            if (progressTick != now)
            {
                progressTick = now;
                ComputeRaidProgress(capTicks);
            }

            giveUp = giveUpProgress;
            colonyDamage = colonyDamageProgress;
        }

        private void Refresh()
        {
            int now = Find.TickManager.TicksGame;
            if (lastCheckTick >= 0 && now - lastCheckTick < CheckInterval)
            {
                return;
            }

            lastCheckTick = now;
            if (AnyThreat())
            {
                lastThreatTick = now;
                if (fightStartTick < 0)
                {
                    fightStartTick = now;
                    colonyCenter = OwnerCentroid();
                }
            }
            else if (fightStartTick >= 0 && now - lastThreatTick >= SmarterCombatAIMod.Settings.FightQuietTicks)
            {
                fightStartTick = -1;
                colonyCenter = IntVec3.Invalid;
            }
        }

        private bool AnyThreat()
        {
            factions.Clear();
            IReadOnlyList<Pawn> pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count; i++)
            {
                Faction faction = pawns[i].Faction;
                if (faction != null && Coverage.TrackedRace(pawns[i].def) && !pawns[i].Dead && !factions.Contains(faction))
                {
                    factions.Add(faction);
                }
            }

            for (int i = 0; i < factions.Count; i++)
            {
                if (GenHostility.AnyHostileActiveThreatTo(map, factions[i]))
                {
                    return true;
                }
            }

            return false;
        }

        // Spectator settlements remain technically player-owned so the game engine keeps their maps loaded.
        internal static Faction OwnerOf(Map map) => DemoMatch.Active?.OwnerOf(map) ?? map?.ParentFaction;

        private IntVec3 OwnerCentroid()
        {
            Faction owner = OwnerOf(map);
            if (owner == null)
            {
                return IntVec3.Invalid;
            }

            long sumX = 0;
            long sumZ = 0;
            int count = 0;
            List<Thing> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial);
            for (int i = 0; i < buildings.Count; i++)
            {
                Thing building = buildings[i];
                if (building.Faction == owner && building.Spawned)
                {
                    sumX += building.Position.x;
                    sumZ += building.Position.z;
                    count++;
                }
            }

            if (count == 0)
            {
                if (!owner.IsPlayer || !map.IsPlayerHome)
                {
                    return IntVec3.Invalid;
                }

                IReadOnlyList<Pawn> pawns = map.mapPawns.AllPawnsSpawned;
                for (int pass = 0; pass < 2 && count == 0; pass++)
                {
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        Pawn p = pawns[i];
                        if (p.Dead || p.Faction != owner)
                        {
                            continue;
                        }

                        if (pass == 0 && (p.Downed || !p.RaceProps.Humanlike))
                        {
                            continue;
                        }

                        sumX += p.Position.x;
                        sumZ += p.Position.z;
                        count++;
                    }
                }

                if (count == 0)
                {
                    return IntVec3.Invalid;
                }
            }

            return new IntVec3(Mathf.RoundToInt((float)sumX / count), 0, Mathf.RoundToInt((float)sumZ / count));
        }

        private void ComputeRaidProgress(int capTicks)
        {
            giveUpProgress = 0f;
            colonyDamageProgress = 0f;
            Faction owner = OwnerOf(map);
            if (owner == null || !ColonyCenter.IsValid)
            {
                return;
            }

            float giveUp = 0f;
            float damage = 0f;
            List<Lord> lords = map.lordManager.lords;
            for (int l = 0; l < lords.Count; l++)
            {
                Lord lord = lords[l];
                LordToil current = lord.CurLordToil;
                if (lord.faction == null || current == null || !lord.faction.HostileTo(owner))
                {
                    continue;
                }

                List<Transition> transitions = lord.Graph.transitions;
                for (int t = 0; t < transitions.Count; t++)
                {
                    Transition transition = transitions[t];
                    if (!transition.sources.Contains(current))
                    {
                        continue;
                    }

                    for (int g = 0; g < transition.triggers.Count; g++)
                    {
                        Trigger trigger = transition.triggers[g];
                        if (trigger is Trigger_TicksPassed ticks && LeavingToil(transition.target) && trigger.data is TriggerData_TicksPassed passed)
                        {
                            int duration = TicksDuration(ticks);
                            if (duration > 0)
                            {
                                giveUp = Mathf.Max(giveUp, (float)Mathf.Min(passed.ticksPassed, capTicks) / duration);
                            }
                        }
                        else if (trigger is Trigger_FractionColonyDamageTaken colony && trigger.data is TriggerData_FractionColonyDamageTaken started)
                        {
                            float needed = Mathf.Max(lord.initialColonyHealthTotal * DamageFraction(colony), MinDamage(colony));
                            if (needed > 0f)
                            {
                                damage = Mathf.Max(damage, (map.damageWatcher.DamageTakenEver - started.startColonyDamage) / needed);
                            }
                        }
                    }
                }
            }

            giveUpProgress = Mathf.Clamp01(giveUp);
            colonyDamageProgress = Mathf.Clamp01(damage);
        }

        // rwsim env leaving_toil: the toils a give-up timer leads to.
        private static bool LeavingToil(LordToil toil)
        {
            string name = toil?.GetType().Name;
            return name == "LordToil_ExitMap" || name == "LordToil_ExitMapFighting" || name == "LordToil_PanicFlee";
        }
    }
}
