using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Interface;
using SmarterCombatAI.Settings;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Demos
{
    /// <summary>The result screen of a demo match: who won, what that says about the brain, and each side's numbers.</summary>
    internal sealed class DemoResultWindow : Window
    {
        private const float CardHeight = 104f;
        private const float RowHeight = 32f;
        private const float ColumnGap = 12f;
        private static readonly string[] Columns =
        {
            "SCADemoFighter".Translate(), "SCADemoSide".Translate(), "SCADemoState".Translate(),
            "SCADemoKills".Translate(), "SCADemoDamageDealt".Translate(), "SCADemoDamageTaken".Translate(),
        };

        private readonly string rematch;
        private readonly Dictionary<string, string> truncated = new Dictionary<string, string>();
        private readonly DemoReport report;
        private Vector2 scroll;

        private DemoResultWindow(DemoReport report)
        {
            this.report = report;
            rematch = "SCADemoRematch".Translate(report.Options.Seed);
            doCloseX = true;
            draggable = true;
            preventCameraMotion = false;
            onlyOneOfTypeAllowed = true;
        }

        private int Count => report.Attackers.Fighters.Count + report.Defenders.Fighters.Count;

        public override Vector2 InitialSize => new Vector2(860f,
            Mathf.Min(UI.screenHeight - 20f, 334f + Count * RowHeight + (report.Failure == null ? 0f : 28f)));

        internal static void Open(DemoReport report)
        {
            Find.WindowStack.TryRemove(typeof(DemoResultWindow), false);
            Find.WindowStack.Add(new DemoResultWindow(report));
        }

        public override void DoWindowContents(Rect area)
        {
            Color headline = DemoVerdict.Winner(report.Outcome) switch
            {
                DemoSide.Attackers => DemoScene.AttackerColor,
                DemoSide.Defenders => DemoScene.DefenderColor,
                _ => Color.white,
            };
            Cell(new Rect(0f, 0f, 352f, 36f), report.Headline, headline, font: GameFont.Medium);
            Cell(new Rect(364f, 0f, area.width - 398f, 36f), report.Meta, Skin.Soft, right: true);
            float y = 52f;
            if (report.Failure != null)
            {
                Cell(new Rect(0f, 38f, area.width, 26f), report.Failure, Skin.Amber);
                y += 28f;
            }

            float column = (area.width - ColumnGap) / 2f;
            Card(new Rect(0f, y, column, CardHeight), report.Attackers);
            Card(new Rect(column + ColumnGap, y, column, CardHeight), report.Defenders);
            y += CardHeight + 12f;

            float footer = area.height - 64f;
            var list = new Rect(0f, y + RowHeight, area.width, footer - y - RowHeight - 12f);
            float content = Count * RowHeight;
            float inner = area.width - (content > list.height ? 16f : 0f);
            Row(y, inner, null, null);
            Widgets.BeginScrollView(list, ref scroll, new Rect(0f, 0f, inner, content));
            int first = Mathf.Max(0, Mathf.FloorToInt(scroll.y / RowHeight));
            int end = Mathf.Min(Count, Mathf.CeilToInt((scroll.y + list.height) / RowHeight));
            int attackers = report.Attackers.Fighters.Count;
            for (int i = first; i < end; i++)
            {
                SideReport side = i < attackers ? report.Attackers : report.Defenders;
                if (i % 2 == 0)
                    Widgets.DrawLightHighlight(new Rect(0f, i * RowHeight, inner, RowHeight));
                Row(i * RowHeight, inner, side, side.Fighters[i < attackers ? i : i - attackers]);
            }
            Widgets.EndScrollView();

            Widgets.DrawBoxSolid(new Rect(0f, footer, area.width, 1f), Skin.Track);
            float top = footer + 18f;
            if (Button(new Rect(0f, top, 140f, 38f),
                "SCADemoView".Translate(), "SCADemoViewHint".Translate()))
                Close();
            if (Button(new Rect(148f, top, 116f, 38f),
                "SCADemoEdit".Translate(), "SCADemoEditHint".Translate()))
                DemoMenu.Open();
            if (Button(new Rect(272f, top, 112f, 38f),
                "SCADemoEnd".Translate(), "SCADemoEndHint".Translate()))
                DemoMatch.ExitToBrowser();
            DemoOptions played = report.Options;
            if (Button(new Rect(area.width - 407f, top - 3f, 155f, 44f),
                "SCADemoNextSeed".Translate(), "SCADemoNextSeedHint".Translate()))
                Launch(played with { Seed = unchecked(played.Seed + 1) });
            var replay = new Rect(area.width - 244f, top - 3f, 244f, 44f);
            if (Button(replay, rematch, "SCADemoRematchHint".Translate()))
                Launch(played);
            Widgets.DrawBoxSolid(new Rect(replay.x + 3f, replay.yMax - 3f, replay.width - 6f, 3f), Skin.Teal);
        }

        private static bool Button(Rect rect, string label, string tip)
        {
            TooltipHandler.TipRegion(rect, tip);
            return Widgets.ButtonText(rect, label);
        }

        private void Cell(Rect rect, string text, Color color, bool right = false, GameFont font = GameFont.Small)
        {
            using (new TextBlock(font, right ? TextAnchor.MiddleRight : TextAnchor.MiddleLeft, false, color))
            {
                string shown = text.Truncate(rect.width, truncated);
                Widgets.Label(rect, shown);
                if (shown != text)
                    TooltipHandler.TipRegion(rect, text);
            }
        }

        private void Card(Rect rect, SideReport side)
        {
            Widgets.DrawBoxSolid(rect, Skin.Card);
            Widgets.DrawBoxSolid(new Rect(rect.x, rect.y, rect.width, 3f), side.Color);
            Cell(new Rect(rect.x + 12f, rect.y + 7f, rect.width - 165f, 28f), side.Label, side.Color);
            Cell(new Rect(rect.xMax - 150f, rect.y + 7f, 138f, 28f), side.Tally, Color.white, right: true);
            float cell = (rect.width - 18f) / SideReport.TotalLabels.Length;
            for (int i = 0; i < SideReport.TotalLabels.Length; i++)
            {
                float x = rect.x + 12f + i * cell;
                Cell(new Rect(x, rect.y + 36f, cell, 30f), side.Totals[i], Color.white, font: GameFont.Medium);
                Cell(new Rect(x, rect.y + 67f, cell, 26f), SideReport.TotalLabels[i], Skin.Soft);
            }
        }

        private void Row(float y, float width, SideReport side, FighterLine fighter)
        {
            Color color = fighter == null ? Skin.Soft : Color.white;
            string team = side == report.Attackers ? "SCADemoAttacker".Translate() : "SCADemoDefender".Translate();
            Cell(new Rect(12f, y, width - 620f, RowHeight), fighter?.Name ?? Columns[0], color);
            Cell(new Rect(width - 596f, y, 104f, RowHeight), side == null ? Columns[1] : team, side?.Color ?? color);
            Cell(new Rect(width - 484f, y, 108f, RowHeight), fighter?.State ?? Columns[2], color);
            Cell(new Rect(width - 368f, y, 60f, RowHeight), fighter?.KillsText ?? Columns[3], color, right: true);
            Cell(new Rect(width - 300f, y, 140f, RowHeight), fighter?.DealtText ?? Columns[4], color, right: true);
            Cell(new Rect(width - 152f, y, 140f, RowHeight), fighter?.TakenText ?? Columns[5], color, right: true);
        }

        private void Launch(DemoOptions options)
        {
            if (DemoMatch.TryLaunch(report.Scene, options, out string error))
            {
                BrainSettings settings = SmarterCombatAIMod.Settings;
                DemoPreferences saved = settings.Demo;
                saved.Remember(saved.Options with { Seed = options.Seed }, report.Scene.defName);
                settings.Write();
                Close();
            }
            else
                Messages.Message(error, MessageTypeDefOf.RejectInput, false);
        }
    }
}
