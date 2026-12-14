using System;

namespace SmarterCombatAI.Brain
{
    /// <summary>Builds contextualized world tokens and the pooled context using reusable packed scratch buffers.</summary>
    internal sealed class WorldEncoder
    {
        public const int VerbToken = 1;

        // Verified v1-prefix feature offsets shared across all RimWorld schemas (RimWorldActor).
        public const int SelfStanceWarmupCol = 11;
        public const int SelfIntentMoveCol = 33;
        public const int SelfIntentAttackCol = 34;
        public const int SelfIntentHasTargetCol = 35;
        public const int SelfIntentDxCol = 36;
        public const int SelfIntentDzCol = 37;
        public const float IntentPosTolerance = 0.004f;

        private readonly WorldEncoderParameters p;
        private readonly bool isV5;
        private readonly bool hasGeoBias;
        private readonly bool hasInputSoftcap;
        private readonly int d;
        private readonly int heads;
        private readonly int headDim;
        private readonly int ffn;
        private readonly float eps;
        private readonly float attentionScale;
        private readonly int worldTokens;
        private readonly FamilyRows[] worldFamilies;
        private readonly SchemaFamily self;
        private readonly SchemaFamily context;
        private readonly SchemaFamily enemy;
        private readonly SchemaFamily structure;

        private readonly float[] world;
        private readonly bool[] worldValid;
        private readonly float[] packedWorld;
        private readonly int[] worldValidIdx;
        private int packedWorldCount;

        private readonly float[] rawBatch;
        private readonly float[] packedRows;
        private readonly int[] packedIdx;
        private readonly float[] norm;
        private readonly float[] qkv;
        private readonly float[] attention;
        private readonly float[] scores;
        private readonly float[] query;
        private readonly float[] row;
        private readonly float[] ffnHidden;
        private readonly float[] outProjBuf;
        private readonly float[] keyValue;
        private readonly float[] context2;
        private readonly float[] hContext;

        private readonly float[] tokenPosX;
        private readonly float[] tokenPosZ;
        private readonly bool[] tokenHasPos;
        private readonly bool[] tokenIsAlly;
        private readonly bool[] tokenIsEnemy;
        private readonly bool[] tokenIsEnv;
        private readonly float[] worldGeoBias;
        private readonly float[] crossGeoBias;
        private readonly float[] geoIn;
        private readonly float[] geoHidden;
        private readonly float[] geoOut;

