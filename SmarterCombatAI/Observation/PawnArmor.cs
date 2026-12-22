using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Replay;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>A pawn's overall armor per category (ITab_Pawn_Gear.TryDrawOverallArmor).</summary>
    public struct ArmorRatings
    {
        public float Sharp;
        public float Blunt;
        public float Heat;

        public float Of(StatDef stat)
        {
            if (stat == StatDefOf.ArmorRating_Sharp)
            {
                return Sharp;
            }

            if (stat == StatDefOf.ArmorRating_Blunt)
            {
                return Blunt;
            }

            return stat == StatDefOf.ArmorRating_Heat ? Heat : 0f;
        }
    }

    /// <summary>RimWorld's Gear tab calculation, evaluated for three damage types together.</summary>
    internal static class PawnArmor
    {
        private const int MaxCachedItems = 2048;
        private const int MaxStackParts = 128;
        private static readonly Dictionary<(BodyDef Body, ThingDef Apparel), int[]> Coverage = new();
        private static readonly Dictionary<int, CachedLayer> ApparelStats = new(256);

        // A layer stores the fraction left unblocked, so overlapping layers multiply.
        internal struct Layer
        {
            public float Sharp;
            public float Blunt;
            public float Heat;
        }

        private readonly record struct CachedLayer(int Tick, ItemCondition Item, Layer Layer);

        internal static void Clear() => ApparelStats.Clear();

        private static float Unblocked(Thing thing, StatDef stat) => 1f - Mathf.Clamp01(thing.GetStatValue(stat) / 2f);

        internal static Layer Natural(Pawn pawn) => Read(pawn);

        private static Layer Read(Thing thing) => new Layer
        {
            Sharp = Unblocked(thing, StatDefOf.ArmorRating_Sharp),
            Blunt = Unblocked(thing, StatDefOf.ArmorRating_Blunt),
            Heat = Unblocked(thing, StatDefOf.ArmorRating_Heat),
        };

        private static Layer ForApparel(Apparel item, int tick)
        {
            if (LiveCombatReplay.Enabled || item.thingIDNumber < 0)
            {
                return Read(item);
            }

            ItemCondition condition = ItemCondition.Of(item);
            if (ApparelStats.TryGetValue(condition.Id, out CachedLayer cached)
                && cached.Item == condition && tick >= cached.Tick && tick - cached.Tick < PawnStatsCache.MaxAgeTicks)
            {
                return cached.Layer;
            }

            if (ApparelStats.Count >= MaxCachedItems)
            {
                ApparelStats.Clear();
            }
            Layer layer = Read(item);
            ApparelStats[condition.Id] = new CachedLayer(tick, condition, layer);
            return layer;
        }

        private static int[] CoveredParts(BodyDef body, ThingDef apparel)
        {
            var key = (body, apparel);
            if (Coverage.TryGetValue(key, out int[] indices))
            {
                return indices;
            }

            var covered = new List<int>();
            List<BodyPartRecord> parts = body.AllParts;
            for (int i = 0; i < parts.Count; i++)
            {
                if (apparel.apparel.CoversBodyPart(parts[i]))
                {
                    covered.Add(i);
                }
            }

            indices = covered.ToArray();
            Coverage.Add(key, indices);
            return indices;
        }

        internal static ArmorRatings Calculate(Pawn pawn, IReadOnlyList<Apparel> worn, in Layer natural)
        {
            BodyDef body = pawn.RaceProps.body;
            List<BodyPartRecord> parts = body.AllParts;
            Span<Layer> unblocked = parts.Count <= MaxStackParts ? stackalloc Layer[parts.Count] : new Layer[parts.Count];
            unblocked.Fill(natural);

            if (worn != null && worn.Count > 0)
            {
                int tick = Find.TickManager?.TicksGame ?? 0;
                for (int i = 0; i < worn.Count; i++)
                {
                    Apparel item = worn[i];
                    int[] covered = CoveredParts(body, item.def);
                    if (covered.Length == 0)
                    {
                        continue;
                    }

                    Layer layer = ForApparel(item, tick);
                    foreach (int index in covered)
                    {
                        ref Layer part = ref unblocked[index];
                        part.Sharp *= layer.Sharp;
                        part.Blunt *= layer.Blunt;
                        part.Heat *= layer.Heat;
                    }
                }
            }

            var total = new ArmorRatings();
            for (int i = 0; i < parts.Count; i++)
            {
                float coverage = parts[i].coverageAbs;
                total.Sharp += coverage * (1f - unblocked[i].Sharp);
                total.Blunt += coverage * (1f - unblocked[i].Blunt);
                total.Heat += coverage * (1f - unblocked[i].Heat);
            }

            return new ArmorRatings
            {
                Sharp = Rating(total.Sharp),
                Blunt = Rating(total.Blunt),
                Heat = Rating(total.Heat),
            };
        }

        // The public single-stat query also accepts stats defined by other mods.
        internal static float SingleStat(Pawn pawn, StatDef stat, IReadOnlyList<Apparel> worn)
        {
            BodyDef body = pawn.RaceProps.body;
            List<BodyPartRecord> parts = body.AllParts;
            Span<float> unblocked = parts.Count <= MaxStackParts ? stackalloc float[parts.Count] : new float[parts.Count];
            unblocked.Fill(Unblocked(pawn, stat));

            if (worn != null)
            {
                for (int i = 0; i < worn.Count; i++)
                {
                    Apparel item = worn[i];
                    int[] covered = CoveredParts(body, item.def);
                    if (covered.Length == 0)
                    {
                        continue;
                    }

                    float factor = Unblocked(item, stat);
                    foreach (int index in covered)
                    {
                        unblocked[index] *= factor;
                    }
                }
            }

            float total = 0f;
            for (int i = 0; i < parts.Count; i++)
            {
                total += parts[i].coverageAbs * (1f - unblocked[i]);
            }
            return Rating(total);
        }

        private static float Rating(float coverage) => Mathf.Clamp(coverage * 2f, 0f, 2f);
    }
}
