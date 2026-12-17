using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RimWorld;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Control;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Demos
{
    public enum DemoArena { Duel, Crossfire, Crucible, Compound, MechAssault, Mechanitors, Interior, PowerGrid, Blueprint, Prefab, Manhunter }

    public enum DemoCategory { Core, Manhunter, PowerGrid, Blueprint, Odyssey, Fortress, Armory, Orbital, Outpost, Gravship, Imported }

    public sealed class DemoScene : Def
    {
        internal static readonly Color AttackerColor = new Color(0.36f, 0.82f, 0.78f);
        internal static readonly Color DefenderColor = new Color(0.98f, 0.72f, 0.42f);

        public DemoArena arena;
        public DemoCategory category = DemoCategory.Core;
        public string blueprint;
        public string prefab;
        public string animalKind;
        public float animalPoints = 1200f;
        [MustTranslate]
        public string teams;
        public bool requiresBiotech;
        public bool requiresOdyssey;
        public bool requiresCE;

        private static IReadOnlyList<DemoScene> scenes;
        private static Task<IReadOnlyList<DemoMapLibrary.Entry>> localMaps;
        private DemoMapBlueprint layout;

        internal string MissingRequirement => requiresBiotech && !ModsConfig.BiotechActive ? "Biotech"
            : requiresOdyssey && !ModsConfig.OdysseyActive ? "Odyssey"
            : requiresCE && !CeDetector.CodeLoaded ? "Combat Extended" : null;

        internal bool IsMap => arena is DemoArena.PowerGrid or DemoArena.Blueprint;
        internal DemoMapBlueprint Layout => UsesBlueprint ? layout ??= DemoMapBlueprint.LoadEmbedded(blueprint) : null;

        internal string Title => LabelCap.ToString();
        internal bool UsesBlueprint => IsMap || (IsManhunter && !string.IsNullOrEmpty(blueprint));
        internal bool UsesPrefab => arena == DemoArena.Prefab;
        internal bool IsManhunter => arena == DemoArena.Manhunter;
        internal bool IsRaid => IsMap || UsesPrefab || IsManhunter ||
            arena is DemoArena.Compound or DemoArena.MechAssault or DemoArena.Interior;

        internal static IReadOnlyList<DemoScene> Scenes => scenes ??= LoadScenes();

        internal static void PrepareLocalMaps()
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SmarterCombatAI", "DemoMaps");
            // Large local collections can take seconds to parse. Only game-free data is built off thread.
            if (Directory.Exists(directory))
                localMaps = Task.Run(() => DemoMapLibrary.Read(directory, error => Log.Warning("[SCA] " + error)));
        }

        private static List<DemoScene> LoadScenes()
        {
            var result = new List<DemoScene>(DefDatabase<DemoScene>.AllDefsListForReading);
            if (localMaps == null)
                return result;
            foreach (DemoMapLibrary.Entry entry in localMaps.GetAwaiter().GetResult())
            {
                DemoMapBlueprint map = entry.Blueprint;
                bool ship = map.Foundations.Any(f => f.DefName == "Substructure");
                bool prefab = entry.Key.StartsWith("odyssey_", StringComparison.OrdinalIgnoreCase);
                var scene = new DemoScene
                {
                    defName = "SCA_Local_" + entry.Key,
                    label = entry.Title,
                    arena = DemoArena.Blueprint,
                    category = map.InVacuum ? DemoCategory.Orbital : prefab ? DemoCategory.Odyssey
                        : ship ? DemoCategory.Gravship : DemoCategory.Imported,
                    blueprint = entry.Key,
                    layout = map,
                    description = map.InVacuum ? "SCADemoBoard".Translate()
                        : ship ? "SCADemoLanded".Translate()
                        : prefab ? "SCADemoOdysseyLayout".Translate()
                        : "SCADemoImportRaid".Translate(),
                    teams = map.InVacuum ? "SCADemoBoardingTeams".Translate() : "SCADemoRaidTeams".Translate(),
                    requiresOdyssey = prefab || ship || map.InVacuum,
                    requiresCE = entry.Key.StartsWith("ce_", StringComparison.OrdinalIgnoreCase)
                        || entry.Key.Contains("_ce_", StringComparison.OrdinalIgnoreCase),
                };
                // Local entries are never registered as game defs. Verse compares defs by name hash.
                scene.ResolveDefNameHash();
                result.Add(scene);
            }
            return result;
        }

        public override IEnumerable<string> ConfigErrors()
        {
            foreach (string error in base.ConfigErrors())
                yield return error;
            if (String.IsNullOrWhiteSpace(teams) || String.IsNullOrWhiteSpace(description))
                yield return "A demo needs its description and team summary.";
            if (UsesBlueprint && !DemoMapBlueprint.HasEmbedded(blueprint))
                yield return "Blueprint demo scene references missing embedded blueprint: " + (blueprint ?? "<null>");
            if (UsesPrefab)
            {
                if (String.IsNullOrWhiteSpace(prefab))
                    yield return "Prefab demo scene requires a PrefabDef name.";
                else if ((!requiresOdyssey || ModsConfig.OdysseyActive) && DefDatabase<PrefabDef>.GetNamedSilentFail(prefab) == null)
                    yield return "Prefab demo scene references missing PrefabDef: " + prefab;
            }
            if (IsManhunter && !String.IsNullOrWhiteSpace(animalKind)
                && DefDatabase<PawnKindDef>.GetNamedSilentFail(animalKind) == null)
            {
                yield return "Manhunter demo scene references missing PawnKindDef: " + animalKind;
            }
        }
    }
}
