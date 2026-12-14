using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SmarterCombatAI.Brain;
using Xunit;

namespace SmarterCombatAI.Tests.Brain
{
    public sealed class ModelFolderTests : IDisposable
    {
        private static readonly NetworkConfig Trained = new NetworkConfig(96, 4, 192, 2, 1e-5f);

        private readonly string folder = TestData.NewFolder();

        public void Dispose()
        {
            Directory.Delete(folder, true);
        }

        [Fact]
        public void LoadsAFolderAndBindsEveryTensor()
        {
            WriteFolder("schema_v4.json", new WeightFileBuilder().AddActor(Trained, TestData.Schema("schema_v4.json")).ToArray());

            ModelFolder model = ModelFolder.Load(folder);

            Assert.Equal("test-model", model.Manifest.Name);
            Assert.Null(model.LoadWinPredictor());
            Assert.Equal(new[] { 96, 4, 192, 2 }, new[] { model.Manifest.Network.DModel, model.Manifest.Network.Heads,
                model.Manifest.Network.FfnDim, model.Manifest.Network.WorldLayers });
            Assert.Equal(1e-5f, model.Manifest.Network.LayerNormEps);
            Assert.Equal("v4", model.Manifest.Schema.Name);
            Assert.Equal(ModelRuleset.Vanilla, model.Manifest.Ruleset);
            Assert.Equal("v4-vanilla-champion-20261202-2250", model.Manifest.Source.Run);
            Assert.Equal(350, model.Manifest.Source.Update);
            Assert.Equal(6556, model.Schema.FeatureSize);
            Assert.True(model.Actor.HasAbilities);
            Assert.Equal(2, model.Actor.WorldBlocks.Count);
            Assert.Equal(5, model.Actor.KindHead.Out);
            Assert.Equal(75, model.Actor.EncSelf.Fc1.In);
            Assert.Null(model.Actor.EncContext.TypeEmbedding);
            Assert.Equal(96, model.Actor.EncSelf.TypeEmbedding.Length);
            Assert.Equal(3 * 96, model.Actor.Target2Proj.In);
        }

        [Fact]
        public void UnreadablePredictorLeavesTheActorAvailable()
        {
            var schema = TestData.Schema("schema_v4.json");
            byte[] actor = new WeightFileBuilder().AddActor(Trained, schema).ToArray();
            WriteFolder("schema_v4.json", actor, manifest => manifest.Replace("\"source\":",
                "\"win_predictor\": {\"file\": \"win_predictor_csharp.bin\", \"format\": \"MLXRLW01\", \"bytes\": 0, "
                + "\"sha256\": \"" + new string('0', 64) + "\"},\n  \"source\":"));

            ModelFolder model = ModelFolder.Load(folder);
            Assert.Equal(566603, model.Actor.ParameterCount);
            Assert.Contains("win_predictor_csharp.bin", Assert.Throws<ModelFormatException>(() => model.LoadWinPredictor()).Message);
        }

        [Theory]
        [InlineData("schema_v4.json", 566603)]
        [InlineData("schema_v4_power.json", 566987)]
        [InlineData("schema_v4_ce_power.json", 572171)]
        [InlineData("schema_v2.json", 564395)]
        public void NeedsTheTrainersTensors(string schemaFile, long trainerActorParams)
        {
            // rw_train logged actor_params=566603 for the v4 champion and 564395 for v2-turbo, 160 tensors each.
            var tensors = ActorParameters.ExpectedTensors(Trained, TestData.Schema(schemaFile));

            long total = 0;
            foreach (var tensor in tensors)
            {
                long size = 1;
                foreach (int dim in tensor.Value)
                {
                    size *= dim;
                }

                total += size;
            }

            Assert.Equal(160, tensors.Count);
            Assert.Equal(trainerActorParams, total);
            Assert.Equal("actor.world.enc_self.fc1.w", tensors[0].Key);
            Assert.Equal("actor.ab_t2_bias.b", tensors[159].Key);
        }

        [Fact]
        public void NeedsTheTrainersV5Tensors()
        {
            // rw_train logged actor_params=2148237 (195 tensors) for v5 d=160 h=4 ffn=384 L=3 on v4_power.
            var v5 = new NetworkConfig(160, 4, 384, 3, 1e-5f, archVersion: 2);
            var tensors = ActorParameters.ExpectedTensors(v5, TestData.Schema("schema_v4_power.json"));

            long total = 0;
            foreach (var tensor in tensors)
            {
                long size = 1;
                foreach (int dim in tensor.Value)
                {
                    size *= dim;
                }

                total += size;
            }

            Assert.Equal(195, tensors.Count);
            Assert.Equal(2148237, total);
            Assert.Equal("actor.world.enc_self.fc1.w", tensors[0].Key);
            Assert.Equal("actor.dec_ln.b", tensors[194].Key);
        }

