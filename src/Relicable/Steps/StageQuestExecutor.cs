using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Lumina.Excel.Sheets;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;
using Relicable.Steps.Combat;
using Relicable.Steps.Interaction;

namespace Relicable.Steps;

// Generic executor for one-time Zodiac stage unlock/intro/finisher quests whose steps are pure
// NPC conversations and item turn-ins:
//   66241 传说中的武器工匠 (Nedrick Ironheart -> Gerolt)
//   66971 寻找英雄的武器   (Gerolt -> Jalzahn)
//   66972 黄道文书         (Jalzahn -> Rowena -> G'Jusana)
//   66998 天球的光芒       (Jalzahn -> Rowena -> Hubairtin)
//   67000 新星璀璨         (Hubairtin -> Jalzahn; stops at seq 255 for Sphere Scroll infusion)
//   65742 注入武器的灵魂   (Jalzahn -> Jalzahn)
//   65892 踏上黄道的征途   (Jalzahn -> Gerolt -> Jalzahn)
//   65897 大器晚成         (Gerolt -> Gerolt; first-weapon Braves finisher, unequips Nexus)
//   66096 力量觉醒         (Jalzahn -> Remon; first-weapon Zeta intro)
//
// Resolves each sequence's target NPC directly from the Lumina Quest sheet (IssuerStart /
// TodoParams / TargetEnd) with verified fallback coordinates, automatically hops between NPCs
// as the sequence advances, and drives Request/ContextIconMenu/SelectYesno/JournalAccept/
// JournalResult independently of TextAdvance.
public sealed class StageQuestExecutor : ITaskExecutor, IManualStop
{
    private const uint ENpcFirst = 1_000_000;
    private const uint ENpcLast = 2_000_000;
    private const long ActionCooldownMs = 400;
    private const long AdvanceGraceMs = 4000;
    private const long PrepareTimeoutMs = 25_000;
    private const long PrepareSettleMs = 1500;
    private const long MissingItemsTimeoutMs = 8000;
    private const long MenuStuckMs = 15_000;

    public StepType Handles => StepType.StageQuest;

    public string ManualStopReason { get; private set; } = string.Empty;

    private enum Phase { Done, Prepare, WaitExit, Teleport, Interact }

    private readonly AetheryteTeleportExecutor _teleport = new();
    private readonly NpcInteractor _npc = new();
    private readonly RequestHandOverDriver _handOver = new();

    private Phase _phase;
    private uint _questId;
    private string _questName = string.Empty;
    private int _stopAtSeq;
    private RelicStage _unequipStage;
    private int _plannedSeq = -1;
    private uint _npcDataId;
    private uint _territory;
    private Vector3 _npcPos;
    private StepData? _teleStep;
    private bool _waypointDone;
    private long _waypointSince;
    private long _lastMenuAction;
    private long _doneDeadline;
    private long _missingSince;
    private long _prepareStartedAt;
    private long _lastPrepareAttempt;
    private long _prepareReadySince;
    private long _menuSince;
    private string _lastMenuSig = string.Empty;
    private bool _pausedForManual;

    private static readonly Dictionary<uint, (uint Territory, Vector3 Pos)> KnownNpcSpots = new()
    {
        [1005021u] = (140u, new Vector3(-436.22f, 23.22f, -346.93f)), // 奈德里克·艾恩哈特（黄昏湾）
        [1003075u] = (154u, BaseRelicData.GeroltPosition),            // 盖罗尔特（林场水车）
        [1008948u] = (154u, NexusData.JalzahnPosition),               // 加尔赞（林场水车）
        [1001304u] = (156u, BaseRelicData.RowenaPosition),            // 罗薇娜（丧灵钟）
        [1006976u] = (156u, new Vector3(29.07f, 29.0f, -721.74f)),    // 古·茱萨娜（丧灵钟）
        [1009151u] = (141u, new Vector3(114.66f, 31.0f, -384.88f)),   // 于贝尔坦（黑尘驿站）
        [1011791u] = (138u, new Vector3(648.62f, 5.56f, 550.25f)),    // 雷蒙（雨燕塔殖民地）
    };

