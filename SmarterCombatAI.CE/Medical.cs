using System.Collections.Generic;
using CombatExtended;
using RimWorld;
using SmarterCombatAI.Observation;
using Verse;
using Verse.AI;

namespace SmarterCombatAI.CombatExtended
{
    internal sealed partial class CombatExtendedAdapter
    {
        /// <summary>
        /// Zero-allocation exact match of CombatExtended.FloatMenuOptionProvider_Stabilize and
        /// Stabilization_Utility.Stabilize (rwsim sim/ai/src/tend.cpp stabilize_offer).
        /// </summary>
        public bool CanStabilize(Pawn doctor, Pawn patient) => TryFindStabilizeMedicine(doctor, patient) != null;

        public bool TryOrderStabilize(Pawn doctor, Pawn patient, out string refusal)
        {
            Thing medicine = TryFindStabilizeMedicine(doctor, patient);
            if (medicine == null)
            {
                refusal = null;
                return false;
            }

            Job job = JobMaker.MakeJob(CE_JobDefOf.Stabilize, patient, medicine);
            job.count = 1;
            refusal = doctor.jobs.TryTakeOrderedJob(job, JobTag.Misc)
                ? null
                : "Combat Extended refused the stabilize order";
            return true;
        }

        private static Thing TryFindStabilizeMedicine(Pawn doctor, Pawn patient)
        {
            if (doctor == null || patient == null || doctor == patient
                || doctor.RaceProps.IsMechanoid || doctor.Dead || doctor.Downed || !doctor.Spawned
                || doctor.Deathresting || doctor.InMentalState
                || !doctor.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation)
                || doctor.WorkTypeIsDisabled(WorkTypeDefOf.Doctor)
                || !patient.Spawned || !DraftedOrders.ValidTendTarget(doctor, patient))
            {
                return null;
            }

            if (!HasStabilizableWound(patient) || !doctor.CanReach(patient, PathEndMode.ClosestTouch, Danger.Deadly))
            {
                return null;
            }

            ThingOwner<Thing> doctorInv = doctor.inventory?.innerContainer;
            ThingOwner<Thing> patientInv = patient.inventory?.innerContainer;
            Thing carried = doctor.carryTracker?.CarriedThing;

            bool doctorHas = HasMedicineInContainer(doctorInv);
            bool patientHas = HasMedicineInContainer(patientInv);
            bool doctorCarrying = carried != null && carried.def.IsMedicine;

            if (!doctorHas && !doctorCarrying && !patientHas)
            {
                Map map = doctor.Map;
                if (map == null)
                {
                    return null;
                }

                Thing near = FindNearbyMedicine(map, doctor, patient.Position)
                    ?? FindNearbyMedicine(map, doctor, doctor.Position);
                return near;
            }

            // Exact Stabilization_Utility.FindBestMedicine tie-break order:
            // patient inventory -> doctor carried thing -> doctor inventory.
            Medicine best = null;
            float bestPotency = -1f;
            if (patientHas)
            {
                ConsiderBestMedicine(patientInv, ref bestPotency, ref best);
            }

            if (doctorCarrying)
            {
                ConsiderBestMedicine(carried, ref bestPotency, ref best);
            }

            if (doctorHas)
            {
                ConsiderBestMedicine(doctorInv, ref bestPotency, ref best);
            }

            return best;
        }

        private static bool HasStabilizableWound(Pawn patient)
        {
            List<Hediff> hediffs = patient.health?.hediffSet?.hediffs;
            if (hediffs == null)
            {
                return false;
            }

            for (int i = 0; i < hediffs.Count; i++)
            {
                Hediff h = hediffs[i];
                if (h.TendableNow() && h.CanBeStabilized())
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasMedicineInContainer(ThingOwner<Thing> container)
        {
            if (container == null)
            {
                return false;
            }

            for (int i = 0; i < container.Count; i++)
            {
                if (container[i].def.IsMedicine)
                {
                    return true;
                }
            }

            return false;
        }

        private static void ConsiderBestMedicine(ThingOwner<Thing> container, ref float bestPotency, ref Medicine best)
        {
            for (int i = 0; i < container.Count; i++)
            {
                ConsiderBestMedicine(container[i], ref bestPotency, ref best);
            }
        }

        private static void ConsiderBestMedicine(Thing source, ref float bestPotency, ref Medicine best)
        {
            if (source is Medicine med)
            {
                float potency = med.GetStatValue(StatDefOf.MedicalPotency);
                if (potency > bestPotency)
                {
                    bestPotency = potency;
                    best = med;
                }
            }
        }

        private static Thing FindNearbyMedicine(Map map, Pawn doctor, IntVec3 origin)
        {
            List<Thing> all = map.listerThings.ThingsInGroup(ThingRequestGroup.Medicine);
            if (all == null || all.Count == 0)
            {
                return null;
            }

            float maxDistSq = Controller.settings.MedicineSearchRadiusSquared;
            float closestSq = float.MaxValue;
            Thing closest = null;
            for (int i = 0; i < all.Count; i++)
            {
                Thing med = all[i];
                if (!med.Spawned || med.IsForbidden(doctor))
                {
                    continue;
                }

                float distSq = med.Position.DistanceToSquared(origin);
                if (distSq > maxDistSq || distSq >= closestSq)
                {
                    continue;
                }

                if (!doctor.CanReserveAndReach(med, PathEndMode.ClosestTouch, Danger.Deadly))
                {
                    continue;
                }

                closestSq = distSq;
                closest = med;
            }

            return closest;
        }
    }
}