        [Fact]
        public void LoadsAV5FolderAndMatchesDecideForPlay()
        {
            var v5 = new NetworkConfig(32, 4, 64, 2, 1e-5f, archVersion: 2);
            ObservationSchema schema = TestData.Schema("schema_v4_power.json");
            byte[] weights = new WeightFileBuilder().AddActor(v5, schema).ToArray();
            WriteFolder("schema_v4_power.json", weights, config: v5);

            ModelFolder model = ModelFolder.Load(folder);
            Assert.Equal(2, model.Manifest.Network.ArchVersion);
            Assert.True(model.Manifest.Network.IsV5);
            Assert.Equal(32, model.Actor.CurrentTargetEmbedding.Length);
            Assert.Equal(32, model.Actor.CurrentTargetWarmupEmbedding.Length);
            Assert.Equal(32, model.Actor.CurrentMoveDestinationEmbedding.Length);
            Assert.NotNull(model.Actor.CandidateSelf);
            Assert.Equal(4 * 32, model.Actor.DecisionProj.In);

            var inference = new ActorInference(model);
            var features = new float[schema.FeatureSize];
            var tokenMask = new byte[schema.TokenMaskSize];
            var actionMask = new byte[schema.ActionMaskSize];

            // Set self attack-warmup intent matching enemy[0] and move intent matching candidate[0] with Current flag.
            SchemaFamily selfFam = schema.Family("self");
            features[selfFam.FeatureOffset + 11] = 1f;
            features[selfFam.FeatureOffset + 34] = 1f;
            features[selfFam.FeatureOffset + 35] = 1f;
            features[selfFam.FeatureOffset + 36] = 0.25f;
            features[selfFam.FeatureOffset + 37] = -0.10f;

            SchemaFamily enemyFam = schema.Family("enemy");
            tokenMask[enemyFam.MaskOffset] = 1;
            features[enemyFam.RowFeatureOffset(0)] = 0.25f;
            features[enemyFam.RowFeatureOffset(0) + 1] = -0.10f;

            SchemaFamily verbFam = schema.Family("verb");
            tokenMask[verbFam.MaskOffset] = 1;

            SchemaFamily candFam = schema.Family("candidate");
            tokenMask[candFam.MaskOffset] = 1;
            tokenMask[candFam.MaskOffset + 1] = 1;
            features[candFam.RowFeatureOffset(0) + 7] = 1f;
            features[candFam.RowFeatureOffset(1)] = 0.05f;

            actionMask[schema.Actions.KindOffset] = 1;
            actionMask[schema.Actions.KindOffset + 2] = 1;
            actionMask[schema.Actions.KindOffset + 3] = 1;
            actionMask[schema.Actions.MoveOffset] = 1;
            actionMask[schema.Actions.MoveOffset + 1] = 1;
            actionMask[schema.Actions.AttackOffset] = 1;

            ActorOutput full = inference.Decide(features, tokenMask, actionMask);
            SmarterCombatAI.Brain.Control.PolicyAction play = inference.DecideForPlay(features, tokenMask, actionMask);
            Assert.Equal(full.Action, play);

            // Also test move-intent match path with zero ability cells.
            features[selfFam.FeatureOffset + 34] = 0f;
            features[selfFam.FeatureOffset + 33] = 1f;
            features[selfFam.FeatureOffset + 36] = 0.05f;
            features[selfFam.FeatureOffset + 37] = 0f;
            Assert.Equal(inference.Decide(features, tokenMask, actionMask).Action,
                inference.DecideForPlay(features, tokenMask, actionMask));
        }

        [Fact]
        public void RefusesAnUnsupportedArchVersion()
        {
            WriteFolder("schema_v4.json", new byte[0], manifest => manifest.Replace("\"d_model\": 96,", "\"arch_version\": 5, \"d_model\": 96,"));

            Assert.Equal(ManifestPath + ": $.network: unsupported arch_version 5 (expected 1, 2, 3 or 4)", LoadError());
        }

