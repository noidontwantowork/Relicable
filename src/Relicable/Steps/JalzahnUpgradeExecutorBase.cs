using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;
using Relicable.Steps.Combat;
using Relicable.Steps.Interaction;

namespace Relicable.Steps;

// Shared driver for a relic upgrade performed at Jalzahn (Hyrstmill, North Shroud, reached
// from Fallgourd Float). Flow: (wait out a farm duty if still bound) -> optional OnBeforeTrip
// prep (the Atma flow unequips the Zenith weapon so it appears in the turn-in list) -> teleport
// to Fallgourd Float -> approach Jalzahn -> interact -> drive his menu chain by needles, then a
// weapon pick, then sub needles -> complete when IsUpgraded holds. Concrete upgrades: Zenith ->
// Atma (AtmaUpgradeExecutor) and Novus -> Nexus (NexusUpgradeExecutor) share this NPC and trip
// and differ only in needles, target tier, weapon-picking, completion, and prep hooks.
//
// SEAM: Jalzahn's exact submenu wording/structure is not exposed by any offline data source, so
// the menus are driven by case-insensitive needles in both list addons via ECommons' AddonMaster
// (correct entry index, prompt-safe), each distinct open menu is logged once (LogOpenMenus), the
// picks are throttled (MenuActionCooldownMs) and a stuck menu fails after MenuStuckMs. If the
// upgrade does not register the step FAILS (it never false-completes), so a wrong needle stalls
// safely with guidance.
public abstract class JalzahnUpgradeExecutorBase : ITaskExecutor, IPreconditionFailure, IManualStop
{
    // Grace after the Jalzahn conversation ends for the upgrade to register before failing.
    private const long UpgradeRegisterGraceMs = 4000;
    // Grace to equip a just-obtained weapon (the traded Atma weapon lands unequipped) before failing,
    // so a weapon that can never be equipped cannot hang the step forever (matches EnsureRelicEquipped).
    private const long EquipGraceMs = 5000;
    // Min gap between menu picks. A list addon re-fired every frame can double-select into the next
    // menu or close it before it settles (the same discipline as BuyRelicBookExecutor).
    private const long MenuActionCooldownMs = 500;
    // Fail if a single Jalzahn menu stays open this long without advancing (our pick did not match).
    private const long MenuStuckMs = 10000;
    // 换装前置条件（脱离战斗/下坐骑/落地站稳）最多等这么久；超时按"前置条件失败"处理，
    // 不让控制器把它当成加尔赞拒绝。
    private const long PrepareTimeoutMs = 30000;

    public abstract StepType Handles { get; }

    // The tier the weapon reaches when this upgrade succeeds (default completion uses it).
    protected abstract RelicStage TargetStage { get; }

    // Stage-2 needles: an upgrade action inside Jalzahn's branch, tried AFTER the main-menu needle
    // and the weapon pick (so a broad word cannot collide with a sibling service line on the main
    // menu). The Atma flow leaves this empty for exactly that reason ("atma" would match "Relic
    // Weapon Atma Enhancement"); the Nexus flow uses light/nexus needles that match no sibling.
    protected abstract string[] SubMenuNeedles { get; }

    // Stage-1 needles: the branch on Jalzahn's main menu that opens this upgrade's flow. Full
    // phrases so a needle cannot also match a sibling branch's submenu header.
    protected abstract string[] MainMenuNeedles { get; }

    // Log prefix for the menu capture, e.g. "Nexus upgrade (加尔赞)".
    protected abstract string FlowLabel { get; }

    // Guidance logged when Jalzahn's dialogue ends without the weapon upgrading.
    protected abstract string RegisterFailGuidance { get; }

    // ---- Overridable hooks (defaults keep the Nexus flow unchanged) ----

    // Completion predicate. Default: the equipped weapon reached the target tier.
    protected virtual bool IsUpgraded(ExecutionContext ctx) => GameState.EquippedRelicStage() >= TargetStage;

