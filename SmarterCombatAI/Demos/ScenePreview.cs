using System;
using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Interface;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Demos
{
    /// <summary>Caches a small map of each demo and draws its starting positions.</summary>
    [StaticConstructorOnStartup]
    internal sealed class ScenePreview
    {
        internal const float Height = 224f;
        private const float Pad = 10f;
        private const float LegendWidth = 118f;
        private static readonly Dictionary<DemoScene, ScenePreview> Made = new Dictionary<DemoScene, ScenePreview>();

        private static Color32 Colour(PreviewCell cell) => cell switch
        {
            PreviewCell.Soil => new(112, 95, 67, 255),
            PreviewCell.Sand => new(212, 179, 117, 255),
            PreviewCell.RichSoil => new(78, 60, 43, 255),
            PreviewCell.Gravel => new(134, 126, 114, 255),
            PreviewCell.Floor => new(166, 161, 143, 255),
            PreviewCell.WoodFloor => new(181, 130, 80, 255),
            PreviewCell.LightFloor => new(184, 201, 206, 255),
            PreviewCell.ShallowWater => new(75, 151, 169, 255),
            PreviewCell.DeepWater => new(33, 78, 119, 255),
            PreviewCell.Grass => new(123, 139, 79, 255),
            PreviewCell.Marsh => new(81, 102, 67, 255),
            PreviewCell.Dirt => new(158, 123, 82, 255),
            PreviewCell.Ice => new(156, 217, 235, 255),
            PreviewCell.Basalt => new(74, 65, 70, 255),
            PreviewCell.Lava => new(235, 87, 36, 255),
            PreviewCell.Space => new(10, 17, 33, 255),
            PreviewCell.Deck => new(85, 109, 130, 255),
            PreviewCell.Bridge => new(230, 184, 120, 255),
            PreviewCell.Gold => new(239, 191, 64, 255),
            PreviewCell.Slate => new(104, 112, 124, 255),
            PreviewCell.Conduit => new(236, 144, 54, 255),
            PreviewCell.Crop => new(162, 196, 91, 255),
            PreviewCell.Tree => new(44, 91, 52, 255),
            PreviewCell.Cover => new(202, 176, 124, 255),
            PreviewCell.Trap => new(209, 38, 46, 255),
            PreviewCell.Turret => new(246, 78, 56, 255),
            PreviewCell.Door => new(219, 162, 86, 255),
            PreviewCell.Rock => new(63, 59, 55, 255),
            PreviewCell.Wall => new(28, 32, 36, 255),
            _ => throw new ArgumentOutOfRangeException(nameof(cell)),
        };
        private static readonly Texture2D DotTexture = MakeDot();

        private readonly Texture2D map;
        private readonly string size;
        private readonly List<BlueprintCell> defenders = new List<BlueprintCell>();
        private readonly List<BlueprintCell> attackers = new List<BlueprintCell>();
        private int shownSquadSize;

        private ScenePreview(int width, int height, PreviewCell[] cells)
        {
            size = "SCADemoMapSize".Translate(width, height);
            map = new Texture2D(width, height, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
            };
            var pixels = new Color32[cells.Length];
            for (int i = 0; i < cells.Length; i++)
                pixels[i] = Colour(cells[i]);
            map.SetPixels32(pixels);
            map.Apply(false, true);
        }

        internal static ScenePreview For(DemoScene scene)
        {
            if (Made.TryGetValue(scene, out ScenePreview preview))
                return preview;

            if (scene.UsesBlueprint)
            {
                DemoMapBlueprint blueprint = scene.Layout;
                PreviewCell[] cells = DemoMapPreview.Cells(blueprint);
                var layout = new DemoPreviewLayout(new CellRect(0, 0, blueprint.Width, blueprint.Height), cells);
                foreach (BlueprintThing thing in blueprint.Things)
                {
                    ThingDef def = DemoTerrain.ResolveThingDef(thing.DefName);
                    if (def?.category == ThingCategory.Building)
                        layout.AddThing(new IntVec3(thing.X, 0, thing.Z), def, new Rot4(thing.Rot));
                }
                preview = new ScenePreview(blueprint.Width, blueprint.Height, cells);
                preview.AddBlueprintStarts(scene, blueprint);
            }
            else
            {
                DemoPreviewLayout layout;
                if (scene.UsesPrefab)
                {
                    PrefabDef prefab = DefDatabase<PrefabDef>.GetNamedSilentFail(scene.prefab);
                    if (prefab == null)
                        return null;
                    layout = DemoPreviewLayout.ForPrefab(prefab);
                }
                else
                {
                    layout = DemoTerrain.PreviewArena(scene.arena);
                }
                preview = new ScenePreview(layout.Bounds.Width, layout.Bounds.Height, layout.Cells);
            }

            Made.Add(scene, preview);
            return preview;
        }

        private void AddBlueprintStarts(DemoScene scene, DemoMapBlueprint blueprint)
        {
            bool[] starts = DemoTeams.SpawnableCells(blueprint);
            bool Clear(IntVec3 cell)
            {
                if (cell.x < 0 || cell.z < 0 || cell.x >= blueprint.Width || cell.z >= blueprint.Height)
                    return !blueprint.InVacuum && blueprint.AttackerEdges.Count == 0 && cell.x == -2;
                return starts[cell.z * blueprint.Width + cell.x];
            }

            void Add(List<BlueprintCell> positions, bool attacks, string edge)
            {
                int count = attacks && scene.IsManhunter ? 1 : DemoTeams.TeamSize(scene.arena, attacks);
                foreach (IntVec3 cell in DemoTeams.BlueprintStarts(blueprint, IntVec3.Zero, attacks, count, edge, Clear))
                    positions.Add(new BlueprintCell(cell.x, cell.z));
            }

            Add(defenders, false, null);
            if (blueprint.AttackerEdges.Count == 0)
                Add(attackers, true, "west");
            foreach (string edge in blueprint.AttackerEdges)
                Add(attackers, true, edge);
        }

        internal void Draw(Rect band, DemoScene scene, int squadSize, bool expanded = false)
        {
            if (!scene.UsesBlueprint && !scene.UsesPrefab && shownSquadSize != squadSize)
            {
                shownSquadSize = squadSize;
                FillStartingPositions(attackers, scene, squadSize, true);
                FillStartingPositions(defenders, scene, squadSize, false);
            }

            Widgets.DrawBoxSolid(band, Skin.Card);
            // RimWorld's learning helper can cover the right edge of either preview.
            float legendLeft = band.x + Pad;
            float mapLeft = legendLeft + LegendWidth + Pad;
            float mapWidth = band.xMax - Pad - mapLeft;
            float mapHeight = band.height - Pad * 2f;
            float margin = scene.Layout?.AttackerEdges.Count == 0 ? DemoMapBlueprint.ArenaMargin : 0f;
            float scale = Mathf.Min(mapWidth / (map.width + margin), mapHeight / map.height);
            if (scale >= 2f)
                scale = Mathf.Floor(scale);
            var drawn = new Rect(mapLeft + (mapWidth - (map.width - margin) * scale) / 2f,
                band.y + Pad + (mapHeight - map.height * scale) / 2f, map.width * scale, map.height * scale);
            GUI.DrawTexture(drawn, map);

            float spot = Mathf.Max(expanded ? 7f : 4.5f, scale + 2f);
            Dots(drawn, scale, spot, attackers, DemoScene.AttackerColor);
            Dots(drawn, scale, spot, defenders, DemoScene.DefenderColor);

            Skin.Caption(new Rect(legendLeft, band.y + Pad, LegendWidth, 22f), size);
            using (new TextBlock(GameFont.Small, TextAnchor.MiddleLeft, false))
            {
                if (attackers.Count > 0)
                    Key(legendLeft, band.y + Pad + 32f, LegendWidth, DemoScene.AttackerColor,
                        scene.Layout?.AttackerEdges.Count > 1 ? "SCADemoEntryOptions".Translate() : "SCAAttackers".Translate());
                if (defenders.Count > 0)
                    Key(legendLeft, band.y + Pad + 54f, LegendWidth, DemoScene.DefenderColor, "SCADefenders".Translate());
            }
            if (!expanded && (Widgets.ButtonText(LegendButton(band), "SCADemoEnlarge".Translate())
                || Widgets.ButtonInvisible(drawn)))
                Find.WindowStack.Add(new MapWindow(this, scene, squadSize));
        }

        private static Rect LegendButton(Rect band) =>
            new Rect(band.x + Pad, band.yMax - Pad - 32f, LegendWidth, 32f);

        private sealed class MapWindow : Window
        {
            private readonly ScenePreview preview;
            private readonly DemoScene scene;
            private readonly int squadSize;

            internal MapWindow(ScenePreview preview, DemoScene scene, int squadSize)
            {
                this.preview = preview;
                this.scene = scene;
                this.squadSize = squadSize;
                doCloseX = true;
                closeOnClickedOutside = true;
                absorbInputAroundWindow = true;
            }

            public override Vector2 InitialSize => new Vector2(UI.screenWidth - 40f, UI.screenHeight - 40f);

            public override void DoWindowContents(Rect area)
            {
                using (new TextBlock(GameFont.Medium))
                    Widgets.Label(new Rect(0f, 0f, area.width - 42f, 36f), scene.Title);
                var band = new Rect(0f, 46f, area.width, area.height - 46f);
                preview.Draw(band, scene, squadSize, expanded: true);
                if (Widgets.ButtonText(LegendButton(band), CloseButtonText))
                    Close();
            }
        }

        private void FillStartingPositions(List<BlueprintCell> side, DemoScene scene, int squadSize, bool attacks)
        {
            side.Clear();
            int count = scene.arena == DemoArena.Crucible ? squadSize
                : attacks && scene.IsManhunter ? 1 : DemoTeams.TeamSize(scene.arena, attacks);
            for (int i = 0; i < count; i++)
            {
                IntVec3 offset = DemoTeams.SpawnOffset(scene.arena, attacks, i, count);
                side.Add(new BlueprintCell(map.width / 2 + offset.x, map.height / 2 + offset.z));
            }
        }

        private static void Key(float x, float y, float width, Color color, string label)
        {
            Dot(new Vector2(x + 6f, y + 11f), 10f, color);
            Widgets.Label(new Rect(x + 20f, y, width - 20f, 22f), label);
        }

        private static void Dots(Rect drawn, float scale, float spot, List<BlueprintCell> cells, Color color)
        {
            foreach (BlueprintCell cell in cells)
                Dot(new Vector2(drawn.x + (cell.X + 0.5f) * scale, drawn.yMax - (cell.Z + 0.5f) * scale), spot, color);
        }

        private static void Dot(Vector2 center, float spot, Color color)
        {
            Color before = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(new Rect(center.x - spot / 2f, center.y - spot / 2f, spot, spot), DotTexture);
            GUI.color = before;
        }

        /// <summary>A white disc with a dark rim, so a dot shows on light floor and on dark rock alike.</summary>
        private static Texture2D MakeDot()
        {
            const int side = 32;
            var texture = new Texture2D(side, side, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var pixels = new Color32[side * side];
            for (int i = 0; i < pixels.Length; i++)
            {
                float dx = i % side + 0.5f - side / 2f;
                float dy = i / side + 0.5f - side / 2f;
                float reach = Mathf.Sqrt(dx * dx + dy * dy) / (side / 2f);
                byte shade = reach < 0.7f ? (byte)255 : (byte)20;
                byte alpha = (byte)(255f * Mathf.Clamp01((1f - reach) * side / 2f));
                pixels[i] = new Color32(shade, shade, shade, alpha);
            }
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            return texture;
        }
    }
}
