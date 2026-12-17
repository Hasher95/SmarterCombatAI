using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Control;
using SmarterCombatAI.Settings;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Interface
{
    /// <summary>
    /// What the Tactics tab shows for a combat pawn, top to bottom: who has the pawn and why, what it is doing, how
    /// the fight is going, what the model weighed, and for a colonist its opt-in. Debug details open under that.
    /// The tab draws it, and so does the pinned window; there is one, so both read the same inspection.
    /// </summary>
    internal sealed class TacticsPanel
    {
        internal const float Width = 495f;
        private const float Padding = 14f;
        private const float RowHeight = 27f;
        private const float ChoiceHeight = 24f;
        private const float ChoicesTop = 173f;
        private const float FooterTop = 284f;
        private const float CompactFooter = 144f;
        private const float DebugTop = 326f;
        private const float DebugRowsTop = 388f;
        private const float DebugHeight = 580f;
        private bool Compact => !debug && (TacticsPinWindow.Pinned || inspection.Control == TacticalControl.PausedDrafted);

        private static float SummaryHeight(bool compact) => compact ? CompactFooter + 42f : FooterTop + 30f;
        private static readonly string[] ActionGroups =
            { "SCAAttacks".Translate(), "SCAMoves".Translate(), "SCAAbilities".Translate() };
        private readonly CombatInspection inspection = new CombatInspection();
        private readonly Dictionary<string, string> intentLabels = new Dictionary<string, string>();
        private readonly Dictionary<string, string> choiceLabels = new Dictionary<string, string>();
        private readonly Dictionary<string, string> noteLabels = new Dictionary<string, string>();
        private readonly Dictionary<string, string> debugLabels = new Dictionary<string, string>();
        private float labelWidth;
        private Vector2 scroll;
        private bool debug;
        private int actionGroup;
        private Pawn displayed;

        internal static TacticsPanel Shared { get; } = new TacticsPanel();

        internal Pawn Pawn => displayed;

        /// <summary>Points the panel at a pawn and brings its reading up to date; call it once a frame while shown.</summary>
        internal void Show(Pawn selected, bool reset)
        {
            bool changed = reset || selected != displayed;
            displayed = selected;
            if (changed)
            {
                debug = false;
                scroll = Vector2.zero;
                actionGroup = 0;
            }
            inspection.Refresh(displayed, Find.TickManager.TicksGame, changed, debug);
        }

        internal void Clear()
        {
            inspection.Clear();
            displayed = null;
        }

        /// <summary>The height the panel wants, within what the screen leaves it.</summary>
        internal float Height(float available, bool pinned = false)
        {
            float content = SummaryHeight(pinned || inspection.Control == TacticalControl.PausedDrafted);
            return Mathf.Max(70f, Mathf.Min(debug ? DebugHeight : content + Padding * 2f, available));
        }

        internal void Draw(Rect rect)
        {
            if (displayed == null)
                return;

            Rect viewport = rect.ContractedBy(Padding);
            int debugCount = debug ? DebugRows.Count : 0;
            float content = debug ? DebugRowsTop + Mathf.Max(1, debugCount) * RowHeight : SummaryHeight(Compact);
            float width = viewport.width - (content > viewport.height ? 16f : 0f);
            if (width != labelWidth || intentLabels.Count > 32 || choiceLabels.Count > 128 || noteLabels.Count > 64 || debugLabels.Count > 256)
            {
                labelWidth = width;
                intentLabels.Clear();
                choiceLabels.Clear();
                noteLabels.Clear();
                debugLabels.Clear();
            }
            Widgets.BeginScrollView(viewport, ref scroll, new Rect(0f, 0f, width, content));
            using (new TextBlock(GameFont.Small))
            {
                DrawStatus(width);
                DrawIntent(width);
                DrawOdds(width);
                if (!Compact)
                    DrawChoices(width);
                DrawFooter(width);
                if (debug)
                    DrawDebug(width, viewport.height);
            }
            Widgets.EndScrollView();
        }

        private void DrawStatus(float width)
        {
            string label;
            Color color;
            switch (inspection.Control)
            {
                case TacticalControl.Active: label = "SCAActive".Translate(); color = Skin.Teal; break;
                case TacticalControl.PausedDrafted: label = "SCADrafted".Translate(); color = Skin.Amber; break;
                case TacticalControl.PlayerOrder: label = "SCAPlayerOrder".Translate(); color = Skin.Amber; break;
                case TacticalControl.Vanilla: label = "SCAVanillaAI".Translate(); color = Skin.Soft; break;
                case TacticalControl.Downed: label = "SCADowned".Translate(); color = Skin.Soft; break;
                default: label = "SCAOutOfCombat".Translate(); color = Skin.Soft; break;
            }
            using (new TextBlock(TextAnchor.MiddleLeft, color))
                Widgets.Label(new Rect(0f, 0f, 110f, 28f), label);
            float toggleX = width - (TacticsPinWindow.Pinned ? 66f : 90f);
            var tier = new Rect(112f, 0f, toggleX - 120f, 28f);
            using (new TextBlock(null, TextAnchor.MiddleLeft, false, Skin.Soft))
                Widgets.Label(tier, inspection.Tier.Truncate(tier.width, noteLabels));
            TooltipHandler.TipRegion(tier, inspection.Tier);
            TacticsPinWindow.DrawToggle(new Rect(toggleX, 0f, 66f, 28f));
        }

        private void DrawIntent(float width)
        {
            string standing = inspection.Standing;
            bool active = inspection.Control == TacticalControl.Active;
            var card = new Rect(0f, 36f, width, 48f);
            Skin.StripedCard(card, active ? Skin.Teal : Skin.Track);
            var label = new Rect(14f, card.y, width - 24f, standing == null ? card.height : 25f);
            using (new TextBlock(standing == null ? GameFont.Medium : GameFont.Small, TextAnchor.MiddleLeft, false))
                Widgets.Label(label, inspection.Intent.Truncate(label.width, intentLabels));
            TooltipHandler.TipRegion(label, inspection.IntentTip);
            if (standing == null)
                return;

            Color tone = inspection.Tone == StandingTone.Good ? Skin.Teal : inspection.Tone == StandingTone.Warning ? Skin.Amber : Skin.Soft;
            var line = new Rect(label.x, label.yMax, label.width, 22f);
            using (new TextBlock(GameFont.Small, TextAnchor.MiddleLeft, false, tone))
                Widgets.Label(line, standing.Truncate(line.width, noteLabels));
            TooltipHandler.TipRegion(line, standing);
        }

        private void DrawOdds(float width)
        {
            float divider = Compact ? 132f : 165f;
            Widgets.DrawBoxSolid(new Rect(0f, divider, width, 1f), Skin.Track);
            if (Compact || !inspection.WinChance.HasValue)
            {
                string text = inspection.ForecastSummary ?? inspection.ForecastStatus ?? "SCANoForecast".Translate();
                var line = new Rect(0f, 91f, width, divider - 94f);
                using (new TextBlock(GameFont.Small, TextAnchor.MiddleLeft, !Compact, Skin.Soft))
                    Widgets.Label(line, Compact ? text.Truncate(width, noteLabels) : text);
                TooltipHandler.TipRegion(line, text);
                return;
            }

            using (new TextBlock(TextAnchor.MiddleLeft, Skin.Soft))
                Widgets.Label(new Rect(0f, 90f, width, 24f), "SCAEstimate".Translate());
            if (inspection.Delta != null)
            {
                using (new TextBlock(TextAnchor.MiddleRight, Skin.Soft))
                    Widgets.Label(new Rect(width - 130f, 90f, 130f, 24f), inspection.Delta);
            }
            float half = width / 2f - 4f;
            using (new TextBlock(TextAnchor.MiddleLeft, Skin.Teal))
                Widgets.Label(new Rect(0f, 116f, half, 25f), inspection.LeftLabel.Truncate(half, noteLabels));
            using (new TextBlock(TextAnchor.MiddleRight, Skin.Amber))
                Widgets.Label(new Rect(width - half, 116f, half, 25f), inspection.RightLabel);
            Widgets.DrawBoxSolid(new Rect(0f, 146f, width, 9f), Skin.Amber);
            Widgets.DrawBoxSolid(new Rect(0f, 146f, width * Mathf.Clamp01(inspection.WinChance.Value), 9f), Skin.Teal);
            Widgets.DrawBoxSolid(new Rect(width / 2f - 1f, 143f, 2f, 15f), Skin.Ink);
            TooltipHandler.TipRegion(new Rect(0f, 90f, width, 68f),
                "SCAEstimateHint".Translate());
        }

        private void DrawChoices(float width)
        {
            var header = new Rect(0f, ChoicesTop, width, 22f);
            Widgets.Label(header, "SCAActionsConsidered".Translate());
            using (new TextBlock(TextAnchor.MiddleRight, Skin.Soft))
                Widgets.Label(header, "SCAPreference".Translate());
            TooltipHandler.TipRegion(header, "SCAPreferenceHint".Translate());
            var choices = inspection.Choices;
            float top = header.yMax;
            if (choices.Count == 0)
            {
                using (new TextBlock(newColor: Skin.Soft))
                    Widgets.Label(new Rect(0f, top + 8f, width, 48f), inspection.Control == TacticalControl.Active
                        ? "SCAWaiting".Translate() : "SCANoDecision".Translate());
                return;
            }

            float step = Mathf.Min(ChoiceHeight, (FooterTop - top - 2f) / choices.Count);
            for (int i = 0; i < choices.Count; i++)
            {
                var choice = choices[i];
                float y = top + i * step;
                var label = new Rect(0f, y, width - 164f, step);
                string description = choice.Description;
                if (choice.Options > 1)
                    description = "SCAGroupedOptions".Translate(description, choice.Options);
                using (new TextBlock(null, TextAnchor.MiddleLeft, false))
                    Widgets.Label(label, description.Truncate(label.width, choiceLabels));
                TooltipHandler.TipRegion(label, description);
                Skin.Bar(new Rect(width - 152f, y + step * 0.5f - 3f, 96f, 6f), choice.Probability, Skin.Soft);
                using (new TextBlock(TextAnchor.MiddleRight))
                    Widgets.Label(new Rect(width - 54f, y, 54f, step), choice.Percent);
            }
        }

        private void DrawFooter(float width)
        {
            CompBrainPawn comp = ControlTable.SeatOf(displayed) == Seat.Colonist ? displayed.GetComp<CompBrainPawn>() : null;
            float top = Compact ? CompactFooter : FooterTop;
            float buttonWidth = comp == null ? width : 185f;
            if (comp != null)
            {
                var optIn = new Rect(0f, top, width - buttonWidth - 12f, 30f);
                string blocker = CompBrainPawn.OptInBlocker(displayed, SmarterCombatAIMod.Settings);
                Widgets.DrawHighlightIfMouseover(optIn);
                bool enabled = comp.OptIn;
                Widgets.CheckboxLabeled(optIn, "SCAPawnToggle".Translate(), ref enabled, disabled: blocker != null);
                if (enabled != comp.OptIn)
                {
                    comp.ToggleOptIn();
                }
                TooltipHandler.TipRegion(optIn, blocker ?? CompBrainPawn.OptInDescription);
            }

            string action = debug ? "SCAHideDetails".Translate() : Compact ? "SCAShowDetails".Translate()
                : comp == null ? "SCAInspectTargets".Translate() : "SCAInspectActions".Translate();
            if (!Widgets.ButtonText(new Rect(width - buttonWidth, top, buttonWidth, 30f), action))
                return;
            debug = !debug;
            inspection.Refresh(displayed, Find.TickManager.TicksGame, false, debug);
            if (!debug)
                scroll.y = 0f;
            else if (inspection.Actions.Attacks.Count == 0)
                actionGroup = inspection.Actions.Moves.Count > 0 ? 1 : 2;
        }

        private IReadOnlyList<InspectionActions.ActionRow> DebugRows => actionGroup == 0 ? inspection.Actions.Attacks
            : actionGroup == 1 ? inspection.Actions.Moves : inspection.Actions.Abilities;

        private void DrawDebug(float width, float viewportHeight)
        {
            InspectionActions actions = inspection.Actions;
            Skin.Caption(new Rect(0f, DebugTop, 150f, 20f), "SCALegalActions".Translate());
            using (new TextBlock(GameFont.Tiny, TextAnchor.MiddleRight, newColor: Skin.Soft))
            {
                string options = actions.CanContinue && actions.CanWait ? "SCAContinueWait".Translate()
                    : actions.CanContinue ? "SCAContinue".Translate() : actions.CanWait ? "SCAWait".Translate() : "";
                Widgets.Label(new Rect(150f, DebugTop, width - 150f, 20f), options);
            }
            actionGroup = Skin.Segmented(new Rect(0f, DebugTop + 26f, width, RowHeight), ActionGroups, actionGroup);

            IReadOnlyList<InspectionActions.ActionRow> rows = DebugRows;
            if (rows.Count == 0)
            {
                using (new TextBlock(newColor: Skin.Soft))
                    Widgets.Label(new Rect(0f, DebugRowsTop, width, RowHeight), "SCANoLegalActions".Translate());
                return;
            }

            int first = Mathf.Max(0, Mathf.FloorToInt((scroll.y - DebugRowsTop) / RowHeight));
            int end = Mathf.Min(rows.Count, Mathf.CeilToInt((scroll.y + viewportHeight - DebugRowsTop) / RowHeight));
            for (int i = first; i < end; i++)
            {
                var row = new Rect(0f, DebugRowsTop + i * RowHeight, width, RowHeight);
                if (i % 2 == 1)
                    Widgets.DrawLightHighlight(row);
                DrawDebugRow(displayed.Map, row, rows[i]);
            }
        }

        private void DrawDebugRow(Map map, Rect rect, InspectionActions.ActionRow action)
        {
            Widgets.DrawHighlightIfMouseover(rect);
            Rect label = rect.ContractedBy(3f, 0f);
            Widgets.Label(label, action.Label.Truncate(label.width, debugLabels));
            bool visible = InspectionActions.IsVisible(action.Target, map);
            if (visible && Widgets.ButtonInvisible(rect))
                CameraJumper.TryJump(action.Target.Cell, map);
            if (action.Detail != null || visible)
                TooltipHandler.TipRegion(rect, visible ? action.Tooltip : action.Detail);
        }
    }
}
