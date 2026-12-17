using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using SmarterCombatAI.Brain;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Control;
using SmarterCombatAI.Settings;
using Verse;
using Verse.AI.Group;

namespace SmarterCombatAI.Demos
{
    /// <summary>Runs a demo match with player, SCA, and vanilla control.</summary>
    internal sealed class DemoMatch : GameComponent
    {
        // The furthest the game's camera pulls back (CameraMapConfig.sizeRange).
        private const float MaxCameraSize = 60f;
        private const int SkirmishMatchTicks = 180 * GenTicks.TicksPerRealSecond;
        private const int RaidMatchTicks = 300 * GenTicks.TicksPerRealSecond;
        private const int LargeRaidMatchTicks = 400 * GenTicks.TicksPerRealSecond;
        private readonly List<Pawn> attackers = new List<Pawn>();
        private readonly List<Pawn> defenders = new List<Pawn>();
        private readonly DemoHud hud = new DemoHud();
        private DemoScene scene;
        private DemoOptions options;
        private Map arenaMap;
        private IntVec3 arenaFocus;
        private float defendRadius = 24f;
        private bool largeMap;
        private Faction attackerFaction;
        private Faction defenderFaction;
        private int startTick;
        private int endTick;
        private string manhunterLabel;
        private bool landing;

        public DemoMatch(Game game)
        {
        }

        internal static DemoMatch Active
        {
            get
            {
                DemoMatch match = Current.Game?.GetComponent<DemoMatch>();
                return match?.scene != null ? match : null;
            }
        }

        internal bool Finished => Report != null;
        internal DemoReport Report { get; private set; }
        internal DemoSide? SideOf(Pawn pawn) => attackers.Contains(pawn) ? DemoSide.Attackers
            : defenders.Contains(pawn) ? DemoSide.Defenders : null;

        internal string AttackerLabel => manhunterLabel ?? "SCAAttackers".Translate().ToString();
        internal int TimeLimitTicks => scene.IsRaid ? (largeMap ? LargeRaidMatchTicks : RaidMatchTicks) : SkirmishMatchTicks;
        internal int ElapsedTicks => (Finished ? endTick : Find.TickManager.TicksGame) - startTick;
        internal IReadOnlyList<Pawn> Attackers => attackers;
        internal IReadOnlyList<Pawn> Defenders => defenders;
        internal DemoScene Scene => scene;
        internal DemoOptions Options => options;

        internal Faction OwnerOf(Map map) => scene.IsRaid && map == arenaMap ? defenderFaction : null;

        internal BrainSettings CombatSettings { get; } = new BrainSettings();

        internal bool Controls(Pawn pawn) =>
            (pawn.Faction == attackerFaction && options.Attackers == DemoController.Sca)
            || (pawn.Faction == defenderFaction && options.Defenders == DemoController.Sca);

        internal static bool TryLaunch(DemoScene scene, DemoOptions options, out string error)
        {
            if (LongEventHandler.AnyEventNowOrWaiting)
            {
                error = "SCADemoLoading".Translate();
                return false;
            }
            if (scene.MissingRequirement is string missing)
            {
                error = "SCADemoRequires".Translate(missing);
                return false;
            }
            if (!DemoTeams.CanFieldTeams(scene))
            {
                error = "SCADemoNoRoom".Translate();
                return false;
            }

            if (scene.IsManhunter)
                options = options.ForManhunters();

            if (options.UsesSca && (ModelHost.Source == null || ModelHost.Source.Failure != null))
            {
                ModelHost.Reload();
                BrainDirector.ApplySettingsNow();
                if (ModelHost.Source == null)
                {
                    error = ModelHost.Status;
                    return false;
                }
                if (ModelHost.Source.Failure is string failure)
                {
                    error = failure;
                    return false;
                }
            }

            error = null;
            if (GenScene.InPlayScene)
                GenScene.GoToMainMenu();
            LongEventHandler.QueueLongEvent(() => PrepareGame(scene, options), "GeneratingMap", doAsynchronously: true,
                GameAndMapInitExceptionHandlers.ErrorWhileGeneratingMap);
            return true;
        }

        internal static void ExitToBrowser()
        {
            GenScene.GoToMainMenu();
            LongEventHandler.QueueLongEvent(DemoMenu.Open, null, doAsynchronously: false, null);
        }