    // A chance at Start to finish immediately without travelling (return true -> go straight to
    // Done). The Atma flow uses it to equip an Atma weapon that is already held (the trade already
    // happened, or a re-select) -- which must run BEFORE BlockedReason, since the consumed atmas
    // would otherwise trip the <12 block. Default: never.
    protected virtual bool TryFinishEarly(ExecutionContext ctx) => false;

    // The weapon name to select in a turn-in / weapon picker. Default: the equipped main-hand name
    // (the Nexus weapon stays equipped). The Atma flow overrides it to the held Zenith weapon name
    // (it is turned in unequipped).
    protected virtual string WeaponMenuName(ExecutionContext ctx) => GameState.EquippedMainHandName();

    // ---- 多件套（骑士）交付的共用钩子 ----
    //
    // TurnInStage = 交付进 NPC 的武器属于哪个阶段；null 表示这个升级不交还武器（Nexus 的
    // 绝灵化保持武器在手上）。三个交还流程（天极/魂灵/新星）各自重写它。
    protected virtual RelicStage? TurnInStage => null;

    // 该 item 是否属于本次要交付的那一组。默认按 TurnInStage；天极强化重写为 IsZenithWeapon。
    protected virtual bool IsTurnInPiece(uint itemId)
    {
        if (TurnInStage is not { } stage || GameState.StageOfItem(itemId) != stage)
            return false;
        var job = BaseRelicState.ActiveRelicJob();
        return job == RelicJob.None || RelicWeaponStages.JobOf(itemId) == job;
    }

    // 优先交付的 id（例如骑士记录的那把）。默认 0 = 主手优先。
    protected virtual uint PreferredTurnInId(ExecutionContext ctx) => 0;

    // 武器离手期间 RelicStageMemo 记录的阶段。
    protected virtual RelicStage TurnInMemoStage => TurnInStage ?? RelicStage.None;

    // One-time prep after the blocked check, before the trip: pick the next turn-in piece, unequip
    // it (and the Paladin's second piece), and move armoury pieces into the bags so Jalzahn lists
    // them. No-op when this upgrade does not turn in a weapon.
    protected virtual void OnBeforeTrip(ExecutionContext ctx)
    {
        if (TurnInStage is null)
            return;
        if (MultiPieceRelic.FindNextPiece(ctx, IsTurnInPiece, PreferredTurnInId(ctx)) is not { } piece)
            return;

        _menuWeaponName = GameState.ItemName(piece.ItemId);
        _prepWeaponId = piece.ItemId;
        RelicStageMemo.Note(TurnInMemoStage);
        if (MultiPieceRelic.UnequipAll(ctx, IsTurnInPiece, out var unequipped))
            _unequipped = true;
    }

    // Runs each Interact tick before the NPC tick. Return true when it did work that should re-check
    // completion next tick (the Atma flow equips a just-traded Atma weapon here). Default: no-op.
    protected virtual bool OnInteractTick(ExecutionContext ctx) => false;

    // Cleanup on Stop (the Atma flow re-equips the Zenith if it unequipped and aborted). Default: none.
    protected virtual void OnStop(ExecutionContext ctx) { }

    // Per-run reset of subclass-owned fields (the base Start resets only its own). Called at the very
    // top of Start so a reused singleton executor never carries derived state across runs. Default: none.
    protected virtual void OnReset() { }

    // True when the subclass must unequip its relic before travelling (Jalzahn only lists UNEQUIPPED
    // weapons). The base then runs Phase.Prepare first: wait until the game allows a gear change,
    // issue the unequip, and verify the slot actually changed. This is what prevents the reported
    // "FATE just ended, still in combat, gear write silently refused" failure.
    protected virtual bool NeedsPreparation => TurnInStage is not null;

    // True once the preparation has actually taken effect (the turn-in weapon left the hands).
    protected virtual bool PreparationComplete(ExecutionContext ctx)
        => TurnInStage is null || (_prepWeaponId != 0 && MultiPieceRelic.HandsFree(IsTurnInPiece));

    // 骑士的古武是两件套，需要在同一 NPC 处连续交付两次；其它职业不受影响。
    protected virtual bool NeedsRepeatTurnIns => MultiPieceRelic.IsPaladin && TurnInStage is not null;

