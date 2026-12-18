using System.IO;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Settings;
using Verse;

namespace SmarterCombatAI.Control
{
    /// <summary>Loads the newest usable actor for the active game's ruleset.</summary>
    public static class ModelHost
    {
        public static ModelFolder Model { get; private set; }

        public static ModelDecisionSource Source { get; private set; }

        public static string Status { get; private set; } = "SCAModelPending".Translate();

        /// <summary>Another package failed to load during discovery or validation.</summary>
        public static bool StoodIn { get; private set; }

        public static string Tag
        {
            get
            {
                ModelManifest manifest = Model?.Manifest;
                if (manifest == null)
                    return "SCAModelUnavailable".Translate();

                string game = manifest.Ruleset == ModelRuleset.CombatExtended ? "CE" : "SCAVanilla".Translate().ToString();
                return game + " " + (manifest.ReleaseVersion == null ? manifest.Name : "v" + manifest.ReleaseVersion);
            }
        }

        internal static string LoadSummary => Model == null
            ? "SCAModelUnavailable".Translate()
            : (StoodIn ? "SCAModelFallback" : "SCAModelLoaded").Translate(Tag);

        public static void Reload()
        {
            Source?.Dispose();
            Model = null;
            Source = null;
            StoodIn = false;
            ModelRuleset wanted = CeDetector.Ruleset;
            if (wanted == ModelRuleset.CombatExtended && !CeDetector.CodeLoaded)
            {
                Status = "SCACeUnavailable".Translate();
                Log.Warning("[SmarterCombatAI] " + Status);
                return;
            }

            string directory = Path.Combine(SmarterCombatAIMod.Instance.Content.RootDir, "Models");
            string firstFailure = null;
            void ReportFailure(string reason)
            {
                firstFailure ??= reason;
                Log.Warning("[SmarterCombatAI] " + reason);
            }

            foreach (ModelFolder model in ModelFolder.LoadCompatible(directory, wanted, ReportFailure))
            {
                ModelDecisionSource source = null;
                try
                {
                    source = new ModelDecisionSource(model);
                    source.WarmUp();
                    Source = source;
                }
                catch (SchemaBindingException e)
                {
                    ReportFailure(model.Manifest.Name + " cannot build its observation. " + e.Message);
                    continue;
                }
                finally
                {
                    if (Source == null)
                        source?.Dispose();
                }

                Model = model;
                StoodIn = firstFailure != null;
                Status = "SCAModelDetails".Translate(LoadSummary, model.Manifest.Name,
                    model.Manifest.Schema.Name, model.Manifest.ParameterCount.ToString("N0"));
                if (StoodIn)
                    Status += " " + "SCAModelLoadWarning".Translate();
                Log.Message("[SmarterCombatAI] " + Status);
                return;
            }

            string ruleset = wanted == ModelRuleset.CombatExtended ? "Combat Extended" : "SCAVanilla".Translate().ToString();
            Status = "SCAModelMissing".Translate(ruleset, firstFailure ?? "SCACheckModels".Translate().ToString());
            Log.Warning("[SmarterCombatAI] " + Status);
        }
    }

    [StaticConstructorOnStartup]
    internal static class ModelHostStartup
    {
        static ModelHostStartup()
        {
            ModelHost.Reload();
        }
    }
}
