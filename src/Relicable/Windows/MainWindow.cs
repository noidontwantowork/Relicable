using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Interface;          // FontAwesomeIcon (settings cog)
using ECommons.ImGuiMethods;      // ImGuiEx.IconButton
using Relicable.BaseRelic;
using Relicable.Controllers;
using Relicable.External;
using Relicable.Model;
using Relicable.Steps;

namespace Relicable.Windows;

// Progress and control window: active stage/objective/step, a progress bar for the
// current objective (read from game state), and start/stop with a clear message
// when a required dependency is missing.
public sealed class MainWindow : Window
{
    private static readonly Vector4 Red = new(0.95f, 0.45f, 0.45f, 1f);
    private static readonly Vector4 Green = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Grey = new(0.70f, 0.70f, 0.70f, 1f);
    private static readonly Vector4 Yellow = new(0.95f, 0.80f, 0.35f, 1f);

    private readonly RelicController _controller;
    private readonly Configuration _config;
    private readonly NavmeshIpc _navmesh;
    private readonly ArtisanCraftingList _artisanLists;
    private readonly Action _openNovus;
    private readonly Action _openBraves;
    private readonly Action _openQuestmap;
    private readonly Action _openProgress;
    private readonly Action _saveConfig;
    private readonly Action _openConfig;
    private string _startError = string.Empty;

    // Confirmation of the last "Skip Step" press. The objective panel it was pressed from is gone by
    // the next frame (the run re-plans onto something else), so without this the button would look
    // like it did nothing. Cleared by Start/Stop.
    private string _skipNotice = string.Empty;

    public MainWindow(
        RelicController controller, Configuration config, NavmeshIpc navmesh,
        ArtisanCraftingList artisanLists,
        Action openNovus, Action openBraves, Action openQuestmap, Action openProgress,
        Action saveConfig, Action openConfig)
        : base("Relicable")
    {
        _controller = controller;
        _config = config;
        _navmesh = navmesh;
        _artisanLists = artisanLists;
        _openNovus = openNovus;
        _openBraves = openBraves;
        _openQuestmap = openQuestmap;
        _openProgress = openProgress;
        _saveConfig = saveConfig;
        _openConfig = openConfig;
    }

    // Human-readable run status: the controller's state machine names (RunStep,
    // SelectObjective) are internal, not something to show a user.
    private static string StatusLabel(RelicController.State state) => state switch
    {
        RelicController.State.Idle => "空闲",
        RelicController.State.SelectStage or RelicController.State.SelectObjective => "规划中",
        RelicController.State.RunStep => "运行中",
        RelicController.State.Stopped => "已停止",
        _ => state.ToString(),
    };

    // First authored world coordinate among an objective's steps -- the spawn / anchor the run
    // itself travels to. Used to flag and travel when the objective name is clicked. Null when
    // the objective has no authored position (nothing to flag).
    private static Vector3? FirstAuthoredSpot(RelicObjective obj)
    {
        foreach (var s in obj.Steps)
            if (s.Position is { } p)
                return p;
        return null;
    }

    public override void Draw()
    {
        ImGui.Text($"状态：{StatusLabel(_controller.Current)}");

        // Settings cog, right-aligned on the header line: opens the config window (same as
        // /relic config). Right-align by pushing the cursor to the far edge of the content region.
        var cog = ImGui.GetFrameHeight();
        ImGui.SameLine();
        var pad = ImGui.GetContentRegionAvail().X - cog;
        if (pad > 0)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + pad);
        if (ImGuiEx.IconButton(FontAwesomeIcon.Cog, "relicSettings", new Vector2(cog, cog)))
            _openConfig();
        Ui.Tooltip("打开 Relicable 设置。");

        // The relic stage: the equipped weapon's tier (base/Unfinished/Zenith -> Relic, then
        // Atma..Zeta and Braves) when a relic weapon is on, otherwise resolved to the first
        // stage (Relic) from the active A Relic Reborn quest id, so a player mid base-relic with
        // nothing equipped to identify it is not shown as "none detected". Shown even when idle.
        var stage = BaseRelicState.EffectiveStage();
        if (stage == RelicStage.None)
            ImGui.Text("古武阶段：未检测到");
        else if (BaseRelicState.StageResolvedFromQuest())
            ImGui.Text("古武阶段：上古武器（来自复苏的上古武器任务）");
        else
            ImGui.Text($"古武阶段：{RelicStageNames.Display(stage)}");

        // Quest-aware "where are you on the whole line" line: reads the accepted Zodiac
        // quest across every stage (Up in Arms, Trials of the Braves, ... Rise and Shine),
        // so a player past the base relic sees their real position -- the weapon-tier line
        // above cannot distinguish a Zenith held mid-Atma from the base Relic stage. Full
        // per-stage breakdown is /relic quests. See ZodiacQuestState.
        ImGui.Text($"进度：{ZodiacQuestState.CurrentPositionLine()}");

        // Alert immediately if the active job's real relic weapon is parked in SaddleBag / Retainer /
        // Glamour Dresser / Armoire while nothing is held on-person.
        var activeRelicJob = BaseRelicState.ActiveRelicJob();
        if (activeRelicJob != RelicJob.None && GameState.HighestHeldRelicStage(activeRelicJob) == RelicStage.None)
        {
            var snap = Data.ZodiacProgressTracker.GetSnapshot();
            var jobRow = System.Linq.Enumerable.FirstOrDefault(snap.Jobs, j => j.Job == activeRelicJob);
            if (jobRow is { ActiveWeaponIsOffPerson: true, ActiveWeaponLocations.Length: > 0 })
            {
                Ui.Wrapped(Yellow,
                    $"提示：【{jobRow.JobName}】的「{jobRow.ActiveWeaponName}」当前存放在：{jobRow.ActiveWeaponLocations}（请取出后再继续自动化）。");
            }
        }