    // 一次菜单对话结束后调用：若上一件确实升级成功、且还有下一件要交付，就设置好下一件的
    // 名称/卸装并返回 true，基类会直接重新打开 NPC 菜单（不再传送）。
    protected virtual bool TryAdvanceToNextTurnIn(ExecutionContext ctx)
    {
        if (!NeedsRepeatTurnIns)
            return false;
        if (!MultiPieceRelic.AllTurnedIn(IsTurnInPiece, _prepWeaponId))
            return false;
        if (MultiPieceRelic.FindNextPiece(ctx, IsTurnInPiece, PreferredTurnInId(ctx)) is not { } next)
            return false;

        _menuWeaponName = GameState.ItemName(next.ItemId);
        _prepWeaponId = next.ItemId;
        RelicStageMemo.Note(TurnInMemoStage);
        if (MultiPieceRelic.UnequipAll(ctx, IsTurnInPiece, out var unequipped))
            _unequipped = true;
        DebugLog.Info($"{FlowLabel}: 继续处理下一件 '{_menuWeaponName}' ({next.ItemId})。");
        return true;
    }

    public bool PreconditionFailed => _preconditionFailed;

    // Set when the configured gate stops this run at Jalzahn. The controller surfaces it as the
    // ManualStop reason; Start/Stop keep the unequipped turn-in state so a manual hand-in works.
    public string ManualStopReason { get; private set; } = string.Empty;

    // Non-null blocks the step at Start: a prerequisite is unmet (e.g. fewer than 12 atmas, or the
    // unlock quest is not complete). The step then fails once with this guidance.
    protected virtual string? BlockedReason(ExecutionContext ctx) => null;

    private enum Phase { Prepare, WaitExit, Teleport, Interact, Equipping, Done, Blocked }

    private readonly AetheryteTeleportExecutor _teleport = new();
    private readonly NpcInteractor _npc = new();
    private readonly RequestHandOverDriver _handOver = new();

    private Phase _phase;
    private StepData? _teleStep;
    private long _doneDeadline;
    private long _equipDeadline;
    private long _lastMenuAction;
    private long _menuSince;
    private string _lastMenuSig = string.Empty;
    private string _blockedReason = string.Empty;
    private string _lastPickSig = string.Empty;
    private long _lastPickAt;
    private bool _rawRetried;
    // Last time the RelicSphereUpgrade "开始强化" button was clicked (0 = window not up). Guarded
    // so a window that lingers a frame cannot be clicked twice.
    private long _sphereClickAt;
    // 交付进 NPC 的那件武器的名字/id，以及"我们把它从手上卸下过"的标记。多件套（骑士）
    // 会连续用同一组字段处理两件，所以放在基类里。
    protected string _menuWeaponName = string.Empty;
    protected bool _unequipped;
    protected uint _prepWeaponId;
    private long _prepareStartedAt;
    private long _lastPrepareAttempt;
    private long _lastPrepareLog;
    private long _prepareReadySince;
    private bool _preconditionFailed;
    private bool _pausedForManual;
    private long _waypointSince;
    private bool _waypointDone;
    // The unequip reads as "hands free" on the CLIENT immediately, but the server can still treat
    // the weapon as equipped for a moment; talking to Jalzahn inside that window makes him say
    // "你好像装备着上古武器…" and refuse. Hold this long after the hands first read free.
    private const long PrepareSettleMs = 1500;