        [Fact]
        public void LoadsAndRunsV6GeoActorWithSoftcapAndAbilityCellGeoBias()
        {
            var cfgV5 = new NetworkConfig(32, 4, 64, 1, 1e-5f, archVersion: 2);
            var cfgV6 = new NetworkConfig(32, 4, 64, 1, 1e-5f, archVersion: 4);
            ObservationSchema schema = TestData.Schema("schema_v4_power.json");

            // Build deterministic non-zero weights shared by v5 and v6_geo, with zero-init geo2 layers on v6_geo.
            var rng = new Random(1234);
            var sharedValues = new Dictionary<string, float[]>();
            var b5 = new WeightFileBuilder();
            foreach (var tensor in ActorParameters.ExpectedTensors(cfgV5, schema))
            {
                int size = 1;
                foreach (int dim in tensor.Value) size *= dim;
                var vals = new float[size];
                for (int i = 0; i < size; i++) vals[i] = (float)(rng.NextDouble() * 0.4 - 0.2);
                sharedValues[tensor.Key] = vals;
                b5.Add(tensor.Key, tensor.Value, vals);
            }

            var b6 = new WeightFileBuilder();
            foreach (var tensor in ActorParameters.ExpectedTensors(cfgV6, schema))
            {
                int size = 1;
                foreach (int dim in tensor.Value) size *= dim;
                float[] vals;
                if (sharedValues.TryGetValue(tensor.Key, out float[] existing))
                {
                    vals = existing;
                }
                else if (tensor.Key.EndsWith("geo2.w", StringComparison.Ordinal) || tensor.Key.EndsWith("geo2.b", StringComparison.Ordinal))
                {
                    vals = new float[size];
                }
                else
                {
                    vals = new float[size];
                    for (int i = 0; i < size; i++) vals[i] = (float)(rng.NextDouble() * 0.4 - 0.2);
                }

                b6.Add(tensor.Key, tensor.Value, vals);
            }

            WriteFolder("schema_v4_power.json", b6.ToArray(), config: cfgV6);
            ModelFolder folderV6 = ModelFolder.Load(folder);
            Assert.Equal(4, folderV6.Manifest.Network.ArchVersion);
            Assert.NotNull(folderV6.Actor.CandidateGeo1);
            Assert.NotNull(folderV6.Actor.AbilityCellGeo1);

            var actorV5 = ActorParameters.Bind(WeightFile.Read(b5.ToArray(), "v5"), cfgV5, schema);
            var inf5 = new ActorInference(actorV5, schema);
            var inf6 = new ActorInference(folderV6);

            var features = new float[schema.FeatureSize];
            var tokenMask = new byte[schema.TokenMaskSize];
            var actionMask = new byte[schema.ActionMaskSize];
            for (int i = 0; i < features.Length; i++) features[i] = (float)(rng.NextDouble() * 4.0 - 2.0);
            for (int i = 0; i < tokenMask.Length; i++) tokenMask[i] = (byte)(i % 3 != 2 ? 1 : 0);
            for (int i = 0; i < actionMask.Length; i++) actionMask[i] = 1;
            tokenMask[schema.Family("enemy").MaskOffset] = 1;
            tokenMask[schema.Family("candidate").MaskOffset] = 1;
            tokenMask[schema.Family("ability_cell").MaskOffset] = 1;

            // 1. On [-2, +2] features with zero-init geo2, v6_geo matches v5 bit-for-bit.
            ActorOutput out5 = inf5.Decide(features, tokenMask, actionMask);
            ActorOutput out6 = inf6.Decide(features, tokenMask, actionMask);
            for (int i = 0; i < out5.KindLogits.Length; i++) Assert.InRange(MathF.Abs(out5.KindLogits[i] - out6.KindLogits[i]), 0f, 1e-5f);
            for (int i = 0; i < out5.MoveLogits.Length; i++) Assert.InRange(MathF.Abs(out5.MoveLogits[i] - out6.MoveLogits[i]), 0f, 1e-5f);
            for (int i = 0; i < out5.AttackLogits.Length; i++) Assert.InRange(MathF.Abs(out5.AttackLogits[i] - out6.AttackLogits[i]), 0f, 1e-5f);

            // 2. DecideForPlay matches Decide on v6_geo even with 300 MPa CE outlier in enemy features.
            int enemy0 = schema.Family("enemy").FeatureOffset;
            features[enemy0 + 10] = 300f;
            ActorOutput out6Ce = inf6.Decide(features, tokenMask, actionMask);
            Assert.Equal(out6Ce.Action, inf6.DecideForPlay(features, tokenMask, actionMask));
            for (int i = 0; i < out6Ce.AttackLogits.Length; i++) Assert.False(float.IsNaN(out6Ce.AttackLogits[i]) || float.IsInfinity(out6Ce.AttackLogits[i]));
        }