        private static void PrepareGame(DemoScene scene, DemoOptions options)
        {
            DemoMapBlueprint blueprint = scene.Layout;
            bool orbital = blueprint?.InVacuum == true;
            Game.ClearCaches();
            Current.Game = new Game
            {
                Scenario = DefDatabase<ScenarioDef>.GetNamed("SCA_DemoScenario").scenario,
                InitData = new GameInitData
                {
                    mapGeneratorDef = DefDatabase<MapGeneratorDef>.GetNamed(orbital ? "SCA_DemoOrbit" : "SCA_DemoArena"),
                    mapSize = blueprint?.ArenaSize ?? DemoMapBlueprint.MinArenaSize,
                    startingSeason = Season.Summer,
                    startingPawnCount = 0,
                },
                storyteller = new Storyteller(DefDatabase<StorytellerDef>.GetNamed("SCA_DemoStoryteller"), DifficultyDefOf.Rough),
            };
            DemoMatch match = Current.Game.GetComponent<DemoMatch>();
            match.scene = scene;
            match.options = options;
            match.largeMap = blueprint != null && Math.Max(blueprint.Width, blueprint.Height) >= 90;
            match.defendRadius = blueprint != null ? Math.Max(24f, Math.Max(blueprint.Width, blueprint.Height) * 0.45f) : 24f;
            match.CombatSettings.Enabled = options.UsesSca;
            match.CombatSettings.EnemyTier = options.Tier;
            match.CombatSettings.PlayerSideTier = options.Tier;
            Find.Scenario.PreConfigure();
            string seed = scene.defName + ":" + options.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var factions = new List<FactionDef> { FactionDefOf.Pirate, FactionDefOf.OutlanderCivil };
            if (scene.arena == DemoArena.MechAssault)
                factions.Add(FactionDefOf.Mechanoid);
            Current.Game.World = WorldGenerator.GenerateWorld(0.05f, seed, OverallRainfall.Normal, OverallTemperature.Normal,
                OverallPopulation.Normal, LandmarkDensity.Normal, factions);
            // Landmarks and biome generation can lay ruins or floors over the empty demo arena.
            Find.GameInitData.startingTile = TileFinder.RandomSettlementTileFor(
                orbital ? Find.WorldGrid.Orbit : Find.WorldGrid.Surface, Faction.OfPlayer,
                mustBeAutoChoosable: !orbital,
                extraValidator: tile => tile.Tile.Mutators.Count == 0 && tile.Tile.PrimaryBiome.extraGenSteps.Count == 0);
            Find.Scenario.PostIdeoChosen();
            PageUtility.InitGameStart();
        }

