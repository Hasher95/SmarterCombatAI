using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Demos
{
    /// <summary>One fighter's row on the result screen, from the records the game keeps for every pawn.</summary>
    internal sealed class FighterLine
    {
        internal FighterLine(Pawn pawn)
        {
            Name = pawn.LabelShortCap;
            Standing = DemoMatch.IsStanding(pawn);
            State = pawn switch
            {
                { Dead: true } => "SCADead".Translate(),
                { Downed: true } => "SCADowned".Translate(),
                _ when Standing => "SCADemoStanding".Translate(),
                _ => "SCADemoGone".Translate(),
            };
            Kills = Record(pawn, RecordDefOf.Kills);
            Downs = Record(pawn, RecordDefOf.PawnsDowned);
            Shots = Record(pawn, RecordDefOf.ShotsFired);
            Dealt = Record(pawn, RecordDefOf.DamageDealt);
            Taken = Record(pawn, RecordDefOf.DamageTaken);
            KillsText = Kills.ToString();
            DealtText = Dealt.ToString();
            TakenText = Taken.ToString();
        }

        internal string Name { get; }
        internal string State { get; }
        internal bool Standing { get; }
        internal int Kills { get; }
        internal int Downs { get; }
        internal int Shots { get; }
        internal int Dealt { get; }
        internal int Taken { get; }
        internal string KillsText { get; }
        internal string DealtText { get; }
        internal string TakenText { get; }

        private static int Record(Pawn pawn, RecordDef record) =>
            pawn.records == null ? 0 : Mathf.RoundToInt(pawn.records.GetValue(record));
    }

    /// <summary>One side of a finished demo match: its fighters, hardest hitter first, and their totals.</summary>
    internal sealed class SideReport
    {
        internal SideReport(string label, DemoController controller, Color color, IReadOnlyList<Pawn> pawns)
        {
            Label = "SCADemoSideController".Translate(label, DemoHud.ControllerLabel(controller));
            Color = color;
            int standing = 0, kills = 0, downs = 0, shots = 0, dealt = 0, taken = 0;
            var fighters = new List<FighterLine>(pawns.Count);
            foreach (Pawn pawn in pawns)
            {
                var line = new FighterLine(pawn);
                fighters.Add(line);
                if (line.Standing)
                    standing++;
                kills += line.Kills;
                downs += line.Downs;
                shots += line.Shots;
                dealt += line.Dealt;
                taken += line.Taken;
            }

            fighters.Sort((a, b) => b.Dealt != a.Dealt ? b.Dealt.CompareTo(a.Dealt) : b.Kills.CompareTo(a.Kills));
            Fighters = fighters;
            Tally = "SCADemoTally".Translate(standing, pawns.Count);
            Totals = new[] { kills.ToString(), downs.ToString(), dealt.ToString(), taken.ToString(), shots.ToString() };
        }

        /// <summary>The headings of <see cref="Totals"/>, in order.</summary>
        internal static readonly string[] TotalLabels =
        {
            "SCADemoKills".Translate(), "SCADemoDowns".Translate(), "SCADemoDealt".Translate(),
            "SCADemoTaken".Translate(), "SCADemoShots".Translate(),
        };

        internal string Label { get; }
        internal Color Color { get; }
        internal IReadOnlyList<FighterLine> Fighters { get; }
        internal string Tally { get; }
        internal string[] Totals { get; }
    }

    /// <summary>What the result screen shows: the verdict and each side's tally, read once when the match ends.</summary>
    internal sealed class DemoReport
    {
        internal DemoReport(DemoMatch match, DemoOutcome outcome, string failure)
        {
            Scene = match.Scene;
            Options = match.Options;
            Outcome = outcome;
            Headline = outcome switch
            {
                DemoOutcome.AttackersWin => "SCADemoAttackersWin".Translate(),
                DemoOutcome.DefendersWin => "SCADemoDefendersWin".Translate(),
                DemoOutcome.AttackersRetreated => "SCADemoAttackersFled".Translate(),
                DemoOutcome.DefendersRetreated => "SCADemoDefendersFled".Translate(),
                DemoOutcome.Draw => "SCADemoDraw".Translate(),
                DemoOutcome.TimeLimit => "SCADemoTimeLimit".Translate(),
                _ => "SCADemoStopped".Translate(),
            };
            Failure = failure;
            BrainResult brain = DemoVerdict.Brain(outcome, Options.Attackers == DemoController.Sca, Options.Defenders == DemoController.Sca);
            var details = new List<string>();
            if (brain != BrainResult.None)
                details.Add(brain == BrainResult.Won ? "SCADemoBrainWon".Translate() : "SCADemoBrainLost".Translate());
            details.Add(Scene.Title);
            details.Add("SCADemoSeed".Translate(Options.Seed));
            if (Options.UsesSca)
                details.Add(DemoHud.TierLabel(Options.Tier));
            details.Add(DemoHud.Clock(match.ElapsedTicks) + " / " + DemoHud.Clock(match.TimeLimitTicks));
            Meta = string.Join("  ·  ", details);
            Attackers = new SideReport(match.AttackerLabel, Options.Attackers, DemoScene.AttackerColor, match.Attackers);
            Defenders = new SideReport("SCADefenders".Translate(), Options.Defenders, DemoScene.DefenderColor, match.Defenders);
        }

        internal DemoScene Scene { get; }
        internal DemoOptions Options { get; }
        internal DemoOutcome Outcome { get; }
        internal string Headline { get; }

        /// <summary>Why the model stopped, for a match that ended that way; otherwise null.</summary>
        internal string Failure { get; }
        internal string Meta { get; }
        internal SideReport Attackers { get; }
        internal SideReport Defenders { get; }
    }
}