        // Atma stage delegated to CBT's Fate Tool Kit (Configuration.AtmaBackend): show the
        // driver's live status/guidance (farming progress; at 12/12 the delegation ends and the
        // engine's own atma-upgrade objective takes over the Jalzahn enhancement).
        var atmaStatus = _controller.AtmaDelegationStatus;
        if (!string.IsNullOrEmpty(atmaStatus))
            ImGui.TextWrapped(atmaStatus);

        // Built-in Atma farm: how many of the CURRENT zone's atma are held against the per-zone
        // target (config "魂晶s per zone, then move on"), so the zone change is not a surprise.
        var atmaZone = _controller.AtmaZoneProgress;
        if (!string.IsNullOrEmpty(atmaZone))
            ImGui.TextWrapped(atmaZone);

        // Cross-world book FATE scanning: shows the active hop or the countdown before hopping.
        var worldHopStatus = _controller.WorldHopStatus;
        if (!string.IsNullOrEmpty(worldHopStatus))
            ImGui.TextWrapped(worldHopStatus);

        // Aggro backstop: it takes the tick away from the running step to fight something that
        // aggroed, so say so rather than leaving the run looking stalled. Also carries its "this
        // fight is going nowhere" warning, which is a backend/line-of-sight problem to look at.
        var aggroStatus = _controller.AggroWatchdogStatus;
        if (!string.IsNullOrEmpty(aggroStatus))
            Ui.Wrapped(Red, aggroStatus);

        // Co-run conflict: CBT's Fate Tool Kit is grinding FATEs at the same time as Relicable, so
        // Relicable has stepped aside to stop them fighting over movement. Tell the user how to
        // reclaim control or coordinate the two.
        if (_controller.CbtFateToolKitConflict)
        {
            Ui.Wrapped(Red, "CBT 的 Fate Tool Kit 正在运行，Relicable 已暂停，避免与其争抢移动。");
            Ui.Wrapped(Grey, "禁用 Fate Tool Kit，或在设置中把魂晶后端设为它，让两者协调工作。");
        }

        // When any finished base relic is held -- equipped, in the armoury chest, or in a
        // bag; it does not need to be on -- the NEXT step for it is the Zenith item gate
        // (3x Thavnairian Mist at the Furnace). It is a pure item gate with no quest, so it
        // is surfaced here as guidance rather than driven by objective selection.
        if (BaseRelicState.NeedsZenith())
            DrawZenithNextStep();

        // Atma weapon equipped but no book yet -> the Animus stage's first step is buying the
        // first Trials of the Braves book from G'Jusana. The controller auto-buys it on Start.
        if (BaseRelicState.NeedsFirstBook())
            DrawFirstBookNextStep();

        // A Relic Reborn part 2 (the melded class weapon): the one base-relic step that cannot be
        // automated, so while the quest sits on it the annotated step is shown here with its
        // market-board search links, travel button, and Artisan crafting list.
        DrawClassWeaponNextStep();

        DrawLightTracker();
        DrawMahatmaTracker();

        // A run that halted because YOU have something to do shows why, right here. Without this the
        // objective panel below is simply absent and the explanation is buried in a debug log most
        // players never open -- "it stops and shows nothing" was indistinguishable from a broken run.
        if (_controller.StopReason.Length > 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(Yellow, "下一步（Relicable 已停止）：");
            Ui.Wrapped(Yellow, _controller.StopReason);
            ImGui.Spacing();
        }

        var obj = _controller.ActiveObjective;
        if (obj != null)
        {
            ImGui.Text($"阶段：{RelicStageNames.Display(obj.Stage)}");

            // Objective name is clickable. A book-stage (Trials of the Braves / Animus) objective
            // lives in the in-game relic note book, so clicking it OPENS that book -- where each
            // enemy/dungeon/FATE/leve entry is itself click-to-flag (RelicNoteBookHook). Other
            // objectives flag their authored spot on the map and travel there instead.
            var isBookObjective = obj.Completion.Kind is CompletionKind.MonsterSlot
                or CompletionKind.DungeonSlot or CompletionKind.FateSlot or CompletionKind.LeveSlot;
            // The Jalzahn enhancements and the Nexus soulglaze check are all at one NPC;
            // clicking flags him, teleports to Fallgourd Float, and flies there.
            var isJalzahnUpgrade = obj.Completion.Kind is CompletionKind.AtmaUpgraded
                or CompletionKind.AnimusUpgraded or CompletionKind.NovusUpgraded
                or CompletionKind.NexusSoulglazed or CompletionKind.NexusUpgraded
                or CompletionKind.BravesUpgraded or CompletionKind.ZetaUpgraded;
            // Any other objective that carries a zone AND an authored world spot (today only the
            // base-relic beastmen hunt): clicking drops the in-game map flag there and travels to
            // it -- the same flag + teleport + fly the Jalzahn line uses. Null (no zone or no
            // authored coordinate) leaves the name inert, with no tooltip promising otherwise.
            var travelSpot = !isBookObjective && !isJalzahnUpgrade && obj.Territory != 0
                ? FirstAuthoredSpot(obj)
                : null;
            ImGui.TextUnformatted("目标：");
            ImGui.SameLine();
            if (ImGui.Selectable(obj.DisplayName, false))
            {
                if (isBookObjective)
                    GameActions.OpenRelicNoteBook();
                else if (isJalzahnUpgrade)
                    LocationNavigator.GoWorld(Data.NexusData.JalzahnTerritory, Data.NexusData.JalzahnPosition);
                else if (travelSpot is { } spot)
                    LocationNavigator.GoWorld(obj.Territory, spot);
            }
            if (isBookObjective)
                Ui.Tooltip("打开黄道文书 秘典。\n点击其中任意条目可在地图上标记目标并前往。");
            else if (isJalzahnUpgrade)
                Ui.Tooltip("在地图上标记 加尔赞（林场水车，黑衣森林北部林区）并传送过去。\n在他的菜单中选择强化，或按「开始」自动执行。");
            else if (travelSpot != null)
                Ui.Tooltip(string.IsNullOrEmpty(obj.TargetName)
                    ? "在地图上标记此目标的位置并传送过去。"
                    : $"在地图上标记 {obj.TargetName} 并传送过去。");

            ImGui.Text($"步骤：{_controller.ActiveStepIndex + 1} / {obj.Steps.Count}");

            // "Skip Step" (Questionable's escape hatch), offered for the two steps that can disagree
            // with what you can see in your own journal: accepting a Braves quest and reporting one.
            // See RelicController.CanSkipCurrentStep for why no other step gets one.
            if (_controller.CanSkipCurrentStep)
            {
                ImGui.SameLine();
                if (ImGui.Button("跳过步骤"))
                    _skipNotice = _controller.SkipCurrentStep();
                Ui.Tooltip(SkipStepTooltip(obj, obj.Steps[_controller.ActiveStepIndex]));
            }
            DrawObjectiveProgress(obj);
        }
        else
        {
            ImGui.TextDisabled("当前没有进行中的目标。");
        }