    public void Start(StepData step, ExecutionContext ctx)
    {
        _menuWeaponName = string.Empty;
        _unequipped = false;
        _prepWeaponId = 0;
        _handOver.Reset();
        OnReset();
        _teleStep = null;
        _doneDeadline = 0;
        _equipDeadline = 0;
        _lastMenuAction = 0;
        _menuSince = 0;
        _lastMenuSig = string.Empty;
        _blockedReason = string.Empty;
        _preconditionFailed = false;
        _pausedForManual = false;
        ManualStopReason = string.Empty;
        _waypointSince = 0;
        _waypointDone = false;

        // Already at/past the target tier (a re-select after the upgrade, or done manually).
        if (IsUpgraded(ctx))
        {
            _phase = Phase.Done;
            return;
        }

        // The result may be held but not yet equipped (trade already done) -> equip it (bounded),
        // no trip. Runs before BlockedReason on purpose (the consumed atmas would trip <12).
        if (TryFinishEarly(ctx))
        {
            _phase = Phase.Equipping;
            _equipDeadline = Environment.TickCount64 + EquipGraceMs;
            return;
        }

        var blocked = BlockedReason(ctx);
        if (blocked != null)
        {
            _blockedReason = blocked;
            _phase = Phase.Blocked;
            return;
        }

        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Enable();

        if (NeedsPreparation)
        {
            // 副本里不能传送，也不要在这里空等 30s 的换装窗口；先等出本，再准备。
            if (BoundByDuty())
            {
                _phase = Phase.WaitExit;
                return;
            }
            _prepareStartedAt = Environment.TickCount64;
            _lastPrepareAttempt = 0;
            _lastPrepareLog = 0;
            _prepareReadySince = 0;
            _phase = Phase.Prepare;
            return;
        }

        OnBeforeTrip(ctx);

        // Coming straight off a farm duty the player can still be bound by the instance (the
        // duty-complete / eject window); teleport is blocked there, so wait for the overworld.
        _phase = BoundByDuty() ? Phase.WaitExit : StartTrip(ctx);
    }

    private Phase StartTrip(ExecutionContext ctx)
    {
        if (NexusData.FallgourdAetheryte != 0)
        {
            _teleStep = new StepData { Type = StepType.AetheryteTeleport, AetheryteId = NexusData.FallgourdAetheryte };
            _teleport.Start(_teleStep, ctx);
            return Phase.Teleport;
        }
        _npc.Reset();
        return Phase.Interact;
    }

    private static bool NearJalzahn()
    {
        var me = Plugin.ObjectTable.LocalPlayer?.Position;
        if (me is not { } p)
            return false;
        foreach (var o in Plugin.ObjectTable)
            if (o.BaseId == NexusData.JalzahnNpcId)
                return Vector3.Distance(p, o.Position) <= 6f;
        return false;
    }

    // Still inside a duty instance (any of the three bound-by-duty flags) -> teleport is blocked.
    private static bool BoundByDuty()
        => Plugin.Condition[ConditionFlag.BoundByDuty]
           || Plugin.Condition[ConditionFlag.BoundByDuty56]
           || Plugin.Condition[ConditionFlag.BoundByDuty95];

