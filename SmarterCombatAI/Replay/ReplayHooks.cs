using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Brain.Replay;
using SmarterCombatAI.Control;
using SmarterCombatAI.Settings;
using SmarterCombatAI.Observation;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Replay
{
    internal static class ReplayHooks
    {
        private struct ShotFormulaCapture
        {
            public bool Valid;
            public int CasterId;
            public float AimChance;
            public float PassCoverChance;
        }

        private static readonly AccessTools.FieldRef<Projectile, Vector3> ProjectileDestination =
            AccessTools.FieldRefAccess<Projectile, Vector3>("destination");
        private static readonly AccessTools.FieldRef<Projectile, int> ProjectileTicksToImpact =
            AccessTools.FieldRefAccess<Projectile, int>("ticksToImpact");
        private static readonly AccessTools.FieldRef<SkillRecord, Pawn> SkillPawn =
            AccessTools.FieldRefAccess<SkillRecord, Pawn>("pawn");

        [ThreadStatic]
        private static ShotFormulaCapture pendingShot;

        private static bool withinTick;
        private static bool inAfterPawns;
        private static int previousTick;
        private static int tickingPawnId = -1;

        internal static void BeginAfterPawns() => inAfterPawns = true;
        internal static void EndAfterPawns() => inAfterPawns = false;

        internal static int CommandTick =>
            Find.TickManager.TicksGame + (!withinTick || Find.TickManager.TicksGame == previousTick ? 1 : 0);

        internal static LiveCombatReplay.Session For(Pawn pawn)
        {
            LiveCombatReplay.Session recording = LiveCombatReplay.Recording(pawn.MapHeld);
            try
            {
                return recording?.Includes(pawn) == true ? recording : null;
            }
            catch (Exception error)
            {
                LiveCombatReplay.CaptureFailed(pawn.MapHeld, error);
                return null;
            }
        }

        internal static LiveCombatReplay.Session BeginBrainDecision(Pawn pawn, in BrainDecision decision)
        {
            if (!LiveCombatReplay.Enabled || For(pawn) is not { } recording) return null;

            LocalTargetInfo target = decision.Kind == ActionKind.Move ? new LocalTargetInfo(decision.Cell) : decision.Target;
            LocalTargetInfo destination = decision.Kind == ActionKind.UseAbility ? decision.Destination : LocalTargetInfo.Invalid;
            recording.ApplyingDecisionSequence = recording.Sequence;
            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                PawnId = pawn.thingIDNumber,
                Source = "brain",
                Kind = decision.Kind.ToString(),
                Phase = "decision",
                Timing = "after_pawns",
                TargetId = target.Thing?.thingIDNumber,
                TargetX = ReplayState.X(target),
                TargetZ = ReplayState.Z(target),
                DestinationId = destination.Thing?.thingIDNumber,
                DestinationX = ReplayState.X(destination),
                DestinationZ = ReplayState.Z(destination),
                Verb = ReplayState.VerbName(decision.Verb),
                VerbSlot = decision.Verb != null ? decision.Verb.verbProps.IsMeleeAttack ? "melee" : "primary" : null,
                AimMode = decision.AimMode.ToString(),
                Ability = decision.Kind == ActionKind.UseAbility ? decision.Usable.Ability?.def.defName : null,
                UsableKind = decision.Kind == ActionKind.UseAbility ? decision.Usable.Kind.ToString() : null,
                Item = decision.Kind == ActionKind.UseAbility ? decision.Usable.Verb?.EquipmentSource?.def.defName
                    ?? decision.Usable.Drug?.defName ?? decision.Usable.Ammo?.defName ?? decision.Usable.Weapon?.def.defName : null,
            });
            return recording;
        }

        internal static void EndBrainDecision(LiveCombatReplay.Session recording, Pawn pawn, string note)
        {
            if (recording == null) return;

            int? decisionSequence = recording.ApplyingDecisionSequence;
            recording.ApplyingDecisionSequence = null;
            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                PawnId = pawn.thingIDNumber,
                Source = "brain",
                Kind = "decisionResult",
                DecisionSequence = decisionSequence,
                Accepted = note == null,
                Note = note,
                Timing = "after_pawns",
            });
        }

        private static string EncodeSparseFeatures(float[] features)
        {
            int nonZero = 0;
            for (int i = 0; i < features.Length; i++)
            {
                if (BitConverter.SingleToInt32Bits(features[i]) != 0) nonZero++;
            }
            byte[] buf = new byte[nonZero * 6];
            int pos = 0;
            for (int i = 0; i < features.Length; i++)
            {
                int bits = BitConverter.SingleToInt32Bits(features[i]);
                if (bits == 0) continue;
                buf[pos++] = (byte)(i & 0xFF);
                buf[pos++] = (byte)((i >> 8) & 0xFF);
                buf[pos++] = (byte)(bits & 0xFF);
                buf[pos++] = (byte)((bits >> 8) & 0xFF);
                buf[pos++] = (byte)((bits >> 16) & 0xFF);
                buf[pos++] = (byte)((bits >> 24) & 0xFF);
            }
            return Convert.ToBase64String(buf);
        }

        private static Dictionary<string, string> ComputeFamilyChecksums(ObservationSchema schema, FrameBuffers buffers)
        {
            var result = new Dictionary<string, string>(schema.Families.Count + 2, StringComparer.Ordinal);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            ReadOnlySpan<float> features = buffers.Features.AsSpan();
            for (int i = 0; i < schema.Families.Count; i++)
            {
                SchemaFamily family = schema.Families[i];
                int count = family.Rows * family.Width;
                hash.AppendData(MemoryMarshal.AsBytes(features.Slice(family.FeatureOffset, count)));
                result[family.Name] = Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            hash.AppendData(buffers.TokenMask);
            result["token_mask"] = Convert.ToHexStringLower(hash.GetHashAndReset());
            hash.AppendData(buffers.ActionMask);
            result["action_mask"] = Convert.ToHexStringLower(hash.GetHashAndReset());
            return result;
        }

        internal static ReplayObservation RecordObservation(BrainPawnState state, DecisionContext context,
            ObservationFrame frame, PolicyAction? action = null)
        {
            Pawn pawn = state.Pawn;
            BrainSettings settings = SmarterCombatAIMod.Settings;
            if (settings?.ReplayObservationChecksums != true || !settings.RecordCombatReplays
                || For(pawn) is not { } recording) return null;

            try
            {
                FrameBuffers buffers = frame.Buffers;
                BrainIntent intent = state.Intent;
                TeamRole role = context.Role;
                TierSettings tier = context.Tier;
                int horizon = role == TeamRole.Skirmisher ? settings.SkirmishHorizonTicks : settings.RaidHorizonTicks;
                int fightElapsed = FightHorizon.ShownElapsed(context.Fight?.ElapsedTicks ?? 0, settings.FightClockCapTicks, horizon);
                float giveUp = 0f;
                float colonyDamage = 0f;
                if (role != TeamRole.Skirmisher)
                {
                    context.Fight.RaidProgress(settings.FightClockCapTicks, out giveUp, out colonyDamage);
                }
                IntVec3 objective = IntVec3.Invalid;
                int bestObjDist = int.MaxValue;
                var validObjectives = new List<object>(context.Objectives.Count);
                for (int i = 0; i < context.Objectives.Count; i++)
                {
                    IntVec3 cell = context.Objectives[i];
                    if (!cell.IsValid) continue;
                    validObjectives.Add(new { cell.x, cell.z });
                    int dist = (cell - pawn.Position).LengthHorizontalSquared;
                    if (dist < bestObjDist)
                    {
                        bestObjDist = dist;
                        objective = cell;
                    }
                }
                object[] randomCandidates = new object[frame.RandomCandidates.Count];
                for (int i = 0; i < frame.RandomCandidates.Count; i++)
                {
                    IntVec3 cell = frame.RandomCandidates[i];
                    randomCandidates[i] = new { cell.x, cell.z };
                }

                using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                checksum.AppendData(MemoryMarshal.AsBytes(buffers.Features.AsSpan()));
                checksum.AppendData(buffers.TokenMask);
                checksum.AppendData(buffers.ActionMask);
                var observed = new ReplayObservation
                {
                    Tick = CommandTick,
                    Sequence = recording.Sequence,
                    PawnId = pawn.thingIDNumber,
                    ObservationChecksum = Convert.ToHexStringLower(checksum.GetHashAndReset()),
                    FamilyChecksums = ComputeFamilyChecksums(frame.Schema, buffers),
                    SparseFeaturesB64 = EncodeSparseFeatures(buffers.Features),
                    RandomCandidates = randomCandidates,
                    Tier = new
                    {
                        tier.Name,
                        tier.MaxEnemies,
                        tier.MaxCandidates,
                        tier.SeeIntents,
                        tier.SeePlans,
                        tier.MinSwitchTicks,
                        tier.ReactionTicks,
                        tier.DecisionFloorTicks,
                        tier.Temperature,
                        tier.ExecutionNoise,
                    },
                    Intent = new
                    {
                        Kind = intent.Kind.ToString(),
                        intent.ChangedTick,
                        TargetId = intent.Target.Thing?.thingIDNumber,
                        TargetX = ReplayState.X(intent.Target),
                        TargetZ = ReplayState.Z(intent.Target),
                        Verb = ReplayState.VerbName(intent.Verb),
                        VerbSlot = intent.Verb == null ? null : intent.Verb.verbProps.IsMeleeAttack ? "melee" : "primary",
                    },
                    Context = new
                    {
                        TeamRole = role.ToString(),
                        Seat = role == TeamRole.Defender ? "colonist" : "raider",
                        TeamKey = state.TeamKey,
                        FightStartTick = context.Fight?.FightStartTick,
                        FightElapsedTicks = fightElapsed,
                        Horizon = horizon,
                        ObjectiveX = objective.IsValid ? objective.x : (int?)null,
                        ObjectiveZ = objective.IsValid ? objective.z : (int?)null,
                        Objectives = validObjectives,
                        RaidGiveUpProgress = giveUp,
                        RaidColonyDamageProgress = colonyDamage,
                        Dials = settings.DialsFor(role),
                    },
                };
                if (action.HasValue)
                    observed.Complete(action.Value);
                recording.Collect(observed);
                return observed;
            }
            catch (Exception error)
            {
                LiveCombatReplay.CaptureFailed(pawn.MapHeld, error);
                return null;
            }
        }

        internal static void CaptureShotReport(Verb_LaunchProjectile verb)
        {
            pendingShot = default;
            if (!LiveCombatReplay.Enabled || verb?.caster == null || LiveCombatReplay.Recording(verb.caster.MapHeld) == null) return;
            LocalTargetInfo target = verb.CurrentTarget;
            if (!target.IsValid) return;
            try
            {
                ShotReport report = ShotReport.HitReportFor(verb.caster, verb, target);
                pendingShot = new ShotFormulaCapture
                {
                    Valid = true,
                    CasterId = verb.caster.thingIDNumber,
                    AimChance = report.AimOnTargetChance_IgnoringPosture,
                    PassCoverChance = report.PassCoverChance,
                };
            }
            catch (Exception)
            {
                pendingShot = default;
            }
        }

        internal static void ClearShotReport() => pendingShot = default;

        internal static void RecordCeProjectile(Thing projectile, Thing launcher, LocalTargetInfo target)
        {
            if (!LiveCombatReplay.Enabled || LiveCombatReplay.Recording(projectile.Map) is not { } recording) return;

            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                PawnId = (launcher as Pawn)?.thingIDNumber,
                Source = "game",
                Kind = "projectile",
                Def = projectile.def.defName,
                ActorId = launcher?.thingIDNumber,
                Id = projectile.thingIDNumber,
                TargetId = target.Thing?.thingIDNumber,
                TargetX = ReplayState.X(target),
                TargetZ = ReplayState.Z(target),
            });
        }

        internal static void RecordProjectile(Projectile projectile, Thing launcher, Vector3 origin,
            LocalTargetInfo usedTarget, LocalTargetInfo intendedTarget, ProjectileHitFlags hitFlags)
        {
            if (!LiveCombatReplay.Enabled || LiveCombatReplay.Recording(projectile.Map) is not { } recording)
            {
                pendingShot = default;
                return;
            }

            float? aimChance = null;
            float? passCoverChance = null;
            if (pendingShot.Valid && (launcher == null || pendingShot.CasterId == launcher.thingIDNumber))
            {
                aimChance = ReplayState.Finite(pendingShot.AimChance);
                passCoverChance = ReplayState.Finite(pendingShot.PassCoverChance);
            }
            pendingShot = default;

            Vector3 dest = ProjectileDestination(projectile);
            int ticksToImpact = ProjectileTicksToImpact(projectile);
            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                PawnId = (launcher as Pawn)?.thingIDNumber,
                Source = "game",
                Kind = "projectile",
                Def = projectile.def.defName,
                ActorId = launcher?.thingIDNumber,
                Id = projectile.thingIDNumber,
                TargetId = intendedTarget.Thing?.thingIDNumber,
                TargetX = ReplayState.X(intendedTarget),
                TargetZ = ReplayState.Z(intendedTarget),
                UsedTargetId = usedTarget.Thing?.thingIDNumber,
                UsedTargetX = ReplayState.X(usedTarget),
                UsedTargetZ = ReplayState.Z(usedTarget),
                HitFlags = (int)hitFlags,
                OriginX = ReplayState.Finite(origin.x),
                OriginZ = ReplayState.Finite(origin.z),
                DestX = ReplayState.Finite(dest.x),
                DestZ = ReplayState.Finite(dest.z),
                TicksToImpact = ticksToImpact,
                AimChance = aimChance,
                PassCoverChance = passCoverChance,
            });
        }

        internal static void RecordProjectileImpact(Projectile projectile, Thing hitThing, bool blockedByShield)
        {
            if (!LiveCombatReplay.Enabled || LiveCombatReplay.Recording(projectile.MapHeld) is not { } recording) return;

            IntVec3 pos = projectile.PositionHeld;
            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                Source = "game",
                Kind = "projectileImpact",
                Id = projectile.thingIDNumber,
                ImpactX = pos.IsValid ? pos.x : (int?)null,
                ImpactZ = pos.IsValid ? pos.z : (int?)null,
                HitThingId = hitThing?.thingIDNumber,
                BlockedByShield = blockedByShield,
            });
        }

        internal static void RecordDamage(Pawn pawn, DamageInfo damage, float amount)
        {
            if (!LiveCombatReplay.Enabled || For(pawn) is not { } recording) return;

            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                PawnId = pawn.thingIDNumber,
                Source = "game",
                Kind = "damage",
                Damage = damage.Def?.defName,
                DamageDealt = ReplayState.Finite(amount),
                InstigatorId = damage.Instigator?.thingIDNumber,
                Weapon = damage.Weapon?.defName,
                Hp = ReplayState.Finite(pawn.health.summaryHealth.SummaryHealthPercent),
                Pain = ReplayState.Finite(pawn.health.hediffSet.PainTotal),
                Downed = pawn.Downed,
                Dead = pawn.Dead,
                Spawned = pawn.Spawned,
                StaggerTicks = pawn.stances?.stagger?.StaggerTicksLeft ?? 0,
                Burning = pawn.HasAttachment(ThingDefOf.Fire),
                Hediffs = pawn.health.hediffSet.hediffs.Select(h => ReplayState.HediffState(h, pawn.RaceProps.body)).ToArray(),
                ApparelHp = pawn.apparel?.WornApparel.Select(a => new { Id = a.thingIDNumber, Hp = a.HitPoints }).ToArray(),
            });
        }

        internal static void RecordBuildingDamage(Building building, DamageInfo damage, float amount)
        {
            if (!LiveCombatReplay.Enabled) return;
            // Thing.TakeDamage calls Destroy() before PostApplyDamage when HitPoints <= 0,
            // clearing building.MapHeld; fall back to instigator's map or the sole active session.
            LiveCombatReplay.Session recording = LiveCombatReplay.Recording(building.MapHeld)
                ?? LiveCombatReplay.Recording(damage.Instigator?.MapHeld)
                ?? LiveCombatReplay.OnlyActiveRecording();
            if (recording == null) return;

            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                Source = "game",
                Kind = "buildingDamage",
                ActorId = building.thingIDNumber,
                Damage = damage.Def?.defName,
                DamageDealt = ReplayState.Finite(amount),
                InstigatorId = damage.Instigator?.thingIDNumber,
                HpAfter = building.HitPoints,
                Destroyed = building.Destroyed,
            });
        }

        internal static void RecordNaturalHeal(Hediff_Injury injury, float amount)
        {
            Pawn pawn = injury?.pawn;
            if (pawn == null || amount <= 0f || For(pawn) is not { } recording) return;
            BodyDef body = pawn.RaceProps.body;
            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                PawnId = pawn.thingIDNumber,
                Source = "game",
                Kind = "heal",
                Def = injury.def.defName,
                PartIndex = injury.Part != null ? body.AllParts.IndexOf(injury.Part) : (int?)null,
                AgeTicks = injury.ageTicks,
                Amount = ReplayState.Finite(amount),
                SeverityAfter = ReplayState.Finite(injury.Severity),
            });
        }

        internal static void RecordSkillLevel(SkillRecord skill, int newLevel)
        {
            if (skill == null || skill.def == null) return;
            Pawn pawn = SkillPawn(skill);
            if (pawn == null || For(pawn) is not { } recording) return;
            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                PawnId = pawn.thingIDNumber,
                Source = "game",
                Kind = "skillLevel",
                Timing = Timing(recording),
                Skill = skill.def.defName,
                Level = newLevel,
            });
        }

        internal static void RecordIntentInterrupt(Pawn pawn)
        {
            if (!LiveCombatReplay.Enabled || For(pawn) is not { } recording) return;

            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                PawnId = pawn.thingIDNumber,
                Source = "brain",
                Kind = "endJob",
                Timing = Timing(recording, pawn),
                DecisionSequence = recording.ApplyingDecisionSequence,
                JobId = pawn.CurJob?.loadID,
                Condition = JobCondition.InterruptForced.ToString(),
            });
        }

        private static string Timing(LiveCombatReplay.Session recording, Pawn pawn = null) =>
            !withinTick ? "between_ticks"
            : (recording.ApplyingBrainDecision || inAfterPawns
               || (pawn != null && tickingPawnId != pawn.thingIDNumber)) ? "after_pawns"
            : "pawn_tick";

        private static void Job(Pawn pawn, Job job, LiveCombatReplay.Session recording, string phase, string source, bool queued,
            bool? cancelBusyStances = null)
        {
            LocalTargetInfo target = job.targetA;
            LocalTargetInfo destination = job.targetB;
            LocalTargetInfo thirdTarget = job.targetC;
            IntVec3 cell = pawn.PositionHeld;
            Pawn_PathFollower path = pawn.pather;
            LocalTargetInfo next = path?.nextCell ?? IntVec3.Invalid;
            Map moveMap = pawn.Spawned && (job.def == JobDefOf.Goto || job.def == JobDefOf.Wait_Combat) ? pawn.Map : null;
            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                PawnId = pawn.thingIDNumber,
                Source = source,
                Kind = "job",
                Phase = phase,
                Timing = Timing(recording, pawn),
                Job = job.def.defName,
                JobId = job.loadID,
                Ability = job.ability?.def.defName,
                job.playerForced,
                DecisionSequence = recording.ApplyingDecisionSequence,
                CancelBusyStances = cancelBusyStances,
                Verb = ReplayState.VerbName(job.verbToUse),
                Weapon = job.verbToUse?.EquipmentSource?.def.defName,
                VerbSlot = job.verbToUse != null ? job.verbToUse.verbProps.IsMeleeAttack ? "melee" : "primary" : null,
                TargetId = target.Thing?.thingIDNumber,
                TargetX = ReplayState.X(target),
                TargetZ = ReplayState.Z(target),
                DestinationId = destination.Thing?.thingIDNumber,
                DestinationX = ReplayState.X(destination),
                DestinationZ = ReplayState.Z(destination),
                ThirdTargetId = thirdTarget.Thing?.thingIDNumber,
                ThirdTargetX = ReplayState.X(thirdTarget),
                ThirdTargetZ = ReplayState.Z(thirdTarget),
                ExpiryInterval = job.expiryInterval,
                job.checkOverrideOnExpire,
                job.collideWithPawns,
                PawnX = cell.IsValid ? cell.x : (int?)null,
                PawnZ = cell.IsValid ? cell.z : (int?)null,
                NextX = ReplayState.X(next),
                NextZ = ReplayState.Z(next),
                PathMoving = path?.Moving,
                PathPending = path == null ? (bool?)null : path.curPathRequest != null,
                MoveCostRemaining = path == null ? null : ReplayState.Finite(path.nextCellCostLeft),
                MoveCostTotal = path == null ? null : ReplayState.Finite(path.nextCellCostTotal),
                UpdateRate = pawn.Spawned ? pawn.UpdateRateTicks : (int?)null,
                GroundGlow = moveMap?.glowGrid.GroundGlowAt(cell),
                MoveSpeed = moveMap != null ? ReplayState.Finite(pawn.GetStatValue(StatDefOf.MoveSpeed)) : null,
                Locomotion = job.locomotionUrgency.ToString(),
                Queued = queued,
            });
        }

        [HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
        private static class GameTick
        {
            private static void Prefix(TickManager __instance)
            {
                HarmonyPatches.SetRecordingIntervals(LiveCombatReplay.Enabled);
                LiveCombatReplay.BeforeTick(__instance.TicksGame);
                if (LiveCombatReplay.Enabled)
                {
                    previousTick = __instance.TicksGame;
                    withinTick = true;
                }
            }

            private static void Postfix(TickManager __instance)
            {
                if (withinTick)
                {
                    LiveCombatReplay.AfterTick(__instance.TicksGame);
                    withinTick = false;
                }
            }
        }

        [HarmonyPatchCategory(HarmonyPatches.PawnIntervals)]
        [HarmonyPatch(typeof(Thing), nameof(Thing.DoTick))]
        private static class ObservePawnIntervals
        {
            private static void Prefix(Thing __instance, out int __state)
            {
                __state = tickingPawnId;
                tickingPawnId = __instance is Pawn pawn ? pawn.thingIDNumber : -1;
            }

            private static void Finalizer(int __state) => tickingPawnId = __state;

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var upperBound = AccessTools.Method(typeof(Mathf), nameof(Mathf.Min), new[] { typeof(int), typeof(int) });
                var record = AccessTools.Method(typeof(ObservePawnIntervals), nameof(Record));
                foreach (CodeInstruction instruction in instructions)
                {
                    yield return instruction;
                    if (instruction.Calls(upperBound))
                    {
                        // Leave the clamped rate on the stack for Thing.DoTick's interval check.
                        yield return new CodeInstruction(OpCodes.Dup);
                        yield return new CodeInstruction(OpCodes.Ldarg_0);
                        yield return new CodeInstruction(OpCodes.Call, record);
                    }
                }
            }

            private static void Record(int updateRate, Thing thing)
            {
                if (thing is Pawn pawn && LiveCombatReplay.Enabled)
                {
                    LiveCombatReplay.Recording(pawn.MapHeld)?.RecordUpdateRate(pawn, updateRate);
                }
            }
        }

        [HarmonyPatch(typeof(CompPowerTrader), nameof(CompPowerTrader.PowerOn), MethodType.Setter)]
        private static class BuildingPower
        {
            private static void Prefix(CompPowerTrader __instance, out bool? __state) =>
                __state = LiveCombatReplay.Enabled && __instance.parent is Building { Spawned: true }
                    ? __instance.PowerOn : null;

            private static void Postfix(CompPowerTrader __instance, bool? __state)
            {
                if (__state.HasValue && __state.Value != __instance.PowerOn
                    && LiveCombatReplay.Recording(__instance.parent.MapHeld) is { } recording)
                {
                    recording.QueueBuildingPower(__instance.parent.thingIDNumber, __instance.PowerOn, Find.TickManager.TicksGame);
                }
            }
        }

        [HarmonyPatch(typeof(Building_TurretGun), "Tick")]
        private static class BeginTurretTick
        {
            private static void Prefix(Building_TurretGun __instance)
            {
                // A power change earlier in the Thing tick list can take effect in this same tick.
                if (LiveCombatReplay.Enabled && LiveCombatReplay.Recording(__instance.MapHeld) is { } recording)
                {
                    recording.FlushBuildingPower(CommandTick, __instance.thingIDNumber);
                }
            }
        }

        [HarmonyPatch(typeof(Building_TurretGun), nameof(Building_TurretGun.TryStartShootSomething))]
        private static class TurretLock
        {
            private static void Prefix(Building_TurretGun __instance, int ___burstWarmupTicksLeft,
                out (LocalTargetInfo Target, int Warmup)? __state) =>
                __state = LiveCombatReplay.Enabled ? (__instance.CurrentTarget, ___burstWarmupTicksLeft) : null;

            private static void Postfix(Building_TurretGun __instance, int ___burstWarmupTicksLeft, int ___burstCooldownTicksLeft,
                (LocalTargetInfo Target, int Warmup)? __state)
            {
                if (!__state.HasValue || LiveCombatReplay.Recording(__instance.MapHeld) is not { } recording) return;

                LocalTargetInfo target = __instance.CurrentTarget;
                if (!target.IsValid || target == __state.Value.Target && ___burstWarmupTicksLeft == __state.Value.Warmup) return;

                recording.Collect(new
                {
                    Tick = CommandTick,
                    recording.Sequence,
                    Source = "game",
                    Kind = "turretLock",
                    ActorId = __instance.thingIDNumber,
                    TargetId = target.Thing?.thingIDNumber,
                    TargetX = ReplayState.X(target),
                    TargetZ = ReplayState.Z(target),
                    WarmupTicks = ___burstWarmupTicksLeft,
                    CooldownTicks = ___burstCooldownTicksLeft,
                });
            }
        }

        [HarmonyPatch(typeof(MapDeiniter), nameof(MapDeiniter.Deinit))]
        private static class MapUnload
        {
            private static void Prefix(Map map)
            {
                if (LiveCombatReplay.Enabled) LiveCombatReplay.FinishMap(map);
            }
        }

        [HarmonyPatch(typeof(Game), nameof(Game.Dispose))]
        private static class GameUnload
        {
            private static void Prefix() => LiveCombatReplay.FinishAll("game_unloaded");
        }

        [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob))]
        private static class StartedJob
        {
            private static void Prefix(Pawn ___pawn, Job newJob, ThinkNode jobGiver, bool fromQueue, bool cancelBusyStances)
            {
                if (!LiveCombatReplay.Enabled || newJob?.def == null || For(___pawn) is not { } recording) return;

                string source = recording.ApplyingBrainDecision || jobGiver is JobGiver_BrainIntent || jobGiver is JobGiver_TakeCombatEnhancingDrug
                    ? "brain" : newJob.playerForced ? "player" : "vanilla";
                Job(___pawn, newJob, recording, "started", source, fromQueue, cancelBusyStances);
            }
        }

        [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob))]
        private static class OrderedJob
        {
            private static void Prefix(Pawn ___pawn, Job job, bool requestQueueing)
            {
                if (!LiveCombatReplay.Enabled || job?.def == null || For(___pawn) is not { } recording) return;

                string source = recording.ApplyingBrainDecision ? "brain" : "player";
                Job(___pawn, job, recording, "ordered", source, requestQueueing || KeyBindingDefOf.QueueOrder.IsDownEvent);
            }
        }

        private static void RecordToggle(Pawn pawn, string kind, bool value)
        {
            if (!LiveCombatReplay.Enabled || For(pawn) is not { } recording) return;

            recording.Collect(new
            {
                Tick = CommandTick,
                recording.Sequence,
                PawnId = pawn.thingIDNumber,
                Source = recording.ApplyingBrainDecision ? "brain" : "player",
                Kind = kind,
                DecisionSequence = recording.ApplyingDecisionSequence,
                Timing = Timing(recording, pawn),
                Value = value,
            });
        }

        [HarmonyPatch(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted), MethodType.Setter)]
        private static class DraftOrder
        {
            private static void Prefix(Pawn_DraftController __instance, bool value)
            {
                if (LiveCombatReplay.Enabled && __instance.Drafted != value)
                {
                    RecordToggle(__instance.pawn, "draft", value);
                }
            }
        }

        [HarmonyPatch(typeof(Pawn_DraftController), nameof(Pawn_DraftController.FireAtWill), MethodType.Setter)]
        private static class FireOrder
        {
            private static void Prefix(Pawn_DraftController __instance, bool value)
            {
                if (LiveCombatReplay.Enabled && __instance.FireAtWill != value)
                {
                    RecordToggle(__instance.pawn, "fireAtWill", value);
                }
            }
        }

        [HarmonyPatch(typeof(Ability), nameof(Ability.Activate), typeof(LocalTargetInfo), typeof(LocalTargetInfo))]
        private static class CastAbility
        {
            private static void Postfix(Ability __instance, LocalTargetInfo target, LocalTargetInfo dest, bool __result)
            {
                if (!LiveCombatReplay.Enabled || !__result || For(__instance.pawn) is not { } recording) return;

                recording.Collect(new
                {
                    Tick = CommandTick,
                    recording.Sequence,
                    PawnId = __instance.pawn.thingIDNumber,
                    Source = "game",
                    Kind = "abilityCast",
                    DecisionSequence = recording.ApplyingDecisionSequence,
                    Ability = __instance.def.defName,
                    TargetId = target.Thing?.thingIDNumber,
                    TargetX = ReplayState.X(target),
                    TargetZ = ReplayState.Z(target),
                    DestinationId = dest.Thing?.thingIDNumber,
                    DestinationX = ReplayState.X(dest),
                    DestinationZ = ReplayState.Z(dest),
                });
            }
        }

        [HarmonyPatch(typeof(Verb), nameof(Verb.TryStartCastOn), typeof(LocalTargetInfo), typeof(LocalTargetInfo),
            typeof(bool), typeof(bool), typeof(bool), typeof(bool))]
        private static class CastVerb
        {
            private static void Postfix(Verb __instance, LocalTargetInfo castTarg, bool __result)
            {
                if (!LiveCombatReplay.Enabled || !__result || __instance.Caster is not { } actor
                    || LiveCombatReplay.Recording(actor.MapHeld) is not { } recording) return;

                recording.Collect(new
                {
                    Tick = CommandTick,
                    recording.Sequence,
                    PawnId = (actor as Pawn)?.thingIDNumber,
                    ActorId = actor.thingIDNumber,
                    Source = "game",
                    Kind = "verbCast",
                    DecisionSequence = recording.ApplyingDecisionSequence,
                    Verb = ReplayState.VerbName(__instance),
                    Equipment = __instance.EquipmentSource?.def.defName,
                    TargetId = castTarg.Thing?.thingIDNumber,
                    TargetX = ReplayState.X(castTarg),
                    TargetZ = ReplayState.Z(castTarg),
                });
            }
        }

        [HarmonyPatch(typeof(Explosion), nameof(Explosion.StartExplosion))]
        private static class StartExplosion
        {
            private static void Postfix(Explosion __instance)
            {
                if (!LiveCombatReplay.Enabled || LiveCombatReplay.Recording(__instance.MapHeld) is not { } recording) return;

                recording.Collect(new
                {
                    Tick = CommandTick,
                    recording.Sequence,
                    Source = "game",
                    Kind = "explosion",
                    Id = __instance.thingIDNumber,
                    __instance.Position.x,
                    __instance.Position.z,
                    __instance.radius,
                    Damage = __instance.damType?.defName,
                    __instance.damAmount,
                });
            }
        }
    }
}