        [Fact]
        public void LoadsCompactV5GeoWinPredictorIndependentlyOfActor()
        {
            var actorCfg = new NetworkConfig(160, 4, 384, 3, 1e-5f, archVersion: 2);
            var wpCfg = new NetworkConfig(96, 4, 192, 2, 1e-5f, archVersion: 3);
            ObservationSchema schema = TestData.Schema("schema_v4_power.json");

            byte[] actorBytes = new WeightFileBuilder().AddActor(actorCfg, schema).ToArray();
            var wpBuilder = new WeightFileBuilder();
            foreach (var tensor in WinPredictor.ExpectedTensors(wpCfg, schema))
            {
                int size = 1;
                foreach (int dim in tensor.Value) size *= dim;
                var values = new float[size];
                if (tensor.Key == "win_pred.head.b") values[0] = (float)Math.Log(3.0);
                wpBuilder.Add(tensor.Key, tensor.Value, values);
            }

            byte[] wpBytes = wpBuilder.ToArray();
            File.WriteAllBytes(Path.Combine(folder, "win_predictor_csharp.bin"), wpBytes);
            string wpJson = "\"win_predictor\": {\"file\": \"win_predictor_csharp.bin\", \"format\": \"MLXRLW01\", \"bytes\": "
                + wpBytes.LongLength.ToString(CultureInfo.InvariantCulture)
                + ", \"sha256\": \"" + ModelFolder.Sha256Hex(wpBytes)
                + "\", \"network\": {\"arch_version\": 3, \"d_model\": 96, \"n_heads\": 4, \"ffn_dim\": 192, \"n_world_layers\": 2, \"layer_norm_eps\": 1e-5}},\n  \"source\":";

            WriteFolder("schema_v4_power.json", actorBytes, manifest => manifest.Replace("\"source\":", wpJson), config: actorCfg);

            ModelFolder model = ModelFolder.Load(folder);
            WinPredictor wp = model.LoadWinPredictor();
            Assert.NotNull(wp);
            Assert.Equal(0.75f, wp.Estimate(new float[schema.FeatureSize], new byte[schema.TokenMaskSize]), 5);
        }

        [Fact]
        public void RefusesAMissingTensor()
        {
            WriteFolder("schema_v4.json", new WeightFileBuilder()
                .AddActor(Trained, TestData.Schema("schema_v4.json"), skip: name => name == "actor.kind_head.b")
                .ToArray());

            Assert.Equal(WeightsPath + ": the tensors do not match the actor network: 1 missing (actor.kind_head.b [5])", LoadError());
        }

        [Fact]
        public void RefusesAnExtraTensor()
        {
            WriteFolder("schema_v4.json", new WeightFileBuilder()
                .AddActor(Trained, TestData.Schema("schema_v4.json"))
                .Add("critic.value_head.b", new[] { 1 }, new[] { 0f })
                .ToArray());

            Assert.Equal(WeightsPath + ": the tensors do not match the actor network: 1 extra (critic.value_head.b [1])", LoadError());
        }

        [Fact]
        public void RefusesATensorOfAnotherShape()
        {
            WriteFolder("schema_v4.json", new WeightFileBuilder()
                .AddActor(Trained, TestData.Schema("schema_v4.json"),
                    reshape: (name, shape) => name == "actor.kind_head.w" ? new[] { 6, 96 } : shape)
                .ToArray());

            Assert.Equal(WeightsPath + ": the tensors do not match the actor network: 1 with the wrong shape "
                + "(actor.kind_head.w is [6, 96], the network needs [5, 96])", LoadError());
        }

        [Fact]
        public void RefusesWeightsTrainedOnAnotherSchema()
        {
            WriteFolder("schema_v2.json", new WeightFileBuilder().AddActor(Trained, TestData.Schema("schema_v4.json")).ToArray());

            Assert.Equal(WeightsPath + ": the weights were not trained on this schema (rwsim-obs-schema-2, d_model 96): "
                + "the self family is 70 wide but actor.world.enc_self.fc1.w is [96, 75]; "
                + "the teammate family is 88 wide but actor.world.enc_mate.fc1.w is [96, 89]; "
                + "the ability family is 34 wide but actor.world.enc_ability.fc1.w is [96, 45]; "
                + "the ability_cell family is 31 wide but actor.enc_ab_cell.fc1.w is [96, 37]", LoadError());
        }

