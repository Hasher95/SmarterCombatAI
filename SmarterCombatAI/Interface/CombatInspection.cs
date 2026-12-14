using System;
using RimWorld;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Control;
using SmarterCombatAI.Demos;
using SmarterCombatAI.Observation;
using SmarterCombatAI.Settings;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Interface
{
    internal enum TacticalControl { Idle, Active, PausedDrafted, PlayerOrder, Vanilla, Downed }

    /// <summary>How the line under a pawn's status reads: the brain has it or will, something stops the brain, or neither.</summary>
    internal enum StandingTone { Neutral, Good, Warning }

    /// <summary>Player-readable intent, model choices and forecast for the pawn whose Tactical Mind tab is open.</summary>
    internal sealed class CombatInspection
    {
        private const int ForecastInterval = 45;
        private const int IntentInterval = 10;
        private static CombatInspection open;

        private ModelFolder model;
        private ObservationBuilder observations;
        private WinPredictor predictor;
        private bool triedPredictor;
        private Pawn pawn;
        private int intentTick = -1;
        private int forecastTick = -1;
        private bool showDebug;
        private bool demoEnded;
        private DemoSide? side;
        private bool drafted;
        private bool optedIn;

        public float? WinChance { get; private set; }
        public string LeftLabel { get; private set; }
        public string RightLabel { get; private set; }
        public string ForecastSummary { get; private set; }
        public string Delta { get; private set; }
        public string ForecastStatus { get; private set; }
        public string Intent { get; private set; }
        public string IntentTip { get; private set; }
        public TacticalControl Control { get; private set; }

        /// <summary>One line on why the brain drives the pawn or does not.</summary>
        public string Standing { get; private set; }
        public StandingTone Tone { get; private set; }
        public string Tier { get; private set; }
        public InspectionActions Actions { get; } = new InspectionActions();
        internal TacticalSummary Choices { get; } = new();

        /// <summary>The inspection on screen for this pawn, on its Tactics tab or in the pinned window; otherwise null.</summary>
        internal static CombatInspection Watching(Pawn candidate)
        {
            if (open?.pawn != candidate)
                return null;
            if (TacticsPinWindow.Pinned)
                return open;
            if (Find.MainTabsRoot?.OpenTab != MainButtonDefOf.Inspect)
                return null;

            var inspect = (MainTabWindow_Inspect)MainButtonDefOf.Inspect.TabWindow;
            return inspect.OpenTabType == typeof(ITab_Pawn_SCA) && Find.Selector.SingleSelectedThing == candidate ? open : null;
        }

        internal void ReadChoices(ObservationFrame frame, ScoredAction[] scored, int count, int now)
        {
            Choices.Clear();
            for (int i = 0; i < count; i++)
            {
                if (!ActionResolver.TryResolve(scored[i].Action, frame, out BrainDecision decision, out _))
                    continue;

                Choices.Add(TacticalLabels.Option(decision, frame.Pawn), scored[i].Probability, decision.Kind == ActionKind.Move);
            }

            if (ForecastDue(now))
            {
                forecastTick = now;
                ReadForecast(frame);
            }
        }

        public void Refresh(Pawn selected, int now, bool force, bool debug)
        {
            open = this;
            ModelFolder active = ModelHost.Model;
            if (active != model)
            {
                Clear();
                open = this;
                model = active;
            }

            if (selected != pawn || force)
            {
                pawn = selected;
                side = selected == null ? null : DemoMatch.Active?.SideOf(selected);
                intentTick = -1;
                forecastTick = -1;
                WinChance = null;
                Choices.Clear();
                Delta = null;
            }

            bool debugChanged = debug != showDebug;
            showDebug = debug;
            if (selected == null)
                return;

            bool ended = DemoMatch.Active?.Finished == true;
            bool outcomeChanged = demoEnded != ended;
            demoEnded = ended;
            bool optIn = selected.GetComp<CompBrainPawn>()?.OptIn == true;
            // The player can draft or change opt-in while the tick clock is paused.
            if (selected.Drafted != drafted || optIn != optedIn || outcomeChanged || intentTick < 0 || now < intentTick || now - intentTick >= IntentInterval)
            {
                drafted = selected.Drafted;
                optedIn = optIn;
                intentTick = now;
                BrainPawnState state = BrainControl.StateOf(pawn);
                Control = ControlOf(pawn, now);
                ReadStanding(now);
                if (Control != TacticalControl.Active)
                    Choices.Clear();
                Intent = TacticalLabels.Intent(pawn, state, Control, now, out string equipment);
                IntentTip = equipment == null ? Intent : Intent + "\n" + equipment;
                string role = side == DemoSide.Attackers ? "Attacker   /   " : side == DemoSide.Defenders ? "Defender   /   " : "";
                Tier = role + TierLabel(pawn);
            }

            bool liveDecisionFrame = Control == TacticalControl.Active && BrainDirector.Instance?.Source is ModelDecisionSource;
            if (!force && !debugChanged && !outcomeChanged && (liveDecisionFrame || !ForecastDue(now)))
                return;

            forecastTick = now;
            string unavailable = ObservationUnavailable(pawn, now);
            if (unavailable != null)
            {
                ReadForecast(null, unavailable);
                return;
            }

            EnsurePredictor();
            if (predictor == null && !showDebug)
            {
                ReadForecast(null, "No win predictor available for this model.");
                return;
            }

            observations ??= new ObservationBuilder(model.Schema);
            ReadForecast(observations.Build(pawn));
        }

        private bool ForecastDue(int now) => forecastTick < 0 || now < forecastTick || now - forecastTick >= ForecastInterval;

        private void EnsurePredictor()
        {
            if (!triedPredictor)
            {
                triedPredictor = true;
                try
                {
                    predictor = model.LoadWinPredictor();
                }
                catch (ModelFormatException e)
                {
                    Log.Warning("[SmarterCombatAI] Win estimate unavailable: " + e.Message);
                }
            }

        }

        private void ReadForecast(ObservationFrame frame, string unavailable = null)
        {
            float? previous = WinChance;
            WinChance = null;
            LeftLabel = RightLabel = ForecastSummary = null;
            Delta = null;
            Actions.Clear();
            ForecastStatus = unavailable;
            if (frame == null)
                return;

            if (showDebug)
                Actions.Read(frame);
            EnsurePredictor();
            if (predictor == null)
            {
                ForecastStatus = "No win predictor available for this model.";
                return;
            }

            float probability = predictor.Estimate(frame.Buffers.Features, frame.Buffers.TokenMask);
            if (!float.IsFinite(probability))
            {
                ForecastStatus = "Win estimate unavailable.";
                return;
            }

            float left = TacticalSummary.LeftChance(probability, side);
            float right = side == DemoSide.Defenders ? probability : 1f - probability;
            WinChance = left;
            string team = side.HasValue ? "Attackers" : pawn.Faction?.Name ?? "This side";
            string opponent = side.HasValue ? "Defenders" : "Opposition";
            LeftLabel = team + "   " + TacticalSummary.Percent(left);
            RightLabel = TacticalSummary.Percent(right) + "   " + opponent;
            ForecastSummary = "Pawn estimate    " + LeftLabel + "    /    " + RightLabel;
            int percent = Mathf.RoundToInt(left * 100f);
            if (previous.HasValue)
            {
                int shift = percent - Mathf.RoundToInt(previous.Value * 100f);
                if (Math.Abs(shift) >= 3)
                    Delta = shift > 0 ? "▲ +" + shift + " pp" : "▼ −" + -shift + " pp";
            }
        }

        public void Clear()
        {
            if (open == this)
                open = null;
            observations?.Dispose();
            observations = null;
            predictor = null;
            triedPredictor = false;
            pawn = null;
            model = null;
            intentTick = -1;
            forecastTick = -1;
            demoEnded = false;
            Choices.Clear();
            Actions.Clear();
            WinChance = null;
            LeftLabel = RightLabel = ForecastSummary = null;
            Delta = null;
            ForecastStatus = null;
            Intent = IntentTip = null;
            Standing = null;
            Tier = null;
        }

        private static TacticalControl ControlOf(Pawn selected, int now)
        {
            if (selected.Dead || selected.Downed)
                return TacticalControl.Downed;
            if (Actuator.PlayerOrderActive(selected))
                return TacticalControl.PlayerOrder;
            if (selected.Drafted && selected.Faction?.IsPlayer == true && SetupBlocker(selected, now) == null)
                return TacticalControl.PausedDrafted;
            if (BrainDirector.DrivesNow(selected))
                return TacticalControl.Active;
            return HasThreat(selected, now) ? TacticalControl.Vanilla : TacticalControl.Idle;
        }

        private static bool HasThreat(Pawn selected, int now) => selected.Spawned && selected.Faction != null
            && CombatSense.HasActiveThreat(selected.Map, selected.Faction, now);

        private static string TierLabel(Pawn selected)
        {
            if (selected.RaceProps.IsMechanoid)
                return "Machine (Unshackled)";

            TierPreset preset = (BrainControl.IsControlled(selected) ? BrainControl.StateOf(selected).Tier
                : BrainControl.Tier(selected)).Preset;
            if (preset == TierPreset.Unshackled || !BrainControl.Settings.ScaleHumanSkillWithStats)
                return preset.ToString();

            float skill = BrainControl.CombatProficiency(selected);
            string proficiency = skill < 0.25f ? "Rookie" : skill > 0.55f ? "Veteran" : "Standard";
            return proficiency + " (" + preset + ")";
        }

        private string ObservationUnavailable(Pawn selected, int now)
        {
            if (!selected.Spawned || selected.Dead || selected.Downed)
                return "This pawn is unable to fight.";
            if (DemoMatch.Active?.Finished == true)
                return "Demo ended.";
            if (model == null)
                return ModelHost.Status;
            if (!HasThreat(selected, now))
                return "No active threats.";

            string gap = Coverage.CachedGapOf(selected, now, BrainDirector.CoverageRecheckTicks);
            if (gap.Length > 0)
                return "Outside model coverage: " + gap + ".";

            return FightGap(selected, now);
        }

        private static string FightGap(Pawn selected, int now)
        {
            Pawn uncovered = BrainDirector.Instance?.FindFightGap(selected, now, BrainControl.Settings);
            return uncovered == null ? null : "This fight includes a combatant outside model coverage ("
                + Coverage.CachedGapOf(uncovered, now, BrainDirector.CoverageRecheckTicks) + ").";
        }

        private void ReadStanding(int now)
        {
            Tone = StandingTone.Neutral;
            switch (Control)
            {
                case TacticalControl.Active:
                    Standing = null;
                    Tone = StandingTone.Good;
                    return;
                case TacticalControl.PausedDrafted:
                    Standing = "Undraft to resume the combat brain.";
                    Tone = StandingTone.Warning;
                    return;
                case TacticalControl.Downed:
                    Standing = pawn.Dead ? "Dead" : null;
                    return;
            }

            string blocker = SetupBlocker(pawn, now);
            if (blocker != null)
            {
                Standing = blocker;
                Tone = StandingTone.Warning;
            }
            else if (Control == TacticalControl.PlayerOrder)
            {
                Standing = "Resumes after the current order.";
                Tone = StandingTone.Warning;
            }
            else if (Control == TacticalControl.Idle)
            {
                if (pawn.TryGetComp<CompCanBeDormant>()?.Awake == false)
                {
                    Standing = "Dormant. Stays with RimWorld's AI until awakened.";
                }
                else if (ControlTable.ForPawn(pawn).EngagementMode != LocalEngagementMode.None)
                {
                    Standing = "Waiting with RimWorld's AI until enemies engage its camp or squad.";
                    Tone = StandingTone.Good;
                }
                else
                {
                    Standing = pawn.Faction?.IsPlayer == true ? "Waiting for hostiles."
                        : "Ready. The brain takes over when this pawn fights under a combat duty.";
                    Tone = StandingTone.Good;
                }
            }
            else
            {
                DutyControl dutyControl = ControlTable.ForPawn(pawn);
                Standing = pawn.TryGetComp<CompCanBeDormant>()?.Awake == false ? "Dormant. Stays with RimWorld's AI until awakened."
                    : !dutyControl.Controlled ? "Its current duty stays with RimWorld's AI."
                    : FightGap(pawn, now)
                      ?? (dutyControl.EngagementMode != LocalEngagementMode.None
                          ? "Waiting with RimWorld's AI until enemies engage its camp or squad."
                          : "Waiting for the brain to take this pawn.");
            }
        }

        /// <summary>
        /// What in the settings, the model or the pawn itself keeps the brain from driving the pawn in any fight; null
        /// when nothing does. The same conditions, in the same order, as the director's own check before the fight.
        /// </summary>
        private static string SetupBlocker(Pawn selected, int now)
        {
            BrainDirector director = BrainDirector.Instance;
            if (director != null && director.Source == null && director.SourceStatus.Length > 0)
                return director.SourceStatus;

            Seat seat = ControlTable.SeatOf(selected);
            if (seat == Seat.None)
                return "Prisoners and pawns without a faction stay with RimWorld's AI.";

            BrainSettings settings = BrainControl.Settings;
            DemoMatch demo = DemoMatch.Active;
            if (demo != null && !demo.Controls(selected))
                return "This demo leaves this side to RimWorld's AI.";
            if (demo == null && !ControlTable.SeatEnabled(seat, settings))
            {
                switch (seat)
                {
                    case Seat.Mechanoid: return "Turn on Mechs in the mod settings.";
                    case Seat.Raider: return "Turn on Raiders in the mod settings.";
                    case Seat.Ally: return "Turn on Allies in the mod settings.";
                    case Seat.Colonist: return "Turn on Colonists in the mod settings.";
                }
            }

            if (seat == Seat.Colonist)
            {
                if (selected.WorkTagIsDisabled(WorkTags.Violent))
                    return "This pawn is incapable of violence.";
                if (selected.GetComp<CompBrainPawn>()?.OptIn != true)
                    return "This pawn's Combat brain toggle is off.";
            }

            if (!selected.Spawned)
                return null;
            string gap = Coverage.CachedGapOf(selected, now, BrainDirector.CoverageRecheckTicks);
            return gap.Length > 0 ? "Outside model coverage: " + gap + "." : null;
        }
    }
}