    public void Start(StepData step, ExecutionContext ctx)
    {
        _questId = step.QuestId;
        _questName = string.IsNullOrEmpty(step.QuestName) ? ResolveQuestName(_questId) : step.QuestName;
        _stopAtSeq = step.StopAtSequence;
        _unequipStage = step.UnequipStage;
        _plannedSeq = -1;
        _npcDataId = 0;
        _territory = 0;
        _npcPos = default;
        _teleStep = null;
        _waypointDone = false;
        _waypointSince = 0;
        _lastMenuAction = 0;
        _doneDeadline = 0;
        _missingSince = 0;
        _prepareStartedAt = Environment.TickCount64;
        _lastPrepareAttempt = 0;
        _prepareReadySince = 0;
        _menuSince = 0;
        _lastMenuSig = string.Empty;
        _pausedForManual = false;
        ManualStopReason = string.Empty;
        _npc.Reset();
        _handOver.Reset();

        if (_questId == 0 || IsGoalReached())
        {
            _phase = Phase.Done;
            return;
        }

        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Enable();

        if (BoundByDuty())
        {
            _phase = Phase.WaitExit;
            return;
        }

        if (_unequipStage != RelicStage.None)
        {
            _phase = Phase.Prepare;
            return;
        }

        _phase = PlanCurrentSequence(ctx) ? _phase : Phase.Done;
    }

    public ExecutorStatus Update(StepData step, ExecutionContext ctx)
    {
        if (_phase == Phase.Done)
            return ExecutorStatus.Complete;

        var liveSeq = GameState.QuestSequence(_questId);
        var label = $"阶段任务「{_questName}」({ _questId } seq {liveSeq})";

        // Drive turn-in / accept / complete windows before checking completion so we never tear down
        // a half-finished Request or JournalResult window.
        var windowBusy = _phase == Phase.Interact && _handOver.Tick(
            label,
            allowAccept: !GameState.IsQuestComplete(_questId) && liveSeq == 0,
            allowComplete: true,
            allowYesNo: true,
            preferHq: false,
            handInItemId: ResolveHandInItemId());

        if (_handOver.AppearsMissingItems)
        {
            if (_missingSince == 0)
                _missingSince = Environment.TickCount64;
            else if (Environment.TickCount64 - _missingSince >= MissingItemsTimeoutMs)
            {
                DebugLog.Warn($"{label}: 递交窗口自动填充后「递交」仍不可用，可能缺少所需物品或待交付武器仍在装备中。");
                return ExecutorStatus.Failed;
            }
        }
        else
        {
            _missingSince = 0;
        }

        if (!windowBusy && !RequestHandOverDriver.IsTurnInWindowOpen() && IsGoalReached())
        {
            DebugLog.Info($"阶段任务「{_questName}」已达成目标（complete={GameState.IsQuestComplete(_questId)}, seq={liveSeq}）。");
            EquipResultIfUpgraded();
            return ExecutorStatus.Complete;
        }

        switch (_phase)
        {
            case Phase.WaitExit:
                if (BoundByDuty())
                    return ExecutorStatus.InProgress;
                if (_unequipStage != RelicStage.None)
                {
                    _prepareStartedAt = Environment.TickCount64;
                    _phase = Phase.Prepare;
                    return ExecutorStatus.InProgress;
                }
                return PlanCurrentSequence(ctx) ? ExecutorStatus.InProgress : ExecutorStatus.Failed;

            case Phase.Prepare:
                return TickPrepare(ctx);

            case Phase.Teleport:
                var t = _teleport.Update(_teleStep!, ctx);
                if (t == ExecutorStatus.Failed)
                    return ExecutorStatus.Failed;
                if (t == ExecutorStatus.Complete)
                {
                    _teleport.Stop(ctx);
                    ctx.Landing.Reset();
                    _npc.Reset();
                    _waypointDone = false;
                    _waypointSince = 0;
                    _phase = Phase.Interact;
                }
                return ExecutorStatus.InProgress;

            case Phase.Interact:
                // If the sequence moved on and no dialogue/turn-in window is open, hop to the next NPC!
                if (!windowBusy && !RequestHandOverDriver.IsTurnInWindowOpen()
                    && !EventConditions.InEvent && !DialogueMenu.AnyOpen()
                    && liveSeq != _plannedSeq)
                {
                    DebugLog.Info($"{label}: 序列由 {_plannedSeq} 推进至 {liveSeq}，重新规划目标 NPC。");
                    return PlanCurrentSequence(ctx) ? ExecutorStatus.InProgress : ExecutorStatus.Failed;
                }

                // Jalzahn uses a two-stage ramp waypoint so vnavmesh doesn't clip into the forge fence.
                if (_npcDataId == NexusData.JalzahnNpcId && !_waypointDone && !NearNpc(_npcDataId))
                {
                    if (TickJalzahnWaypoint(ctx))
                        return ExecutorStatus.InProgress;
                }

                var p = _npc.Tick(
                    _npcDataId,
                    _npcPos,
                    ctx,
                    pauseBeforeInteract: dataId => JalzahnInteractionGate.PauseBeforeInteract(dataId, ctx));
                if (p == InteractionPhase.Paused)
                {
                    _pausedForManual = true;
                    ManualStopReason = _npc.PauseReason;
                    DebugLog.Info($"{label}: {ManualStopReason}");
                    return ExecutorStatus.ManualStop;
                }
                if (p == InteractionPhase.Failed)
                    return ExecutorStatus.Failed;

                var now = Environment.TickCount64;
                if (windowBusy)
                {
                    _menuSince = now;
                }
                else if (DialogueMenu.AnyOpen())
                {
                    var sig = DialogueMenu.OpenSignature();
                    if (sig.Length > 0 && sig != _lastMenuSig)
                    {
                        DialogueMenu.LogOpenMenus(label);
                        _lastMenuSig = sig;
                        _menuSince = now;
                    }
                    else if (_menuSince == 0)
                    {
                        _menuSince = now;
                    }

                    if (now - _lastMenuAction >= ActionCooldownMs)
                    {
                        if (!string.IsNullOrEmpty(_questName)
                            && ((DialogueMenu.IsOpen("SelectIconString") && DialogueMenu.SelectByTextSafe("SelectIconString", _questName))
                                || (DialogueMenu.IsOpen("SelectString") && DialogueMenu.SelectByTextSafe("SelectString", _questName))))
                        {
                            _lastMenuAction = now;
                            _doneDeadline = 0;
                            _menuSince = now;
                        }
                        else if (DialogueMenu.ClickTalkIfIdle())
                        {
                            _lastMenuAction = now;
                            _doneDeadline = 0;
                            _menuSince = now;
                        }
                    }

                    if (_menuSince != 0 && now - _menuSince > MenuStuckMs)
                    {
                        DebugLog.Warn($"{label}: 对话/菜单长时间未推进（{_lastMenuSig}），中止本次尝试。");
                        return ExecutorStatus.Failed;
                    }
                }
                else
                {
                    _menuSince = 0;
                    _lastMenuSig = string.Empty;
                }

                if (windowBusy || RequestHandOverDriver.IsTurnInWindowOpen() || DialogueMenu.AnyOpen())
                {
                    _doneDeadline = 0;
                    return ExecutorStatus.InProgress;
                }

                if (p == InteractionPhase.Done)
                {
                    if (_doneDeadline == 0)
                        _doneDeadline = now + AdvanceGraceMs;
                    else if (now > _doneDeadline)
                    {
                        var seqAfter = GameState.QuestSequence(_questId);
                        if (IsGoalReached())
                        {
                            EquipResultIfUpgraded();
                            return ExecutorStatus.Complete;
                        }
                        if (seqAfter != _plannedSeq)
                            return PlanCurrentSequence(ctx) ? ExecutorStatus.InProgress : ExecutorStatus.Failed;

                        DebugLog.Warn($"{label}: 对话已结束但任务进度未推进（seq={seqAfter}），可能存在未满足的前置条件或缺少物品。");
                        return ExecutorStatus.Failed;
                    }
                }
                return ExecutorStatus.InProgress;

            default:
                return ExecutorStatus.Complete;
        }
    }