        [Fact]
        public void RefusesAWeightFileModelJsonDoesNotDescribe()
        {
            WriteFolder("schema_v4.json", new WeightFileBuilder().AddActor(Trained, TestData.Schema("schema_v4.json")).ToArray());
            byte[] bytes = File.ReadAllBytes(WeightsPath);
            bytes[bytes.Length - 1] ^= 0x40;
            File.WriteAllBytes(WeightsPath, bytes);

            Assert.Matches("^" + Escaped(WeightsPath) + ": SHA-256 [0-9a-f]{64}, but model.json says [0-9a-f]{64}$", LoadError());

            File.WriteAllBytes(WeightsPath, new byte[10]);
            Assert.Equal(WeightsPath + ": 10 bytes, but model.json says " + bytes.Length, LoadError());
        }

        [Fact]
        public void RefusesASchemaModelJsonDoesNotName()
        {
            WriteFolder("schema_v4.json", new WeightFileBuilder().AddActor(Trained, TestData.Schema("schema_v4.json")).ToArray(),
                manifest => manifest.Replace("\"feature_size\": 6556", "\"feature_size\": 6308"));

            Assert.Equal(Path.Combine(folder, "schema.json") + ": the schema is rwsim-obs-schema-4 (version 4, 6556 floats, 139 and 893 "
                + "mask bytes), but model.json names rwsim-obs-schema-4 (version 4, 6308 floats, 139 and 893 mask bytes)", LoadError());
        }

        [Fact]
        public void RefusesAParameterCountModelJsonDoesNotRecord()
        {
            WriteFolder("schema_v4.json", new WeightFileBuilder().AddActor(Trained, TestData.Schema("schema_v4.json")).ToArray(),
                manifest => manifest.Replace("\"parameters\": 566603", "\"parameters\": 566604"));

            Assert.Equal(WeightsPath + ": the actor has 566603 parameters, model.json says 566604", LoadError());
        }

        [Fact]
        public void RefusesAManifestWithoutTheHeadCount()
        {
            WriteFolder("schema_v4.json", new byte[0], manifest => manifest.Replace("\"n_heads\": 4,", ""));

            Assert.Equal(ManifestPath + ": $.network: missing member \"n_heads\"", LoadError());
        }

        [Fact]
        public void RefusesAHeadCountThatDoesNotDivideTheWidth()
        {
            WriteFolder("schema_v4.json", new byte[0], manifest => manifest.Replace("\"n_heads\": 4,", "\"n_heads\": 5,"));

            Assert.Equal(ManifestPath + ": $.network: d_model 96 is not divisible by 5 heads", LoadError());
        }

        [Fact]
        public void RefusesAFileOutsideTheFolder()
        {
            WriteFolder("schema_v4.json", new byte[0], manifest => manifest.Replace("\"file\": \"actor_csharp.bin\"", "\"file\": \"../actor_csharp.bin\""));

            Assert.Equal(ManifestPath + ": $.weights.file: \"../actor_csharp.bin\" is not a file name inside the model folder", LoadError());
        }

        [Fact]
        public void RefusesAnotherFormat()
        {
            WriteFolder("schema_v4.json", new byte[0], manifest => manifest.Replace("sca-model-folder-1", "sca-model-folder-2"));

            Assert.Equal(ManifestPath + ": $.format: expected sca-model-folder-1, found sca-model-folder-2", LoadError());
        }

        [Fact]
        public void RefusesAFolderWithoutModelJson()
        {
            Assert.Equal(ManifestPath + ": no model.json: not a model folder", LoadError());
        }

