using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using SmarterCombatAI.Brain;
using Xunit;

namespace SmarterCombatAI.Tests.Brain
{
    public sealed class NetworkMathTests
    {
        [Fact]
        public void ProjectionIncludesScalarTailsAndRespectsRowOffsets()
        {
            int lanes = Vector<float>.Count;
            foreach (int width in new[] { lanes - 1, lanes, lanes + 1, 2 * lanes + 3 })
            {
                const int outputs = 5;
                int stride = width + 2;
                float[] input = Enumerable.Range(0, 2 * stride).Select(i => (float)(i % 7 - 2)).ToArray();
                float[] weights = Enumerable.Range(0, width * outputs).Select(i => (float)(i % 11 - 5)).ToArray();
                float[] bias = { 1, 2, 3, 4, 5 };
                var layer = new LinearParams(weights, bias, width, outputs);
                var result = new float[2 * (outputs + 1)];
                Array.Fill(result, float.NaN);

                NetworkMath.Linear(input, 1, stride, layer, result, 1, outputs + 1, 2);

                for (int row = 0; row < 2; row++)
                {
                    int start = row * (outputs + 1);
                    Assert.True(float.IsNaN(result[start]));
                    for (int output = 0; output < outputs; output++)
                    {
                        float expected = bias[output];
                        for (int i = 0; i < width; i++)
                            expected += input[row * stride + 1 + i] * weights[output * width + i];

                        Assert.Equal(expected, result[start + 1 + output]);
                    }
                }
            }
        }

        [Fact]
        public void PackedGemmMatchesNaiveAcrossRowAndOutputShapes()
        {
            foreach (int rows in new[] { 1, 2, 3, 4, 6, 8, 9, 17 })
            foreach (int outDim in new[] { 5, 16, 21, 32, 48, 53 })
            foreach (int inDim in new[] { 7, 16, 33 })
            {
                int xStride = inDim + 3;
                int yStride = outDim + 2;
                var input = new float[rows * xStride + 2];
                for (int i = 0; i < input.Length; i++)
                    input[i] = (i % 7) - 3;

                var weights = new float[outDim * inDim];
                for (int i = 0; i < weights.Length; i++)
                    weights[i] = (i % 9) - 4;

                var bias = new float[outDim];
                for (int i = 0; i < outDim; i++)
                    bias[i] = (i % 5) - 2;

                var layer = new LinearParams(weights, bias, inDim, outDim);
                var result = new float[rows * yStride + 2];
                Array.Fill(result, float.NaN);

                NetworkMath.Linear(input, 2, xStride, layer, result, 1, yStride, rows);

                for (int r = 0; r < rows; r++)
                {
                    Assert.True(float.IsNaN(result[r * yStride]));
                    for (int o = 0; o < outDim; o++)
                    {
                        float expected = bias[o];
                        for (int k = 0; k < inDim; k++)
                            expected += input[2 + r * xStride + k] * weights[o * inDim + k];
                        Assert.Equal(expected, result[1 + r * yStride + o]);
                    }
                }
            }
        }

        [Fact]
        public void VectorizedSiluAndSoftmaxMatchScalarReference()
        {
            var values = new float[256];
            float[] edges = { -120f, -88f, -87.3f, -20f, -1f, -0.01f, 0f, 0.01f, 1f, 20f, 87.3f, 88f, 120f };
            Array.Copy(edges, values, edges.Length);
            var rng = new Random(1234);
            for (int i = edges.Length; i < values.Length; i++)
                values[i] = (float)(rng.NextDouble() * 16.0 - 8.0);

            var expected = new float[values.Length];
            for (int i = 0; i < values.Length; i++)
                expected[i] = NetworkMath.Silu(values[i]);

            NetworkMath.SiluInPlace(values, 0, values.Length);
            for (int i = 0; i < values.Length; i++)
            {
                float tol = 2e-6f * (1f + MathF.Abs(expected[i]));
                Assert.True(MathF.Abs(values[i] - expected[i]) <= tol,
                    $"Silu mismatch at {i}: got {values[i]}, expected {expected[i]}");
            }

            foreach (int count in new[] { 1, 7, 8, 16, 37, 74 })
            {
                var scores = new float[count];
                var reference = new float[count];
                var valid = new bool[count];
                for (int i = 0; i < count; i++)
                {
                    float s = (float)(rng.NextDouble() * 20.0 - 10.0);
                    scores[i] = s;
                    reference[i] = s;
                    valid[i] = true;
                }

                NetworkMath.Softmax(reference, 0, count, valid);
                unsafe
                {
                    fixed (float* p = scores)
                    {
                        NetworkMath.SoftmaxContiguous(p, count);
                    }
                }

                float sum = 0f;
                for (int i = 0; i < count; i++)
                {
                    sum += scores[i];
                    Assert.True(MathF.Abs(scores[i] - reference[i]) <= 2e-6f,
                        $"Softmax mismatch at count={count} i={i}: got {scores[i]}, expected {reference[i]}");
                }

                Assert.True(MathF.Abs(sum - 1f) <= 2e-5f);
            }
        }

        [Fact]
        public void SharedActorParametersAreThreadSafeAcrossConcurrentWorkers()
        {
            ModelFolder model = ModelStore.Load(ModelStore.Vanilla);
            ParityFixture fixture = ParityFixture.Load(model);
            var reference = new ActorInference(model);
            int count = Math.Min(32, fixture.Decisions.Count);
            var expected = new SmarterCombatAI.Brain.Control.PolicyAction[count];
            for (int i = 0; i < count; i++)
            {
                FixtureDecision d = fixture.Decisions[i];
                expected[i] = reference.DecideForPlay(d.Features, d.TokenMask, d.ActionMask);
            }

            const int workerCount = 6;
            var workers = Enumerable.Range(0, workerCount).Select(_ => new ActorInference(model)).ToArray();
            var actual = new SmarterCombatAI.Brain.Control.PolicyAction[workerCount * count];

            Parallel.For(0, workerCount, w =>
            {
                ActorInference worker = workers[w];
                for (int i = 0; i < count; i++)
                {
                    FixtureDecision d = fixture.Decisions[i];
                    actual[w * count + i] = worker.DecideForPlay(d.Features, d.TokenMask, d.ActionMask);
                }
            });

            for (int w = 0; w < workerCount; w++)
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(expected[i], actual[w * count + i]);
            }
        }
    }
}