        if (_skipNotice.Length > 0)
            Ui.Wrapped(Yellow, _skipNotice);

        ImGui.Separator();

        if (ImGui.Button("开始"))
        {
            _skipNotice = string.Empty;
            if (_controller.Start())
            {
                _startError = string.Empty;
            }
            else if (Plugin.DebugTestRunning)
            {
                _startError = "调试测试正在运行，请先停止调试测试再开始自动化。";
            }
            else
            {
                var missing = _controller.MissingRequiredDependencies();
                _startError = "缺少必需插件：" + string.Join(", ", missing);
                // The usual "it still wants RSR" cause: the combat backend is set to a plugin
                // you do not have. Point at the setting rather than just naming the plugin.
                foreach (var m in missing)
                    if (m.Contains("Rotation Solver") || m.Contains("BossMod") || m.Contains("Wrath"))
                    {
                        _startError += "\n战斗后端需要它：请在设置（战斗后端）中改为 BossMod Reborn、Rotation Solver Reborn 或 Wrath Combo，以匹配你已安装的插件。";
                        break;
                    }
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("停止"))
        {
            _controller.Stop();
            _startError = string.Empty;
            _skipNotice = string.Empty;
        }

        if (_startError.Length > 0)
            ImGui.TextColored(Red, _startError);

        ImGui.Separator();
        DrawStageSelection();

        ImGui.Separator();
        DrawNavmeshControls();

        // Atma tracker: a collapsible 4x3 grid of the twelve atmas at the bottom, shown only
        // while working the Atma stage. Each cell references both your bags and your retainers.
        if (ShouldShowAtmaTracker())
        {
            ImGui.Separator();
            DrawAtmaTracker();
        }

    }

    // True while the player is working the Atma stage (or has Manual pinned to Atma), so the
    // Atma tracker is offered at the bottom of the window.
    private bool ShouldShowAtmaTracker()
        => ZodiacQuestState.CurrentStage() == RelicStage.Atma
           || (_config.StageMode == StageSelectionMode.Manual && _config.ManualStage == RelicStage.Atma);

