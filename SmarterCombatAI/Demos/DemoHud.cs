using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Interface;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Demos
{
    /// <summary>The bar across the top of a demo match: the scene, the clock, and who still stands on each side.</summary>
    internal sealed class DemoHud
    {
        private const float Width = 610f;
        private const float Edge = 14f;
        private const float SideGap = 16f;
        private const float ButtonWidth = 98f;
        private readonly Dictionary<string, string> truncated = new Dictionary<string, string>();
        private int shownAttackers = -1;
        private int shownDefenders = -1;
        private int shownSecond = -1;
        private readonly string defenderLabel = "SCADefenders".Translate().ToString().ToUpperInvariant();
        private string attackerLabel;
        private string attackerCount;
        private string defenderCount;
        private string clock;

        internal void Draw(DemoMatch match, int attackersStanding, int defendersStanding)
        {
            if (attackerLabel == null)
                attackerLabel = match.AttackerLabel.ToUpperInvariant();
            if (attackersStanding != shownAttackers)
            {
                shownAttackers = attackersStanding;
                attackerCount = attackersStanding + " / " + match.Attackers.Count;
            }
            if (defendersStanding != shownDefenders)
            {
                shownDefenders = defendersStanding;
                defenderCount = defendersStanding + " / " + match.Defenders.Count;
            }
            int second = match.ElapsedTicks / GenTicks.TicksPerRealSecond;
            if (second != shownSecond)
            {
                shownSecond = second;
                clock = Clock(match.ElapsedTicks) + " / " + Clock(match.TimeLimitTicks);
            }

            bool finished = match.Finished;
            float top = 42f;
            if (match.Options.IncludesPlayer && Find.PlaySettings.showColonistBar)
            {
                ColonistBar bar = Find.ColonistBar;
                if (bar.Entries.Count > 0)
                {
                    // Leave room for names and weapons under the portraits.
                    float entryHeight = bar.Size.y + 40f;
                    foreach (Vector2 location in bar.DrawLocs)
                        top = Mathf.Max(top, location.y + entryHeight);
                }
            }
            var panel = new Rect((UI.screenWidth - Width) / 2f, top, Width, finished ? 104f : 84f);
            Widgets.DrawWindowBackground(panel);
            Widgets.BeginGroup(panel);
            using (new TextBlock(GameFont.Small, TextAnchor.MiddleLeft, false))
            {
                var title = new Rect(Edge, 8f, 300f, 24f);
                Widgets.Label(title, match.Scene.Title.Truncate(title.width, truncated));
                using (new TextBlock(GameFont.Tiny, TextAnchor.MiddleRight, newColor: Skin.Soft))
                    Widgets.Label(new Rect(Width - Edge - ButtonWidth - 160f, 8f, 150f, 24f), clock);
                if (Widgets.ButtonText(new Rect(Width - Edge - ButtonWidth, 8f, ButtonWidth, 28f), "SCADemoExit".Translate()))
                    DemoMatch.ExitToBrowser();

                float side = (Width - Edge * 2f - SideGap) / 2f;
                Side(new Rect(Edge, 40f, side, 32f), attackerLabel, match.Options.Attackers, attackerCount,
                    Share(attackersStanding, match.Attackers.Count), DemoScene.AttackerColor);
                Side(new Rect(Edge + side + SideGap, 40f, side, 32f), defenderLabel, match.Options.Defenders, defenderCount,
                    Share(defendersStanding, match.Defenders.Count), DemoScene.DefenderColor);

                if (finished)
                {
                    var status = new Rect(Edge, 78f, Width - Edge * 2f - ButtonWidth - 10f, 20f);
                    Widgets.Label(status, match.Report.Headline);
                    if (Widgets.ButtonText(new Rect(Width - Edge - ButtonWidth, 75f, ButtonWidth, 24f), "SCADemoResults".Translate()))
                        DemoResultWindow.Open(match.Report);
                }
            }
            Widgets.EndGroup();
            if (truncated.Count > 16)
                truncated.Clear();
        }

        private void Side(Rect rect, string label, DemoController controller, string count, float share, Color color)
        {
            Skin.Pill(new Rect(rect.x, rect.y, 104f, 22f), label.Truncate(98f, truncated), color, Skin.Ink);
            using (new TextBlock(GameFont.Tiny, TextAnchor.MiddleLeft, newColor: Skin.Soft))
                Widgets.Label(new Rect(rect.x + 112f, rect.y, 80f, 22f), ControllerLabel(controller));
            using (new TextBlock(TextAnchor.MiddleRight, color))
                Widgets.Label(new Rect(rect.xMax - 90f, rect.y, 90f, 22f), count);
            Skin.Bar(new Rect(rect.x, rect.y + 26f, rect.width, 6f), share, color);
        }

        internal static string TierLabel(TierChoice tier) => TacticalLabels.TierName(TierSettings.Resolve(tier, 1f).Preset);

        internal static string ControllerLabel(DemoController controller) => controller switch
        {
            DemoController.Sca => "SCACombatBrain".Translate(),
            DemoController.Player => "SCADemoYou".Translate(),
            _ => "SCAVanillaAI".Translate(),
        };

        private static float Share(int standing, int total) => total == 0 ? 0f : (float)standing / total;

        /// <summary>Game time as minutes and seconds, at sixty ticks to the second.</summary>
        internal static string Clock(int ticks)
        {
            int seconds = Mathf.Max(0, ticks) / GenTicks.TicksPerRealSecond;
            return seconds / 60 + ":" + (seconds % 60).ToString("00");
        }
    }
}
