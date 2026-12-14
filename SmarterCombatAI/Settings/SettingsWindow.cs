using System;
using System.Globalization;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using SmarterCombatAI.Demos;
using SmarterCombatAI.Interface;
using SmarterCombatAI.Replay;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Settings
{
    /// <summary>
    /// The mod's settings window (Options, Mod settings, Smarter Combat AI). The master switch, the model's state and
    /// the demo launcher stay on top; three pages hold the rest: what most players set, the tuning, and the model
    /// with its diagnostics.
    /// </summary>
    internal static class SettingsWindow
    {
        private const float HeaderHeight = 60f;
        private const float PageBarHeight = 36f;
        private const float Gap = 10f;
        private const float RowHeight = 30f;
        private const float CaptionHeight = 24f;
        private const float SectionGap = 14f;
        private const float LabelWidth = 190f;
        private const float ValueWidth = 130f;
        private const float ScrollbarWidth = 16f;

        private static readonly string[] Pages = { "General", "Tuning", "Model and diagnostics" };
        private static readonly TierChoice[] Tiers =
            { TierChoice.FollowDifficulty, TierChoice.Low, TierChoice.Medium, TierChoice.High, TierChoice.Unshackled };
        private static readonly string[] TierNames = { "Auto", "Low", "Medium", "High", "Unshackled" };
        private static readonly string[] RoleNames = { "Attackers", "Defenders", "Skirmishers" };
        private static readonly Vector2[] scrolls = new Vector2[3];
        private static readonly float[] heights = new float[3];
        private static int page;

        public static void Draw(Rect inRect, BrainSettings s)
        {
            Widgets.BeginGroup(inRect);
            float width = inRect.width;
            DrawHeader(new Rect(0f, 0f, width, HeaderHeight), s);
            page = Skin.Segmented(new Rect(0f, HeaderHeight + Gap, width, PageBarHeight), Pages, page);

            float top = HeaderHeight + Gap + PageBarHeight + Gap;
            var body = new Rect(0f, top, width, inRect.height - top);
            float viewWidth = width - (heights[page] > body.height ? ScrollbarWidth : 0f);
            Widgets.BeginScrollView(body, ref scrolls[page], new Rect(0f, 0f, viewWidth, heights[page]));
            switch (page)
            {
                case 0: heights[0] = DrawGeneral(viewWidth, s); break;
                case 1: heights[1] = DrawTuning(viewWidth, s); break;
                default: heights[2] = DrawModel(viewWidth, s); break;
            }
            Widgets.EndScrollView();
            Widgets.EndGroup();
        }

        private static void DrawHeader(Rect rect, BrainSettings s)
        {
            Skin.StripedCard(rect, s.Enabled ? Skin.Teal : Skin.Track);

            var master = new Rect(rect.x + 16f, rect.y, rect.width - 230f, rect.height);
            Widgets.DrawHighlightIfMouseover(master);
            if (Widgets.ButtonInvisible(master))
            {
                s.Enabled = !s.Enabled;
                BrainDirector.ApplySettingsNow();
            }
            Widgets.CheckboxDraw(master.x, master.y + 18f, s.Enabled, false);
            using (new TextBlock(GameFont.Medium, TextAnchor.MiddleLeft))
                Widgets.Label(new Rect(master.x + 37f, master.y + 3f, master.width - 37f, 32f), "Combat brain");
            bool warning = ModelHost.Model == null || ModelHost.StoodIn;
            var model = new Rect(master.x + 37f, master.y + 31f, master.width - 37f, 25f);
            using (new TextBlock(GameFont.Small, TextAnchor.MiddleLeft, false, warning ? Skin.Amber : Skin.Teal))
                Widgets.Label(model, ModelHost.LoadSummary.Truncate(model.width));
            TooltipHandler.TipRegion(master, ModelHost.Status);
            if (Widgets.ButtonText(new Rect(rect.xMax - 196f, rect.y + 12f, 180f, 36f), "Demo Scenes"))
                DemoMenu.Open();
        }

        private static float DrawGeneral(float width, BrainSettings s)
        {
            using (new TextBlock(GameFont.Medium))
                Widgets.Label(new Rect(0f, 0f, width, 35f), "Who uses the combat brain?");
            float y = SeatRow(39f, width, "Raiders", "Hostile factions", ref s.SeatRaiders, true);
            y = SeatRow(y, width, "Allies", "Visitors, escorts and allied reinforcements", ref s.SeatAllies, false);
            y = SeatRow(y, width, "Mechs", "All combat mechs use Unshackled. Draft yours to take control.", ref s.SeatMechanoids, true);
            bool colonistsWereEnabled = s.SeatColonists;
            y = SeatRow(y, width, "Colonists", "Choose each colonist on their Tactics tab. Draft to take control.", ref s.SeatColonists, false);
            bool wasAutoEquip = s.ColonistsAutoEquip;
            y = SeatRow(y, width, "Colonist auto equip", "Let controlled colonists swap weapons, armor and outfit stands in combat.", ref s.ColonistsAutoEquip, true);
            if ((colonistsWereEnabled && !s.SeatColonists) || (wasAutoEquip && !s.ColonistsAutoEquip))
                BrainDirector.ApplySettingsNow();
            y += Gap;
            Widgets.DrawBoxSolid(new Rect(0f, y, width, 1f), Skin.Track);
            y += Gap;
            using (new TextBlock(GameFont.Medium))
                Widgets.Label(new Rect(0f, y, 170f, 36f), "Tactical tier");
            const string hint = "Higher tiers react faster and consider more options.";
            float hintHeight = Mathf.Max(34f, Text.CalcHeight(hint, width - 180f));
            using (new TextBlock(TextAnchor.MiddleRight, Skin.Soft))
                Widgets.Label(new Rect(180f, y, width - 180f, hintHeight), hint);
            y += hintHeight + Gap;
            float? scale = Current.Game == null ? null : Find.Storyteller?.difficulty?.threatScale;
            TierNames[0] = scale.HasValue ? "Auto (" + TierSettings.Resolve(TierChoice.FollowDifficulty, scale.Value).Preset + ")" : "Auto";
            y = TierRow(y, width, "Enemies", ref s.EnemyTier, scale);
            y = TierRow(y, width, "Colonists and allies", ref s.PlayerSideTier, scale);
            const string skill = "Shooting, Melee and traits affect timing and precision. Unshackled ignores skill.";
            float height = Text.CalcHeight(skill, width - 54f) + 36f;
            var row = new Rect(0f, y, width, height);
            ToggleRow(row, ref s.ScaleHumanSkillWithStats);
            Widgets.Label(new Rect(48f, y + 4f, width - 54f, 26f), "Scale humanlike tactics with combat skill");
            using (new TextBlock(Skin.Soft))
                Widgets.Label(new Rect(48f, y + 30f, width - 54f, height - 30f), skill);
            return row.yMax + Gap;
        }

        private static float DrawTuning(float width, BrainSettings s)
        {
            float y = Caption(0f, width, "DECISION TIMING");
            s.EngagementMemoryTicks = Mathf.RoundToInt(SliderRow(y, width, "Engagement memory", s.EngagementMemoryTicks, 60f, 3600f) / 30f) * 30;
            string seconds = (s.EngagementMemoryTicks / 60f).ToString("0.#", CultureInfo.InvariantCulture);
            ValueLabel(y, width, s.EngagementMemoryTicks + " ticks (" + seconds + " s)");
            TooltipHandler.TipRegion(new Rect(0f, y, width, RowHeight), "How long a recent attack keeps a pawn in combat.");
            y += RowHeight + Gap;

            s.DecisionFloorTicks = Mathf.RoundToInt(SliderRow(y, width, "Decision interval", s.DecisionFloorTicks, 6f, 120f));
            ValueLabel(y, width, s.DecisionFloorTicks + " ticks (" + (s.DecisionFloorTicks / 60f).ToString("0.##", CultureInfo.InvariantCulture) + " s)");
            TooltipHandler.TipRegion(new Rect(0f, y, width, RowHeight), "Events can prompt an earlier decision. Pawns may wait longer in large fights.");
            y += RowHeight + Gap;

            y = CheckRow(y, width, "Fight beside unsupported allies (experimental)",
                "Experimental. With this off, unsupported allies return the side to vanilla AI. Unsupported enemies always do.",
                ref s.AllowUncoveredAllies) + SectionGap;

            y = Caption(y, width, "REWARD DIALS");
            float cellWidth = (width - LabelWidth - 2f * Gap) / 3f;
            using (new TextBlock(TextAnchor.MiddleLeft))
            {
                for (int i = 0; i < RoleNames.Length; i++)
                    Widgets.Label(new Rect(LabelWidth + i * (cellWidth + Gap) + 6f, y, cellWidth, 24f), RoleNames[i]);
            }
            y += 26f;

            RewardDials attacker = RewardDials.TrainerDefault(TeamRole.Attacker);
            RewardDials defender = RewardDials.TrainerDefault(TeamRole.Defender);
            RewardDials skirmisher = RewardDials.TrainerDefault(TeamRole.Skirmisher);
            Widgets.Label(new Rect(0f, y + 4f, LabelWidth, RowHeight - 4f), "Value of lives");
            TooltipHandler.TipRegion(new Rect(0f, y, LabelWidth, RowHeight), "How much this role values keeping its fighters alive.");
            Dial(0, y, cellWidth, ref s.AttackerValueOfLives, attacker.ValueOfLives);
            Dial(1, y, cellWidth, ref s.DefenderValueOfLives, defender.ValueOfLives);
            Dial(2, y, cellWidth, ref s.SkirmisherValueOfLives, skirmisher.ValueOfLives);
            y += RowHeight;
            Widgets.Label(new Rect(0f, y + 4f, LabelWidth, RowHeight - 4f), "Base protection weight");
            TooltipHandler.TipRegion(new Rect(0f, y, LabelWidth, RowHeight), "How much this role values preventing damage to the base.");
            Dial(0, y, cellWidth, ref s.AttackerBaseProtectionWeight, attacker.BaseProtectionWeight);
            Dial(1, y, cellWidth, ref s.DefenderBaseProtectionWeight, defender.BaseProtectionWeight);
            Dial(2, y, cellWidth, ref s.SkirmisherBaseProtectionWeight, skirmisher.BaseProtectionWeight);
            y += RowHeight;
            Widgets.Label(new Rect(0f, y + 4f, LabelWidth, RowHeight - 4f), "Spite weight");
            TooltipHandler.TipRegion(new Rect(0f, y, LabelWidth, RowHeight), "How much this role values inflicting losses on the opposing side.");
            Dial(0, y, cellWidth, ref s.AttackerSpiteWeight, attacker.SpiteWeight);
            Dial(1, y, cellWidth, ref s.DefenderSpiteWeight, defender.SpiteWeight);
            Dial(2, y, cellWidth, ref s.SkirmisherSpiteWeight, skirmisher.SpiteWeight);
            y += RowHeight + 6f;

            if (Widgets.ButtonText(new Rect(0f, y, 170f, RowHeight), "Reset reward dials"))
                ResetDials(s);
            return y + RowHeight + Gap;
        }

        private static float DrawModel(float width, BrainSettings s)
        {
            float y = 0f;
            if (CeDetector.Listed && !CeDetector.CodeLoaded)
                y = Line(y, width, "Combat Extended is enabled, but its combat code failed to load.", Skin.Amber) + 6f;
            y = Line(y, width, ModelHost.Status, ModelHost.Model == null || ModelHost.StoodIn ? Skin.Amber : Skin.Soft) + 6f;
            if (Widgets.ButtonText(new Rect(0f, y, 170f, RowHeight), "Reload model"))
            {
                ModelHost.Reload();
                BrainDirector.ApplySettingsNow();
            }
            y += RowHeight + SectionGap;

            y = Caption(y, width, "OVERLAYS");
            y = CheckRow(y, width, "Debug overlay", "Show each driven pawn's last action and a line to its target.", ref s.DebugOverlay);
            y = CheckRow(y, width, "Budget overlay", "Show the brain's cost per tick.", ref s.BudgetReadout);
            y += SectionGap;

            y = Caption(y, width, "COMBAT REPLAYS");
            bool wasRecording = s.RecordCombatReplays;
            y = CheckRow(y, width, "Record combat replays locally", "Save replays locally.", ref s.RecordCombatReplays);
            if (wasRecording && !s.RecordCombatReplays)
                LiveCombatReplay.FinishAll("recording_disabled");
            if (s.RecordCombatReplays)
            {
                y = Line(y, width, LiveCombatReplay.DirectoryPath, Skin.Soft) + 4f;
                y = CheckRow(y, width, "Include decision observation checksums",
                    "Record a checksum of the brain's observation and masks at each model decision.", ref s.ReplayObservationChecksums);
            }

            if (Prefs.DevMode)
            {
                y = Caption(y + SectionGap, width, "DEVELOPER");
                y = CheckRow(y, width, "Use scripted AI for this session",
                    "Test with a rule that attacks or approaches the closest enemy.",
                    ref s.DebugDecisionSource);
                if (Widgets.ButtonText(new Rect(0f, y + 4f, 220f, RowHeight), "Log coverage report"))
                    Log.Message(Coverage.Report());
                y += RowHeight + 4f;
            }
            return y + Gap;
        }

        /// <summary>A section heading; returns the y below it.</summary>
        private static float Caption(float y, float width, string text)
        {
            Skin.Caption(new Rect(0f, y, width, 20f), text);
            return y + CaptionHeight;
        }

        private static void ToggleRow(Rect row, ref bool on)
        {
            Widgets.DrawHighlightIfMouseover(row);
            if (Widgets.ButtonInvisible(row))
                on = !on;
            Widgets.CheckboxDraw(row.x + 10f, row.y + 10f, on, false);
        }

        private static float SeatRow(float y, float width, string name, string note, ref bool on, bool shaded)
        {
            float noteWidth = width - 248f;
            float height = Mathf.Max(44f, Text.CalcHeight(note, noteWidth) + 10f);
            var row = new Rect(0f, y, width, height);
            if (shaded)
                Widgets.DrawLightHighlight(row);
            ToggleRow(row, ref on);
            using (new TextBlock(TextAnchor.MiddleLeft))
                Widgets.Label(new Rect(48f, y, 186f, height), name);
            using (new TextBlock(TextAnchor.MiddleLeft, Skin.Soft))
                Widgets.Label(new Rect(240f, y, noteWidth, height), note);
            return row.yMax;
        }

        /// <summary>Draws a tier selector and returns the y below.</summary>
        private static float TierRow(float y, float width, string label, ref TierChoice choice, float? threatScale)
        {
            Widgets.Label(new Rect(0f, y + 4f, LabelWidth, RowHeight - 4f), label);
            int current = Array.IndexOf(Tiers, choice);
            int chosen = Skin.Segmented(new Rect(LabelWidth, y, width - LabelWidth, 36f), TierNames, current);
            if (chosen != current)
                choice = Tiers[chosen];
            string tip = choice == TierChoice.FollowDifficulty && !threatScale.HasValue
                ? "Auto follows the difficulty of the loaded colony." : TierSummary(choice, threatScale ?? 1f);
            TooltipHandler.TipRegion(new Rect(0f, y, width, 36f), tip);
            return y + 43f;
        }

        /// <summary>Draws a checkbox and returns the y below.</summary>
        private static float CheckRow(float y, float width, string label, string detail, ref bool on)
        {
            var row = new Rect(0f, y, width, RowHeight);
            Widgets.DrawHighlightIfMouseover(row);
            Widgets.CheckboxLabeled(row, label, ref on);
            TooltipHandler.TipRegion(row, detail);
            return row.yMax + 4f;
        }

        /// <summary>A label and its slider; returns the slider's value. The caller writes the value with ValueLabel.</summary>
        private static float SliderRow(float y, float width, string label, float value, float min, float max)
        {
            Widgets.Label(new Rect(0f, y + 4f, LabelWidth, RowHeight - 4f), label);
            return Widgets.HorizontalSlider(new Rect(LabelWidth, y + 9f, width - LabelWidth - ValueWidth - Gap, 22f), value, min, max);
        }

        private static void ValueLabel(float y, float width, string text)
        {
            using (new TextBlock(TextAnchor.MiddleRight))
                Widgets.Label(new Rect(width - ValueWidth, y, ValueWidth, RowHeight), text);
        }

        /// <summary>One reward dial of the grid: its slider and its value, amber once it is off the trainer's default.</summary>
        private static void Dial(int column, float y, float cellWidth, ref float value, float trainerDefault)
        {
            float x = LabelWidth + column * (cellWidth + Gap);
            value = Hundredths(Widgets.HorizontalSlider(new Rect(x, y + 9f, cellWidth - 52f, 22f), value, 0f, 1f));
            using (new TextBlock(TextAnchor.MiddleRight, Mathf.Abs(value - trainerDefault) < 0.005f ? Color.white : Skin.Amber))
                Widgets.Label(new Rect(x + cellWidth - 48f, y, 44f, RowHeight), Two(value));
        }

        /// <summary>Text wrapped to the width in a colour; returns the y below it.</summary>
        private static float Line(float y, float width, string text, Color color)
        {
            using (new TextBlock(color))
            {
                float height = Text.CalcHeight(text, width);
                Widgets.Label(new Rect(0f, y, width, height), text);
                return y + height;
            }
        }

        private static void ResetDials(BrainSettings s)
        {
            RewardDials attacker = RewardDials.TrainerDefault(TeamRole.Attacker);
            RewardDials defender = RewardDials.TrainerDefault(TeamRole.Defender);
            RewardDials skirmisher = RewardDials.TrainerDefault(TeamRole.Skirmisher);
            s.AttackerValueOfLives = attacker.ValueOfLives;
            s.AttackerBaseProtectionWeight = attacker.BaseProtectionWeight;
            s.AttackerSpiteWeight = attacker.SpiteWeight;
            s.DefenderValueOfLives = defender.ValueOfLives;
            s.DefenderBaseProtectionWeight = defender.BaseProtectionWeight;
            s.DefenderSpiteWeight = defender.SpiteWeight;
            s.SkirmisherValueOfLives = skirmisher.ValueOfLives;
            s.SkirmisherBaseProtectionWeight = skirmisher.BaseProtectionWeight;
            s.SkirmisherSpiteWeight = skirmisher.SpiteWeight;
        }

        private static float Hundredths(float value) => Mathf.Round(value * 100f) / 100f;

        private static string Two(float value) => value.ToString("0.00", CultureInfo.InvariantCulture);

        private static string TierSummary(TierChoice choice, float threatScale)
        {
            TierSettings tier = TierSettings.Resolve(choice, threatScale);
            return (choice == TierChoice.FollowDifficulty ? "Now " + tier.Name + ": " : "")
                   + "reaction " + tier.ReactionTicks + " ticks, " + tier.MaxEnemies + " enemies and " + tier.MaxCandidates + " cells considered, noise "
                   + tier.ExecutionNoise.ToString("0.##", CultureInfo.InvariantCulture) + ", switches after " + tier.MinSwitchTicks + " ticks";
        }
    }
}