        public WorldEncoder(WorldEncoderParameters parameters, NetworkConfig config, ObservationSchema schema, int crossAttentionRows = 0)
        {
            p = parameters;
            isV5 = config.IsV5;
            hasGeoBias = config.HasGeoBias;
            hasInputSoftcap = config.HasInputSoftcap;
            d = config.DModel;
            heads = config.Heads;
            headDim = config.HeadDim;
            ffn = config.FfnDim;
            eps = config.LayerNormEps;
            attentionScale = 1f / MathF.Sqrt(headDim);

            self = schema.Family("self");
            context = schema.Family("context");
            SchemaFamily verb = schema.Family("verb");
            SchemaFamily mate = schema.Family("teammate");
            enemy = schema.Family("enemy");
            structure = schema.Family("structure");
            SchemaFamily cell = schema.Family("cell_target");
            SchemaFamily hazard = schema.Family("hazard");
            SchemaFamily ability = schema.Family("ability");
            TeammateToken = VerbToken + verb.Rows;
            EnemyToken = TeammateToken + mate.Rows;
            StructureToken = EnemyToken + enemy.Rows;
            int cellToken = StructureToken + structure.Rows;
            int hazardToken = cellToken + cell.Rows;
            AbilityToken = hazardToken + hazard.Rows;
            worldTokens = AbilityToken + ability.Rows;
            worldFamilies = new[]
            {
                new FamilyRows(verb, p.EncVerb, VerbToken),
                new FamilyRows(mate, p.EncTeammate, TeammateToken),
                new FamilyRows(enemy, p.EncEnemy, EnemyToken),
                new FamilyRows(structure, p.EncStructure, StructureToken),
                new FamilyRows(cell, p.EncCellTarget, cellToken),
                new FamilyRows(hazard, p.EncHazard, hazardToken),
                new FamilyRows(ability, p.EncAbility, AbilityToken),
            };

            int maxTokens = Math.Max(worldTokens, crossAttentionRows);
            int maxRawElems = Math.Max(self.Width, context.Width);
            foreach (FamilyRows fam in worldFamilies)
            {
                maxRawElems = Math.Max(maxRawElems, fam.Family.Rows * fam.Family.Width);
            }

            if (schema.TryGetFamily("candidate", out SchemaFamily candFam))
            {
                maxRawElems = Math.Max(maxRawElems, candFam.Rows * candFam.Width);
            }

            if (schema.TryGetFamily("ability_cell", out SchemaFamily abCellFam))
            {
                maxRawElems = Math.Max(maxRawElems, abCellFam.Rows * abCellFam.Width);
            }

            world = new float[worldTokens * d];
            worldValid = new bool[worldTokens];
            packedWorld = new float[worldTokens * d];
            worldValidIdx = new int[worldTokens];

            rawBatch = new float[maxRawElems];
            packedRows = new float[maxTokens * d];
            packedIdx = new int[maxTokens];
            norm = new float[maxTokens * d];
            qkv = new float[maxTokens * 3 * d];
            attention = new float[maxTokens * d];
            scores = new float[maxTokens];
            query = new float[crossAttentionRows * d];
            row = new float[d];
            ffnHidden = new float[maxTokens * Math.Max(ffn, d)];
            outProjBuf = new float[maxTokens * d];
            keyValue = crossAttentionRows == 0 ? Array.Empty<float>() : new float[worldTokens * 2 * d];
            context2 = new float[2 * d];
            hContext = new float[d];

            if (hasGeoBias)
            {
                tokenPosX = new float[worldTokens];
                tokenPosZ = new float[worldTokens];
                tokenHasPos = new bool[worldTokens];
                tokenIsAlly = new bool[worldTokens];
                tokenIsEnemy = new bool[worldTokens];
                tokenIsEnv = new bool[worldTokens];
                worldGeoBias = new float[heads * worldTokens * worldTokens];
                crossGeoBias = crossAttentionRows > 0 ? new float[heads * crossAttentionRows * worldTokens] : Array.Empty<float>();
                geoIn = new float[7];
                geoHidden = new float[16];
                geoOut = new float[heads];

                tokenHasPos[0] = true;
                tokenIsAlly[0] = true;
                for (int i = TeammateToken; i < EnemyToken; i++)
                {
                    tokenHasPos[i] = true;
                    tokenIsAlly[i] = true;
                }

                for (int i = EnemyToken; i < StructureToken; i++)
                {
                    tokenHasPos[i] = true;
                    tokenIsEnemy[i] = true;
                }

                for (int i = StructureToken; i < AbilityToken; i++)
                {
                    tokenHasPos[i] = true;
                    tokenIsEnv[i] = true;
                }
            }
        }

        public int TeammateToken { get; }
        public int EnemyToken { get; }
        public int StructureToken { get; }
        public int AbilityToken { get; }
        public float[] Tokens => world;
        public float[] Context => hContext;

