using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SmarterCombatAI.Brain
{
    /// <summary>
    /// Float32 kernels for the actor and win-predictor forward passes.
    /// Uses .NET 10 SIMD hardware intrinsics (AVX-512F / AVX2+FMA) and tiled multi-row GEMM over
    /// pre-packed weight panels while preserving trainer parity (&lt;= 1e-4 relative logit error).
    /// </summary>
    internal static class NetworkMath
    {
        /// <summary>MLX's -1e9 for a masked logit (action_law.cpp, MaskedAttentionPool).</summary>
        public const float MaskedLogit = -1e9f;

        private const int PanelWidth = 16;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Exp(float x)
        {
            return MathF.Exp(x);
        }

        /// <summary>MLX's sigmoid: y = 1 / (1 + exp(|x|)), y for negative x and 1 - y otherwise.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Sigmoid(float x)
        {
            float y = 1f / (1f + MathF.Exp(MathF.Abs(x)));
            return x < 0f ? y : 1f - y;
        }

        /// <summary>SiLU as the trainer writes it, x * sigmoid(x).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Silu(float x)
        {
            return x * Sigmoid(x);
        }

        /// <summary>Packs row-major W[Out, In] into contiguous 32-output panels (then 16-output panel) for tiled SIMD GEMM.</summary>
        public static float[] PackWeight(float[] weight, int inDim, int outDim)
        {
            if (weight == null || inDim <= 0 || outDim < PanelWidth)
            {
                return null;
            }

            int panels32 = outDim >> 5;
            int hasPanel16 = (outDim & 16) != 0 ? 1 : 0;
            int totalPackedCols = (panels32 << 5) + (hasPanel16 << 4);
            var packed = new float[totalPackedCols * inDim];
            int dstOffset = 0;

            for (int p = 0; p < panels32; p++)
            {
                int outBase = p << 5;
                for (int k = 0; k < inDim; k++)
                {
                    for (int j = 0; j < 32; j++)
                    {
                        packed[dstOffset + j] = weight[(outBase + j) * inDim + k];
                    }

                    dstOffset += 32;
                }
            }

            if (hasPanel16 != 0)
            {
                int outBase = panels32 << 5;
                for (int k = 0; k < inDim; k++)
                {
                    for (int j = 0; j < 16; j++)
                    {
                        packed[dstOffset + j] = weight[(outBase + j) * inDim + k];
                    }

                    dstOffset += 16;
                }
            }

            return packed;
        }

        /// <summary>Vectorized SiLU in place over contiguous values[offset, offset + count).</summary>
        public static unsafe void SiluInPlace(float[] values, int offset, int count)
        {
            CheckRange(values, offset, count);
            fixed (float* pv = values)
            {
                SiluInPlacePointers(pv + offset, count);
            }
        }

        private static unsafe void SiluInPlacePointers(float* v, int count)
        {
            int i = 0;
            if (Avx512F.IsSupported && count >= 16)
            {
                var signMask = Vector512.Create(-0.0f);
                var zero = Vector512<float>.Zero;
                var one = Vector512.Create(1.0f);
                var maxAbs = Vector512.Create(87.3f);
                for (; i + 16 <= count; i += 16)
                {
                    Vector512<float> x = Vector512.Load(v + i);
                    Vector512<float> absX = Avx512F.Min(Vector512.AndNot(x, signMask), maxAbs);
                    Vector512<float> e = FastExpNegAvx512(absX);
                    Vector512<float> inv = Avx512F.Divide(one, Avx512F.Add(one, e));
                    Vector512<float> negSig = Avx512F.Multiply(e, inv);
                    Vector512<float> sig = Vector512.ConditionalSelect(Vector512.LessThan(x, zero), negSig, inv);
                    Vector512.Store(Avx512F.Multiply(x, sig), v + i);
                }
            }
            else if (Avx2.IsSupported && Fma.IsSupported && count >= 8)
            {
                var signMask = Vector256.Create(-0.0f);
                var zero = Vector256<float>.Zero;
                var one = Vector256.Create(1.0f);
                var maxAbs = Vector256.Create(87.3f);
                for (; i + 8 <= count; i += 8)
                {
                    Vector256<float> x = Vector256.Load(v + i);
                    Vector256<float> absX = Avx.Min(Avx.AndNot(signMask, x), maxAbs);
                    Vector256<float> e = FastExpNegAvx2(absX);
                    Vector256<float> inv = Avx.Divide(one, Avx.Add(one, e));
                    Vector256<float> negSig = Avx.Multiply(e, inv);
                    Vector256<float> sig = Avx.BlendVariable(inv, negSig, Avx.CompareLessThan(x, zero));
                    Vector256.Store(Avx.Multiply(x, sig), v + i);
                }
            }

            for (; i < count; i++)
            {
                v[i] = Silu(v[i]);
            }
        }

        // Vectorized exp(-a) for a in [0, 87.3f]: Cody-Waite range reduction + degree-6 polynomial (< 2e-7 rel err).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<float> FastExpNegAvx512(Vector512<float> a)
        {
            Vector512<float> t = Vector512.Negate(a);
            Vector512<float> z = Avx512F.Multiply(t, Vector512.Create(1.4426950408889634f));
            Vector512<int> ni = Avx512F.ConvertToVector512Int32(z);
            Vector512<float> nf = Avx512F.ConvertToVector512Single(ni);
            Vector512<float> r = Avx512F.FusedMultiplyAddNegated(nf, Vector512.Create(0.693359375f), t);
            r = Avx512F.FusedMultiplyAddNegated(nf, Vector512.Create(-2.12194440e-4f), r);

            Vector512<float> p = Vector512.Create(0.0013888889f);
            p = Avx512F.FusedMultiplyAdd(p, r, Vector512.Create(0.008333334f));
            p = Avx512F.FusedMultiplyAdd(p, r, Vector512.Create(0.041666668f));
            p = Avx512F.FusedMultiplyAdd(p, r, Vector512.Create(0.16666667f));
            p = Avx512F.FusedMultiplyAdd(p, r, Vector512.Create(0.5f));
            p = Avx512F.FusedMultiplyAdd(p, r, Vector512.Create(1.0f));
            p = Avx512F.FusedMultiplyAdd(p, r, Vector512.Create(1.0f));

            Vector512<float> pow2 = Vector512.AsSingle(Avx512F.ShiftLeftLogical(Avx512F.Add(ni, Vector512.Create(127)), 23));
            return Avx512F.Multiply(p, pow2);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> FastExpNegAvx2(Vector256<float> a)
        {
            Vector256<float> t = Vector256.Negate(a);
            Vector256<float> z = Avx.Multiply(t, Vector256.Create(1.4426950408889634f));
            Vector256<int> ni = Avx.ConvertToVector256Int32(z);
            Vector256<float> nf = Avx.ConvertToVector256Single(ni);
            Vector256<float> r = Fma.MultiplyAddNegated(nf, Vector256.Create(0.693359375f), t);
            r = Fma.MultiplyAddNegated(nf, Vector256.Create(-2.12194440e-4f), r);

            Vector256<float> p = Vector256.Create(0.0013888889f);
            p = Fma.MultiplyAdd(p, r, Vector256.Create(0.008333334f));
            p = Fma.MultiplyAdd(p, r, Vector256.Create(0.041666668f));
            p = Fma.MultiplyAdd(p, r, Vector256.Create(0.16666667f));
            p = Fma.MultiplyAdd(p, r, Vector256.Create(0.5f));
            p = Fma.MultiplyAdd(p, r, Vector256.Create(1.0f));
            p = Fma.MultiplyAdd(p, r, Vector256.Create(1.0f));

            Vector256<float> pow2 = Vector256.AsSingle(Avx2.ShiftLeftLogical(Avx2.Add(ni, Vector256.Create(127)), 23));
            return Avx.Multiply(p, pow2);
        }

        /// <summary>dst[dstOffset + i] += src[srcOffset + i] for i in [0, count).</summary>
        public static unsafe void AddInPlace(float[] dst, int dstOffset, float[] src, int srcOffset, int count)
        {
            CheckRange(dst, dstOffset, count);
            CheckRange(src, srcOffset, count);
            fixed (float* pd = dst, ps = src)
            {
                AddInPlacePointers(pd + dstOffset, ps + srcOffset, count);
            }
        }

        private static unsafe void AddInPlacePointers(float* d, float* s, int count)
        {
            int i = 0;
            if (Avx512F.IsSupported && count >= 16)
            {
                for (; i + 16 <= count; i += 16)
                {
                    Vector512.Store(Avx512F.Add(Vector512.Load(d + i), Vector512.Load(s + i)), d + i);
                }
            }
            else if (Avx.IsSupported && count >= 8)
            {
                for (; i + 8 <= count; i += 8)
                {
                    Vector256.Store(Avx.Add(Vector256.Load(d + i), Vector256.Load(s + i)), d + i);
                }
            }

            for (; i < count; i++)
            {
                d[i] += s[i];
            }
        }

        /// <summary>Adds one vector of length dim to each of rows contiguous rows of dst.</summary>
        public static unsafe void AddRowBroadcast(float[] dst, int dstOffset, int rows, int dim, float[] vec)
        {
            if (rows <= 0 || vec == null)
            {
                return;
            }

            CheckRange(dst, dstOffset, rows * dim);
            CheckRange(vec, 0, dim);
            fixed (float* pd = dst, pv = vec)
            {
                for (int r = 0; r < rows; r++)
                {
                    AddInPlacePointers(pd + dstOffset + r * dim, pv, dim);
                }
            }
        }

        // Accelerate's reduce_add of 8 lanes held as two Vector4: the halves added, then the halves of those.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ReduceLanes(Vector4 low, Vector4 high)
        {
            Vector4 t = low + high;
            return (t.X + t.Z) + (t.Y + t.W);
        }

        private static void CheckRange(float[] array, int offset, int count)
        {
            if (offset < 0 || count < 0 || offset > array.Length - count)
            {
                throw new ArgumentOutOfRangeException(nameof(offset), "the range runs past a buffer");
            }
        }

        /// <summary>Contiguous sum of values[offset, offset + count).</summary>
        public static unsafe float Sum(float[] values, int offset, int count)
        {
            CheckRange(values, offset, count);
            fixed (float* pv = values)
            {
                return SumPointers(pv + offset, count);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe float SumPointers(float* v, int count)
        {
            int i = 0;
            float total = 0f;
            if (Avx512F.IsSupported && count >= 16)
            {
                Vector512<float> acc = Vector512<float>.Zero;
                for (; i + 16 <= count; i += 16)
                {
                    acc = Avx512F.Add(acc, Vector512.Load(v + i));
                }

                total = Vector512.Sum(acc);
            }
            else if (Avx.IsSupported && count >= 8)
            {
                Vector256<float> acc = Vector256<float>.Zero;
                for (; i + 8 <= count; i += 8)
                {
                    acc = Avx.Add(acc, Vector256.Load(v + i));
                }

                total = Vector256.Sum(acc);
            }
            else
            {
                Vector4 low = Vector4.Zero, high = Vector4.Zero;
                for (; i + 8 <= count; i += 8)
                {
                    low += *(Vector4*)(v + i);
                    high += *(Vector4*)(v + i + 4);
                }

                total = ReduceLanes(low, high);
            }

            for (; i < count; i++)
            {
                total += v[i];
            }

            return total;
        }

        /// <summary>mx::sum(a * b, -1).</summary>
        public static unsafe float SumOfProducts(float[] a, int aOffset, float[] b, int bOffset, int count)
        {
            CheckRange(a, aOffset, count);
            CheckRange(b, bOffset, count);
            fixed (float* pa = a, pb = b)
            {
                return DotPointers(pa + aOffset, pb + bOffset, count);
            }
        }

        /// <summary>LayerNorm on one row of length dim.</summary>
        public static unsafe void LayerNorm(float[] x, int xOffset, LayerNormParams p, float eps, float[] y, int yOffset, int dim)
        {
            CheckRange(x, xOffset, dim);
            CheckRange(y, yOffset, dim);
            CheckRange(p.Weight, 0, dim);
            CheckRange(p.Bias, 0, dim);
            fixed (float* px = x, py = y, pw = p.Weight, pb = p.Bias)
            {
                LayerNormRow(px + xOffset, pw, pb, eps, py + yOffset, dim);
            }
        }

        /// <summary>LayerNorm on rows contiguous rows of length dim.</summary>
        public static unsafe void LayerNormBatch(float[] x, int xOffset, int xStride, LayerNormParams p, float eps,
            float[] y, int yOffset, int yStride, int rows, int dim)
        {
            if (rows <= 0)
            {
                return;
            }

            CheckRange(x, xOffset, (rows - 1) * xStride + dim);
            CheckRange(y, yOffset, (rows - 1) * yStride + dim);
            CheckRange(p.Weight, 0, dim);
            CheckRange(p.Bias, 0, dim);
            fixed (float* px = x, py = y, pw = p.Weight, pb = p.Bias)
            {
                for (int r = 0; r < rows; r++)
                {
                    LayerNormRow(px + xOffset + r * xStride, pw, pb, eps, py + yOffset + r * yStride, dim);
                }
            }
        }

        private static unsafe void LayerNormRow(float* xs, float* pw, float* pb, float eps, float* ys, int dim)
        {
            float inverseCount = 1f / dim;
            float mean = SumPointers(xs, dim) * inverseCount;
            float squares = 0f;
            int i = 0;
            if (Avx512F.IsSupported && dim >= 16)
            {
                Vector512<float> meanV = Vector512.Create(mean);
                Vector512<float> sq = Vector512<float>.Zero;
                for (; i + 16 <= dim; i += 16)
                {
                    Vector512<float> c = Avx512F.Subtract(Vector512.Load(xs + i), meanV);
                    sq = Avx512F.FusedMultiplyAdd(c, c, sq);
                }

                squares = Vector512.Sum(sq);
                for (; i < dim; i++)
                {
                    float c = xs[i] - mean;
                    squares += c * c;
                }

                float scale = 1f / MathF.Sqrt(squares * inverseCount + eps);
                Vector512<float> scaleV = Vector512.Create(scale);
                i = 0;
                for (; i + 16 <= dim; i += 16)
                {
                    Vector512<float> normed = Avx512F.Multiply(Avx512F.Subtract(Vector512.Load(xs + i), meanV), scaleV);
                    Vector512.Store(Avx512F.FusedMultiplyAdd(normed, Vector512.Load(pw + i), Vector512.Load(pb + i)), ys + i);
                }

                for (; i < dim; i++)
                {
                    ys[i] = ((xs[i] - mean) * scale) * pw[i] + pb[i];
                }

                return;
            }

            if (Avx2.IsSupported && Fma.IsSupported && dim >= 8)
            {
                Vector256<float> meanV = Vector256.Create(mean);
                Vector256<float> sq = Vector256<float>.Zero;
                for (; i + 8 <= dim; i += 8)
                {
                    Vector256<float> c = Avx.Subtract(Vector256.Load(xs + i), meanV);
                    sq = Fma.MultiplyAdd(c, c, sq);
                }

                squares = Vector256.Sum(sq);
                for (; i < dim; i++)
                {
                    float c = xs[i] - mean;
                    squares += c * c;
                }

                float scale = 1f / MathF.Sqrt(squares * inverseCount + eps);
                Vector256<float> scaleV = Vector256.Create(scale);
                i = 0;
                for (; i + 8 <= dim; i += 8)
                {
                    Vector256<float> normed = Avx.Multiply(Avx.Subtract(Vector256.Load(xs + i), meanV), scaleV);
                    Vector256.Store(Fma.MultiplyAdd(normed, Vector256.Load(pw + i), Vector256.Load(pb + i)), ys + i);
                }

                for (; i < dim; i++)
                {
                    ys[i] = ((xs[i] - mean) * scale) * pw[i] + pb[i];
                }

                return;
            }

            var mean4 = new Vector4(mean);
            Vector4 low = Vector4.Zero, high = Vector4.Zero;
            for (; i + 8 <= dim; i += 8)
            {
                Vector4 c0 = *(Vector4*)(xs + i) - mean4;
                Vector4 c1 = *(Vector4*)(xs + i + 4) - mean4;
                low += c0 * c0;
                high += c1 * c1;
            }

            squares = ReduceLanes(low, high);
            for (; i < dim; i++)
            {
                float c = xs[i] - mean;
                squares += c * c;
            }

            float sc = 1f / MathF.Sqrt(squares * inverseCount + eps);
            var scale4 = new Vector4(sc);
            i = 0;
            for (; i + 4 <= dim; i += 4)
            {
                Vector4 normed = (*(Vector4*)(xs + i) - mean4) * scale4;
                *(Vector4*)(ys + i) = normed * *(Vector4*)(pw + i) + *(Vector4*)(pb + i);
            }

            for (; i < dim; i++)
            {
                ys[i] = ((xs[i] - mean) * sc) * pw[i] + pb[i];
            }
        }

        /// <summary>Masked softmax of row[offset, offset + count) in place.</summary>
        public static void Softmax(float[] row, int offset, int count, bool[] valid)
        {
            float max = float.NegativeInfinity;
            for (int j = 0; j < count; j++)
            {
                if (valid[j] && row[offset + j] > max)
                {
                    max = row[offset + j];
                }
            }

            float total = 0f;
            for (int j = 0; j < count; j++)
            {
                float e = valid[j] ? MathF.Exp(row[offset + j] - max) : 0f;
                row[offset + j] = e;
                total += e;
            }

            float inverse = 1f / total;
            for (int j = 0; j < count; j++)
            {
                row[offset + j] *= inverse;
            }
        }

        /// <summary>Vectorized softmax over contiguous unmasked scores[0, count) in place.</summary>
        public static unsafe void SoftmaxContiguous(float* scores, int count)
        {
            if (count <= 0)
            {
                return;
            }

            float max = scores[0];
            for (int j = 1; j < count; j++)
            {
                if (scores[j] > max)
                {
                    max = scores[j];
                }
            }

            float total = 0f;
            int i = 0;
            if (Avx512F.IsSupported && count >= 16)
            {
                Vector512<float> maxV = Vector512.Create(max);
                Vector512<float> clampV = Vector512.Create(87.3f);
                Vector512<float> sumV = Vector512<float>.Zero;
                for (; i + 16 <= count; i += 16)
                {
                    Vector512<float> diff = Avx512F.Min(Avx512F.Subtract(maxV, Vector512.Load(scores + i)), clampV);
                    Vector512<float> e = FastExpNegAvx512(diff);
                    Vector512.Store(e, scores + i);
                    sumV = Avx512F.Add(sumV, e);
                }

                total = Vector512.Sum(sumV);
            }
            else if (Avx2.IsSupported && Fma.IsSupported && count >= 8)
            {
                Vector256<float> maxV = Vector256.Create(max);
                Vector256<float> clampV = Vector256.Create(87.3f);
                Vector256<float> sumV = Vector256<float>.Zero;
                for (; i + 8 <= count; i += 8)
                {
                    Vector256<float> diff = Avx.Min(Avx.Subtract(maxV, Vector256.Load(scores + i)), clampV);
                    Vector256<float> e = FastExpNegAvx2(diff);
                    Vector256.Store(e, scores + i);
                    sumV = Avx.Add(sumV, e);
                }

                total = Vector256.Sum(sumV);
            }

            for (; i < count; i++)
            {
                float e = MathF.Exp(scores[i] - max);
                scores[i] = e;
                total += e;
            }

            float inv = 1f / total;
            i = 0;
            if (Avx512F.IsSupported && count >= 16)
            {
                Vector512<float> invV = Vector512.Create(inv);
                for (; i + 16 <= count; i += 16)
                {
                    Vector512.Store(Avx512F.Multiply(Vector512.Load(scores + i), invV), scores + i);
                }
            }
            else if (Avx.IsSupported && count >= 8)
            {
                Vector256<float> invV = Vector256.Create(inv);
                for (; i + 8 <= count; i += 8)
                {
                    Vector256.Store(Avx.Multiply(Vector256.Load(scores + i), invV), scores + i);
                }
            }

            for (; i < count; i++)
            {
                scores[i] *= inv;
            }
        }

        /// <summary>MLX's logsumexp of values[offset, offset + count) (backend/cpu/logsumexp.cpp).</summary>
        public static float LogSumExp(float[] values, int offset, int count)
        {
            float max = float.NegativeInfinity;
            for (int j = 0; j < count; j++)
            {
                max = Math.Max(max, values[offset + j]);
            }

            float total = 0f;
            for (int j = 0; j < count; j++)
            {
                total += MathF.Exp(values[offset + j] - max);
            }

            return float.IsInfinity(max) ? max : MathF.Log(total) + max;
        }

        /// <summary>
        /// y = x W^T + b for <paramref name="rows"/> rows: x row r at xOffset + r * xStride, y row r at
        /// yOffset + r * yStride (W row-major [Out, In]).
        /// </summary>
        public static unsafe void Linear(float[] x, int xOffset, int xStride, LinearParams p, float[] y, int yOffset,
            int yStride, int rows)
        {
            if (rows <= 0)
            {
                return;
            }

            int inDim = p.In;
            int outDim = p.Out;
            CheckRange(x, xOffset, (rows - 1) * xStride + inDim);
            CheckRange(y, yOffset, (rows - 1) * yStride + outDim);

            if (rows >= 2 && p.PackedWeight != null)
            {
                fixed (float* px = x, ppw = p.PackedWeight, pw = p.Weight, pb = p.Bias, py = y)
                {
                    GemmPacked(px + xOffset, xStride, ppw, pw, pb, py + yOffset, yStride, rows, inDim, outDim);
                }

                return;
            }

            fixed (float* px = x, pw = p.Weight, pb = p.Bias, py = y)
            {
                for (int r = 0; r < rows; r++)
                {
                    MatVec(px + xOffset + r * xStride, pw, inDim, inDim, outDim, pb, py + yOffset + r * yStride);
                }
            }
        }

        /// <summary>
        /// One part of a linear layer's inputs: y[o] = sum over i &lt; d of W[o, columnOffset + i] x[i], with no
        /// bias, for the d = p.Out outputs.
        /// </summary>
        public static unsafe void LinearPart(float[] x, int xOffset, LinearParams p, int columnOffset, float[] y, int yOffset)
        {
            int inDim = p.Out;
            if (columnOffset < 0 || columnOffset + inDim > p.In)
            {
                throw new ArgumentOutOfRangeException(nameof(columnOffset));
            }

            CheckRange(x, xOffset, inDim);
            CheckRange(y, yOffset, p.Out);
            fixed (float* px = x, pw = p.Weight, py = y)
            {
                MatVec(px + xOffset, pw + columnOffset, p.In, inDim, p.Out, null, py + yOffset);
            }
        }

        private static unsafe void GemmPacked(float* x, int xStride, float* packedW, float* rawW, float* bias,
            float* y, int yStride, int rows, int inDim, int outDim)
        {
            int panels32 = outDim >> 5;
            bool hasPanel16 = (outDim & 16) != 0;
            int panel32Stride = inDim << 5;
            float* panel16Ptr = packedW + panels32 * panel32Stride;

            if (Avx512F.IsSupported)
            {
                for (int p = 0; p < panels32; p++)
                {
                    int col = p << 5;
                    float* pw = packedW + p * panel32Stride;
                    Vector512<float> b0 = bias != null ? Vector512.Load(bias + col) : Vector512<float>.Zero;
                    Vector512<float> b1 = bias != null ? Vector512.Load(bias + col + 16) : Vector512<float>.Zero;

                    int r = 0;
                    for (; r + 8 <= rows; r += 8)
                    {
                        float* x0 = x + r * xStride;
                        float* x1 = x0 + xStride;
                        float* x2 = x1 + xStride;
                        float* x3 = x2 + xStride;
                        float* x4 = x3 + xStride;
                        float* x5 = x4 + xStride;
                        float* x6 = x5 + xStride;
                        float* x7 = x6 + xStride;

                        Vector512<float> c00 = Vector512<float>.Zero, c01 = Vector512<float>.Zero;
                        Vector512<float> c10 = Vector512<float>.Zero, c11 = Vector512<float>.Zero;
                        Vector512<float> c20 = Vector512<float>.Zero, c21 = Vector512<float>.Zero;
                        Vector512<float> c30 = Vector512<float>.Zero, c31 = Vector512<float>.Zero;
                        Vector512<float> c40 = Vector512<float>.Zero, c41 = Vector512<float>.Zero;
                        Vector512<float> c50 = Vector512<float>.Zero, c51 = Vector512<float>.Zero;
                        Vector512<float> c60 = Vector512<float>.Zero, c61 = Vector512<float>.Zero;
                        Vector512<float> c70 = Vector512<float>.Zero, c71 = Vector512<float>.Zero;

                        float* wp = pw;
                        for (int k = 0; k < inDim; k++)
                        {
                            Vector512<float> w0 = Vector512.Load(wp);
                            Vector512<float> w1 = Vector512.Load(wp + 16);
                            wp += 32;

                            Vector512<float> a0 = Vector512.Create(x0[k]);
                            c00 = Avx512F.FusedMultiplyAdd(a0, w0, c00);
                            c01 = Avx512F.FusedMultiplyAdd(a0, w1, c01);

                            Vector512<float> a1 = Vector512.Create(x1[k]);
                            c10 = Avx512F.FusedMultiplyAdd(a1, w0, c10);
                            c11 = Avx512F.FusedMultiplyAdd(a1, w1, c11);

                            Vector512<float> a2 = Vector512.Create(x2[k]);
                            c20 = Avx512F.FusedMultiplyAdd(a2, w0, c20);
                            c21 = Avx512F.FusedMultiplyAdd(a2, w1, c21);

                            Vector512<float> a3 = Vector512.Create(x3[k]);
                            c30 = Avx512F.FusedMultiplyAdd(a3, w0, c30);
                            c31 = Avx512F.FusedMultiplyAdd(a3, w1, c31);

                            Vector512<float> a4 = Vector512.Create(x4[k]);
                            c40 = Avx512F.FusedMultiplyAdd(a4, w0, c40);
                            c41 = Avx512F.FusedMultiplyAdd(a4, w1, c41);

                            Vector512<float> a5 = Vector512.Create(x5[k]);
                            c50 = Avx512F.FusedMultiplyAdd(a5, w0, c50);
                            c51 = Avx512F.FusedMultiplyAdd(a5, w1, c51);

                            Vector512<float> a6 = Vector512.Create(x6[k]);
                            c60 = Avx512F.FusedMultiplyAdd(a6, w0, c60);
                            c61 = Avx512F.FusedMultiplyAdd(a6, w1, c61);

                            Vector512<float> a7 = Vector512.Create(x7[k]);
                            c70 = Avx512F.FusedMultiplyAdd(a7, w0, c70);
                            c71 = Avx512F.FusedMultiplyAdd(a7, w1, c71);
                        }

                        float* y0 = y + r * yStride + col;
                        Vector512.Store(Avx512F.Add(c00, b0), y0);
                        Vector512.Store(Avx512F.Add(c01, b1), y0 + 16);
                        float* y1 = y0 + yStride;
                        Vector512.Store(Avx512F.Add(c10, b0), y1);
                        Vector512.Store(Avx512F.Add(c11, b1), y1 + 16);
                        float* y2 = y1 + yStride;
                        Vector512.Store(Avx512F.Add(c20, b0), y2);
                        Vector512.Store(Avx512F.Add(c21, b1), y2 + 16);
                        float* y3 = y2 + yStride;
                        Vector512.Store(Avx512F.Add(c30, b0), y3);
                        Vector512.Store(Avx512F.Add(c31, b1), y3 + 16);
                        float* y4 = y3 + yStride;
                        Vector512.Store(Avx512F.Add(c40, b0), y4);
                        Vector512.Store(Avx512F.Add(c41, b1), y4 + 16);
                        float* y5 = y4 + yStride;
                        Vector512.Store(Avx512F.Add(c50, b0), y5);
                        Vector512.Store(Avx512F.Add(c51, b1), y5 + 16);
                        float* y6 = y5 + yStride;
                        Vector512.Store(Avx512F.Add(c60, b0), y6);
                        Vector512.Store(Avx512F.Add(c61, b1), y6 + 16);
                        float* y7 = y6 + yStride;
                        Vector512.Store(Avx512F.Add(c70, b0), y7);
                        Vector512.Store(Avx512F.Add(c71, b1), y7 + 16);
                    }

                    for (; r + 4 <= rows; r += 4)
                    {
                        float* x0 = x + r * xStride;
                        float* x1 = x0 + xStride;
                        float* x2 = x1 + xStride;
                        float* x3 = x2 + xStride;
                        Vector512<float> c00 = Vector512<float>.Zero, c01 = Vector512<float>.Zero;
                        Vector512<float> c10 = Vector512<float>.Zero, c11 = Vector512<float>.Zero;
                        Vector512<float> c20 = Vector512<float>.Zero, c21 = Vector512<float>.Zero;
                        Vector512<float> c30 = Vector512<float>.Zero, c31 = Vector512<float>.Zero;
                        float* wp = pw;
                        for (int k = 0; k < inDim; k++)
                        {
                            Vector512<float> w0 = Vector512.Load(wp);
                            Vector512<float> w1 = Vector512.Load(wp + 16);
                            wp += 32;

                            Vector512<float> a0 = Vector512.Create(x0[k]);
                            c00 = Avx512F.FusedMultiplyAdd(a0, w0, c00);
                            c01 = Avx512F.FusedMultiplyAdd(a0, w1, c01);

                            Vector512<float> a1 = Vector512.Create(x1[k]);
                            c10 = Avx512F.FusedMultiplyAdd(a1, w0, c10);
                            c11 = Avx512F.FusedMultiplyAdd(a1, w1, c11);

                            Vector512<float> a2 = Vector512.Create(x2[k]);
                            c20 = Avx512F.FusedMultiplyAdd(a2, w0, c20);
                            c21 = Avx512F.FusedMultiplyAdd(a2, w1, c21);

                            Vector512<float> a3 = Vector512.Create(x3[k]);
                            c30 = Avx512F.FusedMultiplyAdd(a3, w0, c30);
                            c31 = Avx512F.FusedMultiplyAdd(a3, w1, c31);
                        }

                        float* y0 = y + r * yStride + col;
                        Vector512.Store(Avx512F.Add(c00, b0), y0);
                        Vector512.Store(Avx512F.Add(c01, b1), y0 + 16);
                        float* y1 = y0 + yStride;
                        Vector512.Store(Avx512F.Add(c10, b0), y1);
                        Vector512.Store(Avx512F.Add(c11, b1), y1 + 16);
                        float* y2 = y1 + yStride;
                        Vector512.Store(Avx512F.Add(c20, b0), y2);
                        Vector512.Store(Avx512F.Add(c21, b1), y2 + 16);
                        float* y3 = y2 + yStride;
                        Vector512.Store(Avx512F.Add(c30, b0), y3);
                        Vector512.Store(Avx512F.Add(c31, b1), y3 + 16);
                    }

                    for (; r < rows; r++)
                    {
                        float* x0 = x + r * xStride;
                        Vector512<float> c00 = Vector512<float>.Zero, c01 = Vector512<float>.Zero;
                        float* wp = pw;
                        for (int k = 0; k < inDim; k++)
                        {
                            Vector512<float> a0 = Vector512.Create(x0[k]);
                            c00 = Avx512F.FusedMultiplyAdd(a0, Vector512.Load(wp), c00);
                            c01 = Avx512F.FusedMultiplyAdd(a0, Vector512.Load(wp + 16), c01);
                            wp += 32;
                        }

                        float* y0 = y + r * yStride + col;
                        Vector512.Store(Avx512F.Add(c00, b0), y0);
                        Vector512.Store(Avx512F.Add(c01, b1), y0 + 16);
                    }
                }

                if (hasPanel16)
                {
                    int col = panels32 << 5;
                    Vector512<float> b0 = bias != null ? Vector512.Load(bias + col) : Vector512<float>.Zero;
                    int r = 0;
                    for (; r + 4 <= rows; r += 4)
                    {
                        float* x0 = x + r * xStride;
                        float* x1 = x0 + xStride;
                        float* x2 = x1 + xStride;
                        float* x3 = x2 + xStride;
                        Vector512<float> c0 = Vector512<float>.Zero, c1 = Vector512<float>.Zero;
                        Vector512<float> c2 = Vector512<float>.Zero, c3 = Vector512<float>.Zero;
                        float* wp = panel16Ptr;
                        for (int k = 0; k < inDim; k++)
                        {
                            Vector512<float> w0 = Vector512.Load(wp);
                            wp += 16;
                            c0 = Avx512F.FusedMultiplyAdd(Vector512.Create(x0[k]), w0, c0);
                            c1 = Avx512F.FusedMultiplyAdd(Vector512.Create(x1[k]), w0, c1);
                            c2 = Avx512F.FusedMultiplyAdd(Vector512.Create(x2[k]), w0, c2);
                            c3 = Avx512F.FusedMultiplyAdd(Vector512.Create(x3[k]), w0, c3);
                        }

                        float* y0 = y + r * yStride + col;
                        Vector512.Store(Avx512F.Add(c0, b0), y0);
                        Vector512.Store(Avx512F.Add(c1, b0), y0 + yStride);
                        Vector512.Store(Avx512F.Add(c2, b0), y0 + 2 * yStride);
                        Vector512.Store(Avx512F.Add(c3, b0), y0 + 3 * yStride);
                    }

                    for (; r < rows; r++)
                    {
                        float* x0 = x + r * xStride;
                        Vector512<float> c0 = Vector512<float>.Zero;
                        float* wp = panel16Ptr;
                        for (int k = 0; k < inDim; k++)
                        {
                            c0 = Avx512F.FusedMultiplyAdd(Vector512.Create(x0[k]), Vector512.Load(wp), c0);
                            wp += 16;
                        }

                        Vector512.Store(Avx512F.Add(c0, b0), y + r * yStride + col);
                    }
                }
            }
            else if (Avx2.IsSupported && Fma.IsSupported)
            {
                for (int p = 0; p < panels32; p++)
                {
                    int col = p << 5;
                    float* pw = packedW + p * panel32Stride;
                    GemmAvx2Strip16(x, xStride, pw, 32, bias, col, y, yStride, rows, inDim);
                    GemmAvx2Strip16(x, xStride, pw + 16, 32, bias, col + 16, y, yStride, rows, inDim);
                }

                if (hasPanel16)
                {
                    GemmAvx2Strip16(x, xStride, panel16Ptr, 16, bias, panels32 << 5, y, yStride, rows, inDim);
                }
            }
            else
            {
                int packedCols = (panels32 << 5) + (hasPanel16 ? 16 : 0);
                for (int r = 0; r < rows; r++)
                {
                    MatVec(x + r * xStride, rawW, inDim, inDim, packedCols, bias, y + r * yStride);
                }
            }

            int tailCol = (panels32 << 5) + (hasPanel16 ? 16 : 0);
            if (tailCol < outDim)
            {
                int tailCount = outDim - tailCol;
                float* tailW = rawW + tailCol * inDim;
                float* tailBias = bias != null ? bias + tailCol : null;
                for (int r = 0; r < rows; r++)
                {
                    MatVec(x + r * xStride, tailW, inDim, inDim, tailCount, tailBias, y + r * yStride + tailCol);
                }
            }
        }

        private static unsafe void GemmAvx2Strip16(float* x, int xStride, float* pw, int wStep, float* bias, int col,
            float* y, int yStride, int rows, int inDim)
        {
            Vector256<float> b0 = bias != null ? Vector256.Load(bias + col) : Vector256<float>.Zero;
            Vector256<float> b1 = bias != null ? Vector256.Load(bias + col + 8) : Vector256<float>.Zero;

            int r = 0;
            for (; r + 4 <= rows; r += 4)
            {
                float* x0 = x + r * xStride;
                float* x1 = x0 + xStride;
                float* x2 = x1 + xStride;
                float* x3 = x2 + xStride;

                Vector256<float> c00 = Vector256<float>.Zero, c01 = Vector256<float>.Zero;
                Vector256<float> c10 = Vector256<float>.Zero, c11 = Vector256<float>.Zero;
                Vector256<float> c20 = Vector256<float>.Zero, c21 = Vector256<float>.Zero;
                Vector256<float> c30 = Vector256<float>.Zero, c31 = Vector256<float>.Zero;

                float* wp = pw;
                for (int k = 0; k < inDim; k++)
                {
                    Vector256<float> w0 = Vector256.Load(wp);
                    Vector256<float> w1 = Vector256.Load(wp + 8);
                    wp += wStep;

                    Vector256<float> a0 = Vector256.Create(x0[k]);
                    c00 = Fma.MultiplyAdd(a0, w0, c00);
                    c01 = Fma.MultiplyAdd(a0, w1, c01);

                    Vector256<float> a1 = Vector256.Create(x1[k]);
                    c10 = Fma.MultiplyAdd(a1, w0, c10);
                    c11 = Fma.MultiplyAdd(a1, w1, c11);

                    Vector256<float> a2 = Vector256.Create(x2[k]);
                    c20 = Fma.MultiplyAdd(a2, w0, c20);
                    c21 = Fma.MultiplyAdd(a2, w1, c21);

                    Vector256<float> a3 = Vector256.Create(x3[k]);
                    c30 = Fma.MultiplyAdd(a3, w0, c30);
                    c31 = Fma.MultiplyAdd(a3, w1, c31);
                }

                float* y0 = y + r * yStride + col;
                Vector256.Store(Avx.Add(c00, b0), y0);
                Vector256.Store(Avx.Add(c01, b1), y0 + 8);
                float* y1 = y0 + yStride;
                Vector256.Store(Avx.Add(c10, b0), y1);
                Vector256.Store(Avx.Add(c11, b1), y1 + 8);
                float* y2 = y1 + yStride;
                Vector256.Store(Avx.Add(c20, b0), y2);
                Vector256.Store(Avx.Add(c21, b1), y2 + 8);
                float* y3 = y2 + yStride;
                Vector256.Store(Avx.Add(c30, b0), y3);
                Vector256.Store(Avx.Add(c31, b1), y3 + 8);
            }

            for (; r < rows; r++)
            {
                float* x0 = x + r * xStride;
                Vector256<float> c00 = Vector256<float>.Zero, c01 = Vector256<float>.Zero;
                float* wp = pw;
                for (int k = 0; k < inDim; k++)
                {
                    Vector256<float> a0 = Vector256.Create(x0[k]);
                    c00 = Fma.MultiplyAdd(a0, Vector256.Load(wp), c00);
                    c01 = Fma.MultiplyAdd(a0, Vector256.Load(wp + 8), c01);
                    wp += wStep;
                }

                float* y0 = y + r * yStride + col;
                Vector256.Store(Avx.Add(c00, b0), y0);
                Vector256.Store(Avx.Add(c01, b1), y0 + 8);
            }
        }

        // Reuse each input vector across four output rows. Uses AVX-512F / AVX2+FMA with scalar tail.
        private static unsafe void MatVec(float* x, float* w, int rowLength, int inDim, int outDim, float* bias, float* y)
        {
            int o = 0;
            if (Avx512F.IsSupported && inDim >= 16)
            {
                int vectorEnd = inDim & ~15;
                for (; o + 4 <= outDim; o += 4)
                {
                    float* w0 = w + o * rowLength;
                    float* w1 = w0 + rowLength;
                    float* w2 = w1 + rowLength;
                    float* w3 = w2 + rowLength;
                    Vector512<float> s0 = Vector512<float>.Zero;
                    Vector512<float> s1 = Vector512<float>.Zero;
                    Vector512<float> s2 = Vector512<float>.Zero;
                    Vector512<float> s3 = Vector512<float>.Zero;
                    for (int i = 0; i < vectorEnd; i += 16)
                    {
                        Vector512<float> input = Vector512.Load(x + i);
                        s0 = Avx512F.FusedMultiplyAdd(input, Vector512.Load(w0 + i), s0);
                        s1 = Avx512F.FusedMultiplyAdd(input, Vector512.Load(w1 + i), s1);
                        s2 = Avx512F.FusedMultiplyAdd(input, Vector512.Load(w2 + i), s2);
                        s3 = Avx512F.FusedMultiplyAdd(input, Vector512.Load(w3 + i), s3);
                    }

                    float t0 = Vector512.Sum(s0);
                    float t1 = Vector512.Sum(s1);
                    float t2 = Vector512.Sum(s2);
                    float t3 = Vector512.Sum(s3);
                    for (int i = vectorEnd; i < inDim; i++)
                    {
                        float xi = x[i];
                        t0 += xi * w0[i];
                        t1 += xi * w1[i];
                        t2 += xi * w2[i];
                        t3 += xi * w3[i];
                    }

                    if (bias != null)
                    {
                        t0 += bias[o];
                        t1 += bias[o + 1];
                        t2 += bias[o + 2];
                        t3 += bias[o + 3];
                    }

                    y[o] = t0;
                    y[o + 1] = t1;
                    y[o + 2] = t2;
                    y[o + 3] = t3;
                }
            }
            else if (Avx2.IsSupported && Fma.IsSupported && inDim >= 8)
            {
                int vectorEnd = inDim & ~7;
                for (; o + 4 <= outDim; o += 4)
                {
                    float* w0 = w + o * rowLength;
                    float* w1 = w0 + rowLength;
                    float* w2 = w1 + rowLength;
                    float* w3 = w2 + rowLength;
                    Vector256<float> s0 = Vector256<float>.Zero;
                    Vector256<float> s1 = Vector256<float>.Zero;
                    Vector256<float> s2 = Vector256<float>.Zero;
                    Vector256<float> s3 = Vector256<float>.Zero;
                    for (int i = 0; i < vectorEnd; i += 8)
                    {
                        Vector256<float> input = Vector256.Load(x + i);
                        s0 = Fma.MultiplyAdd(input, Vector256.Load(w0 + i), s0);
                        s1 = Fma.MultiplyAdd(input, Vector256.Load(w1 + i), s1);
                        s2 = Fma.MultiplyAdd(input, Vector256.Load(w2 + i), s2);
                        s3 = Fma.MultiplyAdd(input, Vector256.Load(w3 + i), s3);
                    }

                    float t0 = Vector256.Sum(s0);
                    float t1 = Vector256.Sum(s1);
                    float t2 = Vector256.Sum(s2);
                    float t3 = Vector256.Sum(s3);
                    for (int i = vectorEnd; i < inDim; i++)
                    {
                        float xi = x[i];
                        t0 += xi * w0[i];
                        t1 += xi * w1[i];
                        t2 += xi * w2[i];
                        t3 += xi * w3[i];
                    }

                    if (bias != null)
                    {
                        t0 += bias[o];
                        t1 += bias[o + 1];
                        t2 += bias[o + 2];
                        t3 += bias[o + 3];
                    }

                    y[o] = t0;
                    y[o + 1] = t1;
                    y[o + 2] = t2;
                    y[o + 3] = t3;
                }
            }
            else
            {
                int vectorEnd = inDim - inDim % Vector<float>.Count;
                for (; o + 4 <= outDim; o += 4)
                {
                    float* w0 = w + o * rowLength;
                    float* w1 = w0 + rowLength;
                    float* w2 = w1 + rowLength;
                    float* w3 = w2 + rowLength;
                    var s0 = Vector<float>.Zero;
                    var s1 = Vector<float>.Zero;
                    var s2 = Vector<float>.Zero;
                    var s3 = Vector<float>.Zero;
                    for (int i = 0; i < vectorEnd; i += Vector<float>.Count)
                    {
                        var input = Vector.Load(x + i);
                        s0 += input * Vector.Load(w0 + i);
                        s1 += input * Vector.Load(w1 + i);
                        s2 += input * Vector.Load(w2 + i);
                        s3 += input * Vector.Load(w3 + i);
                    }

                    float t0 = Vector.Sum(s0);
                    float t1 = Vector.Sum(s1);
                    float t2 = Vector.Sum(s2);
                    float t3 = Vector.Sum(s3);
                    for (int i = vectorEnd; i < inDim; i++)
                    {
                        float xi = x[i];
                        t0 += xi * w0[i];
                        t1 += xi * w1[i];
                        t2 += xi * w2[i];
                        t3 += xi * w3[i];
                    }

                    if (bias != null)
                    {
                        t0 += bias[o];
                        t1 += bias[o + 1];
                        t2 += bias[o + 2];
                        t3 += bias[o + 3];
                    }

                    y[o] = t0;
                    y[o + 1] = t1;
                    y[o + 2] = t2;
                    y[o + 3] = t3;
                }
            }

            for (; o < outDim; o++)
            {
                float t = DotPointers(x, w + o * rowLength, inDim);
                y[o] = bias != null ? t + bias[o] : t;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe float DotPointers(float* a, float* b, int count)
        {
            int i = 0;
            float t = 0f;
            if (Avx512F.IsSupported && count >= 16)
            {
                Vector512<float> s = Vector512<float>.Zero;
                for (; i + 16 <= count; i += 16)
                {
                    s = Avx512F.FusedMultiplyAdd(Vector512.Load(a + i), Vector512.Load(b + i), s);
                }

                t = Vector512.Sum(s);
            }
            else if (Avx2.IsSupported && Fma.IsSupported && count >= 8)
            {
                Vector256<float> s = Vector256<float>.Zero;
                for (; i + 8 <= count; i += 8)
                {
                    s = Fma.MultiplyAdd(Vector256.Load(a + i), Vector256.Load(b + i), s);
                }

                t = Vector256.Sum(s);
            }
            else
            {
                Vector4 s = Vector4.Zero;
                for (; i + 4 <= count; i += 4)
                {
                    s += *(Vector4*)(a + i) * *(Vector4*)(b + i);
                }

                t = (s.X + s.Y) + (s.Z + s.W);
            }

            for (; i < count; i++)
            {
                t += a[i] * b[i];
            }

            return t;
        }

        /// <summary>A dot product, for the products MLX hands to BLAS.</summary>
        public static unsafe float Dot(float[] a, int aOffset, float[] b, int bOffset, int count)
        {
            CheckRange(a, aOffset, count);
            CheckRange(b, bOffset, count);
            fixed (float* pa = a, pb = b)
            {
                return DotPointers(pa + aOffset, pb + bOffset, count);
            }
        }

        /// <summary>
        /// Multi-head SDPA over contiguous packed valid rows: Mq queries against Mk keys/values.
        /// Queries sit at q[i * qStride + h * headDim], keys at kv[j * kvStride + keyBase + h * headDim],
        /// values at kv[j * kvStride + valueBase + h * headDim]. Writes dest[i * d + h * headDim].
        /// </summary>
        public static unsafe void AttendPacked(float[] q, int qStride, float[] kv, int kvStride, int keyBase, int valueBase,
            int mq, int mk, int heads, int headDim, float scale, float[] scaled, float[] scores, float[] dest,
            float[] attnBias = null, int origTokenCount = 0, int[] origIdx = null)
        {
            if (mq <= 0 || mk <= 0)
            {
                return;
            }

            int d = heads * headDim;
            int headBiasStride = attnBias != null ? (origIdx != null ? origTokenCount * origTokenCount : mq * mk) : 0;
            int headBytes = headDim * sizeof(float);
            // Stack-pack contiguous per-head K and V so the inner QK/SV loops stay 100% in L1d cache.
            // Max mk <= 80, headDim <= 64 -> <= 20 KB per buffer on stack.
            bool stackPack = mk * headDim <= 4096;
            float* kPack = stackalloc float[stackPack ? mk * headDim : 1];
            float* vPack = stackalloc float[stackPack ? mk * headDim : 1];

            fixed (float* pq = q, pkv = kv, ps = scaled, pscores = scores, pd = dest, pbias = attnBias)
            fixed (int* pidx = origIdx)
            {
                for (int h = 0; h < heads; h++)
                {
                    int hOff = h * headDim;
                    int kOff = keyBase + hOff;
                    int vOff = valueBase + hOff;
                    float* hBias = pbias != null ? pbias + h * headBiasStride : null;

                    float* kSrc;
                    float* vSrc;
                    int kStride;
                    int vStride;
                    if (stackPack)
                    {
                        for (int j = 0; j < mk; j++)
                        {
                            Buffer.MemoryCopy(pkv + j * kvStride + kOff, kPack + j * headDim, headBytes, headBytes);
                            Buffer.MemoryCopy(pkv + j * kvStride + vOff, vPack + j * headDim, headBytes, headBytes);
                        }

                        kSrc = kPack;
                        vSrc = vPack;
                        kStride = headDim;
                        vStride = headDim;
                    }
                    else
                    {
                        kSrc = pkv + kOff;
                        vSrc = pkv + vOff;
                        kStride = kvStride;
                        vStride = kvStride;
                    }

                    for (int i = 0; i < mq; i++)
                    {
                        float* qs = pq + i * qStride + hOff;
                        ScaleVector(qs, scale, ps, headDim);

                        if (hBias == null)
                        {
                            for (int j = 0; j < mk; j++)
                            {
                                pscores[j] = DotHead(ps, kSrc + j * kStride, headDim);
                            }
                        }
                        else if (pidx != null)
                        {
                            float* rowBias = hBias + pidx[i] * origTokenCount;
                            for (int j = 0; j < mk; j++)
                            {
                                pscores[j] = DotHead(ps, kSrc + j * kStride, headDim) + rowBias[pidx[j]];
                            }
                        }
                        else
                        {
                            float* rowBias = hBias + i * mk;
                            for (int j = 0; j < mk; j++)
                            {
                                pscores[j] = DotHead(ps, kSrc + j * kStride, headDim) + rowBias[j];
                            }
                        }

                        SoftmaxContiguous(pscores, mk);

                        float* outRow = pd + i * d + hOff;
                        WeightedSumHead(pscores, vSrc, vStride, mk, headDim, outRow);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void ScaleVector(float* src, float scale, float* dst, int headDim)
        {
            int c = 0;
            if (Avx.IsSupported && headDim >= 8)
            {
                Vector256<float> sv = Vector256.Create(scale);
                for (; c + 8 <= headDim; c += 8)
                {
                    Vector256.Store(Avx.Multiply(sv, Vector256.Load(src + c)), dst + c);
                }
            }

            for (; c < headDim; c++)
            {
                dst[c] = scale * src[c];
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe float DotHead(float* a, float* b, int headDim)
        {
            if (Avx2.IsSupported && Fma.IsSupported)
            {
                if (headDim == 40)
                {
                    Vector256<float> s0 = Avx.Multiply(Vector256.Load(a), Vector256.Load(b));
                    Vector256<float> s1 = Avx.Multiply(Vector256.Load(a + 8), Vector256.Load(b + 8));
                    s0 = Fma.MultiplyAdd(Vector256.Load(a + 16), Vector256.Load(b + 16), s0);
                    s1 = Fma.MultiplyAdd(Vector256.Load(a + 24), Vector256.Load(b + 24), s1);
                    s0 = Fma.MultiplyAdd(Vector256.Load(a + 32), Vector256.Load(b + 32), s0);
                    return Vector256.Sum(Avx.Add(s0, s1));
                }

                if (headDim == 32)
                {
                    Vector256<float> s0 = Avx.Multiply(Vector256.Load(a), Vector256.Load(b));
                    Vector256<float> s1 = Avx.Multiply(Vector256.Load(a + 8), Vector256.Load(b + 8));
                    s0 = Fma.MultiplyAdd(Vector256.Load(a + 16), Vector256.Load(b + 16), s0);
                    s1 = Fma.MultiplyAdd(Vector256.Load(a + 24), Vector256.Load(b + 24), s1);
                    return Vector256.Sum(Avx.Add(s0, s1));
                }
            }

            return DotPointers(a, b, headDim);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void WeightedSumHead(float* weights, float* vBase, int vStride, int mk, int headDim, float* outRow)
        {
            if (Avx2.IsSupported && Fma.IsSupported)
            {
                if (headDim == 40)
                {
                    Vector256<float> a0 = Vector256<float>.Zero, a1 = Vector256<float>.Zero, a2 = Vector256<float>.Zero;
                    Vector256<float> a3 = Vector256<float>.Zero, a4 = Vector256<float>.Zero;
                    for (int j = 0; j < mk; j++)
                    {
                        Vector256<float> w = Vector256.Create(weights[j]);
                        float* v = vBase + j * vStride;
                        a0 = Fma.MultiplyAdd(w, Vector256.Load(v), a0);
                        a1 = Fma.MultiplyAdd(w, Vector256.Load(v + 8), a1);
                        a2 = Fma.MultiplyAdd(w, Vector256.Load(v + 16), a2);
                        a3 = Fma.MultiplyAdd(w, Vector256.Load(v + 24), a3);
                        a4 = Fma.MultiplyAdd(w, Vector256.Load(v + 32), a4);
                    }

                    Vector256.Store(a0, outRow);
                    Vector256.Store(a1, outRow + 8);
                    Vector256.Store(a2, outRow + 16);
                    Vector256.Store(a3, outRow + 24);
                    Vector256.Store(a4, outRow + 32);
                    return;
                }

                if (headDim == 32)
                {
                    Vector256<float> a0 = Vector256<float>.Zero, a1 = Vector256<float>.Zero;
                    Vector256<float> a2 = Vector256<float>.Zero, a3 = Vector256<float>.Zero;
                    for (int j = 0; j < mk; j++)
                    {
                        Vector256<float> w = Vector256.Create(weights[j]);
                        float* v = vBase + j * vStride;
                        a0 = Fma.MultiplyAdd(w, Vector256.Load(v), a0);
                        a1 = Fma.MultiplyAdd(w, Vector256.Load(v + 8), a1);
                        a2 = Fma.MultiplyAdd(w, Vector256.Load(v + 16), a2);
                        a3 = Fma.MultiplyAdd(w, Vector256.Load(v + 24), a3);
                    }

                    Vector256.Store(a0, outRow);
                    Vector256.Store(a1, outRow + 8);
                    Vector256.Store(a2, outRow + 16);
                    Vector256.Store(a3, outRow + 24);
                    return;
                }
            }

            for (int c = 0; c < headDim; c++)
            {
                outRow[c] = 0f;
            }

            int vectorEnd = headDim & ~3;
            for (int j = 0; j < mk; j++)
            {
                float weight = weights[j];
                var weight4 = new Vector4(weight);
                float* v = vBase + j * vStride;
                int c = 0;
                for (; c < vectorEnd; c += 4)
                {
                    *(Vector4*)(outRow + c) += weight4 * *(Vector4*)(v + c);
                }

                for (; c < headDim; c++)
                {
                    outRow[c] += weight * v[c];
                }
            }
        }
    }
}