        [Fact]
        public void DiscoversNewestReleaseFirstEvenWhenAnOlderRunWasPackagedLater()
        {
            WriteFolder("schema_v4.json", Array.Empty<byte>());
            string template = File.ReadAllText(ManifestPath);
            Add("a-repacked", "v5.9-archive", "2026-12-11T00:00:00Z");
            Add("b-early", "v5.10-alpha", "2026-12-08T10:00:00Z");
            Add("z-new", "v5.10-polish", "2026-12-08T11:00:00Z");
            Add("c-old", "v4-champion", "2026-12-01T00:00:00Z");

            Assert.Equal(new[] { "z-new", "b-early", "a-repacked", "c-old" },
                ModelFolder.FindInstalled(folder).Select(entry => entry.FolderName));

            void Add(string name, string run, string date)
            {
                string dir = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
                string json = template.Replace("v4-vanilla-champion-20261202-2250", run)
                    .Replace("\"source\":", "\"packaged\": {\"date\": \"" + date + "\"}, \"source\":");
                File.WriteAllText(Path.Combine(dir, ModelFolder.ManifestFileName), json);
            }
        }

        [Theory]
        [InlineData(ModelRuleset.Vanilla, "brain_vanilla_v4")]
        [InlineData(ModelRuleset.CombatExtended, "brain_ce_v4")]
        public void LoadsLatestBundledActorForActiveRuleset(ModelRuleset ruleset, string name)
        {
            ModelFolder selected = ModelFolder.LoadCompatible(ModelStore.Root, ruleset, Assert.Fail).First();
            Assert.Equal(name, selected.Manifest.Name);
        }

        [Fact]
        public void BrokenNewReleaseFallsBackOnlyWithinTheActiveRuleset()
        {
            WriteFolder("schema_v4.json", new WeightFileBuilder().AddActor(Trained, TestData.Schema("schema_v4.json")).ToArray());
            string older = Directory.CreateDirectory(Path.Combine(folder, "working")).FullName;
            foreach (string file in Directory.GetFiles(folder))
                File.Copy(file, Path.Combine(older, Path.GetFileName(file)));

            string latest = File.ReadAllText(ManifestPath).Replace("v4-vanilla", "v7.0-vanilla");
            string broken = Directory.CreateDirectory(Path.Combine(folder, "broken")).FullName;
            File.WriteAllText(Path.Combine(broken, ModelFolder.ManifestFileName), latest);
            var failures = new List<string>();
            ModelFolder selected = ModelFolder.LoadCompatible(folder, ModelRuleset.Vanilla, failures.Add).First();
            Assert.Equal(older, selected.Directory);
            Assert.Contains("broken", Assert.Single(failures));
            Assert.Empty(ModelFolder.LoadCompatible(folder, ModelRuleset.CombatExtended, Assert.Fail));
        }

        [Fact]
        public void DiscoversModelsFromManifestsWithoutReadingWeights()
        {
            WriteFolder("schema_v4.json", Array.Empty<byte>());
            string first = Directory.CreateDirectory(Path.Combine(folder, "a-vanilla")).FullName;
            string last = Directory.CreateDirectory(Path.Combine(folder, "z-archive")).FullName;
            File.Copy(ManifestPath, Path.Combine(first, ModelFolder.ManifestFileName));
            File.Copy(ManifestPath, Path.Combine(last, ModelFolder.ManifestFileName));
            Directory.CreateDirectory(Path.Combine(folder, "notes"));
            string incomplete = Directory.CreateDirectory(Path.Combine(folder, "bad-manifest")).FullName;
            File.WriteAllText(Path.Combine(incomplete, ModelFolder.ManifestFileName), "{");

            var failures = new List<string>();
            Assert.Collection(ModelFolder.FindInstalled(folder, failures.Add),
                entry =>
                {
                    Assert.Equal("a-vanilla", entry.FolderName);
                    Assert.Equal(ModelRuleset.Vanilla, entry.Manifest.Ruleset);
                },
                entry => Assert.Equal("z-archive", entry.FolderName));
            Assert.Contains("bad-manifest", Assert.Single(failures));
        }

        [Theory]
        [InlineData("brain_vanilla_v4", true)]
        [InlineData("brain_ce_v4", true)]
        [InlineData("v2-turbo-20261201-2226-full_suite", true)]
        [InlineData("v4-vanilla-champion-20261202-2250-full_suite", true)]
        [InlineData("v4-vanilla-polish-v2-20261203-1044-polish_ppo", true)]
        [InlineData("v4-grandmaster-20261204-0915-gm_ppo", true)]
        [InlineData("v5-4v4-breakthrough-train_v2", false)]
        public void BundledModelLoadsAndVerifiesChecksums(string folderName, bool hasWinPredictor)
        {
            string dir = ModelStore.ModelFolder(folderName);
            ModelFolder model = ModelFolder.Load(dir);
            Assert.Equal(folderName, model.Manifest.Name);
            Assert.Null(ModelRulesets.Refusal(model.Manifest, model.Manifest.Ruleset));
            var inference = new ActorInference(model);
            var features = new float[model.Schema.FeatureSize];
            var tokenMask = new byte[model.Schema.TokenMaskSize];
            var actionMask = new byte[model.Schema.ActionMaskSize];
            tokenMask[0] = 1;
            actionMask[0] = 1;
            ActorOutput output = inference.Decide(features, tokenMask, actionMask);
            Assert.NotNull(output.KindLogits);
            WinPredictor predictor = model.LoadWinPredictor();
            if (hasWinPredictor)
            {
                Assert.NotNull(predictor);
            }
            else
            {
                Assert.Null(predictor);
            }
        }