    public ExecutorStatus Update(StepData step, ExecutionContext ctx)
    {
        // Authoritative completion (any job).
        if (IsUpgraded(ctx))
            return ExecutorStatus.Complete;

        switch (_phase)
        {
            case Phase.Blocked:
                DebugLog.Warn($"{FlowLabel}: {_blockedReason}");
                return ExecutorStatus.Failed;

            case Phase.Prepare:
                if (PreparationComplete(ctx))
                {
                    // The client reports "hands free" immediately, but the SERVER may still treat the
                    // weapon as equipped for a moment. Talking to Jalzahn inside that window makes him
                    // say "你好像装备着上古武器…" and refuse. Hold a short settle so the replacement
                    // is real before the dialogue starts.
                    if (_prepareReadySince == 0)
                    {
                        _prepareReadySince = Environment.TickCount64;
                        DebugLog.Info($"{FlowLabel}: 换装已完成，等待服务器同步后再对话。");
                        return ExecutorStatus.InProgress;
                    }
                    if (Environment.TickCount64 - _prepareReadySince < PrepareSettleMs)
                        return ExecutorStatus.InProgress;

                    DebugLog.Info($"{FlowLabel}: 换装前置条件已满足，开始前往目的地。");
                    _phase = BoundByDuty() ? Phase.WaitExit : StartTrip(ctx);
                    return ExecutorStatus.InProgress;
                }
                _prepareReadySince = 0;

                // 不能骑在坐骑上换装：先落地/下坐骑。EnsureGrounded 会自己找合法落点，
                // 找不到就明确失败，而不是反复按 23。
                if (!Combat.Mount.IsGrounded())
                {
                    var landing = Combat.Mount.EnsureGrounded(
                        ctx, Plugin.ObjectTable.LocalPlayer?.Position ?? default, out _);
                    if (landing == GroundingResult.Unreachable)
                    {
                        _preconditionFailed = true;
                        DebugLog.Warn($"{FlowLabel}: 无法落地，因此无法更换装备（{ctx.Landing.Reason}）。" +
                                      "请手动下坐骑并脱离战斗后 /relic start。");
                        return ExecutorStatus.Failed;
                    }
                    return ExecutorStatus.InProgress;
                }

                if (Combat.Mount.CanChangeEquipment(ctx, out var why))
                {
                    if (Environment.TickCount64 - _lastPrepareAttempt >= 1000)
                    {
                        _lastPrepareAttempt = Environment.TickCount64;
                        OnBeforeTrip(ctx);
                    }
                }
                else if (Environment.TickCount64 - _lastPrepareLog > 3000)
                {
                    _lastPrepareLog = Environment.TickCount64;
                    DebugLog.Info($"{FlowLabel}: 等待换装条件（{why}）...");
                }

                if (Environment.TickCount64 - _prepareStartedAt > PrepareTimeoutMs)
                {
                    _preconditionFailed = true;
                    DebugLog.Warn($"{FlowLabel}: 无法更换装备（{why}），已等待 {PrepareTimeoutMs / 1000}s。" +
                                  "角色可能仍在战斗/坐骑/下落状态，或没有可替换的武器。" +
                                  "请手动处理后 /relic start；不要把它当成加尔赞拒绝。");
                    return ExecutorStatus.Failed;
                }
                return ExecutorStatus.InProgress;

            case Phase.WaitExit:
                if (BoundByDuty())
                    return ExecutorStatus.InProgress;
                if (NeedsPreparation)
                {
                    _prepareStartedAt = Environment.TickCount64;
                    _lastPrepareAttempt = 0;
                    _lastPrepareLog = 0;
                    _phase = Phase.Prepare;
                    return ExecutorStatus.InProgress;
                }
                _phase = StartTrip(ctx);
                return ExecutorStatus.InProgress;

            case Phase.Teleport:
                var t = _teleport.Update(_teleStep!, ctx);
                if (t == ExecutorStatus.Failed)
                    return ExecutorStatus.Failed;
                if (t == ExecutorStatus.Complete)
                {
                    _teleport.Stop(ctx);
                    // The teleport's pre-cast dismount left a landing session; clear it or the
                    // post-arrival travel cannot mount/fly (the reported "walked after teleport").
                    ctx.Landing.Reset();
                    _npc.Reset();
                    _phase = Phase.Interact;
                }
                return ExecutorStatus.InProgress;

            case Phase.Equipping:
                // A just-obtained weapon (the traded Atma weapon lands unequipped) is being equipped;
                // the top-of-Update IsUpgraded check completes the step the instant it lands. Keep
                // retrying, but bound it so a weapon that can never be equipped fails with guidance
                // instead of hanging InProgress forever.
                OnInteractTick(ctx);
                if (Environment.TickCount64 > _equipDeadline)
                {
                    DebugLog.Warn($"{FlowLabel}: {RegisterFailGuidance}");
                    return ExecutorStatus.Failed;
                }
                return ExecutorStatus.InProgress;

            case Phase.Interact:
                // Two-stage approach: reach the ramp/stairs base first, then let NpcInteractor climb
                // to the live Jalzahn. Skipped when already at the NPC (within 6y).
                if (!_waypointDone && !NearJalzahn())
                {
                    var wp = NexusData.JalzahnWaypoint;
                    var me = Plugin.ObjectTable.LocalPlayer?.Position;
                    var atWp = me is { } q
                        && Vector2.Distance(new Vector2(q.X, q.Z), new Vector2(wp.X, wp.Z)) <= 2.5f;
                    if (!atWp)
                    {
                        if (_waypointSince == 0)
                            _waypointSince = Environment.TickCount64;
                        if (Environment.TickCount64 - _waypointSince < 60_000)
                        {
                            // Same travel rules as everything else: mount, then fly when the leg and
                            // the zone allow it; walk otherwise.
                            if (me is { } m)
                            {
                                var leg = Vector3.Distance(m, wp);
                                Mount.EnsureMounted(ctx, leg);
                                ctx.Navmesh.MoveCloseTo(wp, Flight.ShouldFly(ctx, leg), 2f);
                            }
                            else
                            {
                                ctx.Navmesh.MoveCloseTo(wp, false, 2f);
                            }
                            return ExecutorStatus.InProgress;
                        }
                    }
                    _waypointDone = true;
                    ctx.Navmesh.Stop();
                }

                // First: any post-trade adjustment (the Atma flow equips the freshly-traded weapon).
                // If it did work, hand off to the bounded Equipping phase so completion is the equipped
                // tier (not the mere fact a weapon was found), and it cannot hang.
                if (OnInteractTick(ctx))
                {
                    _phase = Phase.Equipping;
                    _equipDeadline = Environment.TickCount64 + EquipGraceMs;
                    return ExecutorStatus.InProgress;
                }

                var p = _npc.Tick(
                    NexusData.JalzahnNpcId,
                    NexusData.JalzahnPosition,
                    ctx,
                    pauseBeforeInteract: dataId => JalzahnInteractionGate.PauseBeforeInteract(dataId, ctx));
                if (p == InteractionPhase.Paused)
                {
                    _pausedForManual = true;
                    ManualStopReason = _npc.PauseReason;
                    DebugLog.Info($"{FlowLabel}: {ManualStopReason}");
                    return ExecutorStatus.ManualStop;
                }
                if (p == InteractionPhase.Failed)
                {
                    // 附近没有合法落点也是前置条件失败：不要让控制器把它当成加尔赞拒绝。
                    if (!string.IsNullOrEmpty(_npc.FailureReason))
                        _preconditionFailed = true;
                    return ExecutorStatus.Failed;
                }

                // Auto-drive Request (including normal-item slot filling via ContextIconMenu /
                // ContextMenu), SelectOk, and JournalResult before menu list picks.
                if (RequestHandOverDriver.IsTurnInWindowOpen() || DialogueMenu.IsOpen("SelectOk"))
                {
                    _handOver.Tick(FlowLabel, allowAccept: false, allowComplete: true, allowYesNo: true);
                    if (!_handOver.AppearsMissingItems)
                        _menuSince = Environment.TickCount64;
                    _doneDeadline = 0;
                    return ExecutorStatus.InProgress;
                }

                // Drive the menu chain whenever a list menu is open, even if the interactor reports the
                // conversation "done": the upgrade sub-menu can linger as a SelectString after the NPC
                // event ends (as Remon's Mahatma sign picker does), so gating on InDialogue would skip it.
                if (DialogueMenu.AnyOpen())
                {
                    // Log each DISTINCT menu once as the flow advances, so the real wording is captured.
                    var sig = DialogueMenu.OpenSignature();
                    if (sig.Length > 0 && sig != _lastMenuSig)
                    {
                        DialogueMenu.LogOpenMenus(FlowLabel);
                        _lastMenuSig = sig;
                        _menuSince = Environment.TickCount64; // the menu advanced; restart the stuck timer
                        _lastPickAt = 0;
                        _lastPickSig = string.Empty;
                        _rawRetried = false;
                    }

                    // Stuck detector: the SAME menu open (sig unchanged) this long while we keep picking
                    // means our option did not advance it -- fail so the logged menu can be wired, rather
                    // than looping until the generic 60s interaction timeout with worse guidance.
                    if (_menuSince != 0 && Environment.TickCount64 - _menuSince > MenuStuckMs)
                    {
                        DebugLog.Warn($"{FlowLabel}: stuck on the same menu for {MenuStuckMs / 1000}s without it " +
                                      $"advancing. {RegisterFailGuidance}");
                        return ExecutorStatus.Failed;
                    }

                    // Throttle the picks so a list addon is not re-fired every frame.
                    if (Environment.TickCount64 - _lastMenuAction >= MenuActionCooldownMs)
                    {
                        _lastMenuAction = Environment.TickCount64;

                        // A confirm/hand-over already open must be answered. Re-selecting the list
                        // underneath it (the old unconditional TrySelectUpgrade) resets the prompt
                        // and is how the Jalzahn turn-in Yes/No sat open until the game timed out.
                        if (DialogueMenu.IsOpen("SelectYesno"))
                        {
                            DebugLog.Info($"{FlowLabel}: confirming '{DialogueMenu.YesNoText()}'");
                            if (!DialogueMenu.ConfirmYes())
                                DebugLog.Warn($"{FlowLabel}: could not click Yes on SelectYesno");
                        }
                        else if (DialogueMenu.IsOpen("Request"))
                        {
                            if (DialogueMenu.HandOverRequest())
                                DebugLog.Info($"{FlowLabel}: clicked Hand Over on Request");
                        }
                        else if (DialogueMenu.IsOpen("RelicSphereUpgrade"))
                        {
                            // The weapon pick opens Jalzahn's enhancement PREVIEW ("开始强化" /
                            // "取消"). Nothing on the menus advances it and it is not a list
                            // addon, so the old flow just sat there until the conversation
                            // "ended" -- the reported stuck RelicSphereUpgrade window.
                            if (_sphereClickAt == 0 || Environment.TickCount64 - _sphereClickAt > 1500)
                            {
                                _sphereClickAt = Environment.TickCount64;
                                if (DialogueMenu.ConfirmSphereUpgrade())
                                    DebugLog.Info($"{FlowLabel}: clicked 开始强化 on RelicSphereUpgrade.");
                                else
                                    DebugLog.Warn($"{FlowLabel}: RelicSphereUpgrade is open but the " +
                                                  "开始强化 button is not clickable.");
                            }
                        }
                        else if (DialogueMenu.ClickTalkIfIdle())
                        {
                            // A multi-page result speech ("看，这就是…神圣盾·镇魂！"). The Talk addon's
                            // name never changes, so refresh the stuck timer instead of letting it
                            // fail the step 10s into a perfectly normal conversation.
                            _menuSince = Environment.TickCount64;
                        }
                        else
                        {
                            _sphereClickAt = 0;
                            if (TrySelectUpgrade(ctx))
                            {
                                _lastPickSig = sig;
                                _lastPickAt = Environment.TickCount64;
                                _rawRetried = false;
                            }
                            DialogueMenu.ConfirmYes();
                        }

                        // The normal (AddonMaster entry-index) pick did not advance the SAME menu
                        // after 1.5s. On some CN list addons Jalzahn's weapon picker ignores that
                        // callback, so retry once with the raw string ordinal before failing.
                        if (_lastPickAt != 0 && sig == _lastPickSig && !_rawRetried
                            && Environment.TickCount64 - _lastPickAt > 1500)
                        {
                            _rawRetried = true;
                            DebugLog.Warn($"{FlowLabel}: menu did not advance after the normal pick; " +
                                          "retrying with the raw string ordinal.");
                            TrySelectUpgradeRaw(ctx);
                            _lastPickAt = Environment.TickCount64;
                        }
                    }
                    _doneDeadline = 0; // a menu is still up; the conversation is not finished
                    return ExecutorStatus.InProgress;
                }

                if (p == InteractionPhase.Done)
                {
                    // Paladin: one conversation upgraded one piece; if the other Atma piece is
                    // still held, re-open Jalzahn right here instead of travelling again.
                    if (NeedsRepeatTurnIns && TryAdvanceToNextTurnIn(ctx))
                    {
                        DebugLog.Info($"{FlowLabel}: 上一件已交付，继续处理下一件。");
                        _npc.Reset();
                        _lastMenuSig = string.Empty;
                        _menuSince = 0;
                        _doneDeadline = 0;
                        _phase = Phase.Interact;
                        return ExecutorStatus.InProgress;
                    }

                    // No menu open and the conversation ended; allow a moment for the upgrade to register
                    // (the top-of-Update completion check ends the step the instant it does).
                    if (_doneDeadline == 0)
                        _doneDeadline = Environment.TickCount64 + UpgradeRegisterGraceMs;
                    else if (Environment.TickCount64 > _doneDeadline)
                    {
                        DebugLog.Warn($"{FlowLabel}: {RegisterFailGuidance}");
                        return ExecutorStatus.Failed;
                    }
                }

                return ExecutorStatus.InProgress;

            default:
                return ExecutorStatus.Complete; // Done (already handled at Start)
        }
    }

