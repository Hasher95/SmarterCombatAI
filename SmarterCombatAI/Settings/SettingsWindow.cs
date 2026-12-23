using System;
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
        private const float SliderHeight = 22f;
        private const float SliderTop = 9f;
        private const float TierHeight = 36f;
        private const float SeatLabelLeft = 48f;
        private const float SeatDetailLeft = 240f;
        private const int MemoryStep = GenTicks.TicksPerRealSecond / 2;

        private static readonly string[] Pages =
            { "SCAGeneral".Translate(), "SCATuning".Translate(), "SCAModelDiagnostics".Translate() };
        private static readonly TierChoice[] Tiers =
            { TierChoice.FollowDifficulty, TierChoice.Low, TierChoice.Medium, TierChoice.High, TierChoice.Unshackled };
        private static readonly string[] TierNames =
        {
            "SCAAuto".Translate(),
            TacticalLabels.TierName(TierPreset.Low),
            TacticalLabels.TierName(TierPreset.Medium),
            TacticalLabels.TierName(TierPreset.High),
            TacticalLabels.TierName(TierPreset.Unshackled)
        };
        private static readonly string[] RoleNames =
            { "SCAAttackers".Translate(), "SCADefenders".Translate(), "SCASkirmishers".Translate() };
        private static readonly Vector2[] scrolls = new Vector2[Pages.Length];
        private static readonly float[] heights = new float[Pages.Length];
        private static int page;

        public static void Draw(Rect inRect, BrainSettings s)
        {
            Widgets.BeginGroup(inRect);
            float width = inRect.width;
            DrawHeader(new Rect(0f, 0f, width, HeaderHeight), s);
            page = Skin.Segmented(new Rect(0f, HeaderHeight + Gap, width, PageBarHeight), Pages, page);

            float top = HeaderHeight + Gap + PageBarHeight + Gap;
            var body = new Rect(0f, top, width, inRect.height - top);
            float viewWidth = width - (heights[page] > body.height ? GenUI.ScrollBarWidth : 0f);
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

            const float inset = 16f;
            const float buttonWidth = 180f;
            float labelOffset = Widgets.CheckboxSize + Gap;
            var demo = new Rect(rect.xMax - inset - buttonWidth, rect.center.y - PageBarHeight / 2f, buttonWidth, PageBarHeight);
            var master = new Rect(rect.x + inset, rect.y, demo.x - rect.x - inset - Gap, rect.height);
            Widgets.DrawHighlightIfMouseover(master);
            if (Widgets.ButtonInvisible(master))
            {
                s.Enabled = !s.Enabled;
                BrainDirector.ApplySettingsNow();
            }
            Widgets.CheckboxDraw(master.x, master.center.y - Widgets.CheckboxSize / 2f, s.Enabled, false);
            using (new TextBlock(GameFont.Medium, TextAnchor.MiddleLeft))
                Widgets.Label(new Rect(master.x + labelOffset, master.y + 3f, master.width - labelOffset, 32f), "SCACombatBrain".Translate());
            bool warning = ModelHost.Model == null || ModelHost.StoodIn;
            var model = new Rect(master.x + labelOffset, master.y + 31f, master.width - labelOffset, 25f);
            using (new TextBlock(GameFont.Small, TextAnchor.MiddleLeft, false, warning ? Skin.Amber : Skin.Teal))
                Widgets.Label(model, ModelHost.LoadSummary.Truncate(model.width));
            TooltipHandler.TipRegion(master, ModelHost.Status);
            if (Widgets.ButtonText(demo, "SCADemoScenes".Translate()))
                DemoMenu.Open();
        }

        private static float DrawGeneral(float width, BrainSettings s)
        {
            using (new TextBlock(GameFont.Medium))
                Widgets.Label(new Rect(0f, 0f, width, 35f), "SCAWhoUsesBrain".Translate());
            float y = SeatRow(39f, width, "SCARaiders".Translate(), "SCARaidersHint".Translate(), ref s.SeatRaiders, true);
            y = SeatRow(y, width, "SCAAllies".Translate(), "SCAAlliesHint".Translate(), ref s.SeatAllies, false);
            y = SeatRow(y, width, "SCAMechs".Translate(), "SCAMechsHint".Translate(), ref s.SeatMechanoids, true);
            bool colonistsWereEnabled = s.SeatColonists;
            y = SeatRow(y, width, "SCAColonists".Translate(), "SCAColonistsHint".Translate(), ref s.SeatColonists, false);
            bool wasAutoEquip = s.ColonistsAutoEquip;
            y = SeatRow(y, width, "SCAAutoEquip".Translate(), "SCAAutoEquipHint".Translate(), ref s.ColonistsAutoEquip, true);
            if ((colonistsWereEnabled && !s.SeatColonists) || (wasAutoEquip && !s.ColonistsAutoEquip))
                BrainDirector.ApplySettingsNow();
            y += Gap;
            Widgets.DrawBoxSolid(new Rect(0f, y, width, 1f), Skin.Track);
            y += Gap;
            using (new TextBlock(GameFont.Medium))
                Widgets.Label(new Rect(0f, y, 170f, 36f), "SCATacticalTier".Translate());
            string hint = "SCATacticalTierHint".Translate();
            float hintHeight = Mathf.Max(34f, Text.CalcHeight(hint, width - 180f));
            using (new TextBlock(TextAnchor.MiddleRight, Skin.Soft))
                Widgets.Label(new Rect(180f, y, width - 180f, hintHeight), hint);
            y += hintHeight + Gap;
            float? scale = Current.Game == null ? null : Find.Storyteller?.difficulty?.threatScale;
            if (scale.HasValue)
            {
                var preset = TierSettings.Resolve(TierChoice.FollowDifficulty, scale.Value).Preset;
                TierNames[0] = "SCAAutoTier".Translate(TacticalLabels.TierName(preset));
            }
            else
            {
                TierNames[0] = "SCAAuto".Translate();
            }
            y = TierRow(y, width, "SCAEnemies".Translate(), ref s.EnemyTier, scale);
            y = TierRow(y, width, "SCAColonistsAndAllies".Translate(), ref s.PlayerSideTier, scale);
            string skill = "SCASkillHint".Translate();
            float skillWidth = width - SeatLabelLeft - 6f;
            float height = Text.CalcHeight(skill, skillWidth) + 36f;
            var row = new Rect(0f, y, width, height);
            ToggleRow(row, ref s.ScaleHumanSkillWithStats);
            Widgets.Label(new Rect(SeatLabelLeft, y + 4f, skillWidth, 26f), "SCAScaleSkill".Translate());
            using (new TextBlock(Skin.Soft))
                Widgets.Label(new Rect(SeatLabelLeft, y + RowHeight, skillWidth, height - RowHeight), skill);
            return row.yMax + Gap;
        }

        private static float DrawTuning(float width, BrainSettings s)
        {
            float y = Caption(0f, width, "SCADecisionTiming".Translate());
            float memoryTicks = SliderRow(y, width, "SCAEngagementMemory".Translate(), s.EngagementMemoryTicks,
                GenTicks.TicksPerRealSecond, 60 * GenTicks.TicksPerRealSecond);
            s.EngagementMemoryTicks = Mathf.RoundToInt(memoryTicks / MemoryStep) * MemoryStep;
            DrawTicks(y, width, s.EngagementMemoryTicks);
            TooltipHandler.TipRegion(new Rect(0f, y, width, RowHeight), "SCAEngagementHint".Translate());
            y += RowHeight + Gap;

            y = CheckRow(y, width, "SCAFastNoThreatRelease".Translate(),
                "SCAFastNoThreatReleaseHint".Translate(),
                ref s.FastReleaseWhenNoThreats) + Gap;

            y = CheckRow(y, width, "SCAShelteredWork".Translate(),
                "SCAShelteredWorkHint".Translate(),
                ref s.AllowShelteredWork) + Gap;

            s.DecisionFloorTicks = Mathf.RoundToInt(SliderRow(y, width, "SCADecisionInterval".Translate(), s.DecisionFloorTicks, 6f, 2 * GenTicks.TicksPerRealSecond));
            DrawTicks(y, width, s.DecisionFloorTicks);
            TooltipHandler.TipRegion(new Rect(0f, y, width, RowHeight), "SCAIntervalHint".Translate());
            y += RowHeight + Gap;

            y = CheckRow(y, width, "SCAUnsupportedAllies".Translate(),
                "SCAUnsupportedAlliesHint".Translate(),
                ref s.AllowUncoveredAllies);
            y = CheckRow(y, width, "SCAUnsupportedEnemies".Translate(),
                "SCAUnsupportedEnemiesHint".Translate(),
                ref s.AllowUncoveredEnemies) + SectionGap;

            y = Caption(y, width, "SCARewardDials".Translate());
            float cellWidth = (width - LabelWidth - (RoleNames.Length - 1) * Gap) / RoleNames.Length;
            using (new TextBlock(TextAnchor.MiddleLeft))
            {
                for (int i = 0; i < RoleNames.Length; i++)
                    Widgets.Label(new Rect(LabelWidth + i * (cellWidth + Gap) + 6f, y, cellWidth, 24f), RoleNames[i]);
            }
            y += 26f;

            RewardDials attacker = RewardDials.TrainerDefault(TeamRole.Attacker);
            RewardDials defender = RewardDials.TrainerDefault(TeamRole.Defender);
            RewardDials skirmisher = RewardDials.TrainerDefault(TeamRole.Skirmisher);
            Widgets.Label(new Rect(0f, y + 4f, LabelWidth, RowHeight - 4f), "SCAValueLives".Translate());
            TooltipHandler.TipRegion(new Rect(0f, y, LabelWidth, RowHeight), "SCAValueLivesHint".Translate());
            Dial(0, y, cellWidth, ref s.AttackerValueOfLives, attacker.ValueOfLives);
            Dial(1, y, cellWidth, ref s.DefenderValueOfLives, defender.ValueOfLives);
            Dial(2, y, cellWidth, ref s.SkirmisherValueOfLives, skirmisher.ValueOfLives);
            y += RowHeight;
            Widgets.Label(new Rect(0f, y + 4f, LabelWidth, RowHeight - 4f), "SCABaseProtection".Translate());
            TooltipHandler.TipRegion(new Rect(0f, y, LabelWidth, RowHeight), "SCABaseProtectionHint".Translate());
            Dial(0, y, cellWidth, ref s.AttackerBaseProtectionWeight, attacker.BaseProtectionWeight);
            Dial(1, y, cellWidth, ref s.DefenderBaseProtectionWeight, defender.BaseProtectionWeight);
            Dial(2, y, cellWidth, ref s.SkirmisherBaseProtectionWeight, skirmisher.BaseProtectionWeight);
            y += RowHeight;
            Widgets.Label(new Rect(0f, y + 4f, LabelWidth, RowHeight - 4f), "SCASpite".Translate());
            TooltipHandler.TipRegion(new Rect(0f, y, LabelWidth, RowHeight), "SCASpiteHint".Translate());
            Dial(0, y, cellWidth, ref s.AttackerSpiteWeight, attacker.SpiteWeight);
            Dial(1, y, cellWidth, ref s.DefenderSpiteWeight, defender.SpiteWeight);
            Dial(2, y, cellWidth, ref s.SkirmisherSpiteWeight, skirmisher.SpiteWeight);
            y += RowHeight + 6f;

            if (Widgets.ButtonText(new Rect(0f, y, 170f, RowHeight), "SCAResetDials".Translate()))
                ResetDials(s);
            return y + RowHeight + Gap;
        }

        private static float DrawModel(float width, BrainSettings s)
        {
            float y = 0f;
            if (CeDetector.Listed && !CeDetector.CodeLoaded)
                y = Line(y, width, "SCACeLoadFailed".Translate(), Skin.Amber) + 6f;
            y = Line(y, width, ModelHost.Status, ModelHost.Model == null || ModelHost.StoodIn ? Skin.Amber : Skin.Soft) + 6f;
            if (Widgets.ButtonText(new Rect(0f, y, 170f, RowHeight), "SCAReloadModel".Translate()))
            {
                ModelHost.Reload();
                BrainDirector.ApplySettingsNow();
            }
            y += RowHeight + SectionGap;

            y = Caption(y, width, "SCAOverlays".Translate());
            y = CheckRow(y, width, "SCADebugOverlay".Translate(), "SCADebugHint".Translate(), ref s.DebugOverlay);
            y = CheckRow(y, width, "SCABudgetOverlay".Translate(), "SCABudgetHint".Translate(), ref s.BudgetReadout);
            y += SectionGap;

            y = Caption(y, width, "SCAReplays".Translate());
            bool wasRecording = s.RecordCombatReplays;
            y = CheckRow(y, width, "SCARecordReplays".Translate(), "SCARecordReplaysHint".Translate(), ref s.RecordCombatReplays);
            if (wasRecording && !s.RecordCombatReplays)
                LiveCombatReplay.FinishAll("recording_disabled");
            if (s.RecordCombatReplays)
            {
                y = Line(y, width, LiveCombatReplay.DirectoryPath, Skin.Soft) + 4f;
                y = CheckRow(y, width, "SCAChecksums".Translate(),
                    "SCAChecksumsHint".Translate(), ref s.ReplayObservationChecksums);
            }

            if (Prefs.DevMode)
            {
                y = Caption(y + SectionGap, width, "SCADeveloper".Translate());
                y = CheckRow(y, width, "SCAScriptedAI".Translate(),
                    "SCAScriptedAIHint".Translate(),
                    ref s.DebugDecisionSource);
                if (Widgets.ButtonText(new Rect(0f, y + 4f, 220f, RowHeight), "SCALogCoverage".Translate()))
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
            float noteWidth = width - SeatDetailLeft - 8f;
            float height = Mathf.Max(44f, Text.CalcHeight(note, noteWidth) + 10f);
            var row = new Rect(0f, y, width, height);
            if (shaded)
                Widgets.DrawLightHighlight(row);
            ToggleRow(row, ref on);
            using (new TextBlock(TextAnchor.MiddleLeft))
                Widgets.Label(new Rect(SeatLabelLeft, y, SeatDetailLeft - SeatLabelLeft - 6f, height), name);
            using (new TextBlock(TextAnchor.MiddleLeft, Skin.Soft))
                Widgets.Label(new Rect(SeatDetailLeft, y, noteWidth, height), note);
            return row.yMax;
        }

        /// <summary>Draws a tier selector and returns the y below.</summary>
        private static float TierRow(float y, float width, string label, ref TierChoice choice, float? threatScale)
        {
            Widgets.Label(new Rect(0f, y + 4f, LabelWidth, RowHeight - 4f), label);
            int current = Array.IndexOf(Tiers, choice);
            int chosen = Skin.Segmented(new Rect(LabelWidth, y, width - LabelWidth, TierHeight), TierNames, current);
            if (chosen != current)
                choice = Tiers[chosen];
            string tip = choice == TierChoice.FollowDifficulty && !threatScale.HasValue
                ? "SCAAutoHint".Translate() : TierSummary(choice, threatScale ?? 1f);
            TooltipHandler.TipRegion(new Rect(0f, y, width, TierHeight), tip);
            return y + TierHeight + 7f;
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

        /// <summary>A label and its slider; returns the slider's value. The caller writes the value with DrawTicks.</summary>
        private static float SliderRow(float y, float width, string label, float value, float min, float max)
        {
            Widgets.Label(new Rect(0f, y + 4f, LabelWidth, RowHeight - 4f), label);
            return Widgets.HorizontalSlider(new Rect(LabelWidth, y + SliderTop, width - LabelWidth - ValueWidth - Gap, SliderHeight), value, min, max);
        }

        private static void DrawTicks(float y, float width, int ticks)
        {
            string seconds = (ticks / (float)GenTicks.TicksPerRealSecond).ToString("0.##");
            string text = "SCATickDuration".Translate(ticks, seconds);
            using (new TextBlock(TextAnchor.MiddleRight))
                Widgets.Label(new Rect(width - ValueWidth, y, ValueWidth, RowHeight), text);
        }

        /// <summary>One reward dial of the grid: its slider and its value, amber once it is off the trainer's default.</summary>
        private static void Dial(int column, float y, float cellWidth, ref float value, float trainerDefault)
        {
            float x = LabelWidth + column * (cellWidth + Gap);
            value = Hundredths(Widgets.HorizontalSlider(new Rect(x, y + SliderTop, cellWidth - 52f, SliderHeight), value, 0f, 1f));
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

        private static string Two(float value) => value.ToString("0.00");

        private static string TierSummary(TierChoice choice, float threatScale)
        {
            TierSettings tier = TierSettings.Resolve(choice, threatScale);
            return "SCATierSummary".Translate(TacticalLabels.TierName(tier.Preset), tier.ReactionTicks,
                tier.MaxEnemies, tier.MaxCandidates, tier.ExecutionNoise.ToString("0.##"), tier.MinSwitchTicks);
        }
    }
}