    // Collapsible Atma tracker: a 4-column x 3-row grid of the twelve atmas, each showing whether
    // you hold it in your own bags and/or on a retainer. Retainer counts come from the cached
    // summoning-bell scan (AutoRetainer's IPC cannot report retainer inventory), so they reflect
    // the last time a retainer was open. Collapsed by default.
    private void DrawAtmaTracker()
    {
        var atmas = GameState.AtmaItemIds;
        // Per-zone target (config "魂晶s per zone, then move on"): a zone is done once you hold this
        // many of its atma. At the default 1 this is exactly the old "do you have it" tracker.
        var target = Math.Max(1, _config.AtmaPerZone);
        var have = 0;
        foreach (var atmaId in atmas)
            if (GameState.InventoryCount(atmaId) >= target)
                have++;

        // Fixed ### id so the live count in the label cannot reset the open/closed state.
        var targetLabel = target > 1 ? $" 每种 {target} 个" : string.Empty;
        if (!ImGui.CollapsingHeader($"魂晶追踪器（{have}/{atmas.Count}{targetLabel}）###atmaTracker"))
            return;

        ImGui.TextColored(Grey, target > 1
            ? $"绿色 = 该区域已完成（持有 {target} 个），黄色 = 部分持有或在雇员处，灰色 = 没有。"
            : "绿色 = 在背包中，黄色 = 在雇员处，灰色 = 缺失。");
        ImGui.TextColored(Grey, "点击魂晶可传送至其刷取区域。");
        Ui.Tooltip("雇员数量来自召唤铃，反映各雇员最后一次打开时的状态。");

        ImGui.Columns(4, "atmaTrackerGrid", false);
        for (var i = 0; i < atmas.Count; i++)
        {
            var id = atmas[i];
            var local = GameState.InventoryCount(id);
            var retainer = _config.RetainerAtmas.TotalFor(id);

            var full = GameState.ItemName(id);
            var sign = StripAtmaPrefix(full);
            if (string.IsNullOrEmpty(sign))
                sign = $"魂晶 {i + 1}";

            // Green once the per-zone target is met (identical to the old "held" rule at target 1),
            // yellow while partially held or sitting on a retainer, grey when none.
            var color = local >= target ? Green : local > 0 || retainer > 0 ? Yellow : Grey;
            ImGui.BeginGroup();
            ImGui.TextColored(color, sign);
            ImGui.TextColored(Grey, target > 1 ? $"背包 {local}/{target} | 雇员 {retainer}" : $"背包 {local} | 雇员 {retainer}");
            ImGui.EndGroup();

            // Click-to-teleport to this atma's farm zone. The destination is that zone's own farm
            // objective aetheryte (RelicController.AetheryteForAtma), so it lands exactly where the
            // built-in farm would start. CLICK, not hover: the grid is twelve cells wide and a mouse
            // simply crossing it would fire a run of teleports (and burn the gil for them).
            var aetheryte = _controller.AetheryteForAtma(id);
            var where = Data.Locations.AetheryteLabel(aetheryte);
            if (ImGui.IsItemHovered())
            {
                var status = local >= target ? "该区域已完成。"
                    : local > 0 ? $"背包中有 {local}/{target}。"
                    : retainer > 0 ? "在雇员处。" : "尚未获得。";
                var travel = aetheryte == 0
                    ? "未为此魂晶加载刷取区域。"
                    : $"点击传送至 {(string.IsNullOrEmpty(where) ? "其刷取区域" : where)}。";
                Ui.Tooltip($"{(string.IsNullOrEmpty(full) ? sign : full)}\n背包：{local}   雇员：{retainer}\n{status}\n{travel}");
            }
            if (aetheryte != 0 && ImGui.IsItemClicked())
            {
                GameActions.TeleportToAetheryte(aetheryte);
                Diagnostics.DebugLog.Info($"魂晶 tracker: teleporting to {(string.IsNullOrEmpty(where) ? $"aetheryte {aetheryte}" : where)} " +
                              $"for {(string.IsNullOrEmpty(full) ? sign : full)}.");
            }
            ImGui.NextColumn();
        }
        ImGui.Columns(1);
    }

    // "Atma of the Maiden" -> "Maiden"; returns the name unchanged when the prefix is absent.
    private static string StripAtmaPrefix(string name)
    {
        const string prefix = "Atma of the ";
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name.Substring(prefix.Length) : name;
    }

    // Book work: which KINDS of Trials of the Braves slot the engine may work, plus a list of the
    // active book's remaining slots so one can be pushed to the front.
    //
    // Only drawn while a book is actually in hand (a live RelicNote): outside the Animus stage
    // there are no slots and nothing here would mean anything. Auto is unchanged from before this
    // existed, so the section is purely additive for anyone who never opens it.
    private void DrawBookWorkSelection()
    {
        var slots = _controller.IncompleteBookSlots();
        if (slots.Count == 0)
            return;

        ImGui.Separator();
        ImGui.TextDisabled("秘典作业");

        var mode = (int)_config.BookWorkMode;
        if (ImGui.RadioButton("自动##bookwork", ref mode, (int)BookWorkSelectionMode.Auto))
        {
            _config.BookWorkMode = BookWorkSelectionMode.Auto;
            _saveConfig();
            _controller.Replan();
        }
        Ui.Tooltip("按常规顺序处理所有类型的秘典条目：先敌人，再理符任务，然后副本，最后 FATE。");
        ImGui.SameLine();
        if (ImGui.RadioButton("手动##bookwork", ref mode, (int)BookWorkSelectionMode.Manual))
        {
            _config.BookWorkMode = BookWorkSelectionMode.Manual;
            _saveConfig();
            _controller.Replan();
        }
        Ui.Tooltip("只处理你在下面勾选的类型，秘典中的其余内容保持不变。");

        if (_config.BookWorkMode == BookWorkSelectionMode.Manual)
        {
            DrawKindToggle("敌人", BookWorkKinds.Enemies, "讨伐秘典中的敌人条目。");
            ImGui.SameLine();
            DrawKindToggle("理符", BookWorkKinds.Leves, "执行秘典中的理符任务，会消耗理符额度。");
            DrawKindToggle("副本", BookWorkKinds.Dungeons, "排队并通关秘典中的副本（需要 AutoDuty）。");
            ImGui.SameLine();
            DrawKindToggle("FATE", BookWorkKinds.Fates, "等待并完成秘典中的 FATE。");

            if (_config.BookWorkKinds == BookWorkKinds.None)
                Ui.Wrapped(Yellow, "没有勾选任何类型，因此没有可执行的秘典作业。引擎会忽略此筛选而不会停止，" +
                                   "直到你勾选某项或切回自动。");
        }

        // The remaining slots of the book in hand. Clicking one runs it next, ahead of the normal
        // order -- including a kind that is currently unticked, which is the point of the list.
        if (ImGui.TreeNode($"本秘典剩余（{slots.Count}）###bookslots"))
        {
            foreach (var slot in slots)
            {
                var kind = KindLabel(slot.Completion.Kind);
                var enabled = _config.BookWorkMode != BookWorkSelectionMode.Manual
                              || KindAllowed(slot.Completion.Kind);

                if (ImGui.SmallButton($"下次运行##{slot.Id}"))
                    _controller.RunObjectiveNow(slot.Id);
                ImGui.SameLine();
                ImGui.TextColored(enabled ? Grey : Yellow, $"[{kind}]");
                ImGui.SameLine();
                Ui.Wrapped(enabled ? Grey : Yellow, slot.DisplayName);
                if (!enabled)
                    Ui.Tooltip($"{kind} 未勾选，引擎不会自行选择它。" +
                               "「下次运行」仍会执行一次。");
            }

            // Replan() is a no-op while stopped, so a pick made before pressing Start is queued
            // rather than lost. Say so, otherwise the click looks like it did nothing.
            if (_controller.HasForcedObjective && _controller.Current is RelicController.State.Idle or RelicController.State.Stopped)
            {
                Ui.Wrapped(Yellow, "已选定，按下「开始」后执行。");
                ImGui.SameLine();
                if (ImGui.SmallButton("取消##forced"))
                    _controller.ClearForcedObjective();
            }
            ImGui.TreePop();
        }
    }

