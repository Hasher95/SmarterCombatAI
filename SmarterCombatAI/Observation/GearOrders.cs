using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using SmarterCombatAI.Replay;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.Observation
{
    /// <summary>
    /// Equip loose apparel or swap gear at a stand using RimWorld's own jobs.
    /// Previews and orders use the same checks for access to a stand.
    /// </summary>
    internal static class GearOrders
    {
        private static readonly AccessTools.FieldRef<JobDriver_Wear, int> WearDuration =
            AccessTools.FieldRefAccess<JobDriver_Wear, int>("duration");

        private static readonly AccessTools.FieldRef<JobDriver_UseOutfitStand, int> SwapDuration =
            AccessTools.FieldRefAccess<JobDriver_UseOutfitStand, int>("duration");

        // JobDriver_UseOutfitStand.PawnCanWieldWeapon: whether the swap takes the stand's weapon.
        private static readonly Func<Thing, Pawn, bool> PawnCanWieldWeapon =
            AccessTools.MethodDelegate<Func<Thing, Pawn, bool>>(AccessTools.Method(typeof(JobDriver_UseOutfitStand), "PawnCanWieldWeapon"));

        // Match the player's stand toggle only after RimWorld accepts the swap.
        private static readonly Action<Building_OutfitStand, bool> SetAllowHauling =
            AccessTools.MethodDelegate<Action<Building_OutfitStand, bool>>(AccessTools.Method(typeof(Building_OutfitStand), "SetAllowHauling"));

        private static readonly List<Apparel> NoApparel = new List<Apparel>();
        private static readonly CeArmorProfile PreviewArmor = new CeArmorProfile();
        private static readonly List<Apparel> After = new List<Apparel>(16);
        private static readonly List<Apparel> ToStand = new List<Apparel>(8);

        private static readonly Dictionary<ThingDef, ApparelDefInfo> ApparelDefCache = new Dictionary<ThingDef, ApparelDefInfo>(64);
        private static readonly Dictionary<int, CachedEquipDelay> EquipDelayCache = new Dictionary<int, CachedEquipDelay>(256);
        private const int EquipDelayCacheTtlTicks = 120;
        private const int EquipDelayCacheMaxEntries = 2048;

        private struct ApparelDefInfo
        {
            public bool IsShield;
            public bool IsPack;
            public float VacuumOffset;
        }

        private struct CachedEquipDelay
        {
            public int Tick;
            public int HitPoints;
            public int Ticks;
        }

        internal static void ClearCache() => EquipDelayCache.Clear();

        public static void Append(Pawn pawn, List<BrainUsable> output)
        {
            if (!UserReady(pawn))
            {
                return;
            }

            Map map = pawn.Map;
            if (map.listerThings.ThingsInGroup(ThingRequestGroup.Apparel).Count > 0)
            {
                output.Add(BrainUsable.OfOrder(UsableKind.WearApparel));
            }

            if (!HasOutfitTracker(pawn))
            {
                return;
            }

            foreach (Building_OutfitStand stand in MapBuildingCache.OutfitStands(map))
            {
                if (CanSwapAtStand(pawn, stand))
                {
                    output.Add(BrainUsable.OfOrder(UsableKind.UseOutfitStand));
                    return;
                }
            }
        }

        /// <summary>
        /// The orders' checks of the pawn alone (rwsim gear_user_refusal): FloatMenuMakerMap's
        /// pawn rules (dead, downed, unspawned, deathresting), no mechanoid, a tool user with an
        /// apparel tracker (FloatMenuOptionProvider_Wear.AppliesInt), not in a mental state, and a
        /// current job with a def.
        /// </summary>
        public static bool UserReady(Pawn pawn)
        {
            if (!BrainControl.AutoEquipAllowed(pawn) || pawn.Dead || pawn.Downed || !pawn.Spawned || pawn.Deathresting || pawn.InMentalState)
            {
                return false;
            }

            if (pawn.RaceProps.IsMechanoid || !pawn.RaceProps.ToolUser || pawn.apparel == null)
            {
                return false;
            }

            Job current = pawn.jobs?.curJob;
            return current == null || current.def != null;
        }

        public static AbilityRowValues Row(Pawn pawn, UsableKind kind) => new AbilityRowValues
        {
            Ready = UserReady(pawn) && (kind != UsableKind.UseOutfitStand || HasOutfitTracker(pawn)),
            TargetMode = TargetMode.Cell,
            IsWearApparel = kind == UsableKind.WearApparel,
            IsUseOutfitStand = kind == UsableKind.UseOutfitStand,
        };

        /// <summary>The first apparel spawned on the cell (rwsim apparel_at), or null.</summary>
        public static Apparel ApparelAt(Map map, IntVec3 cell)
        {
            if (map == null || !cell.InBounds(map))
            {
                return null;
            }

            List<Thing> things = cell.GetThingList(map);
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i] is Apparel apparel)
                {
                    return apparel;
                }
            }

            return null;
        }

        /// <summary>The outfit stand standing on the cell, or null.</summary>
        public static Building_OutfitStand StandAt(Map map, IntVec3 cell)
        {
            return map != null && cell.InBounds(map) ? cell.GetFirstThing<Building_OutfitStand>(map) : null;
        }

        // DoTransfer removes old apparel before it writes to forcedHandler. A missing
        // tracker interrupts the transfer before the stand receives the removed items.
        private static bool HasOutfitTracker(Pawn pawn) => pawn.outfits?.forcedHandler != null;

        internal static bool CanSwapAtStand(Pawn pawn, Building_OutfitStand stand)
        {
            if (stand == null || !stand.Spawned || stand.HeldItems.Count == 0)
            {
                return false;
            }

            bool ownOrUnclaimed = stand.Faction == null || stand.Faction == pawn.Faction;
            return RaidControlRules.AllowOutfitStandSwap(HasOutfitTracker(pawn), ownOrUnclaimed, stand.IsForbidden(pawn));
        }

        /// <summary>
        /// The Wear order on the apparel lying on the cell (rwsim wear_refusal; FloatMenuOptionProvider_Wear's
        /// checks): a path to touch it, not burning, no locked apparel replaced, a mutant that may wear
        /// apparel, the body parts to wear it, EquipmentUtility.CanEquip, and JobDriver_Wear's reservation.
        /// </summary>
        public static bool WearLegal(Pawn pawn, IntVec3 cell) => WearLegal(pawn, cell, null);

        internal static bool WearLegal(Pawn pawn, IntVec3 cell, DecisionContext ctx)
        {
            Apparel apparel = ApparelAt(pawn.Map, cell);
            if (apparel == null || !UserReady(pawn) || !apparel.Spawned || apparel.Map != pawn.Map)
            {
                return false;
            }

            bool reachable = (ctx != null && ctx.TravelTicks(apparel.Position) >= 0)
                || (MapGeometryMirror.For(pawn.Map)?.FastCanReach(pawn, apparel, PathEndMode.ClosestTouch,
                    TraverseParms.For(pawn, Danger.Deadly, TraverseMode.ByPawn, canBashDoors: false))
                    ?? pawn.CanReach(apparel, PathEndMode.ClosestTouch, Danger.Deadly));
            if (!reachable || apparel.IsBurning())
            {
                return false;
            }

            if (pawn.apparel.WouldReplaceLockedApparel(apparel) || (pawn.IsMutant && pawn.mutant.Def.disableApparel))
            {
                return false;
            }

            if (!ApparelUtility.HasPartsToWear(pawn, apparel.def) || !EquipmentUtility.CanEquip(apparel, pawn, out _))
            {
                return false;
            }

            return pawn.CanReserve(apparel);
        }

        /// <summary>
        /// The swap at the stand on the cell (rwsim use_outfit_stand_refusal; the stand's float menu): a
        /// path to its interaction cell, something held, and JobDriver_UseOutfitStand's reservation.
        /// </summary>
        public static bool SwapLegal(Pawn pawn, IntVec3 cell) => SwapLegal(pawn, cell, null);

        internal static bool SwapLegal(Pawn pawn, IntVec3 cell, DecisionContext ctx)
        {
            Building_OutfitStand stand = StandAt(pawn.Map, cell);
            if (!UserReady(pawn) || !CanSwapAtStand(pawn, stand))
            {
                return false;
            }

            bool reachable = (ctx != null && ctx.TravelTicks(stand.InteractionCell) >= 0)
                || (MapGeometryMirror.For(pawn.Map)?.FastCanReach(pawn, stand, PathEndMode.InteractionCell,
                    TraverseParms.For(pawn, Danger.Deadly, TraverseMode.ByPawn, canBashDoors: false))
                    ?? pawn.CanReach(stand, PathEndMode.InteractionCell, Danger.Deadly));
            return reachable && pawn.CanReserve(stand);
        }

        /// <summary>
        /// The Wear option's action: the apparel unforbidden, then the Wear job taken as an order.
        /// Returns null and the job when the game took it, else why not.
        /// </summary>
        public static string OrderWear(Pawn pawn, IntVec3 cell, out Job job)
        {
            job = null;
            if (!WearLegal(pawn, cell))
            {
                return "the apparel cannot be worn now";
            }

            Apparel apparel = ApparelAt(pawn.Map, cell);
            apparel.SetForbidden(false, warnOnFail: false);
            Job wear = JobMaker.MakeJob(JobDefOf.Wear, apparel);
            if (!pawn.jobs.TryTakeOrderedJob(wear, JobTag.Misc))
            {
                return "the Wear order was refused";
            }

            job = wear;
            return null;
        }

        /// <summary>
        /// Request the swap before changing hauling on a player-owned stand.
        /// </summary>
        public static string OrderSwap(Pawn pawn, IntVec3 cell, out Job job)
        {
            job = null;
            if (!SwapLegal(pawn, cell))
            {
                return "the outfit stand cannot be used now";
            }

            Building_OutfitStand stand = StandAt(pawn.Map, cell);
            Job swap = JobMaker.MakeJob(JobDefOf.UseOutfitStand, stand);
            if (!pawn.jobs.TryTakeOrderedJob(swap, JobTag.Misc))
            {
                return "the swap order was refused";
            }

            if (stand.Faction == Faction.OfPlayer)
            {
                SetAllowHauling(stand, false);
            }

            job = swap;
            return null;
        }

        /// <summary>
        /// The pawn's current or queued job with the load id, or null. Jobs return to a pool when they
        /// end, and a pooled job gets a new load id when it is made again.
        /// </summary>
        public static Job CurrentOrQueued(Pawn pawn, int loadId)
        {
            Pawn_JobTracker jobs = pawn.jobs;
            if (loadId < 0 || jobs == null)
            {
                return null;
            }

            if (jobs.curJob != null && jobs.curJob.loadID == loadId)
            {
                return jobs.curJob;
            }

            JobQueue queue = jobs.jobQueue;
            for (int i = 0; i < queue.Count; i++)
            {
                if (queue[i].job.loadID == loadId)
                {
                    return queue[i].job;
                }
            }

            return null;
        }

        /// <summary>Ends the job the brain ordered: the current job InterruptForced, or its place in the queue.</summary>
        public static void EndOrderedJob(Pawn pawn, int loadId)
        {
            Job job = CurrentOrQueued(pawn, loadId);
            if (job != null)
            {
                pawn.jobs.EndCurrentOrQueuedJob(job, JobCondition.InterruptForced);
            }
        }

        /// <summary>Whether the pawn runs a Wear or UseOutfitStand job (rwsim on_gear_job).</summary>
        public static bool OnGearJob(Pawn pawn)
        {
            JobDef def = pawn.CurJob?.def;
            return def != null && (def == JobDefOf.Wear || def == JobDefOf.UseOutfitStand);
        }

        /// <summary>
        /// The pawn's suit-up state (rwsim gear_job_ticks_left): the job's whole wait before its wait
        /// toil starts, then the toil's ticks left, then 0.
        /// </summary>
        public static SelfGearValues SelfState(Pawn pawn)
        {
            if (!OnGearJob(pawn))
            {
                return default(SelfGearValues);
            }

            JobDriver driver = pawn.jobs.curDriver;
            int duration = driver is JobDriver_Wear wear ? WearDuration(wear)
                : driver is JobDriver_UseOutfitStand swap ? SwapDuration(swap)
                : 0;
            int left = driver == null ? 0
                : driver.CurToilIndex < 1 ? duration
                : driver.CurToilIndex == 1 ? Math.Max(0, driver.ticksLeftThisToil)
                : 0;
            return new SelfGearValues { SuitingUp = true, SuitUpTicksLeft = left };
        }

        // The pawn's worn apparel; none for a pawn without an apparel tracker (a mechanoid or an animal).
        private static List<Apparel> Worn(Pawn pawn) => pawn.apparel?.WornApparel ?? NoApparel;

        private static bool Locked(Pawn pawn, Apparel worn) => pawn.apparel != null && pawn.apparel.IsLocked(worn);

        /// <summary>
        /// What the order at the cell would change (rwsim describe_gear): the apparel lying there worn
        /// (replacing what it cannot be worn with), else the swap at a stocked stand there. Absent
        /// otherwise. <paramref name="before"/> holds the pawn's current armor.
        /// </summary>
        public static GearValues Describe(Pawn pawn, IntVec3 cell, bool combatExtended, in ArmorRatings before) =>
            Describe(pawn, cell, combatExtended, in before, hasNatural: false, default);

        internal static GearValues Describe(Pawn pawn, IntVec3 cell, bool combatExtended, in ArmorRatings before,
            bool hasNatural, in PawnReader.PawnNaturalArmor natural)
        {
            var values = default(GearValues);
            Map map = pawn.Map;
            List<Apparel> worn = Worn(pawn);
            BodyDef body = pawn.RaceProps.body;
            Thing standWeapon = null;
            After.Clear();
            Apparel apparel = ApparelAt(map, cell);
            if (apparel != null)
            {
                // JobDriver_Wear.Notify_Starting's wait, and the apparel it drops.
                values.Apparel = true;
                values.EquipTicks = EquipDelayTicks(apparel);
                for (int i = 0; i < worn.Count; i++)
                {
                    if (ApparelUtility.CanWearTogether(apparel.def, worn[i].def, body))
                    {
                        After.Add(worn[i]);
                    }
                    else
                    {
                        values.EquipTicks += EquipDelayTicks(worn[i]);
                    }
                }

                After.Add(apparel);
            }
            else
            {
                Building_OutfitStand stand = StandAt(map, cell);
                if (!CanSwapAtStand(pawn, stand))
                {
                    return values;
                }

                values.OutfitStand = true;
                values.EquipTicks = PlanSwap(pawn, stand, ToStand, out standWeapon);
                for (int i = 0; i < worn.Count; i++)
                {
                    if (!ToStand.Contains(worn[i]))
                    {
                        After.Add(worn[i]);
                    }
                }

                // The swap's apparel, in the stand's order (PlanSwap left it after the kept apparel).
                IReadOnlyList<Thing> held = stand.HeldItems;
                for (int i = 0; i < held.Count; i++)
                {
                    if (held[i] is Apparel taken && TakesFromStand(pawn, taken, worn, body))
                    {
                        After.Add(taken);
                    }
                }
            }

            ArmorRatings then = combatExtended
                ? CeDetector.Api.ReadArmor(pawn, After, PreviewArmor)
                : (hasNatural ? PawnReader.Armor(pawn, After, in natural) : PawnReader.Armor(pawn, After));
            values.SetArmorDeltas(then.Sharp - before.Sharp, then.Blunt - before.Blunt, then.Heat - before.Heat, combatExtended);
            values.GivesShieldBelt = GivesShield(After) && !GivesShield(worn);
            values.GivesUtilityPack = GivesPack(After) && !GivesPack(worn);
            values.GivesVacsuit = VacuumOffset(After) > VacuumOffset(worn);
            if (standWeapon != null)
            {
                ThingWithComps primary = pawn.equipment?.Primary;
                float current = primary != null ? WeaponDescriptions.Describe(primary).Dps : 0f;
                values.StandWeaponDpsDelta = WeaponDescriptions.Describe(standWeapon).Dps - current;
                values.StandWeaponEmp = WeaponDamage(standWeapon) == DamageDefOf.EMP;
            }

            return values;
        }

        // JobDriver_UseOutfitStand.Notify_Starting's plan: each held apparel the pawn can wear takes off
        // the worn apparel it cannot be worn with, unless one of those is locked; the wait is every
        // EquipDelay counted, the weapon is the held one PawnCanWieldWeapon accepts.
        private static int PlanSwap(Pawn pawn, Building_OutfitStand stand, List<Apparel> toStand, out Thing weapon)
        {
            toStand.Clear();
            int duration = 0;
            List<Apparel> worn = Worn(pawn);
            BodyDef body = pawn.RaceProps.body;
            IReadOnlyList<Thing> held = stand.HeldItems;
            for (int i = 0; i < held.Count; i++)
            {
                if (!(held[i] is Apparel apparel) || !Wearable(pawn, apparel))
                {
                    continue;
                }

                bool takes = true;
                for (int w = 0; w < worn.Count; w++)
                {
                    if (ApparelUtility.CanWearTogether(apparel.def, worn[w].def, body))
                    {
                        continue;
                    }

                    if (Locked(pawn, worn[w]))
                    {
                        takes = false;
                        break;
                    }

                    duration += EquipDelayTicks(worn[w]);
                    if (!toStand.Contains(worn[w]))
                    {
                        toStand.Add(worn[w]);
                    }
                }

                if (takes)
                {
                    duration += EquipDelayTicks(apparel);
                }
            }

            ThingWithComps heldWeapon = stand.HeldWeapon;
            weapon = heldWeapon != null && PawnCanWieldWeapon(heldWeapon, pawn) ? heldWeapon : null;
            return duration;
        }

        // Whether PlanSwap's pass takes the held apparel: wearable, and no locked worn apparel in its way.
        private static bool TakesFromStand(Pawn pawn, Apparel apparel, List<Apparel> worn, BodyDef body)
        {
            if (!Wearable(pawn, apparel))
            {
                return false;
            }

            for (int w = 0; w < worn.Count; w++)
            {
                if (!ApparelUtility.CanWearTogether(apparel.def, worn[w].def, body) && Locked(pawn, worn[w]))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool Wearable(Pawn pawn, Apparel apparel) =>
            apparel.PawnCanWear(pawn) && ApparelUtility.HasPartsToWear(pawn, apparel.def)
            && (!CompBiocodable.IsBiocoded(apparel) || CompBiocodable.IsBiocodedFor(apparel, pawn));

        private static int EquipDelayTicks(Thing apparel)
        {
            if (LiveCombatReplay.Enabled)
            {
                return (int)(apparel.GetStatValue(StatDefOf.EquipDelay) * GenTicks.TicksPerRealSecond);
            }

            int tick = Find.TickManager?.TicksGame ?? 0;
            int id = apparel.thingIDNumber;
            int hp = apparel.HitPoints;
            if (EquipDelayCache.TryGetValue(id, out CachedEquipDelay cached)
                && cached.HitPoints == hp
                && tick >= cached.Tick && tick - cached.Tick < EquipDelayCacheTtlTicks)
            {
                return cached.Ticks;
            }

            if (EquipDelayCache.Count > EquipDelayCacheMaxEntries)
            {
                EquipDelayCache.Clear();
            }

            int ticks = (int)(apparel.GetStatValue(StatDefOf.EquipDelay) * GenTicks.TicksPerRealSecond);
            EquipDelayCache[id] = new CachedEquipDelay { Tick = tick, HitPoints = hp, Ticks = ticks };
            return ticks;
        }

        private static ApparelDefInfo GetApparelDefInfo(ThingDef def)
        {
            if (ApparelDefCache.TryGetValue(def, out ApparelDefInfo cached))
            {
                return cached;
            }

            bool isShield = def.GetCompProperties<CompProperties_Shield>() != null;
            bool isPack = false;
            List<VerbProperties> verbs = def.Verbs;
            for (int v = 0; v < verbs.Count; v++)
            {
                if (Usables.IsPackVerb(verbs[v]))
                {
                    isPack = true;
                    break;
                }
            }

            float vacOffset = 0f;
            List<StatModifier> offsets = def.equippedStatOffsets;
            if (offsets != null)
            {
                for (int s = 0; s < offsets.Count; s++)
                {
                    if (offsets[s].stat == StatDefOf.VacuumResistance)
                    {
                        vacOffset += offsets[s].value;
                    }
                }
            }

            var info = new ApparelDefInfo { IsShield = isShield, IsPack = isPack, VacuumOffset = vacOffset };
            ApparelDefCache[def] = info;
            return info;
        }

        private static bool GivesShield(List<Apparel> worn)
        {
            for (int i = 0; i < worn.Count; i++)
            {
                if (GetApparelDefInfo(worn[i].def).IsShield)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool GivesPack(List<Apparel> worn)
        {
            for (int i = 0; i < worn.Count; i++)
            {
                if (GetApparelDefInfo(worn[i].def).IsPack)
                {
                    return true;
                }
            }

            return false;
        }

        private static float VacuumOffset(List<Apparel> worn)
        {
            float total = 0f;
            for (int i = 0; i < worn.Count; i++)
            {
                total += GetApparelDefInfo(worn[i].def).VacuumOffset;
            }

            return total;
        }

        // The damage def of the weapon's primary verb's projectile (rwsim weapon_damage_def); null for a melee weapon.
        private static DamageDef WeaponDamage(Thing weapon)
        {
            List<VerbProperties> verbs = weapon.def.Verbs;
            return verbs.Count > 0 ? verbs[0].defaultProjectile?.projectile?.damageDef : null;
        }
    }
}