    public void Stop(ExecutionContext ctx)
    {
        _teleport.Stop(ctx);
        ctx.Navmesh.Stop();
        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Disable();
        if (_pausedForManual)
            return;
        EquipResultIfUpgraded();
    }

    private bool IsGoalReached()
    {
        if (_questId == 0)
            return true;
        if (GameState.IsQuestComplete(_questId))
            return true;
        if (_stopAtSeq > 0 && GameState.QuestSequence(_questId) >= _stopAtSeq)
            return true;
        return false;
    }

    private bool IsUnequipTarget(uint itemId)
    {
        if (_unequipStage == RelicStage.None || GameState.StageOfItem(itemId) != _unequipStage)
            return false;
        var job = BaseRelicState.ActiveRelicJob();
        return job == RelicJob.None || RelicWeaponStages.JobOf(itemId) == job;
    }

    // CN client: normal-item hand-overs are not auto-filled into InventoryType.HandIn. When this
    // stage quest unequipped a relic first (e.g. 65897 大器晚成 needs the Nexus weapon), push that
    // weapon in; otherwise fall back to whatever the Request window itself names.
    private uint ResolveHandInItemId()
    {
        if (_unequipStage != RelicStage.None
            && GameState.TryFindHeldRelic(IsUnequipTarget, includeEquipped: false, out _, out _, out var itemId))
            return itemId;
        GameState.TryGetHandInDemand(out var demand);
        return demand;
    }

