using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Observation;
using SmarterCombatAI.Demos;
using Verse;

namespace SmarterCombatAI.Settings
{
    /// <summary>
    /// The combat brain's settings (Verse ModSettings, saved in the profile's Config folder as
    /// Mod_SmarterCombatAI_SmarterCombatAIMod.xml).
    /// </summary>
    public sealed class BrainSettings : ModSettings
    {
        /// <summary>The brain on or off. Off hands every pawn back to the vanilla AI at once.</summary>
        public bool Enabled = true;

        public bool SeatRaiders = true;
        public bool SeatAllies = true;
        public bool SeatMechanoids = true;
        public bool ScaleHumanSkillWithStats = true;

        /// <summary>Player colonists: off by default, and each colonist also needs its own opt-in toggle.</summary>
        public bool SeatColonists;

        /// <summary>Whether brain-controlled player colonists may swap weapons, apparel, or outfit stands.</summary>
        public bool ColonistsAutoEquip;

        /// <summary>The tier of hostile pawns: the game's difficulty, or a named preset.</summary>
        public TierChoice EnemyTier = TierChoice.FollowDifficulty;

        /// <summary>The tier of colonists and allies (DESIGN.md "The player's side"): high by default.</summary>
        public TierChoice PlayerSideTier = TierChoice.High;

        /// <summary>The in-combat rule's engagement memory: ticks since the pawn was harmed or attacked.</summary>
        public int EngagementMemoryTicks = InCombatRule.DefaultEngagementMemoryTicks;

        /// <summary>Cap post-combat engagement memory to 2 seconds once zero active threats remain on the map.</summary>
        public bool FastReleaseWhenNoThreats = true;

        /// <summary>Keep sheltered colonists working behind intact closed doors during raids.</summary>
        public bool AllowShelteredWork = true;

        /// <summary>Regular interval in ticks before event, skill and scheduling adjustments.</summary>
        public int DecisionFloorTicks = DecisionClock.DefaultFloorTicks;

        /// <summary>Draw each driven pawn's last action and target on the map.</summary>
        public bool DebugOverlay;

        /// <summary>Show the per-tick budget on screen.</summary>
        public bool BudgetReadout;

        public bool RecordCombatReplays;
        public bool ReplayObservationChecksums;

        internal DemoPreferences Demo = new DemoPreferences();

        /// <summary>
        /// Let the brain fight beside uncovered allies (untested): an uncovered pawn fighting on a
        /// side's own team (such as an unsupported race or a mutant)
        /// no longer sends the side to the vanilla AI, and acts only through its effects. Training
        /// never had such allies, so it is off by default. Uncovered enemies always count.
        /// </summary>
        public bool AllowUncoveredAllies;

        /// <summary>
        /// Keep the combat brain active against unsupported/modded enemies (such as modded animals
        /// or races) using their live stats instead of falling back to vanilla AI for the whole fight.
        /// </summary>
        public bool AllowUncoveredEnemies;

        /// <summary>
        /// A test tool, never saved and honoured only in dev mode: a simple rule (attack the
        /// nearest enemy, else move toward it) decides instead of the model. It is no fallback.
        /// </summary>
        public bool DebugDecisionSource;

        /// <summary>
        /// The reward dials the observation's context row shows a pawn of each role: the value of a
        /// life, the weight of protecting the base, the weight of spite. The defaults are the trainer's
        /// (<see cref="RewardDials.TrainerDefault"/>, the trainer's library defaults).
        /// </summary>
        public float AttackerValueOfLives = RewardDials.TrainerDefault(TeamRole.Attacker).ValueOfLives;
        public float AttackerBaseProtectionWeight = RewardDials.TrainerDefault(TeamRole.Attacker).BaseProtectionWeight;
        public float AttackerSpiteWeight = RewardDials.TrainerDefault(TeamRole.Attacker).SpiteWeight;
        public float DefenderValueOfLives = RewardDials.TrainerDefault(TeamRole.Defender).ValueOfLives;
        public float DefenderBaseProtectionWeight = RewardDials.TrainerDefault(TeamRole.Defender).BaseProtectionWeight;
        public float DefenderSpiteWeight = RewardDials.TrainerDefault(TeamRole.Defender).SpiteWeight;
        public float SkirmisherValueOfLives = RewardDials.TrainerDefault(TeamRole.Skirmisher).ValueOfLives;
        public float SkirmisherBaseProtectionWeight = RewardDials.TrainerDefault(TeamRole.Skirmisher).BaseProtectionWeight;
        public float SkirmisherSpiteWeight = RewardDials.TrainerDefault(TeamRole.Skirmisher).SpiteWeight;

