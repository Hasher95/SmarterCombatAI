using System;
using System.Runtime.CompilerServices;
using CombatExtended;
using RimWorld;
using SmarterCombatAI.Observation;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.CombatExtended
{
    /// <summary>Combat Extended line checks over the current map's occupancy and cover grids.</summary>
    internal static class CeSight
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool OutsideRange(IntVec3 root, LocalTargetInfo targ, CellRect cellRect, Verb verb, float effRange)
        {
            float minRange = verb.verbProps.EffectiveMinRange(targ, verb.caster);
            float distSq = cellRect.ClosestDistSquaredTo(root);
            return distSq > effRange * effRange || distSq < minRange * minRange;
        }

        internal static bool CheckMinRangeInCover(Verb_LaunchProjectileCE verb, Map map, IntVec3 root, LocalTargetInfo target, float effRange, in ShootLine shootLine)
        {
            int distSq = (root - target.Cell).LengthHorizontalSquared;
            if (distSq > effRange * effRange)
            {
                return false;
            }

            float minRange = verb.verbProps.minRange;
            if (distSq >= minRange * minRange)
            {
                return false;
            }

            VerbPropertiesCE vpce = verb.VerbPropsCE;
            float mric = vpce.minRangeInCover;
            if (mric <= -1f || distSq < mric * mric)
            {
                return false;
            }

            // Walk interior cells of GenSight.PointsOnLineOfSight(shootLine.Source, shootLine.Dest).
            IntVec3 start = shootLine.Source;
            IntVec3 end = shootLine.Dest;
            bool sideOnEqual = start.x != end.x ? start.x < end.x : start.z < end.z;
            int dx = end.x - start.x;
            int dz = end.z - start.z;
            int absDx = dx >= 0 ? dx : -dx;
            int absDz = dz >= 0 ? dz : -dz;
            int x = start.x;
            int z = start.z;
            int n = 1 + absDx + absDz;
            int stepX = dx > 0 ? 1 : -1;
            int stepZ = dz > 0 ? 1 : -1;
            int error = absDx - absDz;
            int dx2 = absDx << 1;
            int dz2 = absDz << 1;

            int index = 0;
            int lastIndex = n - 1;
            while (n > 0)
            {
                if (index > 0 && index < lastIndex)
                {
                    var ivc = new IntVec3(x, 0, z);
                    Thing cover = ivc.GetFirstPawn(map) ?? ivc.GetCover(map);
                    if (cover != null && CE_Utility.GetBoundsFor(cover).size.y >= vpce.minCoverHeight)
                    {
                        return true;
                    }
                }

                if (error > 0 || (error == 0 && sideOnEqual))
                {
                    x += stepX;
                    error -= dz2;
                }
                else
                {
                    z += stepZ;
                    error += dx2;
                }

                index++;
                n--;
            }

            return false;
        }

        internal static bool TryFindLine(Verb_LaunchProjectileCE verb, in CeVerbProfile info, Map map, int tick,
            IntVec3 root, LocalTargetInfo targ, bool suppressFire, out ShootLine resultingLine, out bool outOfRange)
        {
            outOfRange = false;
            Vector3 targetPos = targ.Thing is Pawn ? targ.Thing.TrueCenter() : targ.Cell.ToVector3Shifted();
            if (targ.HasThing && targ.Thing.Map != map)
            {
                resultingLine = default;
                return false;
            }

            float effRange = info.EffectiveRange;
            if (effRange <= ShootTuning.MeleeRange)
            {
                resultingLine = new ShootLine(root, targetPos.ToIntVec3());
                return ReachabilityImmediate.CanReachImmediate(root, targ, map, PathEndMode.Touch, null);
            }

            CellRect cellRect = !targ.HasThing ? CellRect.SingleCell(targ.Cell) : targ.Thing.OccupiedRect();
            if (OutsideRange(root, targ, cellRect, verb, effRange))
            {
                outOfRange = true;
                resultingLine = new ShootLine(root, targetPos.ToIntVec3());
                return false;
            }

            if (info.FlyOverhead)
            {
                resultingLine = new ShootLine(root, targetPos.ToIntVec3());
                return true;
            }

            Thing caster = info.Caster;
            Vector3 shotSource = root.ToVector3Shifted();
            shotSource.y = info.ShotHeight;
            if (info.CasterIsTurret)
            {
                Vector3 casterPos = caster.DrawPos;
                shotSource = new Vector3(casterPos.x, shotSource.y, casterPos.z);
            }

            // Precompute per-target invariants once outside the lean & cell loops.
            MapGeometryMirror mirror = MapGeometryMirror.For(map);
            mirror.SyncStandingPawns(tick);
            IntVec3 targCell = targ.Cell;
            Thing targThing = targ.Thing;
            Vector3 rayTargetPos;
            float adjustedShotHeight = shotSource.y;
            if (targThing != null)
            {
                float targetMaxY = CeVerbCache.CollisionHeight(targThing);
                AdjustShotHeight(info.IsInstant, info.ShooterMaxY, map, mirror, caster, targThing, targCell, targetMaxY, ref adjustedShotHeight);
                Vector3 targDrawPos = targThing.DrawPos;
                rayTargetPos = new Vector3(targDrawPos.x, targetMaxY, targDrawPos.z);
                if (targThing is Pawn targPawn)
                {
                    rayTargetPos += targPawn.Drawer.leaner.LeanOffset * 0.6f;
                }
            }
            else
            {
                rayTargetPos = targCell.ToVector3Shifted();
            }

            bool skipPartial = info.IgnorePartial || suppressFire;
            Vector3 targetCellCenter = targCell.ToVector3Shifted();

            Vector3 directSource = new Vector3(shotSource.x, adjustedShotHeight, shotSource.z);
            if (CanHitCell(map, mirror, in info, directSource,
                targCell, targThing, rayTargetPos, targetCellCenter, skipPartial))
            {
                resultingLine = new ShootLine(root, targCell);
                return true;
            }

            if (info.CasterIsPawn)
            {
                IntVec3 closest = cellRect.ClosestCellTo(root);
                Span<int> leanX = stackalloc int[9];
                Span<int> leanZ = stackalloc int[9];
                Span<int> leanDistSq = stackalloc int[9];
                int leanCount = mirror.Sight.FillLeanSources(root.x, root.z, closest.x, closest.z, leanX, leanZ);

                // Exact OrderBy(c => c.DistanceTo(targ.Cell)) via stable insertion sort on DistanceToSquared.
                for (int i = 0; i < leanCount; i++)
                {
                    int ddx = leanX[i] - targCell.x;
                    int ddz = leanZ[i] - targCell.z;
                    leanDistSq[i] = ddx * ddx + ddz * ddz;
                }

                for (int i = 1; i < leanCount; i++)
                {
                    int keyD = leanDistSq[i];
                    int keyX = leanX[i];
                    int keyZ = leanZ[i];
                    int j = i - 1;
                    while (j >= 0 && leanDistSq[j] > keyD)
                    {
                        leanDistSq[j + 1] = leanDistSq[j];
                        leanX[j + 1] = leanX[j];
                        leanZ[j + 1] = leanZ[j];
                        j--;
                    }

                    leanDistSq[j + 1] = keyD;
                    leanX[j + 1] = keyX;
                    leanZ[j + 1] = keyZ;
                }

                const float leanOffset = 0.5f - 0.001f;
                for (int i = 0; i < leanCount; i++)
                {
                    int lx = leanX[i];
                    int lz = leanZ[i];
                    if (lx == root.x && lz == root.z)
                    {
                        continue; // Identical to directSource tested above.
                    }

                    Vector3 leanedSource = new Vector3(
                        shotSource.x + (lx - root.x) * leanOffset,
                        adjustedShotHeight,
                        shotSource.z + (lz - root.z) * leanOffset);
                    if (CanHitCell(map, mirror, in info, leanedSource,
                        targCell, targThing, rayTargetPos, targetCellCenter, skipPartial))
                    {
                        resultingLine = new ShootLine(new IntVec3(lx, 0, lz), targCell);
                        return true;
                    }
                }
            }

            resultingLine = new ShootLine(root, targCell);
            return false;
        }

        // Follow CE's height adjustment using nearby cover.
        private static void AdjustShotHeight(bool isInstant, float shooterHeight, Map map, MapGeometryMirror mirror,
            Thing caster, Thing targetThing, IntVec3 targetCell, float targetMaxY, ref float shotHeight)
        {
            IntVec3 casterPos = caster.Position;
            int sx = targetCell.x;
            int sz = targetCell.z;
            int ex = casterPos.x;
            int ez = casterPos.z;
            int absDx = ex >= sx ? ex - sx : sx - ex;
            int absDz = ez >= sz ? ez - sz : sz - ez;
            int totalCells = 1 + absDx + absDz;
            Thing highestCover = null;
            float highestCoverHeight = 0f;
            if (totalCells >= 3)
            {
                int endCell = isInstant ? totalCells : totalCells / 2;
                bool sideOnEqual = sx != ex ? sx < ex : sz < ez;
                int stepX = ex > sx ? 1 : -1;
                int stepZ = ez > sz ? 1 : -1;
                int error = absDx - absDz;
                int dx2 = absDx << 1;
                int dz2 = absDz << 1;
                int x = sx;
                int z = sz;
                int w = mirror.SizeX;
                int h = mirror.SizeZ;
                byte[] hasCov = mirror.Sight.HasCover;
                byte[] anyPawn = mirror.AnyPawnCount;

                for (int i = 0; i < endCell; i++)
                {
                    if ((uint)x < (uint)w && (uint)z < (uint)h)
                    {
                        int cdx = x - ex;
                        int cdz = z - ez;
                        bool adj8 = cdx >= -1 && cdx <= 1 && cdz >= -1 && cdz <= 1 && (cdx != 0 || cdz != 0);
                        if (!adj8)
                        {
                            int idx = z * w + x;
                            if (hasCov[idx] != 0 && anyPawn[idx] == 0)
                            {
                                Thing newCover = map.coverGrid[idx];
                                if (newCover != null
                                    && (targetThing == null || !newCover.Equals(targetThing))
                                    && newCover.def.Fillage == FillCategory.Partial
                                    && !newCover.IsPlant()
                                    && newCover is not Building_TrapExplosive)
                                {
                                    float newCoverHeight = CeVerbCache.CollisionHeight(newCover);
                                    if (highestCover == null || highestCoverHeight < newCoverHeight)
                                    {
                                        highestCover = newCover;
                                        highestCoverHeight = newCoverHeight;
                                    }
                                }
                            }
                        }
                    }

                    if (error > 0 || (error == 0 && sideOnEqual))
                    {
                        x += stepX;
                        error -= dz2;
                    }
                    else
                    {
                        z += stepZ;
                        error += dx2;
                    }
                }
            }

            float coverHeight = highestCover != null ? highestCoverHeight : 0f;
            float centerOfVisibleTarget = (targetMaxY - coverHeight) / 2f + coverHeight;
            if (centerOfVisibleTarget > shotHeight)
            {
                if (centerOfVisibleTarget > shooterHeight)
                {
                    centerOfVisibleTarget = shooterHeight;
                }

                shotHeight = centerOfVisibleTarget;
            }
        }

        // Match the order used by GenSightCE.PointsOnLineOfSight.
        private static bool CanHitCell(Map map, MapGeometryMirror mirror, in CeVerbProfile info,
            Vector3 shotSource, IntVec3 targetLoc, Thing targetThing, Vector3 rayTargetPos, Vector3 endPos,
            bool skipPartial)
        {
            if (info.MustOpenGround && (!targetLoc.Standable(map) || mirror.AnyPawnCount[targetLoc.z * mirror.SizeX + targetLoc.x] != 0))
            {
                return false;
            }

            if (!info.RequireLos)
            {
                return true;
            }

            var ray = new SightRay(map, mirror, in info, shotSource, targetLoc, targetThing, rayTargetPos, skipPartial);
            IntVec3 sourceCell = shotSource.ToIntVec3();

            // Straight-line fast path matching GenSightCE.PointsOnStraightLineOfSight.
            if (shotSource.x == endPos.x)
            {
                int stepZ = endPos.z - shotSource.z >= 0f ? 1 : -1;
                float currentZ = shotSource.z;
                int x = sourceCell.x;
                while (stepZ > 0 ? currentZ <= endPos.z : currentZ >= endPos.z)
                {
                    int z = (int)currentZ;
                    if ((x != sourceCell.x || z != sourceCell.z) && (x != targetLoc.x || z != targetLoc.z))
                    {
                        if (!ray.CanPass(x, z))
                        {
                            return false;
                        }
                    }

                    currentZ += stepZ;
                }

                return true;
            }

            if (shotSource.z == endPos.z)
            {
                int stepX = endPos.x - shotSource.x >= 0f ? 1 : -1;
                float currentX = shotSource.x;
                int z = sourceCell.z;
                while (stepX > 0 ? currentX <= endPos.x : currentX >= endPos.x)
                {
                    int x = (int)currentX;
                    if ((x != sourceCell.x || z != sourceCell.z) && (x != targetLoc.x || z != targetLoc.z))
                    {
                        if (!ray.CanPass(x, z))
                        {
                            return false;
                        }
                    }

                    currentX += stepX;
                }

                return true;
            }

            // Diagonal DDA matching GenSightCE.PointsOnLineOfSight bit-for-bit without iterator or Math.Pow.
            float losX = endPos.x - shotSource.x;
            float losZ = endPos.z - shotSource.z;
            float curX = shotSource.x;
            float curZ = shotSource.z;
            int dStepX = losX >= 0f ? 1 : -1;
            int dStepZ = losZ >= 0f ? 1 : -1;
            float xzRatio = losX / losZ;

            while (IsWithinVector(curX, curZ, endPos.x, endPos.z, dStepX, dStepZ))
            {
                float nextXDist = dStepX;
                float fracX = curX % 1f;
                if (!NearlyEqual(fracX, 0f) && !NearlyEqual(MathF.Abs(fracX), 1f))
                {
                    nextXDist = (fracX >= 0.5f ? 1f - fracX : fracX) * dStepX;
                }

                float nxX = curX + nextXDist;
                float nxZ = curZ + (nextXDist / xzRatio);

                float nextZDist = dStepZ;
                float fracZ = curZ % 1f;
                if (!NearlyEqual(fracZ, 0f) && !NearlyEqual(MathF.Abs(fracZ), 1f))
                {
                    nextZDist = (fracZ >= 0.5f ? 1f - fracZ : fracZ) * dStepZ;
                }

                float nzX = curX + nextZDist * xzRatio;
                float nzZ = curZ + nextZDist;

                double dx1 = (double)nxX - curX;
                double dz1 = (double)nxZ - curZ;
                double dx2 = (double)nzX - curX;
                double dz2 = (double)nzZ - curZ;
                if (dx1 * dx1 + dz1 * dz1 < dx2 * dx2 + dz2 * dz2)
                {
                    curX = nxX;
                    curZ = nxZ;
                }
                else
                {
                    curX = nzX;
                    curZ = nzZ;
                }

                if (IsWithinVector(curX, curZ, endPos.x, endPos.z, dStepX, dStepZ))
                {
                    int cx = (int)(curX + 0.0001f * dStepX);
                    int cz = (int)(curZ + 0.0001f * dStepZ);
                    if ((cx != sourceCell.x || cz != sourceCell.z) && (cx != targetLoc.x || cz != targetLoc.z))
                    {
                        if (!ray.CanPass(cx, cz))
                        {
                            return false;
                        }
                    }

                    if (NearlyEqual(curX, Mathf.RoundToInt(curX)) && NearlyEqual(curZ, Mathf.RoundToInt(curZ)))
                    {
                        int c1x = (int)(curX + (0.0001f * dStepX) - dStepX);
                        if ((c1x != sourceCell.x || cz != sourceCell.z) && (c1x != targetLoc.x || cz != targetLoc.z))
                        {
                            if (!ray.CanPass(c1x, cz))
                            {
                                return false;
                            }
                        }

                        int c2z = (int)(curZ + (0.0001f * dStepZ) - dStepZ);
                        if ((cx != sourceCell.x || c2z != sourceCell.z) && (cx != targetLoc.x || c2z != targetLoc.z))
                        {
                            if (!ray.CanPass(cx, c2z))
                            {
                                return false;
                            }
                        }
                    }
                }
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsWithinVector(float cx, float cz, float ex, float ez, int stepX, int stepZ)
        {
            if ((stepX > 0 && cx >= ex) || (stepX < 0 && cx <= ex))
            {
                return false;
            }

            if ((stepZ > 0 && cz >= ez) || (stepZ < 0 && cz <= ez))
            {
                return false;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool NearlyEqual(float a, float b) => a == b || MathF.Abs(a - b) < 0.0001f;

        private readonly struct SightRay
        {
            private readonly Map map;
            private readonly MapGeometryMirror mirror;
            private readonly Thing caster;
            private readonly Pawn shooterPawn;
            private readonly Faction shooterFaction;
            private readonly IntVec3 sourceCell;
            private readonly IntVec3 targetLoc;
            private readonly Thing targetThing;
            private readonly Ray shotLine;
            private readonly bool skipPartial;

            public SightRay(Map map, MapGeometryMirror mirror, in CeVerbProfile info, Vector3 origin,
                IntVec3 targetLoc, Thing targetThing, Vector3 target, bool skipPartial)
            {
                this.map = map;
                this.mirror = mirror;
                caster = info.Caster;
                shooterPawn = info.ShooterPawn;
                shooterFaction = info.ShooterFaction;
                sourceCell = origin.ToIntVec3();
                this.targetLoc = targetLoc;
                this.targetThing = targetThing;
                shotLine = new Ray(origin, target - origin);
                this.skipPartial = skipPartial;
            }

            public bool CanPass(int x, int z)
            {
                var cell = new IntVec3(x, 0, z);
                if ((uint)cell.x >= (uint)mirror.SizeX || (uint)cell.z >= (uint)mirror.SizeZ)
                {
                    return true;
                }

                int idx = cell.z * mirror.SizeX + cell.x;
                bool hasCov = mirror.Sight.HasCover[idx] != 0;
                bool hasPawn = mirror.AnyPawnCount[idx] != 0;
                if (!hasCov && !hasPawn)
                {
                    return true;
                }

                Thing pawn = hasPawn ? cell.GetFirstPawn(map) : null;
                Thing coverThing = hasCov ? map.coverGrid[idx] : null;
                float pawnHeight = pawn == null ? 0f : CeVerbCache.CollisionHeight(pawn);
                float coverHeight = coverThing == null ? 0f : CeVerbCache.CollisionHeight(coverThing);
                if ((pawnHeight > coverHeight ? pawnHeight : coverHeight) < shotLine.origin.y)
                {
                    return true;
                }

                Thing cover = pawn ?? coverThing;
                if (cover == null || cover == shooterPawn || cover == caster || cover == targetThing
                    || cover.IsPlant() || (cover is Pawn && cover.HostileTo(caster)))
                {
                    return true;
                }

                if (cover is Pawn { Downed: false, Faction: not null } cellPawn && shooterFaction != null
                    && (shooterFaction == cellPawn.Faction || shooterFaction.RelationKindWith(cellPawn.Faction) == FactionRelationKind.Ally)
                    && !cellPawn.AdjacentTo8WayOrInside(caster))
                {
                    return false;
                }

                if (skipPartial && cover.def.Fillage != FillCategory.Full)
                {
                    return true;
                }

                Bounds bounds = CE_Utility.GetBoundsFor(cover);
                if (cover.def.Fillage != FillCategory.Full && cover.AdjacentTo8WayOrInside(caster))
                {
                    if (sourceCell.DistanceToSquared(targetLoc) > cell.DistanceToSquared(targetLoc))
                    {
                        return cover is Pawn || bounds.size.y < shotLine.origin.y;
                    }
                }

                return !bounds.IntersectRay(shotLine);
            }
        }
    }
}