    private void DrawKindToggle(string label, BookWorkKinds kind, string tooltip)
    {
        var on = (_config.BookWorkKinds & kind) != 0;
        if (ImGui.Checkbox(label, ref on))
        {
            _config.BookWorkKinds = on
                ? _config.BookWorkKinds | kind
                : _config.BookWorkKinds & ~kind;
            _saveConfig();
            _controller.Replan();
        }
        Ui.Tooltip(tooltip);
    }

    private bool KindAllowed(CompletionKind kind) => kind switch
    {
        CompletionKind.MonsterSlot => (_config.BookWorkKinds & BookWorkKinds.Enemies) != 0,
        CompletionKind.LeveSlot => (_config.BookWorkKinds & BookWorkKinds.Leves) != 0,
        CompletionKind.DungeonSlot => (_config.BookWorkKinds & BookWorkKinds.Dungeons) != 0,
        CompletionKind.FateSlot => (_config.BookWorkKinds & BookWorkKinds.Fates) != 0,
        _ => true,
    };

    private static string KindLabel(CompletionKind kind) => kind switch
    {
        CompletionKind.MonsterSlot => "敌人",
        CompletionKind.LeveSlot => "理符",
        CompletionKind.DungeonSlot => "副本",
        CompletionKind.FateSlot => "FATE",
        _ => kind.ToString(),
    };

    // Stage selection: Auto works the lowest incomplete stage (original behaviour);
    // Manual pins work to a user-inserted stage so a passed/farmable stage (Atma,
    // Novus, Nexus, Zeta) can be revisited. Changes apply immediately via Replan.
    private void DrawStageSelection()
    {
        ImGui.TextDisabled("阶段选择");

        var mode = (int)_config.StageMode;
        if (ImGui.RadioButton("自动", ref mode, (int)StageSelectionMode.Auto))
        {
            _config.StageMode = StageSelectionMode.Auto;
            _saveConfig();
            _controller.Replan();
        }
        ImGui.SameLine();
        if (ImGui.RadioButton("手动", ref mode, (int)StageSelectionMode.Manual))
        {
            _config.StageMode = StageSelectionMode.Manual;
            _saveConfig();
            _controller.Replan();
        }

        if (_config.StageMode == StageSelectionMode.Manual)
        {
            // Index maps directly to the RelicStage enum (None=0, Relic=1 .. Complete=8).
            var stage = (int)_config.ManualStage;
            if (ImGui.Combo("阶段", ref stage, RelicStageNames.ComboItems))
            {
                _config.ManualStage = (RelicStage)stage;
                _saveConfig();
                _controller.Replan();
            }
            ImGui.TextColored(Grey, "将作业固定到此阶段，可回到可重复刷取的阶段。");
        }

        DrawBookWorkSelection();

        // Heads-up when Auto has nothing to do because the base weapon is not done yet.
        if (_config.StageMode == StageSelectionMode.Auto && BaseRelicState.ShouldWorkBaseRelic())
            Ui.Wrapped(Grey, "当前处于初始古武阶段：进行 复苏的上古武器。下方的任务地图会显示前置条件、任务环节与材料。");

        // Full ARR relic/zodiac progress matrix + full-container item location window (always reachable).
        if (ImGui.Button("打开总进度与道具存放"))
            _openProgress();
        Ui.Tooltip("查看 10 职业 × 8 阶段古武/黄道总进度、首把/重复阶段任务状态，以及背包/兵装库/鞍囊/雇员/投影台/收藏柜中的道具存放地点（/relic progress）。");

        // The base-relic questmap (A Relic Reborn): prerequisites, the ten parts, and materials,
        // all live-verified. Relevant before/while doing the base relic (equipped stage None or
        // Relic), the same one-stage-ahead pattern the Novus/Braves buttons use.
        var relicStage = GameState.EquippedRelicStage();
        if (relicStage is RelicStage.None or RelicStage.Relic || BaseRelicState.ShouldWorkBaseRelic())
        {
            if (ImGui.Button("打开 复苏的上古武器任务地图"))
                _openQuestmap();
            Ui.Tooltip("复苏的上古武器的前置条件、十个任务环节与材料，均根据你的角色实时校验。");
        }

        // The Novus planner (materia melding route) is relevant from the moment you hold the ANIMUS
        // weapon: Novus is the next stage, so the meld route is worth planning through the WHOLE Animus
        // stage, and it stays relevant while actually melding the Novus. Surface it for both: Manual
        // pinned to Animus/Novus, or an Animus/Novus relic equipped in Auto. (Mirrors the Braves
        // planner below, which shows one stage ahead, on Nexus.) Hidden for base-relic / Atma / Nexus+.
        var planStage = _config.StageMode == StageSelectionMode.Manual
            ? _config.ManualStage
            : GameState.EquippedRelicStage();
        var onNovusStage = planStage is RelicStage.Animus or RelicStage.Novus;
        if (onNovusStage)
        {
            if (ImGui.Button("打开新星规划器"))
                _openNovus();
            Ui.Tooltip("你的背包与雇员中的魔晶石，以及按顺序列出的最省镶嵌路线。");
        }

        // The Braves planner (il125 shopping list) is relevant to a player working the
        // Braves stage: Manual pinned to Braves, or a Nexus weapon equipped in Auto (Nexus
        // complete, Braves is the next stage). It prices every Braves material on the board.
        // Keep the reopen button available across the whole Braves stage: from Nexus-complete
        // (Braves is next) through holding the il125 Braves weapon (EquippedRelicStage()==Braves).
        // The prior version showed it only on Nexus, so once the Braves weapon was equipped the
        // button vanished and a closed planner could not be reopened. Mirrors the Novus button,
        // which includes its own stage; Manual mirrors the same, keyed on the pinned stage.
        var bravesPlanStage = _config.StageMode == StageSelectionMode.Manual
            ? _config.ManualStage
            : GameState.EquippedRelicStage();
        var onBravesStage = bravesPlanStage is RelicStage.Nexus or RelicStage.Braves;
        if (onBravesStage)
        {
            if (ImGui.Button("打开黄道规划器"))
                _openBraves();
            Ui.Tooltip("完整的黄道采购清单，含市场价格、一键购买总价与 Artisan 制作。");
        }
    }