    // Jalzahn's upgrade path is a SEAM (no offline data). Try, in the order that advances the flow:
    // (1) the main-menu branch that opens this upgrade (so a broad sub needle cannot collide with a
    // sibling service line on the main menu), (2) the specific weapon in a turn-in / weapon picker,
    // (3) an upgrade action inside the branch. The Yes/No cost/confirmation is handled by ConfirmYes
    // in the caller. The first match fires; a null result is fine.
    private static readonly string[] Addons = { "SelectString", "SelectIconString" };

    private bool TrySelectUpgrade(ExecutionContext ctx)
    {
        // A modal confirmation/hand-over is already on top; do not re-fire the list underneath it.
        if (DialogueMenu.IsOpen("SelectYesno")
            || DialogueMenu.IsOpen("SelectOk")
            || DialogueMenu.IsOpen("Request"))
            return false;

        var weapon = WeaponMenuName(ctx);
        foreach (var addon in Addons)
        {
            if (!DialogueMenu.IsOpen(addon))
                continue;

            foreach (var needle in MainMenuNeedles)
                if (DialogueMenu.SelectByTextSafe(addon, needle))
                {
                    DebugLog.Info($"{FlowLabel}: selected main-menu '{needle}' on {addon}.");
                    return true;
                }

            if (!string.IsNullOrEmpty(weapon) && DialogueMenu.SelectByTextSafe(addon, weapon))
            {
                DebugLog.Info($"{FlowLabel}: selected weapon '{weapon}' on {addon}.");
                return true;
            }

            foreach (var needle in SubMenuNeedles)
                if (DialogueMenu.SelectByTextSafe(addon, needle))
                {
                    DebugLog.Info($"{FlowLabel}: selected sub-menu '{needle}' on {addon}.");
                    return true;
                }
        }
        return false;
    }

