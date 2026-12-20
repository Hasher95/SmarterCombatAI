using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using Verse;

namespace SmarterCombatAI.Control
{
    /// <summary>
    /// What a Use ability row stands for, in the simulator's order (rwsim env/usable.hpp
    /// UsableKind): an ability (psycast, gene or equipment ability), a worn pack's verb, a carried
    /// combat drug, Combat Extended's reload and ammunition switch, and the orders a player gives a
    /// drafted pawn in schemas v4 and v4_ce (field tend, beating a teammate's fire, carrying a
    /// downed teammate, switching to a carried weapon, picking a weapon up, and Combat Extended's
    /// pick-up into the inventory).
    /// </summary>
    public enum UsableKind : byte
    {
        Ability,
        Pack,
        Drug,
        Reload,
        SwitchAmmo,
        FieldTend,
        BeatFire,
        Carry,
        SwitchWeapon,
        Pickup,
        PickupToInventory,
        ManTurret,
        TargetTurret,
        WearApparel,
        UseOutfitStand,
    }

    /// <summary>
    /// One usable thing behind an ability row (rwsim env/usable.hpp Usable): its kind and the game
    /// object its use path needs. The observation side fills one per ability row; the actuator
    /// carries out the use. The drafted orders and the pick-ups need no object here: their target
    /// (a teammate, a weapon's cell) names what they act on.
    /// </summary>
    public struct BrainUsable
    {
        public UsableKind Kind;

        /// <summary>For <see cref="UsableKind.Ability"/>: the pawn's ability, its own or its primary's CompEquippableAbility.</summary>
        public Ability Ability;

        /// <summary>For <see cref="UsableKind.Pack"/>: the worn pack's apparel verb.</summary>
        public Verb Verb;

        /// <summary>For <see cref="UsableKind.Drug"/>: the carried combat drug's def.</summary>
        public ThingDef Drug;

        /// <summary>For <see cref="UsableKind.SwitchAmmo"/>: the round's AmmoDef (Combat Extended).</summary>
        public ThingDef Ammo;

        /// <summary>For <see cref="UsableKind.SwitchWeapon"/>: the carried weapon to draw.</summary>
        public Thing Weapon;

        public static BrainUsable OfAbility(Ability ability) => new BrainUsable { Kind = UsableKind.Ability, Ability = ability };

        public static BrainUsable OfPack(Verb verb) => new BrainUsable { Kind = UsableKind.Pack, Verb = verb };

        public static BrainUsable OfDrug(ThingDef drug) => new BrainUsable { Kind = UsableKind.Drug, Drug = drug };

        public static BrainUsable OfWeaponSwitch(Thing weapon) => new BrainUsable { Kind = UsableKind.SwitchWeapon, Weapon = weapon };

        public static BrainUsable OfOrder(UsableKind kind) => new BrainUsable { Kind = kind };

        /// <summary>A short label for traces and the debug overlay.</summary>
        public string Label
        {
            get
            {
                switch (Kind)
                {
                    case UsableKind.Ability: return Ability?.def?.defName ?? "ability";
                    case UsableKind.Pack: return Verb?.EquipmentSource?.def?.defName ?? "pack";
                    case UsableKind.Drug: return Drug?.defName ?? "drug";
                    case UsableKind.SwitchAmmo: return "switch ammo " + (Ammo?.defName ?? "");
                    case UsableKind.SwitchWeapon: return "switch to " + (Weapon?.def?.defName ?? "weapon");
                    default: return Kind.ToString();
                }
            }
        }

        public override string ToString() => Label;
    }

    /// <summary>
    /// What the brain wants a pawn to keep doing between decisions: the intent's kind, its target
    /// (the Move's cell, the Attack's thing or cell), the Attack's verb, and the tick it last
    /// changed (-1 before the first), which the observation's intent_age reads.
    /// </summary>
    public struct BrainIntent
    {
        public IntentKind Kind;
        public LocalTargetInfo Target;
        public Verb Verb;
        public CeAimMode AimMode;
        public int ChangedTick;