        [Theory]
        [InlineData("brain_vanilla_v4", "vanilla")]
        [InlineData("brain_ce_v4", "combat_extended")]
        [InlineData("v2-turbo-20261201-2226-full_suite", "vanilla")]
        [InlineData("v4-vanilla-champion-20261202-2250-full_suite", "vanilla")]
        [InlineData("v4-vanilla-polish-v2-20261203-1044-polish_ppo", "vanilla")]
        [InlineData("v4-grandmaster-20261204-0915-gm_ppo", "vanilla")]
        [InlineData("v5-4v4-breakthrough-train_v2", "vanilla")]
        public void BundledModelSaysWhichGameItPlays(string folderName, string label)
        {
            string path = Path.Combine(ModelStore.ModelFolder(folderName), "model.json");

            // The label is written in the file, not worked out from the schema's name.
            Assert.Equal(label, JsonValue.Parse(File.ReadAllText(path), path).Member("ruleset").AsString());
            Assert.Equal(label, ModelRulesets.Label(ModelManifest.ReadFile(path).Ruleset));
        }

        [Fact]
        public void ALabelNamesTheGameForASchemaTheModHasNotSeen()
        {
            WriteFolder("schema_v4.json", new byte[0], manifest => manifest.Replace("\"name\": \"v4\"", "\"name\": \"v9\""));
            Assert.Equal(ManifestPath + ": $.schema.name: this mod does not know the schema v9, so model.json must say which game "
                + "the model plays: add \"ruleset\": \"vanilla\" or \"ruleset\": \"combat_extended\"", LoadError());

            string labelled = Labelled(File.ReadAllText(ManifestPath), "combat_extended");
            Assert.Equal(ModelRuleset.CombatExtended, ModelManifest.Parse(labelled, ManifestPath).Ruleset);
        }

        [Fact]
        public void RefusesALabelThatContradictsAKnownSchema()
        {
            WriteFolder("schema_v4.json", new byte[0], manifest => Labelled(manifest, "combat_extended"));
            Assert.Equal(ManifestPath + ": $.ruleset: the label says combat_extended but v4 is a vanilla schema", LoadError());
        }

        [Fact]
        public void RefusesALabelThatIsNotARuleset()
        {
            WriteFolder("schema_v4.json", new byte[0], manifest => Labelled(manifest, "ce"));
            Assert.Equal(ManifestPath + ": $.ruleset: expected vanilla or combat_extended, found ce", LoadError());
        }

        [Fact]
        public void AModelOnlyPlaysTheGameItIsLabelledFor()
        {
            WriteFolder("schema_v4.json", new byte[0]);
            string vanillaText = File.ReadAllText(ManifestPath);
            ModelManifest vanilla = ModelManifest.Parse(vanillaText, ManifestPath);
            ModelManifest combatExtended = ModelManifest.Parse(vanillaText.Replace("\"name\": \"v4\"", "\"name\": \"v4_ce\""), ManifestPath);
            ModelManifest earlierCombatExtended = ModelManifest.Parse(vanillaText.Replace("\"name\": \"v4\"", "\"name\": \"v3_ce\""), ManifestPath);
            ModelManifest gearCombatExtended = ModelManifest.Parse(vanillaText.Replace("\"name\": \"v4\"", "\"name\": \"v4_ce_gear\""), ManifestPath);
            ModelManifest gearVanilla = ModelManifest.Parse(vanillaText.Replace("\"name\": \"v4\"", "\"name\": \"v4_gear\""), ManifestPath);

            Assert.Null(ModelRulesets.Refusal(vanilla, ModelRuleset.Vanilla));
            Assert.Null(ModelRulesets.Refusal(combatExtended, ModelRuleset.CombatExtended));
            Assert.Null(ModelRulesets.Refusal(gearCombatExtended, ModelRuleset.CombatExtended));
            Assert.Null(ModelRulesets.Refusal(gearVanilla, ModelRuleset.Vanilla));
            Assert.Equal("The model test-model is a Vanilla model. This game runs Combat Extended.",
                ModelRulesets.Refusal(vanilla, ModelRuleset.CombatExtended));
            Assert.Equal("The model test-model is a Combat Extended model. This game does not run Combat Extended.",
                ModelRulesets.Refusal(combatExtended, ModelRuleset.Vanilla));
            Assert.Equal("The model test-model uses v3_ce. Combat Extended requires v4_ce, v4_ce_power, v4_ce_space, v4_ce_mount, or v4_ce_gear.",
                ModelRulesets.Refusal(earlierCombatExtended, ModelRuleset.CombatExtended));
        }