    // vnavmesh status and recovery controls. Shows the build progress when the mesh
    // is (re)building, and offers a manual stop and reload for when navigation gets
    // stuck mid-path.
    private void DrawNavmeshControls()
    {
        var progress = _navmesh.BuildProgress();
        ImGui.TextUnformatted("导航网格：");
        ImGui.SameLine();
        if (progress >= 0f)
            ImGui.ProgressBar(System.Math.Clamp(progress, 0f, 1f), new Vector2(-1, 0), $"构建中 {progress * 100:0}%");
        else if (_navmesh.IsReady())
            ImGui.TextColored(Green, "就绪");
        else
            ImGui.TextColored(Red, "未加载");

        if (ImGui.Button("停止寻路"))
            _navmesh.Stop();
        Ui.Tooltip("立即停止移动。角色卡在半路时使用。");

        ImGui.SameLine();
        if (ImGui.Button("重新加载导航网格"))
            _navmesh.Reload();
        Ui.Tooltip("取消寻路并重新加载本区域的导航网格，可解决大多数卡住的情况。");
    }

    // Persistent Nexus Light readout: shown whenever a Novus relic is equipped, so the
    // 0/2000 gauge is visible while farming regardless of the active objective. This is
    // the in-game Light gauge value, read live from the equipped relic.
    private static void DrawLightTracker()
    {
        if (!GameState.TryGetNexusLight(out var light))
            return;
        var max = GameState.NexusLightMax;
        ImGui.TextUnformatted("镇魂光之力：");
        ImGui.SameLine();
        ImGui.ProgressBar(System.Math.Clamp((float)light / max, 0f, 1f), new Vector2(-1, 0), $"{light} / {max}");
    }

    // Persistent Zeta Mahatma readout: shown whenever a Zodiac Braves weapon is
    // equipped. Overall Mahatma awakened (X/12) plus the current Mahatma's fill (Y/40),
    // read live from the relic. At 12/12 it prompts the one-time Jalzahn finish (which
    // needs the relic unequipped, so it is left to the player).
    private static void DrawMahatmaTracker()
    {
        if (!GameState.TryGetMahatma(out var completed, out var points, out _))
            return;
        var max = GameState.MahatmaCount;
        ImGui.TextUnformatted("圣魂：");
        ImGui.SameLine();
        // "completed" tops out at 11 (the 12th has no next to bank into), so the done state is the
        // last Mahatma sitting full -- use IsZetaFarmComplete and show 12/12 for it.
        var charged = GameState.IsZetaFarmComplete();
        var shown = charged ? max : completed;
        ImGui.ProgressBar(System.Math.Clamp((float)shown / max, 0f, 1f), new Vector2(-1, 0), $"{shown} / {max}");
        if (charged)
        {
            Ui.Wrapped(Green, "12 个圣魂已全部充能：按「开始」可自动前往加尔赞（林场水车）选择「让“黄道武器”觉醒」。");
        }
        else
        {
            ImGui.TextUnformatted("当前：");
            ImGui.SameLine();
            ImGui.ProgressBar(System.Math.Clamp((float)points / GameState.MahatmaPointsMax, 0f, 1f),
                new Vector2(-1, 0), $"{points} / {GameState.MahatmaPointsMax}");
        }
    }

    // The Zenith next-step prompt shown while any finished base relic still awaits the trade:
    // Zenith is the il90 upgrade right after the base 2-star relic and is a pure item gate (no
    // quest to drive selection), so HOLDING the weapon anywhere -- equipped, armoury chest, or
    // bags -- keeps this step shown until it is traded at the Furnace beside Gerolt. Several
    // weapons at the stage are each listed (x2/x3 when duplicated) with the total mist need;
    // "3x each" is only claimed when every pending weapon really costs 3 (the Paladin pair is
    // its own two trades at 2 + 1 mists, see RelicWeaponStages.ZenithMistCost).
    private static void DrawZenithNextStep()
    {
        var pending = BaseRelicState.ZenithPendingWeapons();
        var weapons = BaseRelicState.CountZenithPending(pending);
        var need = BaseRelicState.ZenithMistNeeded(pending);
        var mistId = BaseRelicCatalog.ItemId("萨维奈灵药");
        var have = mistId != 0 ? GameState.InventoryCount(mistId) : 0;
        ImGui.TextColored(Yellow, weapons > 1
            ? $"下一步（天极）：{weapons} 把武器可交付（{have} / {need} 个萨维奈灵药）"
            : $"下一步（天极）：交付 {(need > 0 ? need : 3)} 个萨维奈灵药（持有 {have}）");
        if (pending.Count > 0)
            Ui.Tooltip($"待交付至 冶炼炉：{BaseRelicState.DescribeZenithPending(pending)}。\n装备中或放在军械库都算。");
        ImGui.TextColored(Grey, have >= need && need > 0
            ? "「开始」会直接前往 盖罗尔特（林场水车，黑衣森林北部林区）旁的 冶炼炉 并交付。"
            : "「开始」会从 奥里亚娜（丧灵钟，每个 20 诗学）购买萨维奈灵药，然后在 盖罗尔特（林场水车）旁的 冶炼炉 交付。");
    }

