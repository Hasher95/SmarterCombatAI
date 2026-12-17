using System;
using System.Collections.Generic;

namespace SmarterCombatAI.Brain
{
    /// <summary>The inspected choices only. Legal destinations remain separate in the detailed view.</summary>
    internal sealed class TacticalSummary
    {
        internal readonly record struct Choice(string Description, bool Move, int Options, float Probability)
        {
            internal string Percent { get; } = TacticalSummary.Percent(Probability);
        }

        private readonly List<Choice> rows = new(4);
        internal int Count => rows.Count;
        internal Choice this[int index] => rows[index];
        internal void Clear() => rows.Clear();

        internal void Add(string description, float probability, bool move)
        {
            if (move)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    Choice row = rows[i];
                    if (row.Move && row.Description == description)
                    {
                        rows[i] = new Choice(description, true, row.Options + 1, row.Probability + probability);
                        return;
                    }
                }
            }
            rows.Add(new Choice(description, move, 1, probability));
        }

        internal static string Percent(float value) => value switch
        {
            > 0f and < 0.01f => "<1%",
            > 0.99f and < 1f => ">99%",
            _ => MathF.Round(value * 100f) + "%",
        };

        // The predictor sees the selected pawn's side. The demo HUD always puts attackers first.
        internal static float LeftChance(float chance, DemoSide? side) => side == DemoSide.Defenders ? 1f - chance : chance;
    }
}