        public static BrainIntent None => new BrainIntent { Kind = IntentKind.Native, Target = LocalTargetInfo.Invalid, ChangedTick = -1 };

        /// <summary>The same intent as the simulator compares them: kind, target and verb.</summary>
        public bool SameAs(BrainIntent other) => Kind == other.Kind && Target == other.Target && Verb == other.Verb && AimMode == other.AimMode;

        public static BrainIntent Idle() => new BrainIntent { Kind = IntentKind.Idle, Target = LocalTargetInfo.Invalid };

        public static BrainIntent Move(IntVec3 cell) => new BrainIntent { Kind = IntentKind.Move, Target = cell };

        public static BrainIntent Attack(LocalTargetInfo target, Verb verb, CeAimMode mode = CeAimMode.None) =>
            new BrainIntent { Kind = IntentKind.Attack, Target = target, Verb = verb, AimMode = mode };

        public static BrainIntent ManTurret(Building turret) =>
            new BrainIntent { Kind = IntentKind.ManTurret, Target = turret };

        public override string ToString()
        {
            switch (Kind)
            {
                case IntentKind.Move: return "move " + Target.Cell;
                case IntentKind.Attack: return "attack " + (Target.HasThing ? Target.Thing.LabelShort : Target.Cell.ToString());
                case IntentKind.ManTurret: return "man " + (Target.HasThing ? Target.Thing.LabelShort : Target.Cell.ToString());
                case IntentKind.Idle: return "idle";
                default: return "native";
            }
        }
    }

    /// <summary>
    /// One decision resolved to game targets: what the actuator carries out. Move has its cell;
    /// Attack its target and verb (the primary weapon's primary verb, or the melee slot's verb,
    /// for which the game's AttackMelee job lets Pawn_MeleeVerbs choose each blow); Use ability its
    /// usable, first target and destination. Continue and Idle have none.
    /// </summary>
    public struct BrainDecision
    {
        public ActionKind Kind;
        public IntVec3 Cell;
        public LocalTargetInfo Target;
        public Verb Verb;
        public CeAimMode AimMode;
        public BrainUsable Usable;
        public LocalTargetInfo Destination;

        /// <summary>The network's action this came from; Continue for a decision of the debug rule.</summary>
        public PolicyAction Action;

        public static BrainDecision Continue() => new BrainDecision { Kind = ActionKind.Continue, Target = LocalTargetInfo.Invalid };

        public static BrainDecision Idle() => new BrainDecision { Kind = ActionKind.Idle, Target = LocalTargetInfo.Invalid };

        public static BrainDecision Move(IntVec3 cell) =>
            new BrainDecision { Kind = ActionKind.Move, Cell = cell, Target = LocalTargetInfo.Invalid };

        public static BrainDecision Attack(LocalTargetInfo target, Verb verb, CeAimMode mode = CeAimMode.None) =>
            new BrainDecision { Kind = ActionKind.Attack, Target = target, Verb = verb, AimMode = mode };

        public static BrainDecision Use(BrainUsable usable, LocalTargetInfo target, LocalTargetInfo destination) =>
            new BrainDecision { Kind = ActionKind.UseAbility, Usable = usable, Target = target, Destination = destination };

        public override string ToString()
        {
            switch (Kind)
            {
                case ActionKind.Move: return "move " + Cell;
                case ActionKind.Attack:
                    return "attack " + DescribeTarget(Target) + (Verb != null && Verb.verbProps.IsMeleeAttack ? " (melee)" : "");
                case ActionKind.UseAbility:
                    return "use " + Usable.Label + " on " + DescribeTarget(Target) + (Destination.IsValid ? " to " + Destination.Cell : "");
                default: return ActionKinds.Name(Kind);
            }
        }

        internal static string DescribeTarget(LocalTargetInfo target)
        {
            if (target.HasThing)
            {
                return target.Thing.LabelShort;
            }

            return target.IsValid ? target.Cell.ToString() : "nothing";
        }
    }
}