        public void Run(float[] features, byte[] tokenMask)
        {
            // Stage 1: encode valid world tokens directly into contiguous packedWorld[0..mw).
            Array.Clear(world, 0, world.Length);
            Array.Clear(worldValid, 0, worldValid.Length);

            if (hasInputSoftcap)
            {
                Array.Copy(features, self.FeatureOffset, rawBatch, 0, self.Width);
                SoftCap3InPlace(rawBatch, 0, self.Width);
                Encode(rawBatch, 0, p.EncSelf, packedWorld, 0);

                Array.Copy(features, context.FeatureOffset, rawBatch, 0, context.Width);
                SoftCap3InPlace(rawBatch, 0, context.Width);
                Encode(rawBatch, 0, p.EncContext, row, 0);
            }
            else
            {
                Encode(features, self.FeatureOffset, p.EncSelf, packedWorld, 0);
                Encode(features, context.FeatureOffset, p.EncContext, row, 0);
            }
            NetworkMath.AddInPlace(packedWorld, 0, row, 0, d);
            worldValid[0] = true;
            worldValidIdx[0] = 0;
            int mw = 1;

            bool intentAttack = false;
            bool selfWarmup = false;
            float intentDx = 0f;
            float intentDz = 0f;
            if (isV5)
            {
                int selfBase = self.FeatureOffset;
                intentAttack = features[selfBase + SelfIntentAttackCol] > 0.5f
                    && features[selfBase + SelfIntentHasTargetCol] > 0.5f;
                if (intentAttack)
                {
                    selfWarmup = features[selfBase + SelfStanceWarmupCol] > 0.5f;
                    intentDx = features[selfBase + SelfIntentDxCol];
                    intentDz = features[selfBase + SelfIntentDzCol];
                }
            }

            for (int f = 0; f < worldFamilies.Length; f++)
            {
                FamilyRows fam = worldFamilies[f];
                SchemaFamily sf = fam.Family;
                int width = sf.Width;
                int rows = sf.Rows;
                int maskBase = sf.MaskOffset;
                int firstToken = fam.FirstToken;
                int startSlot = mw;
                int count = 0;
                for (int r = 0; r < rows; r++)
                {
                    if (tokenMask[maskBase + r] == 0)
                    {
                        continue;
                    }

                    int token = firstToken + r;
                    worldValid[token] = true;
                    worldValidIdx[mw++] = token;
                    Array.Copy(features, sf.RowFeatureOffset(r), rawBatch, count * width, width);
                    count++;
                }

                if (count == 0)
                {
                    continue;
                }

                EncodeBatch(rawBatch, width, count, fam.Encoder, packedWorld, startSlot * d);

                if (intentAttack && (firstToken == EnemyToken || firstToken == StructureToken))
                {
                    float[] targetEmb = p.CurrentTargetEmbedding;
                    float[] warmupEmb = p.CurrentTargetWarmupEmbedding;
                    for (int k = 0; k < count; k++)
                    {
                        int origRow = worldValidIdx[startSlot + k] - firstToken;
                        int featOff = sf.RowFeatureOffset(origRow);
                        if (MathF.Abs(features[featOff] - intentDx) < IntentPosTolerance
                            && MathF.Abs(features[featOff + 1] - intentDz) < IntentPosTolerance)
                        {
                            int dstOff = (startSlot + k) * d;
                            NetworkMath.AddInPlace(packedWorld, dstOff, targetEmb, 0, d);
                            if (selfWarmup)
                            {
                                NetworkMath.AddInPlace(packedWorld, dstOff, warmupEmb, 0, d);
                            }
                        }
                    }
                }
            }

            packedWorldCount = mw;

            if (hasGeoBias)
            {
                ComputeWorldGeoBias(features);
            }

            // Stage 2: Pre-LN self-attention blocks over packedWorld[0..mw) without repacking.
            for (int i = 0; i < p.WorldBlocks.Length; i++)
            {
                RunSelfAttentionPacked(p.WorldBlocks[i], packedWorld, mw, hasGeoBias ? worldGeoBias : null, worldTokens, worldValidIdx);
            }

            // Unpack world tokens into their slot positions for pointer heads.
            for (int m = 0; m < mw; m++)
            {
                Array.Copy(packedWorld, m * d, world, worldValidIdx[m] * d, d);
            }

            // Pooling: token 0 and the masked attention pool over packedWorld[0..mw).
            Array.Copy(packedWorld, 0, context2, 0, d);
            MaskedPoolPacked(p.PoolScore, packedWorld, mw, context2, d);

            NetworkMath.Linear(context2, 0, 0, p.ContextProj, row, 0, 0, 1);
            NetworkMath.SiluInPlace(row, 0, d);
            NetworkMath.LayerNorm(row, 0, p.ContextNorm, eps, hContext, 0, d);
        }

        /// <summary>Encodes all rows marked true in rowValid into dest[r * d] using a single batched GEMM.</summary>
        public void EncodeRows(float[] features, SchemaFamily family, bool[] rowValid, TokenEncoderParams encoder, float[] dest)
        {
            int rows = family.Rows;
            int width = family.Width;
            int count = 0;
            for (int r = 0; r < rows; r++)
            {
                if (!rowValid[r])
                {
                    continue;
                }

                packedIdx[count] = r;
                Array.Copy(features, family.RowFeatureOffset(r), rawBatch, count * width, width);
                count++;
            }

            if (count == 0)
            {
                return;
            }

            EncodeBatch(rawBatch, width, count, encoder, packedRows, 0);
            for (int k = 0; k < count; k++)
            {
                Array.Copy(packedRows, k * d, dest, packedIdx[k] * d, d);
            }
        }

