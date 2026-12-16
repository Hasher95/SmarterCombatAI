using System;
using RimWorld;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Demos;
using SmarterCombatAI.Settings;
using Verse;

namespace SmarterCombatAI.Control
{
    /// <summary>
    /// What the control layer tells the rest of the mod about a pawn: whether the brain drives it,
    /// its intent, its tier and its allowed area. The observation builders read these for the
    /// self, teammate and context rows and the Move mask.
    /// </summary>
    public static class BrainControl
    {
        /// <summary>The pawn's control state, or null when the brain never looked at it.</summary>
        public static BrainPawnState StateOf(Pawn pawn) => pawn?.GetComp<CompBrainPawn>()?.StateIfAny;

        /// <summary>Whether the brain drives the pawn now (the simulator's controller of a participant).</summary>
        public static bool IsControlled(Pawn pawn)
        {
            BrainPawnState state = StateOf(pawn);
            return state != null && state.Controlled;
        }

        /// <summary>The pawn's intent under the brain; Native for a pawn the brain does not drive.</summary>
        public static BrainIntent Intent(Pawn pawn)
        {
            BrainPawnState state = StateOf(pawn);
            return state != null && state.Controlled ? state.Intent : BrainIntent.None;
        }

        internal static BrainSettings Settings => DemoMatch.Active?.CombatSettings ?? SmarterCombatAIMod.Settings;

        /// <summary>
        /// Whether the brain may issue gear or weapon swap orders (Wear, outfit-stand swap, weapon
        /// pickup/switch) for this pawn. Controlled by <see cref="BrainSettings.ColonistsAutoEquip"/>
        /// for player colonists; raiders and allies always keep normal order legality.
        /// </summary>
        public static bool AutoEquipAllowed(Pawn pawn)
        {
            if (pawn == null || ControlTable.SeatOf(pawn) != Seat.Colonist)
            {
                return true;
            }

            return Settings?.ColonistsAutoEquip == true;
        }

        /// <summary>
        /// The pawn's tier: a hostile pawn's follows the enemy tier setting (the game's difficulty
        /// by default), a colonist's or an ally's the player-side setting (high by default).
        /// </summary>
        public static TierSettings Tier(Pawn pawn, TierSettings previous = null)
        {
            BrainSettings settings = Settings;
            TierChoice choice = ControlTable.SeatOf(pawn) == Seat.Raider ? settings.EnemyTier : settings.PlayerSideTier;
            float threatScale = Find.Storyteller?.difficulty?.threatScale ?? 1f;
            bool machine = pawn.RaceProps.IsMechanoid;
            bool scale = pawn.RaceProps.Humanlike && settings.ScaleHumanSkillWithStats;
            return TierSettings.ForPawn(choice, threatScale, settings.DecisionFloorTicks, machine, scale,
                scale && choice != TierChoice.Unshackled ? CombatProficiency(pawn) : 0f, previous);
        }

        internal static float CombatProficiency(Pawn pawn)
        {
            int shooting = pawn.skills?.GetSkill(SkillDefOf.Shooting)?.Level ?? 0;
            int melee = pawn.skills?.GetSkill(SkillDefOf.Melee)?.Level ?? 0;
            float proficiency = Math.Max(shooting, melee) / 20f;
            if (pawn.story?.traits == null)
            {
                return proficiency;
            }

            foreach (Trait trait in pawn.story.traits.allTraits)
            {
                if (trait.Suppressed)
                {
                    continue;
                }

                switch (trait.def.defName)
                {
                    case "ShootingAccuracy":
                        if (shooting >= melee)
                        {
                            proficiency += 0.02f * trait.Degree; // Careful shooter +1, trigger-happy -1.
                        }
                        break;
                    case "Brawler":
                        proficiency += melee >= shooting ? 0.03f : -0.03f;
                        break;
                    case "Nimble":
                    case "Tough":
                        proficiency += 0.03f;
                        break;
                    case "Wimp":
                        proficiency -= 0.06f;
                        break;
                }
            }

            return proficiency;
        }

        /// <summary>The cells the pawn may move to under its duty (the control table's allowed area); false when unbounded.</summary>
        public static bool TryGetAllowedArea(Pawn pawn, out IntVec3 center, out float radius)
        {
            DutyControl control = ControlTable.ForPawn(pawn);
            center = control.AreaCenter;
            radius = control.AreaRadius;
            return control.Controlled && control.HasArea;
        }
    }
}
