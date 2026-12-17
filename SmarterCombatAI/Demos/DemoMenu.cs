using System;
using System.Collections.Generic;
using System.Globalization;
using LudeonTK;
using RimWorld;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Control;
using SmarterCombatAI.Interface;
using SmarterCombatAI.Settings;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Demos
{
    /// <summary>The launcher: the scenes on the left, the chosen scene and its match setup on the right.</summary>
    internal sealed class DemoMenu : Window
    {
        private const float MaxListWidth = 304f;
        private const float SceneRow = 48f;
        private const float FieldLabel = 128f;
        private const float LaunchHeight = 66f;
        private const float ButtonHeight = 43f;
        private const int MapsFilter = 1;
        private const int FirstCategory = 2;
        private static readonly string[] CategoryLabels =
        {
            "SCADemoAllScenes".Translate(), "SCADemoAllMaps".Translate(), "SCADemoCore".Translate(),
            "SCADemoManhunter".Translate(), "SCADemoPowerGrid".Translate(), "SCADemoGroundColonies".Translate(),
            "Odyssey", "SCADemoFortresses".Translate(), "SCADemoArmories".Translate(), "SCADemoOrbital".Translate(),
            "SCADemoOutposts".Translate(), "SCADemoGravships".Translate(), "SCADemoImported".Translate(),
        };

        private static readonly string[] ModeLabels = { "SCADemoPlay".Translate(), "SCADemoWatch".Translate() };
        private static readonly string[] OpponentLabels = { "SCACombatBrain".Translate(), "SCAVanillaAI".Translate() };
        private readonly string[] sideLabels = new string[2];
        private static readonly TierChoice[] Tiers = { TierChoice.Low, TierChoice.Medium, TierChoice.High, TierChoice.Unshackled };
        private static readonly string[] TierLabels = Array.ConvertAll(Tiers, DemoHud.TierLabel);
        private static readonly string[] SizeLabels =
        {
            "SCADemoVersus".Translate(4, 4), "SCADemoVersus".Translate(6, 6), "SCADemoVersus".Translate(8, 8),
        };

        private readonly QuickSearchWidget search = new QuickSearchWidget { maxSearchTextLength = 90 };
        private readonly List<DemoScene> visibleScenes = new List<DemoScene>();
        private readonly Dictionary<string, string> truncated = new Dictionary<string, string>();
        private readonly int[] categoryCounts = new int[CategoryLabels.Length];
        private DemoOptions EffectiveOptions => scene.IsManhunter ? options.ForManhunters() : options;
        private DemoOptions options;
        private string seedText;
        private string launchError;
        private Vector2 scroll;
        private Vector2 detailScroll;
        private DemoScene scene;
        private string teamsText;
        private ScenePreview preview;
        private int categoryFilter;
        private bool scrollToScene = true;
        private float contentHeight = 390f;

        internal DemoMenu()
        {
            doCloseX = true;
            absorbInputAroundWindow = true;
            forcePause = true;
            DemoPreferences saved = SmarterCombatAIMod.Settings.Demo;
            DemoScene selection = DemoScene.Scenes[0];
            foreach (DemoScene item in DemoScene.Scenes)
            {
                if (item.defName == saved.SceneName)
                    selection = item;
                categoryCounts[0]++;
                if (item.IsMap)
                    categoryCounts[MapsFilter]++;
                categoryCounts[(int)item.category + FirstCategory]++;
            }
            options = saved.Options;
            seedText = saved.SceneName == null ? RandomSeed() : options.Seed.ToString(CultureInfo.InvariantCulture);
            Select(selection);
            RefreshVisibleScenes();
        }

        public override Vector2 InitialSize => new Vector2(Mathf.Min(1120f, UI.screenWidth - 20f), Mathf.Min(760f, UI.screenHeight - 20f));

        internal static void Open() => Find.WindowStack.Add(new DemoMenu());

        [DebugAction("Smarter Combat AI", "Open Demo Scenes...")]
        private static void OpenFromDebugActions() => Open();

        private void Select(DemoScene chosen)
        {
            scene = chosen;
            launchError = null;
            detailScroll = Vector2.zero;
            teamsText = chosen.teams.Replace(" | ", "  ·  ");
            preview = ScenePreview.For(chosen);
        }

        private void RefreshVisibleScenes()
        {
            visibleScenes.Clear();
            foreach (DemoScene item in DemoScene.Scenes)
            {
                int category = (int)item.category + FirstCategory;
                if ((categoryFilter == MapsFilter && !item.IsMap) || (categoryFilter >= FirstCategory && categoryFilter != category))
                    continue;
                if (search.filter.Active && !search.filter.Matches(item.Title) && !(item.UsesBlueprint && search.filter.Matches(item.blueprint + ".json"))
                    && !search.filter.Matches(CategoryLabels[category]))
                    continue;
                visibleScenes.Add(item);
            }

            scrollToScene = true;
            launchError = null;
            search.noResultsMatched = visibleScenes.Count == 0;
            if (visibleScenes.Count > 0 && !visibleScenes.Contains(scene))
                Select(visibleScenes[0]);
        }

        public override void DoWindowContents(Rect area)
        {
            float listWidth = Mathf.Min(MaxListWidth, area.width * 0.30f);
            float detailsLeft = listWidth + 30f;
            float footerTop = area.height - LaunchHeight;
            float buttonTop = footerTop + 14f;

            using (new TextBlock(GameFont.Medium))
                Widgets.Label(new Rect(0f, 0f, listWidth, 34f), "SCADemoScenes".Translate());
            using (new TextBlock(GameFont.Small, TextAnchor.MiddleLeft, false, ModelHost.StoodIn || ModelHost.Model == null ? Skin.Amber : Skin.Teal))
                Widgets.Label(new Rect(detailsLeft, 0f, area.width - detailsLeft - 40f, 34f), ModelHost.LoadSummary);
            Widgets.DrawBoxSolid(new Rect(0f, 44f, area.width, 1f), Skin.Track);

            // The learning helper can cover the window's top-right close icon.
            if (Widgets.ButtonText(new Rect(0f, buttonTop, listWidth, ButtonHeight), CloseButtonText))
            {
                Close();
                return;
            }

            if (Widgets.ButtonText(new Rect(0f, 60f, listWidth, 34f), CategoryName(categoryFilter) + "   ▾"))
            {
                var items = new List<FloatMenuOption>();
                for (int i = 0; i < CategoryLabels.Length; i++)
                {
                    int filter = i;
                    if (categoryCounts[i] > 0)
                        items.Add(new FloatMenuOption(CategoryName(i), () =>
                        {
                            categoryFilter = filter;
                            RefreshVisibleScenes();
                        }));
                }
                Find.WindowStack.Add(new FloatMenu(items));
            }

            var searchRect = new Rect(0f, 102f, listWidth, QuickSearchWidget.WidgetHeight);
            search.OnGUI(searchRect, RefreshVisibleScenes);
            TooltipHandler.TipRegion(searchRect, "SCADemoSearchTip".Translate());
            var list = new Rect(0f, 138f, listWidth, footerTop - 138f);
            if (visibleScenes.Count == 0)
            {
                using (new TextBlock(GameFont.Small, TextAnchor.MiddleCenter, false, Skin.Soft))
                    Widgets.Label(area, "SCADemoNoMatches".Translate(CategoryLabels[categoryFilter]));
                return;
            }
            float height = visibleScenes.Count * SceneRow;
            if (scrollToScene)
            {
                int selected = visibleScenes.IndexOf(scene);
                scroll.y = Mathf.Clamp((selected + 0.5f) * SceneRow - list.height / 2f, 0f, Mathf.Max(0f, height - list.height));
                scrollToScene = false;
            }
            float rowWidth = listWidth - (height > list.height ? 16f : 0f);
            Widgets.BeginScrollView(list, ref scroll, new Rect(0f, 0f, rowWidth, height));
            int first = Mathf.Max(0, Mathf.FloorToInt(scroll.y / SceneRow));
            int end = Mathf.Min(visibleScenes.Count, Mathf.CeilToInt((scroll.y + list.height) / SceneRow));
            for (int i = first; i < end; i++)
            {
                DemoScene candidate = visibleScenes[i];
                var row = new Rect(0f, i * SceneRow, rowWidth, SceneRow - 4f);
                bool selected = candidate == scene;
                if (selected)
                {
                    Widgets.DrawBoxSolid(row, Skin.Selected);
                    Widgets.DrawBoxSolid(new Rect(0f, row.y, 4f, row.height), Skin.Teal);
                }
                else if (i % 2 == 1)
                    Widgets.DrawLightHighlight(row);
                Widgets.DrawHighlightIfMouseover(row);
                string required = candidate.MissingRequirement;
                var text = new Rect(12f, row.y + 1f, rowWidth - 18f, 24f);
                using (new TextBlock(GameFont.Small, TextAnchor.MiddleLeft, false, selected ? Skin.Teal : Color.white))
                    Widgets.Label(text, candidate.Title.Truncate(text.width, truncated));
                string group = CategoryLabels[(int)candidate.category + FirstCategory];
                Skin.Caption(new Rect(text.x, row.y + 23f, text.width, 20f), group);
                if (required != null)
                {
                    using (new TextBlock(GameFont.Tiny, TextAnchor.MiddleRight, false, Skin.Amber))
                        Widgets.Label(new Rect(0f, row.y + 23f, rowWidth - 9f, 20f), required == "Combat Extended" ? "CE" : required);
                }
                string tip = candidate.Title + (candidate.UsesBlueprint ? "\n" + candidate.blueprint + ".json" : "");
                TooltipHandler.TipRegion(row, required == null ? tip : tip + "\n" + "SCADemoRequires".Translate(required));
                if (Widgets.ButtonInvisible(row))
                    Select(candidate);
            }
            Widgets.EndScrollView();

            // The scene and its setup scroll if they must; the launch button stays put under them.
            Widgets.DrawBoxSolid(new Rect(listWidth + 14f, 60f, 1f, area.height - 60f), Skin.Track);
            string missing = scene.MissingRequirement;
            var details = new Rect(detailsLeft, 54f, area.width - detailsLeft, footerTop - 60f);
            Widgets.BeginScrollView(details, ref detailScroll, new Rect(0f, 0f, details.width - 18f, contentHeight));
            contentHeight = DrawDetails(details.width - 18f);
            Widgets.EndScrollView();

            Widgets.DrawBoxSolid(new Rect(detailsLeft, footerTop, details.width, 1f), Skin.Track);
            DemoOptions match = EffectiveOptions;
            string problem = missing != null ? "SCADemoRequires".Translate(missing).ToString() : launchError;
            string summary = problem ?? MatchSummary(match);
            var line = new Rect(detailsLeft, footerTop + 8f, details.width - 230f, 26f);
            using (new TextBlock(GameFont.Small, TextAnchor.MiddleLeft, false, problem != null ? Skin.Amber : Skin.Teal))
                Widgets.Label(line, summary.Truncate(line.width, truncated));
            TooltipHandler.TipRegion(line, summary);
            string note = GenScene.InPlayScene && DemoMatch.Active == null
                ? "SCADemoSaveFirst".Translate() : "SCADemoPaused".Translate();
            using (new TextBlock(GameFont.Small, TextAnchor.MiddleLeft, false, Skin.Soft))
                Widgets.Label(new Rect(line.x, line.yMax, line.width, 24f), note.Truncate(line.width, truncated));
            string launch = !match.IncludesPlayer ? "SCADemoWatchMatch".Translate()
                : match.Side == DemoSide.Attackers ? "SCADemoPlayAttack".Translate() : "SCADemoPlayDefend".Translate();
            if (Widgets.ButtonText(new Rect(area.width - 222f, buttonTop, 222f, ButtonHeight), launch, active: missing == null))
            {
                if (Int32.TryParse(seedText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed))
                    Launch(options with { Seed = seed });
                else
                    launchError = "SCADemoBadSeed".Translate();
            }
            if (truncated.Count > 128)
                truncated.Clear();
        }

        private string MatchSummary(DemoOptions match)
        {
            string summary;
            if (match.IncludesPlayer)
            {
                DemoController other = match.Side == DemoSide.Attackers ? match.Defenders : match.Attackers;
                string opponent = scene.IsManhunter ? "SCADemoManhunterPack".Translate().ToString() : DemoHud.ControllerLabel(other);
                string role = match.Side == DemoSide.Attackers ? "SCADemoYouAttack" : "SCADemoYouDefend";
                summary = role.Translate(opponent);
            }
            else
            {
                summary = "SCADemoVersus".Translate(
                    DemoHud.ControllerLabel(match.Attackers), DemoHud.ControllerLabel(match.Defenders));
            }

            if (match.UsesSca)
                return "SCADemoMatchTier".Translate(summary, DemoHud.TierLabel(match.Tier));
            return summary;
        }

        private string CategoryName(int index) => "SCADemoCategoryCount".Translate(CategoryLabels[index], categoryCounts[index]);

        private float DrawDetails(float width)
        {
            float y;
            using (new TextBlock(GameFont.Medium))
                y = Label(scene.Title, 0f, width);
            y = Label(scene.description, y + 4f, width);
            using (new TextBlock(GameFont.Small, Skin.Soft))
                y = Label(teamsText, y + 8f, width);
            if (preview != null)
            {
                preview.Draw(new Rect(0f, y + 12f, width, ScenePreview.Height), scene, options.SquadSize);
                y += 12f + ScenePreview.Height;
            }

            y += 12f;
            bool play = Field("SCADemoMode".Translate(), ModeLabels, options.IncludesPlayer ? 0 : 1, y, width) == 0;
            options = options.WithControllers(play, options.OpponentIsBrain);
            y += 41f;
            if (!scene.IsManhunter)
            {
                if (options.Matchup != DemoMatchup.ScaVsSca)
                {
                    int attackers = scene.arena == DemoArena.Crucible ? options.SquadSize : DemoTeams.TeamSize(scene.arena, true);
                    int defenders = scene.arena == DemoArena.Crucible ? options.SquadSize : DemoTeams.TeamSize(scene.arena, false);
                    if (scene.arena == DemoArena.MechAssault && play)
                        attackers++;
                    sideLabels[0] = attackers == 1 ? "SCADemoOneAttacker".Translate() : "SCADemoManyAttackers".Translate(attackers);
                    sideLabels[1] = defenders == 1 ? "SCADemoOneDefender".Translate() : "SCADemoManyDefenders".Translate(defenders);
                    string side = play ? "SCADemoYourSide".Translate() : "SCADemoBrainSide".Translate();
                    options = options with { Side = (DemoSide)Field(side, sideLabels, (int)options.Side, y, width) };
                    y += 41f;
                }
                bool brain = Field("SCADemoOpponent".Translate(), OpponentLabels, options.OpponentIsBrain ? 0 : 1, y, width) == 0;
                options = options.WithControllers(play, brain);
                y += 41f;
                if (scene.arena == DemoArena.MechAssault && options.Attackers == DemoController.Player)
                    y = Label("SCADemoMechanitor".Translate(), y, width) + 8f;
            }

            if (EffectiveOptions.UsesSca)
            {
                int tier = Math.Max(0, Array.IndexOf(Tiers, options.Tier));
                string title = play ? "SCADemoOpponentTier".Translate() : "SCATacticalTier".Translate();
                options = options with { Tier = Tiers[Field(title, TierLabels, tier, y, width)] };
                if (scene.arena == DemoArena.MechAssault || scene.arena == DemoArena.Mechanitors)
                    TooltipHandler.TipRegion(new Rect(0f, y, width, 29f), "SCADemoMechTier".Translate());
                y += 41f;
            }
            if (scene.arena == DemoArena.Crucible)
            {
                int size = Math.Clamp((options.SquadSize - 4) / 2, 0, SizeLabels.Length - 1);
                options = options with { SquadSize = 4 + 2 * Field("SCADemoSquadSize".Translate(), SizeLabels, size, y, width) };
                y += 41f;
            }

            Widgets.Label(new Rect(0f, y + 4f, FieldLabel, 27f), "SCADemoMatchSeed".Translate());
            string oldSeed = seedText;
            seedText = Widgets.TextField(new Rect(FieldLabel, y, 175f, 32f), seedText, 11);
            if (Widgets.ButtonText(new Rect(FieldLabel + 184f, y, 124f, 32f), "SCADemoRandomize".Translate()))
                seedText = RandomSeed();
            if (oldSeed != seedText)
                launchError = null;
            return y + 35f;
        }

        private void Launch(DemoOptions options)
        {
            DemoScene chosen = scene;
            void OpenMatch()
            {
                if (DemoMatch.TryLaunch(chosen, options, out launchError))
                {
                    BrainSettings settings = SmarterCombatAIMod.Settings;
                    settings.Demo.Remember(options, chosen.defName);
                    settings.Write();
                    Close();
                }
            }

            if (GenScene.InPlayScene && DemoMatch.Active == null)
            {
                Find.WindowStack.Add(new Dialog_Confirm(
                    "SCADemoConfirm".Translate(), "SCADemoLaunch".Translate(), OpenMatch));
            }
            else
            {
                OpenMatch();
            }
        }

        private static float Label(string label, float y, float width)
        {
            float height = Text.CalcHeight(label, width);
            Widgets.Label(new Rect(0f, y, width, height), label);
            return y + height;
        }

        private static string RandomSeed() => System.Random.Shared.Next(1, Int32.MaxValue).ToString(CultureInfo.InvariantCulture);

        private static int Field(string label, string[] options, int current, float y, float width)
        {
            Widgets.Label(new Rect(0f, y + 4f, FieldLabel, 27f), label);
            return Skin.Segmented(new Rect(FieldLabel, y, width - FieldLabel, 34f), options, current);
        }
    }
}
