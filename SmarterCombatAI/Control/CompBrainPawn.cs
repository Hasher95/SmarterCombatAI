using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Settings;
using Verse;

namespace SmarterCombatAI.Control
{
    /// <summary>The control layer's record of one combat pawn while the game runs (never saved).</summary>
    public sealed class BrainPawnState
    {
        internal BrainPawnState(Pawn pawn)
        {
            Pawn = pawn;
        }

        public Pawn Pawn { get; }

        /// <summary>The brain drives the pawn: it holds the in-combat rule, its seat, coverage and the control table.</summary>
        public bool Controlled { get; internal set; }

        public BrainIntent Intent = BrainIntent.None;

        /// <summary>
        /// The intent failed (its target went down or away, its verb became unavailable, its path
        /// failed, or the game's order would refuse it): the pawn holds as a wait until it next
        /// decides, never retrying by itself (the simulator's ControlEntry.intent_failed).
        /// </summary>
        public bool IntentFailed { get; internal set; }

        /// <summary>The director has turned the failure into a decision event.</summary>
        internal bool FailureNoticed;

        /// <summary>The load id of the intent job current at the last refresh; -1 when another node's job runs.</summary>
        internal int IntentJobId = -1;

        /// <summary>When the pawn decides next.</summary>
        public readonly DecisionClock Clock = new DecisionClock();

        /// <summary>Why the in-combat rule held at the last check.</summary>
        public CombatReason CombatReason { get; internal set; }

        /// <summary>The pawn's tier at the last check.</summary>
        public TierSettings Tier { get; internal set; } = TierSettings.High;

        /// <summary>The pawns of one team decide in turns (its faction's load id).</summary>
        internal int TeamKey;

        // What the director last saw of the pawn, to turn changes into decision events.
        internal int EffectSignature;
        internal int LastMeleeThreatId = -1;
        internal int CoolingMask;
        internal int AbilityCount = -1;
        internal bool AbilityCooldownDirty = true;
        internal int TierTick = -1;
        internal int TierVersion = -1;
        internal int MountId = -1;
        internal int MountHp;
        internal bool MountReloading;
        internal bool MountThreatened;

        /// <summary>The tick the director last saw the pawn on a map.</summary>
        internal int SeenTick = -1;

        /// <summary>True while an async background forward pass is running for this pawn.</summary>
        internal bool InFlight;

        /// <summary>True while this undrafted colonist is emergently yielding to sheltered peacetime work.</summary>
        internal bool ShelteredWorkActive;

        // Coverage: the tick of the last check (-1 before the first) and what it found outside it ("" when covered).
        internal int CoverageTick = -1;
        internal string CoverageGap = "";
        internal string LoggedGap;

        /// <summary>The last decision applied, for the debug overlay and the trace.</summary>
        public BrainDecision LastDecision { get; internal set; }

        public int LastDecisionTick { get; internal set; } = -1;

        internal BrainDecision RecentUse;
        internal int RecentUseTick = -1;

        // A carry order's pending drop (the simulator's AiState carry_order): the downed teammate
        // and the cell to drop it on once the queued move ends there.
        internal Pawn CarryTakee;
        internal IntVec3 CarryDestination = IntVec3.Invalid;
        internal int CarryMoveJobId = -1;

        // The load id of the Wear or UseOutfitStand job the brain ordered, current or queued, until the
        // director sees it end (rwsim Env member.gear); -1 otherwise.
        internal int GearJobId = -1;

        /// <summary>Forgets the intent and its bookkeeping, as for a pawn handed back to the vanilla AI.</summary>
        internal void ClearIntent()
        {
            Intent = BrainIntent.None;
            IntentFailed = false;
            FailureNoticed = false;
            IntentJobId = -1;
            CarryTakee = null;
            CarryDestination = IntVec3.Invalid;
            CarryMoveJobId = -1;
            GearJobId = -1;
            MountId = -1;
            MountHp = 0;
            MountReloading = false;
            MountThreatened = false;
            ShelteredWorkActive = false;
        }
    }

    public sealed class CompProperties_BrainPawn : CompProperties
    {
        public CompProperties_BrainPawn()
        {
            compClass = typeof(CompBrainPawn);
        }
    }

