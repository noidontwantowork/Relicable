using System;
using System.Collections.Generic;
using Dalamud.Game;
using Dalamud.Game.Chat;
using Dalamud.Game.Text;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons;
using Relicable.Controllers;
using Relicable.Data;
using Relicable.External;
using Relicable.Model;
using Relicable.Steps;
using Relicable.Windows;

namespace Relicable;

// Plugin entry point. Wires up Dalamud services, builds the IPC wrappers and the
// executor set, constructs the controller, and registers commands and the tick.
public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] internal static IFateTable FateTable { get; private set; } = null!;
    [PluginService] internal static IBuddyList Buddies { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;

    // Shared Lifestream IPC wrapper. Teleporter is static and reached from both step executors and
    // the window click helpers, neither of which shares an ExecutionContext, so the world teleport
    // path is exposed here instead of only through ExecutionContext.
    public static LifestreamIpc Lifestream { get; private set; } = null!;

    // The single ExecutionContext, exposed for the debug tooling that runs outside the controller
    // (FatePadTestRunner needs the same navmesh/landing path the executors use).
    public static Relicable.Model.ExecutionContext Context { get; private set; } = null!;

    private static Plugin? _instance;

    // True while the automation owns the character. Debug tools that issue teleports/navigation
    // must refuse to start in this state; both would drive the same LandingSession.
    public static bool AutomationRunning
        => _instance is { } p
           && p._controller is { } c
           && c.Current is not (RelicController.State.Idle or RelicController.State.Stopped);

    // Debug runners own the character just like automation does; the two must not run together.
    // In particular KillTargetFormalTestRunner installs a synthetic CurrentObjective, which the
    // controller would otherwise pick up if the player pressed Start during the test.
    public static bool DebugTestRunning
        => Steps.ApproachPathTestRunner.IsRunning
           || Steps.KillTargetFormalTestRunner.IsRunning
           || Steps.FatePadTestRunner.IsRunning
           || Steps.NpcFlowTestRunner.IsRunning
           || Steps.StepFlowTestRunner.IsRunning;

    // Debug tooling (rerun the last real step) needs the controller's retained objective/step.
    public static RelicController Controller => _instance!._controller;

    private readonly Configuration _config;
    private readonly RelicController _controller;
    private readonly WindowSystem _windowSystem = new("Relicable");
    private readonly MainWindow _mainWindow;
    private readonly ConfigWindow _configWindow;
    private readonly NovusWindow _novusWindow;
    private readonly BravesWindow _bravesWindow;
    private readonly External.UniversalisClient _universalis;
    private readonly External.UniversalisClient _bravesUniversalis;
    private readonly Novus.RetainerScanner _retainerScanner;
    private readonly Novus.NovusActionRunner _novusRunner;
    private readonly Steps.RetainerFetchRunner _bravesFetch;
    private readonly BaseRelic.PrerequisiteChecker _prereqChecker;
    private readonly BaseRelicWindow _baseRelicWindow;
    private readonly ZodiacProgressWindow _progressWindow;
    private readonly External.AutoDutyIpc _autoDuty;
    private readonly Braves.RelicNoteBookHook _bookHook;
    private readonly External.IfritBurstRotationSwap _burstRotationSwap;
    private readonly External.WrathComboCombatBackend _wrathCombo;

    public Plugin()
    {
        _instance = this;

        // Initialize ECommons before anything uses Svc / AddonMaster (the leve
        // accept + initiate flow, ported from Battlevest, relies on it).
        ECommonsMain.Init(PluginInterface, this);

        _config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        // One-time: move the Zeta farm off the old Aurum Vale (172) default to Bowl of Embers
        // (Extreme) (295). Skipped once applied, so a later deliberate choice is preserved.
        if (!_config.ZetaFarmUpgradedToEmbers)
        {
            if (_config.ZetaFarmTerritoryType == 172)
                _config.ZetaFarmTerritoryType = 295;
            _config.ZetaFarmUpgradedToEmbers = true;
            PluginInterface.SavePluginConfig(_config);
        }

        // One-time: move the BossMod Reborn avoidance preset off the old "VBM Multibox"
        // default and onto Relicable's own shipped, movement-only preset (empty = use it).
        // "VBM Multibox" writes TargetSystem->Target every frame via MiscAI.AutoTarget, so
        // under the RSR and Wrath Combo backends it fought the plugin that actually owned
        // the rotation for the hard target. Skipped once applied, so a deliberate later
        // choice is preserved.
        if (!_config.AvoidancePresetMigratedOffMultibox)
        {
            if (string.Equals(_config.BossModRebornAvoidancePreset, "VBM Multibox", StringComparison.OrdinalIgnoreCase))
                _config.BossModRebornAvoidancePreset = string.Empty;
            _config.AvoidancePresetMigratedOffMultibox = true;
            PluginInterface.SavePluginConfig(_config);
        }

        Diagnostics.DebugLog.Enabled = _config.EnableDebugLog;
        // Diagnostic bundle (config -> 诊断 -> 双击按钮): the background packer may not touch Dalamud
        // APIs, so hand it the config directory once, on the main thread.
        Diagnostics.DiagnosticsPack.ProvideConfigDir(PluginInterface.ConfigDirectory.FullName);
        Diagnostics.DiagnosticsTrace.ProvideConfigDir(PluginInterface.ConfigDirectory.FullName);

        Steps.LocationNavigator.Config = _config; // flight gate for the click-to-fly flow
        _prereqChecker = new BaseRelic.PrerequisiteChecker(_config);

        // IPC wrappers.
        var commands = new CommandHelper();
        var navmesh = new NavmeshIpc(PluginInterface);
        var rotation = new RotationSolverIpc(PluginInterface, commands, _config);
        var lifestream = new LifestreamIpc(PluginInterface);
        Lifestream = lifestream;
        var textAdvance = new TextAdvanceIpc(PluginInterface);
        var autoDuty = new AutoDutyIpc(PluginInterface);
        _autoDuty = autoDuty;
        var bossModReborn = new BossModRebornIpc(PluginInterface);
        // Combat backend: RSR or BossMod Reborn's autorotation, selected live from
        // Configuration.Backend. BossModRebornCombatBackend lets BossMod Reborn drive the
        // rotation so RSR is not required; CombatRouter dispatches to the chosen one (or none).
        var bossModRebornCombat = new BossModRebornCombatBackend(PluginInterface, _config);
        // Wrath Combo: lease-based, so it is held as a field and released in Dispose.
        _wrathCombo = new WrathComboCombatBackend(PluginInterface, _config);
        var combat = new CombatRouter(_config, rotation, bossModRebornCombat, _wrathCombo);
        var autoRetainer = new AutoRetainerIpc(PluginInterface);
        // Croizat's Bundle of Tweaks (CBT) -- optional Atma FATE-farm backend (its Fate Tool Kit).
        var bundleOfTweaks = new BundleOfTweaksIpc(PluginInterface);

        // Bowl of Embers (Extreme) burst rotations: while in the farm duty, RSR runs the
        // job-specific "Ifrit EX Burst" rotation instead of the user's normal pick, and gets it
        // back on the way out. Ticked below; independent of the automation runner, so it also
        // applies to manual farm runs.
        _burstRotationSwap = new IfritBurstRotationSwap(
            _config,
            new RsrRotationOverride(_config, () => PluginInterface.SavePluginConfig(_config), PluginInterface),
            new RsrTargetingOverride());

        // Novus materia: live market prices, the planner that joins held + retainer
        // materia with the cheapest route, and a scanner that records retainer materia
        // from the native bell UI (AutoRetainer's IPC cannot supply item-level counts).
        _universalis = new External.UniversalisClient();
        _bravesUniversalis = new External.UniversalisClient();
        var planner = new Novus.MateriaPlanner(_config, _universalis);
        // The Braves planner is built here rather than beside its window because the ENGINE needs it
        // too: the auto-fetch step asks it which quest materials are short and which of those a
        // retainer is holding.
        var bravesPlanner = new Braves.BravesPlanner(_config, _bravesUniversalis);
        _retainerScanner = new Novus.RetainerScanner(_config, () => PluginInterface.SavePluginConfig(_config));
        _novusRunner = new Novus.NovusActionRunner(_config, planner, autoRetainer);

        // Targeting layer backed by the live object table.
        var targeting = new Targeting(new DalamudObjectProvider());

        var ctx = new ExecutionContext
        {
            Navmesh = navmesh,
            Rotation = combat,
            Lifestream = lifestream,
            TextAdvance = textAdvance,
            AutoDuty = autoDuty,
            BossModReborn = bossModReborn,
            Bot = bundleOfTweaks,
            Targeting = targeting,
            Commands = commands,
            Config = _config,
            MateriaPlanner = planner,
            BravesPlanner = bravesPlanner,
        };
        Context = ctx;

        // Objective data: static files (Atma, Novus, upgrades) from Data/relics,
        // plus Animus entries generated from the RelicNote Excel sheet.
        var objectives = LoadObjectives();

        var executors = new List<ITaskExecutor>
        {
            new AetheryteTeleportExecutor(),
            new AethernetTravelExecutor(),
            new MoveToExecutor(),
            new MoveToFlagExecutor(),
            new KillTargetExecutor(),
            new ParticipateFateExecutor(),
            new StartLeveExecutor(),
            new TurnInLeveExecutor(),
            new EnterDutyExecutor(),
            new EnsureRelicEquippedExecutor(),
            new AttachMahatmaExecutor(),
            new AtmaUpgradeExecutor(),
            new AnimusUpgradeExecutor(),
            new BravesAcceptExecutor(),
            new FetchBravesMaterialsExecutor(),
            new NovusUpgradeExecutor(),
            new NexusSoulglazeGateExecutor(),
            new NexusUpgradeExecutor(),
            new BravesUpgradeExecutor(),
            new ZetaUpgradeExecutor(),
            new StageQuestExecutor(),
            new AcquireZenithMistExecutor(),
            new ZenithTradeExecutor(),
            new BravesReportExecutor(),
            new BuyRelicBookExecutor(),
            new BuyRadzOilExecutor(),
            new InteractNpcExecutor(),
            new InteractObjectExecutor(),
            new TurnInItemsExecutor(),
            new UseItemExecutor(),
            new UpgradeRelicExecutor(),
            new MeldMateriaExecutor(),
            new MeldNovusRouteExecutor(),
            new WaitForConditionExecutor(),
            new TreasureMapExecutor(),
        };

        var dependencies = new DependencyRegistry(
            PluginInterface, _config, navmesh, rotation, lifestream, textAdvance, autoDuty, bossModReborn,
            _wrathCombo, autoRetainer);

        _controller = new RelicController(ctx, objectives, executors, dependencies);

        // Silent inventory cleanup. The protected-id set is a LAMBDA, not a snapshot: it is
        // evaluated on first use (the Item sheet and the data catalogues are not all resolved this
        // early) and rebuilt until it comes back non-empty. Reading it off the loaded objectives
        // means every material the relic line counts is protected the moment its objective exists,
        // with nothing to keep in sync by hand.
        Steps.AutoDiscard.Configure(
            _config,
            () => _controller.Current is not (RelicController.State.Idle or RelicController.State.Stopped),
            () => ProtectedItemIds(objectives));

        _novusWindow = new NovusWindow(_config, planner, _novusRunner, () => PluginInterface.SavePluginConfig(_config));

        // Braves (il125) planner: its own Universalis client so its item set does not
        // contend with the Novus planner's price cache. Artisan is optional (best-effort).
        var artisan = new ArtisanIpc(PluginInterface);
        // Its own retainer-fetch engine (the Novus panel has one too); the engine itself makes
        // sure only one of them drives the summoning bell at a time.
        _bravesFetch = new Steps.RetainerFetchRunner(_config, "Braves", autoRetainer);
        _bravesWindow = new BravesWindow(_config, bravesPlanner, artisan, _bravesFetch,
            () => PluginInterface.SavePluginConfig(_config));

        // Artisan crafting LISTS (the base relic's class-weapon step). Artisan registers no
        // create-a-list IPC gate, so this drives its own public list API in the loaded assembly;
        // absent Artisan it simply reports unavailable and the button is hidden.
        var artisanLists = new ArtisanCraftingList();

        // Base-relic questmap: the Questionable-style journal for A Relic Reborn (prerequisites,
        // parts, materials), rendered live from the PrerequisiteChecker report.
        _baseRelicWindow = new BaseRelicWindow(_prereqChecker, _config, artisanLists);
        _progressWindow = new ZodiacProgressWindow();

        _mainWindow = new MainWindow(
            _controller, _config, navmesh, artisanLists,
            _novusWindow.Toggle, _bravesWindow.Toggle, _baseRelicWindow.Toggle, _progressWindow.Toggle,
            () => PluginInterface.SavePluginConfig(_config),
            // Deferred: _configWindow is assigned on the next line, so a method group here would
            // capture the still-null field. The lambda reads it when the cog is actually clicked
            // (always assigned by then; ?. keeps the compiler's null-flow analysis happy).
            () => _configWindow?.Toggle());
        _configWindow = new ConfigWindow(_config, PluginInterface, dependencies, _burstRotationSwap);

        // Book click-to-travel helper: click a Trials of the Braves entry in the in-game book to flag it
        // and teleport. Hooks the RelicNoteBook addon; independent of the automation runner.
        _bookHook = new Braves.RelicNoteBookHook(_config);

        _windowSystem.AddWindow(_mainWindow);
        _windowSystem.AddWindow(_configWindow);
        _windowSystem.AddWindow(_novusWindow);
        _windowSystem.AddWindow(_bravesWindow);
        _windowSystem.AddWindow(_baseRelicWindow);
        _windowSystem.AddWindow(_progressWindow);

        PluginInterface.UiBuilder.Draw += _windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi += OpenMainUi;
        PluginInterface.UiBuilder.OpenConfigUi += _configWindow.Toggle;

        Commands.AddHandler("/relic", new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 Relicable 窗口。子命令：config、novus、braves、questmap、progress、storage、start、stop、reload、booksdone。",
        });

        // Resolve the one native signature this plugin sig-scans (the retainer item command)
        // NOW, so a game patch that moved it is one line in the log at load rather than a
        // feature that silently does nothing hours into a Novus restock. Never throws.
        Steps.RetainerWithdraw.ProbeSignature();

        Framework.Update += OnUpdate;
        ChatGui.ChatMessage += OnChatMessage;
    }

    private static List<Model.RelicObjective> LoadObjectives()
    {
        var objectives = new List<Model.RelicObjective>();

        // Static objectives (Data/relics/*.json) plus the generated Animus book objectives. The
        // generator reads the real RelicNote book data (correct zone + authored spawn coords), so
        // a static Animus monster/FATE/leve/dungeon sample for a slot the generator already produces
        // is a redundant -- and, as with the Amalj'aa Thaumaturge sample, wrong -- duplicate; drop it
        // in favour of the generated one. (The generator now emits DungeonSlot objectives too, from
        // MonsterNoteTargetNM via AutoDuty, so those are deduped by the Book:Slot:Kind key as well.) A
        // static the generator does NOT cover (a book/slot/kind it did not emit -- e.g. a dungeon slot
        // whose duty did not resolve) is kept, and if the generator produced nothing (it failed) no
        // keys exist so every static survives as a fallback.
        var generated = RelicNoteDataGenerator.Generate(DataManager);
        var genAnimusKeys = new HashSet<string>();
        foreach (var g in generated)
            if (g.Stage == Model.RelicStage.Animus)
                genAnimusKeys.Add($"{g.Completion.Book}:{g.Completion.Slot}:{g.Completion.Kind}");
        foreach (var o in DataLoader.LoadAll(PluginInterface))
        {
            if (o.Stage == Model.RelicStage.Animus
                && genAnimusKeys.Contains($"{o.Completion.Book}:{o.Completion.Slot}:{o.Completion.Kind}"))
                continue; // the generated book objective supersedes this static sample
            objectives.Add(o);
        }
        objectives.AddRange(generated);
        // Quest-path objectives (sequence-accurate, from Data/questpaths) supplement the
        // generated hunt/trial objectives: the controller runs a path step when one is
        // mapped for the live quest sequence, otherwise the generated objective. So both
        // are loaded; the generator is not skipped.
        var (questPaths, questPathJobs) = BaseRelic.QuestPathLoader.LoadAll(PluginInterface);
        objectives.AddRange(questPaths);
        // Pass the quest-path-covered jobs so the generator does not duplicate the start-of-line
        // (accept / broken weapon / report) sequences those files already author; Parts 3-10 are
        // still generated for every job.
        objectives.AddRange(BaseRelic.BaseRelicHuntGenerator.Generate(questPathJobs));
        // Braves (il125) material-quest dungeons: the controller runs the active quest's set.
        objectives.AddRange(Braves.BravesDungeonGenerator.Generate());
        return objectives;
    }

    // Every item id the relic line itself cares about, for the auto-discard guard. Read off the
    // loaded objectives (each slot/farm objective names the item it counts, and the upgrade ones
    // name the weapon), plus the catalogues whose ids never appear in an objective: all materia,
    // Alexandrite, the Radz-at-Han oil, both treasure maps, and the Thavnairian mist.
    //
    // Derived rather than authored on purpose -- a hand-kept list of "do not delete" ids is exactly
    // the thing that goes stale the next time a stage is added.
    private static IEnumerable<uint> ProtectedItemIds(IReadOnlyList<Model.RelicObjective> objectives)
    {
        var ids = new HashSet<uint>();
        foreach (var o in objectives)
        {
            Add(o.Completion.ItemId);
            Add(o.Completion.ExpectedRelicItemId);
            Add(o.RequiredWeaponItemId);
            foreach (var s in o.Steps)
            {
                Add(s.ItemId);
                Add(s.ExpectedRelicItemId);
            }
        }

        // Catalogue ids resolve off the Item sheet, so any of these can legitimately be 0 while the
        // sheet is still loading -- Add skips those and AutoDiscard re-asks until the set fills in.
        try
        {
            foreach (var m in MateriaCatalog.AllMateriaItemIds())
                Add(m);
            Add(NovusData.AlexandriteItemId);
            Add(NovusData.RadzOilItemId);
            Add(NovusData.MysteriousMapItemId);
            Add(NovusData.AlexandriteMapItemId);
            Add(ZenithData.MistItemId);
            // The four Braves quest rewards (Book of Skylight, Zodium, Zodiac Scroll, Flawless
            // Alexandrite): each is the proof its material quest is delivered for the weapon in
            // progress (BravesData.QuestDelivered), and the stage finisher consumes them.
            foreach (var quest in BravesData.MaterialQuests)
                Add(BravesData.RewardItemId(quest));
        }
        catch (Exception ex)
        {
            Log.Warning($"Relicable: auto-discard protected-id catalogue lookup failed: {ex.Message}");
        }

        return ids;

        void Add(uint id)
        {
            if (id != 0)
                ids.Add(id);
        }
    }

    // The one place the plugin's main window is opened, so a locked build always lands on
    // the gate instead of a window whose buttons do nothing.
    private void OpenMainUi()
    {
        _mainWindow.Toggle();
    }

    private void OnUpdate(IFramework framework)
    {
        // Consume a finished diagnostic bundle even at the title screen (the zip is written off-thread).
        Diagnostics.DiagnosticsPack.PollResult();

        if (!ClientState.IsLoggedIn)
            return;

        // Drive the planner's click-to-fly (teleport, then /vnav flyflag once you arrive).
        Steps.LocationNavigator.Tick();
        // Record retainer materia whenever a retainer is open, independent of whether
        // automation is running, so the Novus planner always has fresh stock data.
        _retainerScanner.Tick();
        // The Novus popout actions (Infuse / Fetch) run independently of the main
        // controller, so tick them here too -- as does the Braves planner's retainer fetch
        // (its window only draws while open, so it cannot drive its own runner).
        _novusRunner.Tick();
        _bravesFetch.Tick();
        // Keep the active gear set naming the CURRENT relic: an upgrade replaces the weapon's item
        // id, which silently leaves the set pointing at one that no longer exists. Polled here (not
        // driven from the upgrade steps) so a manual upgrade at Jalzahn is covered too.
        Steps.RelicGearsetSync.Tick(_config);
        // Swap RSR to the Ifrit EX burst rotation while in the Bowl of Embers (Extreme), and
        // restore the user's own choice on the way out. Polled (not event-driven) so re-entries
        // and duplicate zone events converge instead of re-running a handler.
        _burstRotationSwap.Tick();
        // Global leve-completion handler (mirrors Battlevest's always-on Core.OnUpdate -> HandleYesno):
        // accept the "return to the levemete?" prompt the leve director raises AFTER a leve completes.
        // It can appear in the gap between the StartLeve step crediting and the next step -- or after the
        // LAST leve, once the controller has Stopped -- where no executor is alive to catch it (the
        // reported "not accepting the teleport back"). Driven unconditionally (NOT gated on the run
        // state, so it survives a Stop); it self-gates on a leve-activity window StartLeveExecutor keeps
        // warm, so it is inert -- and leaves YesAlready alone -- outside that brief window.
        Steps.Interaction.LeveReturn.Tick();
        // Silent inventory cleanup (off by default). Driven here rather than from an executor
        // because bags fill up across every stage, not during one step -- and, like the leve
        // handler, it self-gates rather than being tied to the run state.
        Steps.AutoDiscard.Tick();
        // Debug-only FATE staging-point walk; refuses to start while the controller runs.
        Steps.FatePadTestRunner.Tick();
        // Debug-only real NPC flow (teleport step + interaction executor).
        Steps.NpcFlowTestRunner.Tick();
        // Debug-only: rerun the last real step through its real executor.
        Steps.StepFlowTestRunner.Tick();
        // Debug-only: U'Ghamaro ApproachPath (423), independent of book progress.
        Steps.ApproachPathTestRunner.Tick();
        // Debug-only: formal KillTargetExecutor end-to-end test for 423.
        Steps.KillTargetFormalTestRunner.Tick();
        _controller.Tick();

    }

    // Leve completion is announced in the System Messages channel as
    // `理符任务“<name>”完成。`. The scoreboard and the accepted-list/BoundByDuty checks lag behind
    // this line, so LeveRunner uses it to stop fighting immediately and hold in place.
    private static void OnChatMessage(IHandleableChatMessage msg)
    {
        if (msg.LogKind != XivChatType.SystemMessage)
            return;

        var text = msg.Message.TextValue;
        if (string.IsNullOrEmpty(text))
            return;

        if (text.Contains("理符任务") && text.Contains("完成"))
        {
            var name = ExtractLeveName(text);
            if (name.Length > 0)
                Steps.Interaction.LeveRunner.NoteChatCompletion(name);
            return;
        }

        // 647 escort feedback: the game's explicit beckon ack / already-moving line and the route
        // progress. LeveRunner forwards them only while a tuned escort is active, so 654 and every
        // other leve ignore them.
        if (text.Contains("开始向")
            || text.Contains("没有任何反应")
            || text.Contains("到目的地为止的行程")
            || text.Contains("带到了目的地"))
            Steps.Interaction.LeveRunner.NoteEscortFeedback(text);
    }


    private static string ExtractLeveName(string text)
    {
        var start = text.IndexOf('“');
        var end = start >= 0 ? text.IndexOf('”', start + 1) : -1;
        if (start < 0 || end <= start + 1)
        {
            start = text.IndexOf('「');
            end = start >= 0 ? text.IndexOf('」', start + 1) : -1;
        }
        return start >= 0 && end > start + 1 ? text.Substring(start + 1, end - start - 1).Trim() : string.Empty;
    }

    private void OnCommand(string command, string args)
    {
        var trimmed = args.Trim();
        var lower = trimmed.ToLowerInvariant();

        // Undocumented diagnostic subcommands. Kept, because an alpha tester with a stuck step
        // gets asked to run one and paste /xllog -- but only reachable with "Enable debug log"
        // ticked in /relic config > Diagnostics, and never advertised in the /relic help text.
        // `adset` in particular writes live into ANOTHER plugin's configuration, which no normal
        // install should be able to reach by typing a word after /relic.
        if (IsDiagnosticCommand(lower))
        {
            if (!_config.EnableDebugLog)
            {
                Log.Warning("Relicable：诊断命令需要勾选 \"Enable debug log\" " +
                            "（/relic config > Diagnostics）。");
                return;
            }
            RunDiagnosticCommand(lower, trimmed);
            return;
        }

        switch (lower)
        {
            case "config": _configWindow.Toggle(); break;
            case "novus": _novusWindow.Toggle(); break;
            case "braves": _bravesWindow.Toggle(); break;
            case "questmap": _baseRelicWindow.Toggle(); break;
            case "progress":
            case "storage": _progressWindow.Toggle(); break;
            case "start":
                if (!_controller.Start())
                {
                    var missing = _controller.MissingRequiredDependencies();
                    var msg = "Relicable：无法启动，缺少必需插件：" + string.Join(", ", missing);
                    if (MissingIsCombatBackend(missing))
                        msg += "。你的战斗后端需要该插件——请在 /relic config > Settings " +
                               "(Combat backend) 中切换到你已安装的插件（BossMod Reborn、Rotation Solver Reborn " +
                               "或 Wrath Combo），或安装提示中列出的那个。";
                    Log.Warning(msg);
                }
                break;
            case "stop": _controller.Stop(); break;
            case "reload": _controller.ReloadObjectives(LoadObjectives()); break;
            // The one thing the game cannot tell us. A finished Relic Note stays active forever, so
            // a complete last book on an Atma weapon means either "this weapon's nine books are
            // done" or "this is a new relic wearing the previous one's leftover note" -- and on a
            // REPEAT relic nothing in memory separates them. Relicable normally remembers which it
            // drove; this is how you tell it directly when that record is missing (it was lost with
            // the plugin reload, or you did the books by hand), instead of watching it buy book 1
            // and grind all nine again.
            case "booksdone": Log.Information("Relicable: " + _controller.MarkAnimusBooksDone()); break;
            default: _mainWindow.Toggle(); break;
        }
    }

    // The set of undocumented diagnostic subcommands, matched before the user-facing switch.
    private static bool IsDiagnosticCommand(string lower)
        => lower is "adcfg" or "bravesseq" or "prereq" or "questwork" or "quests" or "mahatma"
                 or "leveboard"
           || lower.StartsWith("adset ");

    // Diagnostic dispatch. Only called once EnableDebugLog has been verified, so every report
    // here is an explicit, opt-in action rather than something a stray /relic argument can hit.
    private void RunDiagnosticCommand(string lower, string trimmed)
    {
        if (lower == "adcfg")
        {
            // Dump AutoDuty's candidate config fields (see AutoDutyIpc.ProbeConfig).
            _autoDuty.ProbeConfig();
            return;
        }
        if (lower.StartsWith("adset "))
        {
            // Set one AutoDuty config field live, so a key found by adcfg can be tested
            // without a rebuild. Writes into another plugin's configuration.
            var rest = trimmed.Substring("adset ".Length).Trim();
            var sp = rest.IndexOf(' ');
            if (sp <= 0)
            {
                Log.Warning("Relicable：用法 /relic adset <key> <value>");
                return;
            }
            _autoDuty.SetConfigDebug(rest.Substring(0, sp).Trim(), rest.Substring(sp + 1).Trim());
            return;
        }

        switch (lower)
        {
            case "bravesseq":
                foreach (var line in Braves.BravesDungeonGenerator.CalibrationReport())
                    Log.Information("Relicable: " + line);
                break;
            case "prereq":
                RunPrereqReport();
                break;
            case "questwork":
            case "quests":
                foreach (var line in BaseRelic.ZodiacQuestState.LineReport())
                    Log.Information(line);
                break;
            case "mahatma":
                Steps.GameState.LogMahatmaDebug();
                break;
            case "leveboard":
                // Dump the open GuildLeve board's AtkValue layout. The board is driven by
                // hardcoded indices (entry count, entry names, current selection) that a game
                // patch can renumber without any compile error, so this is the tool for
                // re-deriving them: open a levemete's leve list, then run this.
                Steps.Interaction.LeveBoard.DumpLayout();
                break;
        }
    }

    // True when a missing required plugin is a combat backend (RSR, BossMod Reborn or Wrath Combo), so the
    // start-blocked message can point the user at the Combat backend setting instead of just
    // naming the plugin -- the usual cause of "it still wants RSR" is the backend being set to
    // RSR (the required backend gates on Configuration.Backend).
    private static bool MissingIsCombatBackend(IReadOnlyList<string> missing)
    {
        foreach (var m in missing)
            if (m.Contains("Rotation Solver") || m.Contains("BossMod") || m.Contains("Wrath"))
                return true;
        return false;
    }

    // Foundation testability hook: write the base-relic readiness report for the active
    // (or overridden) job to the Dalamud log (/xllog). The visual panel is a later pass.
    private void RunPrereqReport()
    {
        var report = _prereqChecker.Build();
        foreach (var line in BaseRelic.PrerequisiteReportFormatter.ToLines(report))
            Log.Information(line);
        var unresolved = BaseRelic.BaseRelicCatalog.UnresolvedNames();
        if (unresolved.Count > 0)
            Log.Warning($"Relicable: {unresolved.Count} base-relic name(s) did not resolve to ids: {string.Join(", ", unresolved)}");
    }

    public void Dispose()
    {
        Framework.Update -= OnUpdate;
        ChatGui.ChatMessage -= OnChatMessage;
        PluginInterface.UiBuilder.Draw -= _windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;
        PluginInterface.UiBuilder.OpenConfigUi -= _configWindow.Toggle;
        _windowSystem.RemoveAllWindows();
        Commands.RemoveHandler("/relic");
        _bookHook.Dispose();
        // Hand RSR's rotation choice back BEFORE the config is saved below, so the cleared
        // breadcrumb is what gets persisted.
        _burstRotationSwap.Restore();
        _controller.Stop();
        // A retainer fetch holds an AutoRetainer suppression for as long as it runs, and only its
        // Stop restores it -- unloading mid-fetch would otherwise leave AutoRetainer paused with
        // nothing left to un-pause it.
        _novusRunner.Stop("Plugin unloading.");
        _bravesFetch.Stop("Plugin unloading.");
        // Hand Wrath Combo's Auto-Rotation settings back to the user. Without this our
        // lease keeps the settings it took over locked, with Relicable still named as
        // their owner in Wrath's own window.
        _wrathCombo.Dispose();
        // Drop our YesAlready stop-request so our name does not linger in the shared set after we are
        // gone (the leve-return handler adds it while running). Must run before ECommonsMain.Dispose,
        // which tears down the EzSharedData plumbing this reads.
        Steps.Interaction.LeveReturn.Release();
        Steps.AutoDiscard.Release();
        _universalis.Dispose();
        _bravesUniversalis.Dispose();
        Diagnostics.DiagnosticsTrace.Shutdown();
        PluginInterface.SavePluginConfig(_config);
        ECommonsMain.Dispose();

    }

    private sealed class CommandHelper : ICommandHelper
    {
        public void Run(string command)
            => Commands.ProcessCommand(command);
    }
}