    private ExecutorStatus TickPrepare(ExecutionContext ctx)
    {
        if (MultiPieceRelic.HandsFree(IsUnequipTarget))
        {
            GameState.MoveRelicsToBags(IsUnequipTarget);
            if (_prepareReadySince == 0)
            {
                _prepareReadySince = Environment.TickCount64;
                return ExecutorStatus.InProgress;
            }
            if (Environment.TickCount64 - _prepareReadySince < PrepareSettleMs)
                return ExecutorStatus.InProgress;
            return PlanCurrentSequence(ctx) ? ExecutorStatus.InProgress : ExecutorStatus.Failed;
        }
        _prepareReadySince = 0;

        if (!Combat.Mount.IsGrounded())
        {
            Combat.Mount.EnsureGrounded(ctx, Plugin.ObjectTable.LocalPlayer?.Position ?? default, out _);
            return ExecutorStatus.InProgress;
        }

        var now = Environment.TickCount64;
        if (Combat.Mount.CanChangeEquipment(ctx, out _) && now - _lastPrepareAttempt >= 900)
        {
            _lastPrepareAttempt = now;
            RelicStageMemo.Note(_unequipStage);
            MultiPieceRelic.UnequipAll(ctx, IsUnequipTarget, out _);
        }

        if (now - _prepareStartedAt > PrepareTimeoutMs)
        {
            DebugLog.Warn($"阶段任务「{_questName}」: 卸下 {_unequipStage} 武器超时（请确保有备用武器且不在战斗/坐骑中）。");
            return ExecutorStatus.Failed;
        }
        return ExecutorStatus.InProgress;
    }

    private void EquipResultIfUpgraded()
    {
        if (_unequipStage == RelicStage.None)
            return;
        var job = BaseRelicState.ActiveRelicJob();
        var nextStage = _unequipStage == RelicStage.Nexus ? RelicStage.Braves : RelicStage.None;
        if (nextStage != RelicStage.None && GameState.HeldRelicPieceCount(nextStage) > 0)
        {
            var moved = MultiPieceRelic.EquipAll(id =>
                GameState.StageOfItem(id) == nextStage
                && (job == RelicJob.None || RelicWeaponStages.JobOf(id) == job));
            if (moved > 0)
                DebugLog.Info($"阶段任务「{_questName}」: 已自动装备新获得的 {nextStage} 武器（{moved} 件）。");
            RelicStageMemo.Clear();
            return;
        }
        // Not consumed yet (aborted/failed): put the unequipped weapon back on.
        var restored = MultiPieceRelic.EquipAll(IsUnequipTarget);
        if (restored > 0)
            RelicStageMemo.Clear();
    }

    private bool PlanCurrentSequence(ExecutionContext ctx)
    {
        var liveSeq = GameState.QuestSequence(_questId);
        _plannedSeq = liveSeq;
        _doneDeadline = 0;
        _missingSince = 0;
        _menuSince = 0;
        _lastMenuSig = string.Empty;
        _handOver.Reset();

        if (!TryResolveTargetNpc(_questId, liveSeq, out var npcId, out var terr, out var pos))
        {
            DebugLog.Warn($"阶段任务「{_questName}」({ _questId } seq {liveSeq}): 无法从游戏数据解析目标 NPC。");
            return false;
        }

        var changedZone = terr != 0 && Plugin.ClientState.TerritoryType != terr;
        _npcDataId = npcId;
        _territory = terr;
        _npcPos = pos;
        _waypointDone = false;
        _waypointSince = 0;
        _npc.Reset();

        DebugLog.Info($"阶段任务「{_questName}」(seq {liveSeq}): 前往 NPC {npcId}（区域 {terr}）。");

        if (changedZone)
        {
            var aeth = Locations.NearestAetheryteToWorld(terr, Locations.MapForTerritory(terr), pos)?.AetheryteId
                       ?? Locations.AetheryteForTerritory(terr, pos);
            if (aeth != 0)
            {
                _teleStep = new StepData { Type = StepType.AetheryteTeleport, AetheryteId = aeth };
                _teleport.Start(_teleStep, ctx);
                _phase = Phase.Teleport;
                return true;
            }
        }

        _phase = Phase.Interact;
        return true;
    }