    /// <summary>
    /// Every tracked combat pawn's brain comp: the colonist's per-pawn opt-in (saved with the pawn,
    /// off by default) and its gizmo, and the pawn's control state.
    /// </summary>
    public sealed class CompBrainPawn : ThingComp
    {
        private static readonly Dictionary<int, CompBrainPawn> Registry = new Dictionary<int, CompBrainPawn>(256);

        /// <summary>A player colonist's opt-in toggle: the brain may drive it only when this and the colonist seat are on.</summary>
        public bool OptIn;

        private BrainPawnState state;

        /// <summary>The pawn's control state, made on first use.</summary>
        public BrainPawnState State => state ?? (state = new BrainPawnState((Pawn)parent));

        /// <summary>The control state if it was ever made, else null.</summary>
        public BrainPawnState StateIfAny => state;

        internal static void ResetRegistry() => Registry.Clear();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static CompBrainPawn FastGet(Pawn pawn)
        {
            if (pawn == null)
            {
                return null;
            }

            if (Registry.TryGetValue(pawn.thingIDNumber, out CompBrainPawn comp) && ReferenceEquals(comp.parent, pawn))
            {
                return comp;
            }

            comp = pawn.GetComp<CompBrainPawn>();
            if (comp != null && pawn.Spawned)
            {
                Registry[pawn.thingIDNumber] = comp;
            }

            return comp;
        }

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            if (parent is Pawn pawn)
            {
                Registry[pawn.thingIDNumber] = this;
            }
        }

        public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish)
        {
            base.PostDeSpawn(map, mode);
            Unregister();
        }

        public override void PostDestroy(DestroyMode mode, Map previousMap)
        {
            base.PostDestroy(mode, previousMap);
            Unregister();
        }

        private void Unregister()
        {
            if (parent is Pawn pawn
                && Registry.TryGetValue(pawn.thingIDNumber, out CompBrainPawn existing)
                && ReferenceEquals(existing, this))
            {
                Registry.Remove(pawn.thingIDNumber);
            }
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref OptIn, "scaBrainOptIn", false);
        }

        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            if (!(parent is Pawn pawn) || ControlTable.SeatOf(pawn) != Seat.Colonist)
            {
                yield break;
            }

            var toggle = new Command_Toggle
            {
                defaultLabel = "Combat brain",
                defaultDesc = OptInDescription,
                icon = TexCommand.SquadAttack,
                isActive = () => OptIn,
                toggleAction = ToggleOptIn,
            };
            string blocker = OptInBlocker(pawn, SmarterCombatAIMod.Settings);
            if (blocker != null)
            {
                toggle.Disable(blocker);
            }

            yield return toggle;
        }

        internal void ToggleOptIn()
        {
            OptIn = !OptIn;
            if (!OptIn)
            {
                BrainDirector.Instance?.ReleaseColonist((Pawn)parent, "colonist opted out");
            }
        }

        /// <summary>What the opt-in does, as its gizmo and the Tactics tab's checkbox tell it.</summary>
        internal const string OptInDescription =
            "Engage automatically when hostiles are on the map. Drafting restores manual control.";

        /// <summary>Why a colonist's opt-in cannot be changed now; null when it can.</summary>
        internal static string OptInBlocker(Pawn pawn, BrainSettings settings)
        {
            if (!settings.Enabled)
            {
                return "The combat brain is off in the mod settings.";
            }

            if (pawn.WorkTagIsDisabled(WorkTags.Violent))
            {
                return "This pawn is incapable of violence.";
            }

            return settings.SeatColonists ? null : "Turn on Colonists in the mod settings.";
        }
    }

    /// <summary>Gives every tracked combat race the brain comp once the defs have loaded.</summary>
    [StaticConstructorOnStartup]
    internal static class BrainCompInjector
    {
        static BrainCompInjector()
        {
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (Coverage.TrackedRace(def) && !def.HasComp(typeof(CompBrainPawn)))
                {
                    def.comps.Add(new CompProperties_BrainPawn());
                }
            }
        }
    }
}