        public override void StartedNewGame()
        {
            if (scene == null)
                return;

            Map map = arenaMap = Find.CurrentMap;
            attackerFaction = scene.IsManhunter ? null
                : options.Attackers == DemoController.Player ? Faction.OfPlayer
                : scene.arena == DemoArena.MechAssault ? Faction.OfMechanoids
                : Faction.OfPirates;
            defenderFaction = options.Defenders == DemoController.Player
                ? Faction.OfPlayer
                : Find.FactionManager.FirstFactionOfDef(FactionDefOf.OutlanderCivil);
            if (attackerFaction == Faction.OfPlayer && !attackerFaction.HostileTo(defenderFaction))
            {
                int change = attackerFaction.GoodwillToMakeHostile(defenderFaction);
                attackerFaction.TryAffectGoodwillWith(defenderFaction, change, canSendMessage: false, canSendHostilityLetter: false);
            }

            DemoMapBlueprint blueprint = null;
            IntVec3 bpOrigin = IntVec3.Zero;
            CellRect? prefabRect = null;
            manhunterLabel = null;
            Rand.PushState(options.Seed);
            try
            {
                if (scene.UsesPrefab)
                {
                    prefabRect = DemoTerrain.BuildPrefab(map, scene, defenderFaction);
                    arenaFocus = prefabRect.Value.CenterCell;
                }
                else
                {
                    blueprint = DemoTerrain.Build(map, scene, attackerFaction, defenderFaction, out bpOrigin);
                    arenaFocus = blueprint != null
                        ? bpOrigin + new IntVec3(blueprint.EffectiveCenter.X, 0, blueprint.EffectiveCenter.Z)
                        : map.Center;
                }

                if (scene.IsManhunter)
                {
                    PawnKindDef kind = DemoTeams.SpawnManhunters(map, scene, attackers, blueprint, bpOrigin);
                    manhunterLabel = kind != null ? kind.GetLabelPlural().CapitalizeFirst() : "SCADemoManhunters".Translate();
                }
                else
                {
                    DemoTeams.Spawn(map, scene.arena, options.SquadSize, attackerFaction, attackers, true, blueprint, bpOrigin, prefabRect);
                }
                DemoTeams.Spawn(map, scene.arena, options.SquadSize, defenderFaction, defenders, false, blueprint, bpOrigin, prefabRect);
            }
            finally
            {
                Rand.PopState();
            }

            landing = scene.arena == DemoArena.Interior;
            if (!landing && !scene.IsManhunter)
                ActivateTeam(map, attackerFaction, attackers, options.Attackers, defends: false);
            ActivateTeam(map, defenderFaction, defenders, options.Defenders, defends: scene.IsRaid);
            map.fogGrid.ClearAllFog();
            startTick = Find.TickManager.TicksGame;
            float cameraSize = scene.UsesPrefab
                ? (prefabRect.HasValue && Math.Max(prefabRect.Value.Width, prefabRect.Value.Height) >= 40 ? 44f : 36f)
                : scene.UsesBlueprint ? Math.Max(38f, Math.Min(MaxCameraSize, map.Size.z * 0.5f))
                : scene.arena == DemoArena.Compound || scene.arena == DemoArena.MechAssault || scene.arena == DemoArena.Manhunter ? 36f
                : 25f;
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                Find.CameraDriver.SetRootPosAndSize(arenaFocus.ToVector3Shifted(), cameraSize);
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            });
        }

        private void ActivateTeam(Map map, Faction faction, List<Pawn> team, DemoController controller, bool defends)
        {
            if (controller != DemoController.Player)
            {
                if (defends)
                {
                    int mannableCount = CountFriendlyMannables(map, faction);
                    if (mannableCount > 0 && team.Count > 0)
                    {
                        var crew = new List<Pawn>();
                        var guards = new List<Pawn>(team);
                        PickTurretCrew(map, faction, guards, crew, Math.Min(mannableCount, guards.Count));
                        if (crew.Count > 0)
                            LordMaker.MakeNewLord(faction, new DemoCrewLordJob(arenaFocus, defendRadius), map, crew);
                        if (guards.Count > 0)
                            LordMaker.MakeNewLord(faction, new DemoLordJob(true, arenaFocus, defendRadius), map, guards);
                        return;
                    }
                }

                LordMaker.MakeNewLord(faction, new DemoLordJob(defends, arenaFocus, defendRadius), map, team);
                return;
            }

            foreach (Pawn pawn in team)
            {
                if (pawn.Spawned && pawn.drafter != null)
                    pawn.drafter.Drafted = true;
            }
        }

        private static int CountFriendlyMannables(Map map, Faction faction)
        {
            int count = 0;
            List<Thing> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial);
            for (int i = 0; i < buildings.Count; i++)
            {
                if (buildings[i] is Building_Turret turret && turret.Spawned && turret.Faction == faction
                    && turret.GetComp<CompMannable>() != null)
                {
                    count++;
                }
            }

            return count;
        }

        private static void PickTurretCrew(Map map, Faction faction, List<Pawn> guards, List<Pawn> crew, int needed)
        {
            List<Thing> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial);
            for (int i = 0; i < buildings.Count && crew.Count < needed; i++)
            {
                if (!(buildings[i] is Building_Turret turret) || !turret.Spawned || turret.Faction != faction
                    || turret.GetComp<CompMannable>() == null)
                {
                    continue;
                }

                int bestIdx = -1;
                int bestDist = int.MaxValue;
                IntVec3 seat = turret.InteractionCell;
                for (int g = 0; g < guards.Count; g++)
                {
                    if (!guards[g].RaceProps.ToolUser)
                        continue;
                    int d = guards[g].Position.DistanceToSquared(seat);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestIdx = g;
                    }
                }

                if (bestIdx >= 0)
                {
                    crew.Add(guards[bestIdx]);
                    guards.RemoveAt(bestIdx);
                }
            }
        }

        public override void GameComponentTick()
        {
            if (scene == null || Finished)
                return;

            int elapsed = Find.TickManager.TicksGame - startTick;
            if (landing)
            {
                foreach (Pawn pawn in attackers)
                {
                    if (!pawn.Spawned && !pawn.Dead && elapsed < 600)
                        return;
                }

                landing = false;
                ActivateTeam(arenaMap, attackerFaction, attackers, options.Attackers, defends: false);
            }

            string failure = options.UsesSca ? ModelHost.Source?.Failure : null;
            var attack = Combatants(attackers);
            var defense = Combatants(defenders);
            DemoOutcome? outcome = failure != null ? DemoOutcome.Stopped
                : DemoVerdict.Outcome(attack.Standing, defense.Standing, elapsed >= TimeLimitTicks,
                    attack.Retreating, defense.Retreating);
            if (outcome == null)
                return;

            endTick = Find.TickManager.TicksGame;
            Report = new DemoReport(this, outcome.Value, failure);
            CombatSettings.Enabled = false;
            BrainDirector.ApplySettingsNow();
            Find.TickManager.Pause();
            DemoResultWindow.Open(Report);
        }

        public override void GameComponentOnGUI()
        {
            if (scene == null || Current.ProgramState != ProgramState.Playing)
                return;

            hud.Draw(this, landing ? attackers.Count : Standing(attackers), Standing(defenders));
        }

        internal static bool IsStanding(Pawn pawn) => pawn.SpawnedOrAnyParentSpawned && !pawn.Downed && !pawn.Dead;

        private static (int Standing, int Retreating) Combatants(List<Pawn> pawns)
        {
            int standing = 0;
            int retreating = 0;
            foreach (Pawn pawn in pawns)
            {
                if (!IsStanding(pawn))
                    continue;
                standing++;
                if (pawn.MentalStateDef == MentalStateDefOf.PanicFlee || pawn.CurJob?.exitMapOnArrival == true
                    || pawn.GetLord()?.CurLordToil is LordToil_PanicFlee or LordToil_ExitMap or LordToil_ExitMapAndDefendSelf
                        or LordToil_ExitMapAndEscortCarriers or LordToil_ExitMapNear or LordToil_ExitMapRandom or LordToil_ExitMapTraderFighting)
                {
                    retreating++;
                }
            }
            return (standing, retreating);
        }

        private static int Standing(List<Pawn> pawns)
        {
            int count = 0;
            foreach (Pawn pawn in pawns)
            {
                if (IsStanding(pawn))
                    count++;
            }
            return count;
        }
    }

    public sealed class GenStep_DemoGround : GenStep
    {
        public override int SeedPart => 64107217;

        public override void Generate(Map map, GenStepParams parms)
        {
            Find.TickManager.gameStartAbsTick += (12 - GenLocalDate.HourOfDay(map)) * GenDate.TicksPerHour;
            TerrainDef ground = map.Biome.inVacuum ? TerrainDefOf.Space : TerrainDefOf.Soil;
            foreach (IntVec3 cell in map.AllCells)
                map.terrainGrid.SetTerrain(cell, ground);

            MapGenerator.PlayerStartSpot = map.Center;
        }
    }

    internal sealed class DemoLordJob : LordJob
    {
        private readonly bool defends;
        private readonly IntVec3 center;
        private readonly float defendRadius;

        internal DemoLordJob(bool defends, IntVec3 center, float defendRadius)
        {
            this.defends = defends;
            this.center = center;
            this.defendRadius = defendRadius;
        }

        public override StateGraph CreateGraph()
        {
            var graph = new StateGraph();
            graph.AddToil(defends ? new LordToil_DefendPoint(center, defendRadius, 7f) : new LordToil_HuntEnemies(center));
            return graph;
        }
    }

    internal sealed class DemoCrewLordJob : LordJob
    {
        private readonly IntVec3 center;
        private readonly float radius;

        internal DemoCrewLordJob(IntVec3 center, float radius)
        {
            this.center = center;
            this.radius = radius;
        }

        public override StateGraph CreateGraph()
        {
            var graph = new StateGraph();
            graph.AddToil(new LordToil_ManDemoTurrets(center, radius));
            return graph;
        }
    }

    internal sealed class LordToil_ManDemoTurrets : LordToil
    {
        private readonly IntVec3 center;
        private readonly float radius;

        internal LordToil_ManDemoTurrets(IntVec3 center, float radius)
        {
            this.center = center;
            this.radius = radius;
        }

        public override void UpdateAllDuties()
        {
            for (int i = 0; i < lord.ownedPawns.Count; i++)
            {
                lord.ownedPawns[i].mindState.duty = new Verse.AI.PawnDuty(DutyDefOf.ManClosestTurret, center, radius);
            }
        }
    }

    [HarmonyPatch(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SavingIsTemporarilyDisabled), MethodType.Getter)]
    internal static class DemoSavePatch
    {
        private static void Postfix(ref bool __result) => __result |= DemoMatch.Active != null;
    }

    [HarmonyPatch(typeof(GameEnder), nameof(GameEnder.GameEndTick))]
    internal static class DemoGameEndPatch
    {
        private static bool Prefix() => DemoMatch.Active == null;
    }

    // Cerebrex layouts keep their assemblers as cover. Demo arenas have no campaign site
    // to supply threat points or reinforcements.
    [HarmonyPatch(typeof(CompMechhiveAssembler), nameof(CompMechhiveAssembler.PostSpawnSetup))]
    internal static class DemoAssemblerPatch
    {
        private static bool Prefix() => DemoMatch.Active == null;
    }
}