        /// <summary>C1-smooth softcap_3 matching RimWorldActor arch_version &gt;= 4 (identity on [-3, +3]).</summary>
        private static void SoftCap3InPlace(float[] data, int offset, int count)
        {
            int end = offset + count;
            for (int i = offset; i < end; i++)
            {
                float x = data[i];
                float ax = MathF.Abs(x);
                if (ax > 3f)
                {
                    float mag = 3f + MathF.Log(1f + (ax - 3f));
                    data[i] = x < 0f ? -mag : mag;
                }
            }
        }

        /// <summary>Encodes count contiguous raw rows of width into dest[destOffset .. destOffset + count * d).</summary>
        private void EncodeBatch(float[] raw, int width, int count, TokenEncoderParams encoder, float[] dest, int destOffset)
        {
            if (hasInputSoftcap)
            {
                SoftCap3InPlace(raw, 0, count * width);
            }

            if (count == 1)
            {
                Encode(raw, 0, encoder, dest, destOffset);
                return;
            }

            NetworkMath.Linear(raw, 0, width, encoder.Fc1, ffnHidden, 0, d, count);
            NetworkMath.LayerNormBatch(ffnHidden, 0, d, encoder.Ln1, eps, outProjBuf, 0, d, count, d);
            NetworkMath.SiluInPlace(outProjBuf, 0, count * d);
            NetworkMath.Linear(outProjBuf, 0, d, encoder.Fc2, dest, destOffset, d, count);
            if (encoder.TypeEmbedding != null)
            {
                NetworkMath.AddRowBroadcast(dest, destOffset, count, d, encoder.TypeEmbedding);
            }
        }

        // TokenEncoderSpec::forward for one row.
        public void Encode(float[] input, int offset, TokenEncoderParams encoder, float[] dest, int destOffset)
        {
            NetworkMath.Linear(input, offset, 0, encoder.Fc1, ffnHidden, 0, 0, 1);
            NetworkMath.LayerNorm(ffnHidden, 0, encoder.Ln1, eps, outProjBuf, 0, d);
            NetworkMath.SiluInPlace(outProjBuf, 0, d);
            NetworkMath.Linear(outProjBuf, 0, 0, encoder.Fc2, dest, destOffset, 0, 1);
            if (encoder.TypeEmbedding != null)
            {
                NetworkMath.AddInPlace(dest, destOffset, encoder.TypeEmbedding, 0, d);
            }
        }

        /// <summary>MaskedAttentionPoolSpec::forward: outputs zero when no row is valid.</summary>
        public unsafe void MaskedPool(LinearParams poolScore, float[] rows, bool[] rowValid, int rowCount, float[] dest, int destOffset)
        {
            Array.Clear(dest, destOffset, d);
            int count = 0;
            float bias = poolScore.Bias[0];
            for (int j = 0; j < rowCount; j++)
            {
                if (rowValid[j])
                {
                    packedIdx[count] = j;
                    scores[count] = NetworkMath.Dot(rows, j * d, poolScore.Weight, 0, d) + bias;
                    count++;
                }
            }

            if (count == 0)
            {
                return;
            }

            fixed (float* ps = scores)
            {
                NetworkMath.SoftmaxContiguous(ps, count);
            }

            for (int k = 0; k < count; k++)
            {
                float weight = scores[k];
                int at = packedIdx[k] * d;
                for (int c = 0; c < d; c++)
                {
                    dest[destOffset + c] += rows[at + c] * weight;
                }
            }
        }

        private unsafe void MaskedPoolPacked(LinearParams poolScore, float[] rows, int count, float[] dest, int destOffset)
        {
            Array.Clear(dest, destOffset, d);
            if (count <= 0)
            {
                return;
            }

            float bias = poolScore.Bias[0];
            for (int j = 0; j < count; j++)
            {
                scores[j] = NetworkMath.Dot(rows, j * d, poolScore.Weight, 0, d) + bias;
            }

            fixed (float* ps = scores)
            {
                NetworkMath.SoftmaxContiguous(ps, count);
            }

            for (int j = 0; j < count; j++)
            {
                float weight = scores[j];
                int at = j * d;
                for (int c = 0; c < d; c++)
                {
                    dest[destOffset + c] += rows[at + c] * weight;
                }
            }
        }