    // "复苏的上古武器" part 2: the class weapon plus its two Grade III materia. Shown while the
    // live relic-quest sequence is still short of the hand-over (see ClassWeaponSteps.IsWindow),
    // so it appears as soon as the line is underway and disappears once Gerolt has the melded
    // weapon and the Chimera becomes the active step.
    private void DrawClassWeaponNextStep()
    {
        var job = BaseRelicState.ActiveRelicJob();
        if (job == RelicJob.None)
            return;
        if (!Data.ClassWeaponSteps.IsWindow(BaseRelicState.RelicQuestSequenceFor(job)))
            return;

        ClassWeaponPanel.Draw(job, _artisanLists,
            "下一步（复苏的上古武器）：镶嵌好的职业武器", "main");
        ImGui.TextColored(Grey, "镶嵌好后交给 盖罗尔特（林场水车）；「开始」会执行交付及随后的奇美拉。");
    }

    // The Animus next-step prompt shown when the Atma weapon is equipped with no book yet: buy the
    // first Trials of the Braves book from G'Jusana. Relicable auto-buys it on Start (this is the
    // guidance shown while idle).
    private static void DrawFirstBookNextStep()
    {
        ImGui.TextColored(Yellow, "下一步（魂灵）：购买你的第一本黄道文书 秘典");
        ImGui.TextColored(Grey, "在 G'Jusana（罗薇娜的商会，摩杜纳；100 诗学）处购买。「开始」会自动完成。");
    }

    // Hover text for "Skip Step": what it does, how long it lasts, and -- the part that matters when
    // the quest in front of you says something different -- the numbers the engine actually read to
    // decide this step is still owed, so the disagreement can be seen instead of argued with.
    private static string SkipStepTooltip(RelicObjective obj, StepData step)
    {
        // The quest is per step (an accept objective is a sweep of every takeable quest), with the
        // objective's headline quest as the single-quest fallback.
        var quest = step.BravesQuest.Length > 0 ? step.BravesQuest : obj.BravesQuest;
        var id = Data.BravesData.MaterialQuestId(quest);
        var seq = GameState.QuestSequence(id);

        var accept = step.Type == StepType.AcceptBravesQuest;
        var what = accept
            ? $"不再尝试接受「{quest}」，继续行程的其余部分。\n" +
              "该任务在本次会话中会一直被跳过；本次行程的其他停靠点仍会执行。"
            : $"不再向 NPC 报告「{quest}」，继续执行剩余流程。\n" +
              $"只跳过本次报告（该任务位于步骤 {seq}）；任务推进后，下一次" +
              "会正常执行。";

        var why = accept
            ? "序号 0 会被判定为「未持有」——这些任务可重复完成，所以已完成的任务" +
              "看起来和从未接取过完全一样。"
            : "只有当你持有该步骤要求的全部物品时，报告才会推进任务，包括" +
              "引擎不会去刷的商店购买/制作/军票物品——详见 /relic braves。";

        return what + "\n停止/开始后仍保持跳过；重载插件可取消跳过。\n\n" +
               $"Relicable 读取到：任务 ID {id}，实时序号 {seq}，" +
               $"已完成 {(GameState.IsQuestComplete(id) ? "是" : "否")}，" +
               $"奖励已入账 {(Data.BravesData.QuestDelivered(quest) ? "是" : "否")}。\n" + why;
    }

