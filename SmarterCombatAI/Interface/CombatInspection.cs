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
                Tier = TierLabel(pawn);
                if (side.HasValue)
                    Tier = (side == DemoSide.Attackers ? "SCAAttackerTier" : "SCADefenderTier").Translate(Tier);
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
                ReadForecast(null, "SCANoPredictor".Translate());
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
                ForecastStatus = "SCANoPredictor".Translate();
                return;
            }

            float probability = predictor.Estimate(frame.Buffers.Features, frame.Buffers.TokenMask);
            if (!float.IsFinite(probability))
            {
                ForecastStatus = "SCAForecastUnavailable".Translate();
                return;
            }

            float left = TacticalSummary.LeftChance(probability, side);
            float right = side == DemoSide.Defenders ? probability : 1f - probability;
            WinChance = left;
            string team = side.HasValue ? "SCAAttackers".Translate() : pawn.Faction?.Name ?? "SCAOurSide".Translate();
            string opponent = side.HasValue ? "SCADefenders".Translate() : "SCAOpposition".Translate();
            LeftLabel = $"{team}   {TacticalSummary.Percent(left)}";
            RightLabel = $"{TacticalSummary.Percent(right)}   {opponent}";
            ForecastSummary = "SCAPawnEstimate".Translate(LeftLabel, RightLabel);
            int percent = Mathf.RoundToInt(left * 100f);
            if (previous.HasValue)
            {
                int shift = percent - Mathf.RoundToInt(previous.Value * 100f);
                if (Math.Abs(shift) >= 3)
                    Delta = (shift > 0 ? "SCAEstimateGain" : "SCAEstimateLoss").Translate(Math.Abs(shift));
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
                return "SCAMachineTier".Translate();

            TierPreset preset = (BrainControl.IsControlled(selected) ? BrainControl.StateOf(selected).Tier
                : BrainControl.Tier(selected)).Preset;
            if (preset == TierPreset.Unshackled || !BrainControl.Settings.ScaleHumanSkillWithStats)
                return TacticalLabels.TierName(preset);

            float skill = BrainControl.CombatProficiency(selected);
            string proficiencyKey = skill < 0.25f ? "SCARookie" : skill > 0.55f ? "SCAVeteran" : "SCAStandard";
            return "SCASkillTier".Translate(proficiencyKey.Translate(), TacticalLabels.TierName(preset));
        }

        private string ObservationUnavailable(Pawn selected, int now)
        {
            if (!selected.Spawned || selected.Dead || selected.Downed)
                return "SCACannotFight".Translate();
            if (DemoMatch.Active?.Finished == true)
                return "SCADemoEnded".Translate();
            if (model == null)
                return ModelHost.Status;
            if (!HasThreat(selected, now))
                return "SCANoThreats".Translate();

            string gap = Coverage.CachedGapOf(selected, now, BrainDirector.CoverageRecheckTicks);
            if (gap.Length > 0)
                return "SCAOutsideCoverage".Translate(gap);

            return FightGap(selected, now);
        }

        private static string FightGap(Pawn selected, int now)
        {
            Pawn uncovered = selected.Map?.GetComponent<CombatMap>()?.FindFightGap(selected, now, BrainControl.Settings);
            if (uncovered == null)
                return null;

            string reason = Coverage.CachedGapOf(uncovered, now, BrainDirector.CoverageRecheckTicks);
            return "SCAFightGap".Translate(reason);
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
                    Standing = "SCAUndraft".Translate();
                    Tone = StandingTone.Warning;
                    return;
                case TacticalControl.Downed:
                    Standing = pawn.Dead ? "SCADead".Translate().ToString() : null;
                    return;
            }

            string blocker = SetupBlocker(pawn, now);
            if (blocker != null)
            {
                Standing = blocker;
                Tone = StandingTone.Warning;
                return;
            }
            if (Control == TacticalControl.PlayerOrder)
            {
                Standing = "SCAResumeAfterOrder".Translate();
                Tone = StandingTone.Warning;
                return;
            }
            if (pawn.TryGetComp<CompCanBeDormant>()?.Awake == false)
            {
                Standing = "SCADormant".Translate();
                return;
            }

            MechWorkModeDef mode = ControlTable.BlockingMechMode(pawn);
            if (mode != null)
            {
                Standing = "SCAMechWorkMode".Translate(mode.LabelCap, MechWorkModeDefOf.Work.LabelCap);
                return;
            }

            DutyControl duty = ControlTable.ForPawn(pawn);
            bool local = duty.EngagementMode != LocalEngagementMode.None;
            if (Control == TacticalControl.Idle)
            {
                Tone = StandingTone.Good;
                if (local)
                    Standing = "SCAWaitingLocal".Translate();
                else
                    Standing = pawn.Faction?.IsPlayer == true ? "SCAWaitingHostiles".Translate() : "SCAWaitingDuty".Translate();
                return;
            }

            if (!duty.Controlled)
            {
                Standing = "SCADutyVanilla".Translate();
                return;
            }
            Standing = FightGap(pawn, now) ?? (local ? "SCAWaitingLocal" : "SCAWaitingControl").Translate();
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
            if (BrainControl.StateOf(selected)?.RetryDecisionAt > now)
                return "SCADecisionRetry".Translate();

            Seat seat = ControlTable.SeatOf(selected);
            if (seat == Seat.None)
                return "SCANoFaction".Translate();

            BrainSettings settings = BrainControl.Settings;
            DemoMatch demo = DemoMatch.Active;
            if (demo != null && !demo.Controls(selected))
                return "SCADemoVanilla".Translate();
            if (demo == null && !ControlTable.SeatEnabled(seat, settings))
            {
                switch (seat)
                {
                    case Seat.Mechanoid: return "SCAMechsOff".Translate();
                    case Seat.Raider: return "SCARaidersOff".Translate();
                    case Seat.Ally: return "SCAAlliesOff".Translate();
                    case Seat.Colonist: return "SCAColonistsOff".Translate();
                }
            }

            if (!ThinkNode_ConditionalBrainControlled.Supports(selected.thinker?.MainThinkTree))
                return "SCAUnsupportedTree".Translate();

            if (seat == Seat.Colonist)
            {
                if (selected.WorkTagIsDisabled(WorkTags.Violent))
                    return "SCAIncapable".Translate();
                if (selected.GetComp<CompBrainPawn>()?.OptIn != true)
                    return "SCAPawnOff".Translate();
            }

            if (!selected.Spawned)
                return null;
            string gap = Coverage.CachedGapOf(selected, now, BrainDirector.CoverageRecheckTicks);
            return gap.Length > 0 ? "SCAOutsideCoverage".Translate(gap).ToString() : null;
        }
    }
}