        private void ComputeWorldGeoBias(float[] features)
        {
            Array.Clear(tokenPosX, 0, worldTokens);
            Array.Clear(tokenPosZ, 0, worldTokens);
            foreach (FamilyRows family in worldFamilies)
            {
                if (family.FirstToken < TeammateToken || family.FirstToken >= AbilityToken)
                {
                    continue;
                }

                for (int r = 0; r < family.Family.Rows; r++)
                {
                    int token = family.FirstToken + r;
                    if (!worldValid[token])
                    {
                        continue;
                    }

                    int rowOffset = family.Family.RowFeatureOffset(r);
                    tokenPosX[token] = features[rowOffset];
                    tokenPosZ[token] = features[rowOffset + 1];
                }
            }

            Array.Clear(worldGeoBias, 0, worldGeoBias.Length);
            int headStride = worldTokens * worldTokens;
            for (int i = 0; i < worldTokens; i++)
            {
                if (!worldValid[i] || !tokenHasPos[i])
                {
                    continue;
                }

                float xi = tokenPosX[i];
                float zi = tokenPosZ[i];
                bool ai = tokenIsAlly[i];
                bool ei = tokenIsEnemy[i];
                bool vi = tokenIsEnv[i];
                int rowBase = i * worldTokens;
                for (int j = 0; j < worldTokens; j++)
                {
                    if (!worldValid[j] || !tokenHasPos[j])
                    {
                        continue;
                    }

                    float dx = xi - tokenPosX[j];
                    float dz = zi - tokenPosZ[j];
                    float dist = MathF.Sqrt(dx * dx + dz * dz + 1e-4f);
                    geoIn[0] = dx;
                    geoIn[1] = dz;
                    geoIn[2] = dist;
                    geoIn[3] = NetworkMath.Exp(-8.0f * dist);
                    geoIn[4] = (ai && tokenIsAlly[j]) || (ei && tokenIsEnemy[j]) ? 1f : 0f;
                    geoIn[5] = (ai && tokenIsEnemy[j]) || (ei && tokenIsAlly[j]) ? 1f : 0f;
                    geoIn[6] = (vi || tokenIsEnv[j]) ? 1f : 0f;

                    NetworkMath.Linear(geoIn, 0, 0, p.Geo1, geoHidden, 0, 0, 1);
                    NetworkMath.SiluInPlace(geoHidden, 0, 16);
                    NetworkMath.Linear(geoHidden, 0, 0, p.Geo2, geoOut, 0, 0, 1);
                    for (int h = 0; h < heads; h++)
                    {
                        worldGeoBias[h * headStride + rowBase + j] = geoOut[h];
                    }
                }
            }
        }

        public void SelfAttention(SelfAttentionParams block, float[] rows, bool[] rowValid, int rowCount,
            float[] attnBias = null)
        {
            int count = 0;
            for (int n = 0; n < rowCount; n++)
            {
                if (rowValid[n])
                {
                    packedIdx[count] = n;
                    Array.Copy(rows, n * d, packedRows, count * d, d);
                    count++;
                }
            }

            if (count == 0)
            {
                return;
            }

            RunSelfAttentionPacked(block, packedRows, count, attnBias, rowCount, packedIdx);

            for (int k = 0; k < count; k++)
            {
                Array.Copy(packedRows, k * d, rows, packedIdx[k] * d, d);
            }
        }

        private void RunSelfAttentionPacked(SelfAttentionParams block, float[] x, int count,
            float[] attnBias, int origRowCount, int[] origIdx)
        {
            NetworkMath.LayerNormBatch(x, 0, d, block.Ln1, eps, norm, 0, d, count, d);
            NetworkMath.Linear(norm, 0, d, block.Qkv, qkv, 0, 3 * d, count);
            NetworkMath.AttendPacked(qkv, 3 * d, qkv, 3 * d, d, 2 * d, count, count, heads, headDim,
                attentionScale, row, scores, attention, attnBias, origRowCount, origIdx);
            ResidualBatch(x, attention, count, block.OutProj, block.Ln2, block.Ffn1, block.Ffn2);
        }

