using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SmarterCombatAI.Brain;

namespace SmarterCombatAI.Tests.Brain
{
    internal static class ModelStore
    {
        public const string Vanilla = "brain_vanilla_v4";
        public const string CombatExtended = "brain_ce_v4";

        private static readonly string ExternalStore = Environment.GetEnvironmentVariable("SCA_MODEL_STORE");

        public static string Root
        {
            get
            {
                if (!string.IsNullOrEmpty(ExternalStore))
                    return ExternalStore;

                for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                {
                    string models = Path.Combine(dir.FullName, "Models");
                    if (Directory.Exists(models))
                        return models;
                }

                throw new DirectoryNotFoundException("Cannot find Models in the checkout. Set SCA_MODEL_STORE for an external store.");
            }
        }

        public static string PathOf(string name) => Path.Combine(Root, name);

        public static ModelFolder Load(string name) => ModelFolder.Load(PathOf(name));

        public static string Fixture(string name)
        {
            string file = name + ".fixture.gz";
            if (string.IsNullOrEmpty(ExternalStore) && (name == Vanilla || name == CombatExtended))
                return TestData.PathOf(Path.Combine("Parity", file));

            return Path.Combine(Root, "parity", file);
        }
    }

    /// <summary>One decision sca_parity recorded: the observation and the trainer's outputs for it.</summary>
    internal sealed class FixtureDecision
    {
        public int Scenario;
        public int Seed;
        public int Tick;
        public int Pawn;
        public float[] Features;
        public byte[] TokenMask;
        public byte[] ActionMask;
        public float[] Kind;
        public float[] Move;
        public float[] Attack;
        public float[] Ability;
        public float[] Target1;
        public int Target2Ability;
        public int Target2Target;
        public float[] Target2;
        public int RandomAbility;
        public int RandomTarget;
        public float[] Target2Random;
        public int[] Greedy;
        public int[] Bf16Gpu;
        public int[] Bf16Cpu;
    }

    /// <summary>sca_parity's fixture file, SCAPAR01, gzipped.</summary>
    internal sealed class ParityFixture
    {
        public List<string> Scenarios = new List<string>();
        public List<FixtureDecision> Decisions = new List<FixtureDecision>();

        public static ParityFixture Load(ModelFolder model)
        {
            string path = ModelStore.Fixture(model.Manifest.Name);
            using (var file = File.OpenRead(path))
            using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            using (var reader = new BinaryReader(gzip))
            {
                if (Encoding.ASCII.GetString(reader.ReadBytes(8)) != "SCAPAR01" || reader.ReadUInt32() != 1)
                {
                    throw new InvalidDataException(path + " is not an SCAPAR01 version 1 fixture");
                }

                using var metadata = JsonDocument.Parse(reader.ReadBytes(reader.ReadInt32()));
                string digest = metadata.RootElement.GetProperty("weights_sha256").GetString();
                if (digest != model.Manifest.Weights.Sha256)
                    throw new InvalidDataException(path + " was recorded with different actor weights.");

                var fixture = new ParityFixture();
                int features = reader.ReadInt32(), tokens = reader.ReadInt32(), actions = reader.ReadInt32();
                int kinds = reader.ReadInt32(), moves = reader.ReadInt32(), attacks = reader.ReadInt32();
                int abilities = reader.ReadInt32(), target1 = reader.ReadInt32(), target2 = reader.ReadInt32();
                int scenarios = reader.ReadInt32();
                for (int i = 0; i < scenarios; i++)
                {
                    fixture.Scenarios.Add(Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32())));
                }

                int count = reader.ReadInt32();
                if (count <= 0)
                    throw new InvalidDataException(path + " contains no recorded decisions.");

                for (int i = 0; i < count; i++)
                {
                    var d = new FixtureDecision
                    {
                        Scenario = reader.ReadInt32(),
                        Seed = reader.ReadInt32(),
                        Tick = reader.ReadInt32(),
                        Pawn = reader.ReadInt32(),
                        Features = Floats(reader, features),
                        TokenMask = reader.ReadBytes(tokens),
                        ActionMask = reader.ReadBytes(actions),
                        Kind = Floats(reader, kinds),
                        Move = Floats(reader, moves),
                        Attack = Floats(reader, attacks),
                        Ability = Floats(reader, abilities),
                        Target1 = Floats(reader, abilities * target1),
                        Target2Ability = reader.ReadInt32(),
                        Target2Target = reader.ReadInt32(),
                        Target2 = Floats(reader, target2),
                        RandomAbility = reader.ReadInt32(),
                        RandomTarget = reader.ReadInt32(),
                        Target2Random = Floats(reader, target2),
                        Greedy = Ints(reader, 4),
                        Bf16Gpu = Ints(reader, 4),
                        Bf16Cpu = Ints(reader, 4),
                    };
                    fixture.Decisions.Add(d);
                }

                if (gzip.ReadByte() != -1)
                {
                    throw new InvalidDataException(path + " has bytes after its " + count + " decisions");
                }

                return fixture;
            }
        }

        private static float[] Floats(BinaryReader reader, int count)
        {
            byte[] bytes = reader.ReadBytes(count * 4);
            if (bytes.Length != count * 4)
            {
                throw new EndOfStreamException("the fixture is truncated");
            }

            var values = new float[count];
            Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
            return values;
        }

        private static int[] Ints(BinaryReader reader, int count)
        {
            var values = new int[count];
            for (int i = 0; i < count; i++)
            {
                values[i] = reader.ReadInt32();
            }

            return values;
        }
    }
}