    private void DrawObjectiveProgress(RelicObjective obj)
    {
        var c = obj.Completion;
        switch (c.Kind)
        {
            case CompletionKind.MonsterSlot:
                Bar(GameState.MonsterProgress(c.Slot), c.Threshold, "击杀");
                break;
            case CompletionKind.ItemCount:
                Bar(GameState.InventoryCount(c.ItemId), c.Threshold, "个");
                break;
            case CompletionKind.KeyItemCount:
                Bar(GameState.KeyItemCount(c.ItemId), c.Threshold, "个");
                break;
            case CompletionKind.AlexandriteCount:
                Bar(GameState.InventoryCount(Data.NovusData.AlexandriteItemId),
                    _config.AlexandriteTarget, "星光变石");
                break;
            case CompletionKind.DungeonSlot:
                Done(GameState.IsDungeonComplete(c.Slot));
                break;
            case CompletionKind.FateSlot:
                Done(GameState.IsFateComplete(c.Slot));
                break;
            case CompletionKind.LeveSlot:
                Done(GameState.IsLeveComplete(c.Slot));
                break;
            case CompletionKind.RelicItem:
                Done(GameState.EquippedRelicItemId() == c.ExpectedRelicItemId);
                break;
            case CompletionKind.LightGauge:
                if (GameState.TryGetNexusLight(out _))
                    ImGui.TextColored(Grey, $"正在刷光之力至 {GameState.NexusLightMax}（满后自动停止）。");
                else
                    ImGui.TextColored(Grey, "装备你的新星古武以追踪并刷取光之力。");
                break;
            case CompletionKind.AtmaUpgraded:
                ImGui.TextColored(Grey,
                    $"在 加尔赞（林场水车）进行魂晶强化：{GameState.AtmaCollectedCount()}/12 个魂晶 + 已装备的天极武器。");
                Done(GameState.EquippedRelicStage() >= RelicStage.Atma);
                break;
            case CompletionKind.SphereScrollFull:
            {
                // The scroll's own infused counter (recorded whenever its window is open), which is
                // also what decides when the run moves on to the enhancement at Jalzahn.
                var (infused, cap) = Novus.NovusScrollState.Progress(_config);
                if (cap > 0 && infused > 0)
                    Bar(infused, cap, "已注入");
                else
                    ImGui.TextColored(Grey, "打开一次天球书卷的窗口，以便读取其注入计数。");
                break;
            }
            case CompletionKind.BravesMaterialsFetched:
                // Deliberately static text: the live answer means recomputing the whole Braves plan,
                // and this runs every frame the window is open.
                ImGui.TextColored(Grey, "正在前往召唤铃取出雇员持有的任务材料。");
                break;
            case CompletionKind.BravesQuestAccepted:
            {
                // An accept objective is a SWEEP: one step per quest still to take, so count them
                // rather than reading the objective's headline quest, which would show "complete"
                // while the trip still had givers to visit.
                var want = 0;
                var have = 0;
                foreach (var s in obj.Steps)
                {
                    if (s.Type != StepType.AcceptBravesQuest || s.BravesQuest.Length == 0)
                        continue;
                    want++;
                    if (Steps.BravesAcceptExecutor.IsInHand(s.BravesQuest))
                        have++;
                }
                if (want > 1)
                    Bar(have, want, "已接受任务");
                else
                    Done(Steps.BravesAcceptExecutor.IsInHand(
                        want == 1 ? obj.Steps[0].BravesQuest : obj.BravesQuest));
                break;
            }
            case CompletionKind.NovusUpgraded:
                ImGui.TextColored(Grey,
                    "在 加尔赞（林场水车）进行魂灵强化：充满的天球书卷 + 已卸下的魂灵武器。");
                Done(GameState.EquippedRelicStage() >= RelicStage.Novus);
                break;
            case CompletionKind.NexusSoulglazed:
                ImGui.TextColored(Grey,
                    "在 加尔赞（林场水车）自动处理「注入武器的灵魂」与「将“上古武器·新星”绝灵化」（骑士会自动处理剑与盾）。");
                Done(Steps.NexusSoulglazeGate.IsComplete());
                break;
            case CompletionKind.NexusUpgraded:
                ImGui.TextColored(Grey,
                    "在 加尔赞（林场水车）选择「强化“上古武器·新星”」：光之力 2000/2000 + 已卸下的新星武器。");
                Done(GameState.HeldRelicPieceCount(RelicStage.Nexus) >=
                     (BaseRelic.BaseRelicState.ActiveRelicJob() == Model.RelicJob.Paladin ? 2 : 1));
                break;
            case CompletionKind.StageQuestDone:
                ImGui.TextColored(Grey, $"自动推进一次性阶段任务（ID {c.QuestId}）。");
                Done(c.QuestId != 0
                     && (GameState.IsQuestComplete(c.QuestId)
                         || (c.StopAtSequence > 0 && GameState.QuestSequence(c.QuestId) >= c.StopAtSequence)));
                break;
            case CompletionKind.BravesUpgraded:
                ImGui.TextColored(Grey,
                    "在 加尔赞（林场水车）选择「再铸“黄道武器”」：4 项材料任务奖励 + 已卸下的镇魂武器。");
                Done(GameState.HeldRelicPieceCount(RelicStage.Braves) >=
                     (BaseRelic.BaseRelicState.ActiveRelicJob() == Model.RelicJob.Paladin ? 2 : 1));
                break;
            case CompletionKind.ZetaUpgraded:
                ImGui.TextColored(Grey,
                    "在 加尔赞（林场水车）选择「让“黄道武器”觉醒」：12 个满充能圣魂 + 已卸下的黄道武器。");
                Done(GameState.HeldRelicPieceCount(RelicStage.Zeta) >=
                     (BaseRelic.BaseRelicState.ActiveRelicJob() == Model.RelicJob.Paladin ? 2 : 1));
                break;
            case CompletionKind.MahatmaGauge:
                if (GameState.IsZetaFarmComplete())
                    ImGui.TextColored(Grey, "12 个圣魂已全部充能；即将前往 加尔赞 完成本我觉醒。");
                else if (GameState.TryGetMahatma(out var doneMahatma, out _, out _))
                    ImGui.TextColored(Grey, $"正在为圣魂充能（{doneMahatma}/{GameState.MahatmaCount}）；在 雷蒙 处附加，通过 AutoDuty 刷取。");
                else
                    ImGui.TextColored(Grey, "装备你的黄道武器以为圣魂充能。");
                break;
            case CompletionKind.AllStepsDone:
                ImGui.TextDisabled("逐步执行（没有单一的进度条）。");
                break;
            default:
                break;
        }
    }

    private static void Bar(int current, int threshold, string unit)
    {
        var max = threshold <= 0 ? 1 : threshold;
        ImGui.ProgressBar(System.Math.Clamp((float)current / max, 0f, 1f),
            new Vector2(-1, 0), $"{current} / {max} {unit}");
    }

    private static void Done(bool done)
        => ImGui.ProgressBar(done ? 1f : 0f, new Vector2(-1, 0), done ? "完成" : "进行中");
}
