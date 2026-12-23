using System.Collections.Generic;
using RimWorld;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Control;
using SmarterCombatAI.Observation;
using Verse;

namespace SmarterCombatAI.CombatExtended
{
    // The optional assembly implements these operations. No CE types cross into the vanilla assembly.
    internal interface ICombatExtended
    {
        CePawnValues PawnState(Pawn pawn, Verb primary, bool self, in ArmorRatings armor);
        ArmorRatings ReadArmor(Pawn pawn, IReadOnlyList<Apparel> worn, CeArmorProfile profile);
        int WeaponCacheKey(Pawn pawn, Verb primary);
        CePenetration Penetration(Verb verb);
        CeVerbValues VerbState(Pawn pawn, Verb verb);
        WeaponSummary Weapon(Verb verb, WeaponSummary values);
        WeaponSummary ForMode(Pawn pawn, Verb verb, CeAimMode mode, WeaponSummary values, float recoil);
        float StandingShotHeight(Pawn pawn);
        void Candidate(Map map, IntVec3 cell, ref CandidateValues values);

        bool SupportsMode(Verb verb, CeAimMode mode);
        CeAimMask AvailableModes(Verb verb);
        bool CanDamageZeroFill(Verb verb);
        bool CanHit(Verb verb, CeAimMode mode, IntVec3 origin, LocalTargetInfo target);
        // Reuse AvailableModes for all targets in a decision.
        CeAimMask CanHitModes(Verb verb, IntVec3 origin, LocalTargetInfo target, CeAimMask supported);
        void ClearVerbCache();
        bool CanHitTargetFrom(Verb verb, IntVec3 origin, LocalTargetInfo target);
        bool TryFindShootLine(Verb verb, IntVec3 root, LocalTargetInfo target, bool ignoreRange, out ShootLine line);
        float EffectiveRange(Verb verb);
        int CountReadyAmmo(Pawn pawn);
        bool ApplyMode(Verb verb, CeAimMode mode);

        void PrepareDemoLoadout(Pawn pawn);
        void AppendAmmoOrders(Pawn pawn, List<BrainUsable> output);
        bool TryDescribeCePack(VerbProperties props, out ushort effects, out float effectRadius);
        bool AmmoReady(Pawn pawn, BrainUsable usable);
        AbilityRowValues AmmoRow(Pawn pawn, BrainUsable usable);
        string OrderAmmo(Pawn pawn, BrainUsable usable);
        bool Reloading(Pawn pawn);
        ThingDef SelectedAmmo(Pawn pawn);
        bool PickupReady(Pawn pawn);
        bool CanPickup(Pawn pawn, Thing weapon);
        bool CanSwitch(Pawn pawn, Thing weapon);
        string OrderPickup(Pawn pawn, Thing weapon);
        string OrderSwitch(Pawn pawn, Thing weapon);
        bool CanStabilize(Pawn doctor, Pawn patient);
        bool TryOrderStabilize(Pawn doctor, Pawn patient, out string refusal);

        Thing TurretGun(Building_Turret turret);
        bool? ProjectileOverhead(Building_Turret turret);
        bool TurretActive(Building_Turret turret);
        bool TurretLoaded(Building_Turret turret);
        int WarmupLeft(Building_Turret turret);
        int CooldownLeft(Building_Turret turret);
        float? AmmoFraction(Building_Turret turret);
        bool? HasSupply(Pawn pawn, Building_Turret turret);
        bool WithinArc(Building_Turret turret, LocalTargetInfo target);

        object PawnReplay(Pawn pawn, Verb primary);
        object ProjectileReplay(Thing thing);
    }
}