        /// <summary>
        /// The fight clock the context row shows (elapsed_ticks, has_timeout, ticks_left). The game
        /// has no episode timeout, so the mod gives each fight a horizon from its start, as the
        /// library's scenario timeouts did: a raid's (attackers and defenders) and a skirmish's. The
        /// clock shown stops at the cap (and a tick before the horizon), the longest elapsed time the
        /// trainer's episodes reached (rw_train cuts them at 12000 ticks), so ticks_left never
        /// falls below what training saw. A fight ends after the quiet spell without a hostile active
        /// threat on its map.
        /// </summary>
        public int RaidHorizonTicks = DefaultRaidHorizonTicks;
        public int SkirmishHorizonTicks = DefaultSkirmishHorizonTicks;
        public int FightClockCapTicks = DefaultFightClockCapTicks;
        public int FightQuietTicks = DefaultFightQuietTicks;

        public const int DefaultRaidHorizonTicks = 40000;
        public const int DefaultSkirmishHorizonTicks = 10800;
        public const int DefaultFightClockCapTicks = 12000;
        public const int DefaultFightQuietTicks = 2500;

        /// <summary>The reward dials of a role.</summary>
        public RewardDials DialsFor(TeamRole role)
        {
            switch (role)
            {
                case TeamRole.Attacker: return new RewardDials(AttackerValueOfLives, AttackerBaseProtectionWeight, AttackerSpiteWeight);
                case TeamRole.Defender: return new RewardDials(DefenderValueOfLives, DefenderBaseProtectionWeight, DefenderSpiteWeight);
                default: return new RewardDials(SkirmisherValueOfLives, SkirmisherBaseProtectionWeight, SkirmisherSpiteWeight);
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref Enabled, "enabled", true);
            Scribe_Values.Look(ref SeatRaiders, "seatRaiders", true);
            Scribe_Values.Look(ref SeatAllies, "seatAllies", true);
            Scribe_Values.Look(ref SeatMechanoids, "seatMechanoids", true);
            Scribe_Values.Look(ref ScaleHumanSkillWithStats, "scaleHumanSkillWithStats", true);
            Scribe_Values.Look(ref SeatColonists, "seatColonists", false);
            Scribe_Values.Look(ref ColonistsAutoEquip, "colonistsAutoEquip", false);
            Scribe_Values.Look(ref EnemyTier, "enemyTier", TierChoice.FollowDifficulty);
            Scribe_Values.Look(ref PlayerSideTier, "playerSideTier", TierChoice.High);
            Scribe_Values.Look(ref EngagementMemoryTicks, "engagementMemoryTicks", InCombatRule.DefaultEngagementMemoryTicks);
            Scribe_Values.Look(ref FastReleaseWhenNoThreats, "fastReleaseWhenNoThreats", true);
            Scribe_Values.Look(ref AllowShelteredWork, "allowShelteredWork", true);
            Scribe_Values.Look(ref DecisionFloorTicks, "decisionFloorTicks", DecisionClock.DefaultFloorTicks);
            Scribe_Values.Look(ref DebugOverlay, "debugOverlay", false);
            Scribe_Values.Look(ref BudgetReadout, "budgetReadout", false);
            Scribe_Values.Look(ref RecordCombatReplays, "recordCombatReplays", false);
            Scribe_Values.Look(ref ReplayObservationChecksums, "replayObservationChecksums", false);
            Scribe_Deep.Look(ref Demo, "demo");
            Demo ??= new DemoPreferences();
            Scribe_Values.Look(ref AllowUncoveredAllies, "allowUncoveredAllies", false);
            Scribe_Values.Look(ref AllowUncoveredEnemies, "allowUncoveredEnemies", false);
            LookDials(TeamRole.Attacker, "attacker", ref AttackerValueOfLives, ref AttackerBaseProtectionWeight, ref AttackerSpiteWeight);
            LookDials(TeamRole.Defender, "defender", ref DefenderValueOfLives, ref DefenderBaseProtectionWeight, ref DefenderSpiteWeight);
            LookDials(TeamRole.Skirmisher, "skirmisher", ref SkirmisherValueOfLives, ref SkirmisherBaseProtectionWeight, ref SkirmisherSpiteWeight);
            Scribe_Values.Look(ref RaidHorizonTicks, "raidHorizonTicks", DefaultRaidHorizonTicks);
            Scribe_Values.Look(ref SkirmishHorizonTicks, "skirmishHorizonTicks", DefaultSkirmishHorizonTicks);
            Scribe_Values.Look(ref FightClockCapTicks, "fightClockCapTicks", DefaultFightClockCapTicks);
            Scribe_Values.Look(ref FightQuietTicks, "fightQuietTicks", DefaultFightQuietTicks);
        }

        private static void LookDials(TeamRole role, string prefix, ref float valueOfLives, ref float baseProtectionWeight, ref float spiteWeight)
        {
            RewardDials defaults = RewardDials.TrainerDefault(role);
            Scribe_Values.Look(ref valueOfLives, prefix + "ValueOfLives", defaults.ValueOfLives);
            Scribe_Values.Look(ref baseProtectionWeight, prefix + "BaseProtectionWeight", defaults.BaseProtectionWeight);
            Scribe_Values.Look(ref spiteWeight, prefix + "SpiteWeight", defaults.SpiteWeight);
        }
    }
}