    private bool TickJalzahnWaypoint(ExecutionContext ctx)
    {
        var wp = NexusData.JalzahnWaypoint;
        var me = Plugin.ObjectTable.LocalPlayer?.Position;
        var atWp = me is { } q && Vector2.Distance(new Vector2(q.X, q.Z), new Vector2(wp.X, wp.Z)) <= 2.5f;
        if (!atWp)
        {
            if (_waypointSince == 0)
                _waypointSince = Environment.TickCount64;
            if (Environment.TickCount64 - _waypointSince < 60_000)
            {
                if (me is { } m)
                {
                    var leg = Vector3.Distance(m, wp);
                    Combat.Mount.EnsureMounted(ctx, leg);
                    ctx.Navmesh.MoveCloseTo(wp, Flight.ShouldFly(ctx, leg), 2f);
                }
                else
                {
                    ctx.Navmesh.MoveCloseTo(wp, false, 2f);
                }
                return true;
            }
        }
        _waypointDone = true;
        ctx.Navmesh.Stop();
        return false;
    }

    private static bool NearNpc(uint npcDataId)
    {
        var me = Plugin.ObjectTable.LocalPlayer?.Position;
        if (me is not { } p)
            return false;
        foreach (var o in Plugin.ObjectTable)
            if (o.BaseId == npcDataId)
                return Vector3.Distance(p, o.Position) <= 6f;
        return false;
    }

    private static bool BoundByDuty()
        => Plugin.Condition[ConditionFlag.BoundByDuty]
           || Plugin.Condition[ConditionFlag.BoundByDuty56]
           || Plugin.Condition[ConditionFlag.BoundByDuty95];

    private static string ResolveQuestName(uint questId)
    {
        if (questId == 0)
            return string.Empty;
        try
        {
            return Plugin.DataManager.GetExcelSheet<Quest>().GetRowOrDefault(questId)?.Name.ExtractText() ?? $"任务 {questId}";
        }
        catch
        {
            return $"任务 {questId}";
        }
    }

    private static bool TryResolveTargetNpc(uint questId, int seq, out uint npcId, out uint territory, out Vector3 pos)
    {
        npcId = 0;
        territory = 0;
        pos = default;
        try
        {
            if (Plugin.DataManager.GetExcelSheet<Quest>().GetRowOrDefault(questId) is not { } q)
                return false;

            if (seq == 0)
            {
                npcId = q.IssuerStart.RowId;
                if (q.IssuerLocation.ValueNullable is { } loc && loc.Territory.RowId != 0)
                {
                    territory = loc.Territory.RowId;
                    pos = new Vector3(loc.X, loc.Y, loc.Z);
                    return npcId != 0;
                }
                if (KnownNpcSpots.TryGetValue(npcId, out var known))
                {
                    territory = known.Territory;
                    pos = known.Pos;
                    return true;
                }
                return false;
            }

            // Active sequence: find the ENpc marker in TodoParams whose ToDoCompleteSeq == seq.
            foreach (var todo in q.TodoParams)
            {
                if (todo.ToDoCompleteSeq != seq)
                    continue;
                foreach (var locRef in todo.ToDoLocation)
                {
                    if (locRef.ValueNullable is not { } level)
                        continue;
                    var objId = level.Object.RowId;
                    if (objId < ENpcFirst || objId >= ENpcLast)
                        continue;
                    npcId = objId;
                    territory = level.Territory.RowId;
                    pos = KnownNpcSpots.TryGetValue(objId, out var exact) && exact.Territory == territory
                        ? exact.Pos
                        : new Vector3(level.X, level.Y, level.Z);
                    return true;
                }
            }

            // Fallback (including seq == 255 turn-in): use TargetEnd + KnownNpcSpots or last ENpc in TodoParams.
            var endNpc = q.TargetEnd.RowId;
            if (endNpc >= ENpcFirst && endNpc < ENpcLast)
            {
                npcId = endNpc;
                if (KnownNpcSpots.TryGetValue(endNpc, out var known))
                {
                    territory = known.Territory;
                    pos = known.Pos;
                    return true;
                }
                // Find any TodoLocation referencing TargetEnd to get its territory/position.
                foreach (var todo in q.TodoParams)
                {
                    foreach (var locRef in todo.ToDoLocation)
                    {
                        if (locRef.ValueNullable is { } level && level.Object.RowId == endNpc)
                        {
                            territory = level.Territory.RowId;
                            pos = new Vector3(level.X, level.Y, level.Z);
                            return true;
                        }
                    }
                }
                if (q.IssuerStart.RowId == endNpc && q.IssuerLocation.ValueNullable is { } startLoc)
                {
                    territory = startLoc.Territory.RowId;
                    pos = new Vector3(startLoc.X, startLoc.Y, startLoc.Z);
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"Relicable: StageQuest target lookup failed for {questId} seq {seq}: {ex.Message}");
        }
        return false;
    }
}