        private static string Labelled(string manifest, string label)
        {
            return manifest.Replace("\"name\": \"test-model\",", "\"name\": \"test-model\",\n  \"ruleset\": \"" + label + "\",");
        }

        private string WeightsPath => Path.Combine(folder, "actor_csharp.bin");

        private string ManifestPath => Path.Combine(folder, "model.json");

        private string LoadError()
        {
            return Assert.Throws<ModelFormatException>(() => ModelFolder.Load(folder)).Message;
        }

        private static string Escaped(string text)
        {
            return System.Text.RegularExpressions.Regex.Escape(text);
        }

        private void WriteFolder(string schemaFile, byte[] weights, Func<string, string> editManifest = null, NetworkConfig config = null)
        {
            NetworkConfig network = config ?? Trained;
            byte[] schemaBytes = File.ReadAllBytes(TestData.PathOf(schemaFile));
            ObservationSchema schema = TestData.Schema(schemaFile);
            File.WriteAllBytes(Path.Combine(folder, "schema.json"), schemaBytes);
            File.WriteAllBytes(WeightsPath, weights);

            var expected = ActorParameters.ExpectedTensors(network, schema);
            long parameters = 0;
            foreach (var tensor in expected)
            {
                long size = 1;
                foreach (int dim in tensor.Value)
                {
                    size *= dim;
                }

                parameters += size;
            }

            string name = schema.Version == 6 ? "v4_power" : schema.Version == 4 ? "v4" : "v2";
            string archField = network.ArchVersion > 1 ? "\"arch_version\": " + network.ArchVersion + ", " : "";
            string manifest = string.Join("\n", new[]
            {
                "{",
                "  \"format\": \"sca-model-folder-1\",",
                "  \"name\": \"test-model\",",
                "  \"network\": {\"architecture\": \"RimWorldActor\", " + archField
                    + "\"d_model\": " + network.DModel + ", \"n_heads\": " + network.Heads
                    + ", \"ffn_dim\": " + network.FfnDim + ", \"n_world_layers\": " + network.WorldLayers
                    + ", \"layer_norm_eps\": 1e-05, \"parameters\": " + parameters + ", \"tensors\": " + expected.Count + "},",
                "  \"weights\": {\"file\": \"actor_csharp.bin\", \"format\": \"MLXRLW01\", \"bytes\": " + weights.Length
                    + ", \"sha256\": \"" + ModelFolder.Sha256Hex(weights) + "\"},",
                "  \"schema\": {\"file\": \"schema.json\", \"name\": \"" + name + "\", \"format\": \"" + schema.Format + "\", \"version\": "
                    + schema.Version + ", \"feature_size\": " + schema.FeatureSize + ", \"token_mask_size\": " + schema.TokenMaskSize
                    + ", \"action_mask_size\": " + schema.ActionMaskSize + ", \"bytes\": " + schemaBytes.Length
                    + ", \"sha256\": \"" + ModelFolder.Sha256Hex(schemaBytes) + "\"},",
                "  \"source\": {\"host\": \"published\", \"run\": \"v4-vanilla-champion-20261202-2250\", \"stage\": \"full_suite\", "
                    + "\"update\": 350, \"path\": \"v4-vanilla-champion-20261202-2250/full_suite\"}",
                "}",
            });
            if (editManifest != null)
            {
                manifest = editManifest(manifest);
            }

            File.WriteAllText(ManifestPath, manifest, new UTF8Encoding(false));
        }
    }
}
