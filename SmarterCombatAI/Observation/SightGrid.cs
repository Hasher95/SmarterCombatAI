using System;
using System.Runtime.CompilerServices;
using Verse;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Cell visibility and cover calculations shared by the live map and worker snapshots.
    /// Only the main thread populates these arrays.
    /// </summary>
    internal sealed class SightGrid
    {
        // Preserve GenAdj order for the lean tests and cover angles without reading game state on workers.
        private static readonly IntVec3[] Neighbors = (IntVec3[])GenAdj.AdjacentCells.Clone();
        private static readonly float[] AdjAngles = { 0f, 90f, 180f, 270f, 135f, 45f, 315f, 225f };
        private const float RadToDeg = 180f / MathF.PI;

        public readonly int Width;
        public readonly int Height;

        /// <summary>1 when the cell's edifice (if any) can be seen over (GenGrid.CanBeSeenOverFast).</summary>
        public readonly byte[] CanSeeOver;

        /// <summary>1 when map.coverGrid[idx] != null (including open doors, matching ShootLeanUtility).</summary>
        public readonly byte[] HasCover;

        /// <summary>CoverUtility.BaseBlockChance(map.coverGrid[idx]), or 0 when null / open door.</summary>
        public readonly float[] CoverBlock;

        /// <summary>Count (0..8) of 8-way neighbors with HasCover != 0 for O(1) open-field cover skip.</summary>
        public readonly byte[] AdjCoverCount;

        public SightGrid(int width, int height)
        {
            Width = width;
            Height = height;
            int cells = width * height;
            CanSeeOver = new byte[cells];
            HasCover = new byte[cells];
            CoverBlock = new float[cells];
            AdjCoverCount = new byte[cells];
        }

        internal static ReadOnlySpan<IntVec3> AdjacentCells => Neighbors;

        public bool LineOfSightSkipFirst(IntVec3 start, IntVec3 end)
        {
            int sx = start.x;
            int sz = start.z;
            int ex = end.x;
            int ez = end.z;
            if ((uint)sx >= (uint)Width || (uint)sz >= (uint)Height
                || (uint)ex >= (uint)Width || (uint)ez >= (uint)Height)
            {
                return false;
            }

            return LineOfSightSkipFirstUnchecked(sx, sz, ex, ez);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool LineOfSightSkipFirstUnchecked(int sx, int sz, int ex, int ez)
        {
            bool sideOnEqual = sx != ex ? sx < ex : sz < ez;
            int dx = ex - sx;
            int dz = ez - sz;
            int stepX = dx > 0 ? 1 : -1;
            int stepZ = dz > 0 ? 1 : -1;
            int absDx = dx >= 0 ? dx : -dx;
            int absDz = dz >= 0 ? dz : -dz;
            int n = 1 + absDx + absDz;
            if (n <= 2)
            {
                return true;
            }

            int scaledDx = absDx << 2;
            int scaledDz = absDz << 2;
            int error = (scaledDx >> 1) - (scaledDz >> 1);
            int strideZ = stepZ * Width;
            int idx = sz * Width + sx;

            // Skip start cell (first iteration of GenSight.LineOfSight with skipFirstCell: true).
            if (error > 0 || (error == 0 && sideOnEqual))
            {
                idx += stepX;
                error -= scaledDz;
            }
            else
            {
                idx += strideZ;
                error += scaledDx;
            }
            n--;

            while (n > 1)
            {
                if (CanSeeOver[idx] == 0)
                {
                    return false;
                }

                if (error > 0 || (error == 0 && sideOnEqual))
                {
                    idx += stepX;
                    error -= scaledDz;
                }
                else
                {
                    idx += strideZ;
                    error += scaledDx;
                }

                n--;
            }

            return true;
        }

        public bool CellCanSeeCell(IntVec3 source, IntVec3 dest)
        {
            int sx = source.x;
            int sz = source.z;
            int dx = dest.x;
            int dz = dest.z;
            if ((uint)sx >= (uint)Width || (uint)sz >= (uint)Height
                || (uint)dx >= (uint)Width || (uint)dz >= (uint)Height)
            {
                return false;
            }

            if (CanSeeOver[sz * Width + sx] == 0 || CanSeeOver[dz * Width + dx] == 0)
            {
                return false;
            }

            // Both endpoints are valid lean sources, so try the direct line first.
            if (LineOfSightSkipFirstUnchecked(sx, sz, dx, dz))
            {
                return true;
            }

            Span<int> destX = stackalloc int[9];
            Span<int> destZ = stackalloc int[9];
            int destCount = FillLeanSources(dx, dz, sx, sz, destX, destZ);

            Span<int> srcX = stackalloc int[9];
            Span<int> srcZ = stackalloc int[9];
            int srcCount = FillLeanSources(sx, sz, dx, dz, srcX, srcZ);

            for (int j = 0; j < srcCount; j++)
            {
                int lx = srcX[j];
                int lz = srcZ[j];
                for (int k = 0; k < destCount; k++)
                {
                    int rx = destX[k];
                    int rz = destZ[k];
                    if (lx == sx && lz == sz && rx == dx && rz == dz)
                    {
                        continue; // Already tested above and returned false.
                    }

                    if (LineOfSightSkipFirstUnchecked(lx, lz, rx, rz))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // Keep the same source order as ShootLeanUtility.LeanShootingSourcesFromTo.
        internal int FillLeanSources(int sx, int sz, int tx, int tz, Span<int> outX, Span<int> outZ)
        {
            int ddx = tx - sx;
            int ddz = tz - sz;
            // AngleFlat for due east is slightly above 90 degrees in this game version.
            // This affects which side is eligible when north/south displacement is zero.
            bool facesNorth = ddz > 0 || (ddx == 0 && ddz == 0);
            bool facesSouth = ddz < 0 || (ddx > 0 && ddz == 0);
            bool facesWest = ddx < 0;
            bool facesEast = ddx > 0 || (ddx == 0 && ddz >= 0);

            int blockedMask = 0;
            for (int i = 0; i < 8; i++)
            {
                int nx = sx + Neighbors[i].x;
                int nz = sz + Neighbors[i].z;
                if ((uint)nx >= (uint)Width || (uint)nz >= (uint)Height || CanSeeOver[nz * Width + nx] == 0)
                {
                    blockedMask |= 1 << i;
                }
            }

            bool northBlocked = (blockedMask & (1 << 0)) != 0;
            bool eastBlocked = (blockedMask & (1 << 1)) != 0;
            bool southBlocked = (blockedMask & (1 << 2)) != 0;
            bool westBlocked = (blockedMask & (1 << 3)) != 0;
            bool southEastBlocked = (blockedMask & (1 << 4)) != 0;
            bool northEastBlocked = (blockedMask & (1 << 5)) != 0;
            bool northWestBlocked = (blockedMask & (1 << 6)) != 0;
            bool southWestBlocked = (blockedMask & (1 << 7)) != 0;

            int count = 0;
            if (!eastBlocked && ((northBlocked && !northEastBlocked && facesNorth) || (southBlocked && !southEastBlocked && facesSouth)))
            {
                outX[count] = sx + 1;
                outZ[count++] = sz;
            }

            if (!westBlocked && ((northBlocked && !northWestBlocked && facesNorth) || (southBlocked && !southWestBlocked && facesSouth)))
            {
                outX[count] = sx - 1;
                outZ[count++] = sz;
            }

            if (!southBlocked && ((westBlocked && !southWestBlocked && facesWest) || (eastBlocked && !southEastBlocked && facesEast)))
            {
                outX[count] = sx;
                outZ[count++] = sz - 1;
            }

            if (!northBlocked && ((westBlocked && !northWestBlocked && facesWest) || (eastBlocked && !northEastBlocked && facesEast)))
            {
                outX[count] = sx;
                outZ[count++] = sz + 1;
            }

            if ((uint)sx < (uint)Width && (uint)sz < (uint)Height && CanSeeOver[sz * Width + sx] != 0)
            {
                outX[count] = sx;
                outZ[count++] = sz;
            }

            for (int j = 0; j < 4; j++)
            {
                if ((blockedMask & (1 << j)) != 0)
                {
                    continue;
                }

                if ((j == 0 && !facesNorth) || (j == 1 && !facesEast) || (j == 2 && !facesSouth) || (j == 3 && !facesWest))
                {
                    continue;
                }

                int cx = sx + Neighbors[j].x;
                int cz = sz + Neighbors[j].z;
                if ((uint)cx < (uint)Width && (uint)cz < (uint)Height && HasCover[cz * Width + cx] != 0)
                {
                    outX[count] = cx;
                    outZ[count++] = cz;
                }
            }

            return count;
        }

        // CoverUtility.CalculateOverallBlockChance for a target cell with no Thing.
        public float CalculateCellBlockChance(IntVec3 shooter, IntVec3 target)
        {
            int tx = target.x;
            int tz = target.z;
            if ((uint)tx >= (uint)Width || (uint)tz >= (uint)Height)
            {
                return 0f;
            }

            int sx = shooter.x;
            int sz = shooter.z;
            if (sx == tx && sz == tz)
            {
                return 0f;
            }

            int tIdx = tz * Width + tx;
            if (AdjCoverCount[tIdx] == 0)
            {
                return 0f;
            }

            float shooterAngle = FlatAngle(sx - tx, sz - tz);
            float total = 0f;

            for (int i = 0; i < 8; i++)
            {
                int nx = tx + Neighbors[i].x;
                int nz = tz + Neighbors[i].z;
                if ((uint)nx >= (uint)Width || (uint)nz >= (uint)Height)
                {
                    continue;
                }

                if (nx == sx && nz == sz)
                {
                    continue;
                }

                int nIdx = nz * Width + nx;
                if (HasCover[nIdx] == 0)
                {
                    continue;
                }

                float angle = AngleDifference(AdjAngles[i], shooterAngle);
                if (i >= 4)
                {
                    angle *= 1.75f;
                }

                float block = CoverBlock[nIdx];
                if (angle >= 65f)
                {
                    continue;
                }
                if (angle >= 52f)
                {
                    block *= 0.2f;
                }
                else if (angle >= 40f)
                {
                    block *= 0.4f;
                }
                else if (angle >= 27f)
                {
                    block *= 0.6f;
                }
                else if (angle >= 15f)
                {
                    block *= 0.8f;
                }

                int ddx = sx - nx;
                int ddz = sz - nz;
                int distSq = ddx * ddx + ddz * ddz;
                // Squared integer distances below the game's 1.9 and 2.9 cell cutoffs.
                if (distSq <= 3)
                {
                    block *= 0.3333f;
                }
                else if (distSq <= 8)
                {
                    block *= 0.66666f;
                }

                total += (1f - total) * block;
            }

            return total;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static float FlatAngle(int dx, int dz)
        {
            if (dx == 0 && dz == 0)
            {
                return 0f;
            }

            float angle = MathF.Atan2(dx, dz) * RadToDeg;
            return angle < 0f ? angle + 360f : angle;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float AngleDifference(float a, float b)
        {
            float diff = MathF.Abs(a - b);
            float d2 = MathF.Abs(a + 360f - b);
            if (d2 < diff)
            {
                diff = d2;
            }

            float d3 = MathF.Abs(a - (b + 360f));
            if (d3 < diff)
            {
                diff = d3;
            }

            return diff;
        }
    }
}