    // Raw-ordinal variant of TrySelectUpgrade (see SelectByTextRaw). Only used as a retry when the
    // normal pick failed to advance the same menu.
    private bool TrySelectUpgradeRaw(ExecutionContext ctx)
    {
        if (DialogueMenu.IsOpen("SelectYesno")
            || DialogueMenu.IsOpen("SelectOk")
            || DialogueMenu.IsOpen("Request"))
            return false;

        var weapon = WeaponMenuName(ctx);
        foreach (var addon in Addons)
        {
            if (!DialogueMenu.IsOpen(addon))
                continue;

            foreach (var needle in MainMenuNeedles)
                if (DialogueMenu.SelectByTextRaw(addon, needle))
                    return true;

            if (!string.IsNullOrEmpty(weapon) && DialogueMenu.SelectByTextRaw(addon, weapon))
                return true;

            foreach (var needle in SubMenuNeedles)
                if (DialogueMenu.SelectByTextRaw(addon, needle))
                    return true;
        }
        return false;
    }

    public void Stop(ExecutionContext ctx)
    {
        _teleport.Stop(ctx);
        ctx.Navmesh.Stop();
        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Disable();

        // The configured gate stops AFTER the turn-in weapon was unequipped and moved into the
        // bags. Running the normal OnStop cleanup here would equip it again and make the manual
        // hand-in fail, so leave that state intact until the next Start.
        if (_pausedForManual)
            return;

        OnStop(ctx);
    }
}