        private void ComputeCrossGeoBias(float[] features, SchemaFamily family, int mq, int mw, LinearParams geo1, LinearParams geo2)
        {
            int headStride = mq * mw;
            Array.Clear(crossGeoBias, 0, heads * headStride);
            for (int i = 0; i < mq; i++)
            {
                int qOff = family.RowFeatureOffset(packedIdx[i]);
                float qx = features[qOff];
                float qz = features[qOff + 1];
                int rowBase = i * mw;
                for (int j = 0; j < mw; j++)
                {
                    int wt = worldValidIdx[j];
                    if (!tokenHasPos[wt])
                    {
                        continue;
                    }

                    float dx = qx - tokenPosX[wt];
                    float dz = qz - tokenPosZ[wt];
                    float dist = MathF.Sqrt(dx * dx + dz * dz + 1e-4f);
                    geoIn[0] = dx;
                    geoIn[1] = dz;
                    geoIn[2] = dist;
                    geoIn[3] = NetworkMath.Exp(-8.0f * dist);
                    geoIn[4] = tokenIsAlly[wt] ? 1f : 0f;
                    geoIn[5] = tokenIsEnemy[wt] ? 1f : 0f;
                    geoIn[6] = tokenIsEnv[wt] ? 1f : 0f;

                    NetworkMath.Linear(geoIn, 0, 0, geo1, geoHidden, 0, 0, 1);
                    NetworkMath.SiluInPlace(geoHidden, 0, 16);
                    NetworkMath.Linear(geoHidden, 0, 0, geo2, geoOut, 0, 0, 1);
                    for (int h = 0; h < heads; h++)
                    {
                        crossGeoBias[h * headStride + rowBase + j] = geoOut[h];
                    }
                }
            }
        }

        public void CrossAttention(CrossAttentionParams block, float[] rows, bool[] rowValid, int rowCount,
            float[] features = null, SchemaFamily family = null, LinearParams geo1 = null, LinearParams geo2 = null)
        {
            int mq = 0;
            for (int r = 0; r < rowCount; r++)
            {
                if (rowValid[r])
                {
                    packedIdx[mq] = r;
                    Array.Copy(rows, r * d, packedRows, mq * d, d);
                    mq++;
                }
            }

            int mw = packedWorldCount;
            if (mq == 0 || mw == 0)
            {
                return;
            }

            float[] bias = null;
            if (hasGeoBias && geo1 != null && geo2 != null && features != null && family != null)
            {
                ComputeCrossGeoBias(features, family, mq, mw, geo1, geo2);
                bias = crossGeoBias;
            }

            NetworkMath.LayerNormBatch(packedWorld, 0, d, block.LnKv, eps, norm, 0, d, mw, d);
            NetworkMath.Linear(norm, 0, d, block.Kv, keyValue, 0, 2 * d, mw);

            NetworkMath.LayerNormBatch(packedRows, 0, d, block.LnQ, eps, norm, 0, d, mq, d);
            NetworkMath.Linear(norm, 0, d, block.Q, query, 0, d, mq);

            NetworkMath.AttendPacked(query, d, keyValue, 2 * d, 0, d, mq, mw, heads, headDim,
                attentionScale, row, scores, attention, bias);

            ResidualBatch(packedRows, attention, mq, block.OutProj, block.LnFfn, block.Ffn1, block.Ffn2);

            for (int k = 0; k < mq; k++)
            {
                Array.Copy(packedRows, k * d, rows, packedIdx[k] * d, d);
            }
        }

        private void ResidualBatch(float[] x, float[] attended, int count, LinearParams outProj,
            LayerNormParams ln, LinearParams ffn1, LinearParams ffn2)
        {
            NetworkMath.Linear(attended, 0, d, outProj, outProjBuf, 0, d, count);
            NetworkMath.AddInPlace(x, 0, outProjBuf, 0, count * d);

            NetworkMath.LayerNormBatch(x, 0, d, ln, eps, norm, 0, d, count, d);
            NetworkMath.Linear(norm, 0, d, ffn1, ffnHidden, 0, ffn, count);
            NetworkMath.SiluInPlace(ffnHidden, 0, count * ffn);
            NetworkMath.Linear(ffnHidden, 0, ffn, ffn2, outProjBuf, 0, d, count);
            NetworkMath.AddInPlace(x, 0, outProjBuf, 0, count * d);
        }

        private readonly struct FamilyRows
        {
            public FamilyRows(SchemaFamily family, TokenEncoderParams encoder, int firstToken)
            {
                Family = family;
                Encoder = encoder;
                FirstToken = firstToken;
            }

            public SchemaFamily Family { get; }

            public TokenEncoderParams Encoder { get; }

            public int FirstToken { get; }
        }
    }
}
