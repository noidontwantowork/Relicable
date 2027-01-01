using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using ECommons.UIHelpers.AddonMasterImplementations;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;
using Relicable.Steps.Interaction;
using static ECommons.GenericHelpers;

namespace Relicable.Steps;

// Braves (il125) material-quest report / turn-in. After a dungeon batch is obtained, the quest waits
// for you to report to its NPC (Papana / Guiding Star / Adkin / Brangwine) and HAND OVER the batch,
// which advances it to the next batch (confirmed by the user: the four quests advance via an NPC
// report-back, and the interaction is an item hand-over menu).
//
// Flow: (wait out a duty if still bound) -> teleport to the NPC's zone -> approach the NPC by data id
// -> interact (TextAdvance drives the Talk) -> the item hand-over window (Request): the game auto-fills
// the required Key Items and only ENABLES "Hand Over" when they are all present, so this hands over
// exactly when it can, and if the window sits with Hand Over disabled it means the step also needs
// items you have not gathered (the vendor/crafted/seals materials, which the engine does not farm) ->
// fail with guidance instead of looping -> the quest-advance summary (JournalResult) -> confirm.
// Completes when the quest's sequence changes (advanced, or the final turn-in set it complete).
//
// Which quest is read from ctx.CurrentObjective.BravesQuest; the controller builds a per-quest report
// objective. SEAM: the exact dialog is not offline-verifiable, so the Talk is TextAdvance-driven and
// the Request/JournalResult windows use ECommons' AddonMaster. Wants an in-game run.
public sealed class BravesReportExecutor : ITaskExecutor, IManualStop
{
    private const long AdvanceGraceMs = 4000;    // after the dialog ends, wait for the sequence to change
    // Request open and still disabled after multiple auto-fill passes -> required items are missing.
    private const long MissingItemsTimeoutMs = 8000;
    private const long ActionCooldownMs = 400;

    public StepType Handles => StepType.BravesReport;

    public string ManualStopReason { get; private set; } = string.Empty;

    private enum Phase { Done, WaitExit, Teleport, Interact }

    private readonly AetheryteTeleportExecutor _teleport = new();
    private readonly NpcInteractor _npc = new();
    private readonly RequestHandOverDriver _handOver = new();

    private Phase _phase;
    private string _quest = string.Empty;
    private uint _questId;
    private int _startSeq;
    private uint _npcDataId;
    private Vector3 _npcPos;
    private uint _territory;
    private StepData? _teleStep;
    private long _doneDeadline;
    private long _handOverBlockedSince;
    private long _lastAction;

    public void Start(StepData step, ExecutionContext ctx)
    {
        _teleStep = null;
        _doneDeadline = 0;
        _handOverBlockedSince = 0;
        _lastAction = 0;
        _handOver.Reset();
        ManualStopReason = string.Empty;

        _quest = ctx.CurrentObjective?.BravesQuest ?? string.Empty;
        _questId = BravesData.MaterialQuestId(_quest);
        // Already delivered for this weapon (reward item banked): there is nothing left to hand
        // over even if the quest sits accepted again, so a report trip could only end in "the
        // dialogue ended but the quest did not advance". The controller no longer selects these;
        // this guard covers a user-forced run and any stale objective.
        if (BravesData.QuestDelivered(_quest))
        {
            _phase = Phase.Done;
            return;
        }
        // Resolve the sequence FIRST: which NPC a quest wants depends on where it is. A Treasured
        // Mother reports to Ealdwine at Swiftperch between batches and only returns to Brangwine for
        // the final turn-in, so a sequence-blind lookup sends the whole trip to the wrong zone.
        _startSeq = _questId == 0 ? 0 : GameState.QuestSequence(_questId);
        var (_, dataId, territory, pos, _) = BravesData.TurnInNpc(_quest, _startSeq);
        _npcDataId = dataId;
        _npcPos = pos;
        _territory = territory;

        // Not a known/accepted quest, or the NPC did not resolve -> nothing to do; the controller re-plans.
        if (_questId == 0 || _npcDataId == 0 || _startSeq <= 0)
        {
            _phase = Phase.Done;
            return;
        }

        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Enable();

        _phase = BoundByDuty() ? Phase.WaitExit : StartTrip(ctx);
    }

    private Phase StartTrip(ExecutionContext ctx)
    {
        // Nearest aetheryte to the NPC, not merely one in the zone: Western La Noscea has two and
        // Ealdwine stands at Swiftperch, so a zone-level pick can drop you at Aleport and walk it.
        var aeth = Locations.NearestAetheryteToWorld(_territory, Locations.MapForTerritory(_territory), _npcPos)
                       ?.AetheryteId
                   ?? Locations.AetheryteForTerritory(_territory, _npcPos);
        if (aeth != 0)
        {
            _teleStep = new StepData { Type = StepType.AetheryteTeleport, AetheryteId = aeth };
            _teleport.Start(_teleStep, ctx);
            return Phase.Teleport;
        }
        _npc.Reset();
        return Phase.Interact;
    }

    private static bool BoundByDuty()
        => Plugin.Condition[ConditionFlag.BoundByDuty]
           || Plugin.Condition[ConditionFlag.BoundByDuty56]
           || Plugin.Condition[ConditionFlag.BoundByDuty95];

    public ExecutorStatus Update(StepData step, ExecutionContext ctx)
    {
        if (_phase == Phase.Done)
            return ExecutorStatus.Complete;

        // The turn-in windows are driven (and observed) BEFORE the completion test, because a changed
        // sequence is NOT proof that the delivery happened.
        //
        // Talking to the NPC can advance the quest on its own -- the Request window then opens on top
        // of the NEW sequence. Testing the sequence first therefore reported Complete while the
        // Request was still up with the items in the bag: the step "succeeded", nothing was handed
        // over, and Stop() tore down the interaction. Doing it by hand worked because a human finishes
        // the window the executor walked away from. The same hazard sits immediately after HandOver(),
        // when JournalResult is still waiting to be confirmed.
        //
        // So while either window is up this step is unfinished, whatever the sequence says.
        var windowUp = _phase == Phase.Interact && DriveTurnIn();

        // Authoritative completion: the quest sequence changed -- it advanced to the next batch, or the
        // final turn-in completed it (sequence -> 0). Job/language proof; never a proxy event.
        if (!windowUp && _questId != 0 && GameState.QuestSequence(_questId) != _startSeq)
            return ExecutorStatus.Complete;

        switch (_phase)
        {
            case Phase.WaitExit:
                if (BoundByDuty())
                    return ExecutorStatus.InProgress;
                _phase = StartTrip(ctx);
                return ExecutorStatus.InProgress;

            case Phase.Teleport:
                var t = _teleport.Update(_teleStep!, ctx);
                if (t == ExecutorStatus.Failed)
                    return ExecutorStatus.Failed;
                if (t == ExecutorStatus.Complete)
                {
                    _teleport.Stop(ctx);
                    _npc.Reset();
                    _phase = Phase.Interact;
                }
                return ExecutorStatus.InProgress;

            case Phase.Interact:
                var p = _npc.Tick(
                    _npcDataId,
                    _npcPos,
                    ctx,
                    pauseBeforeInteract: dataId => JalzahnInteractionGate.PauseBeforeInteract(dataId, ctx));
                if (p == InteractionPhase.Paused)
                {
                    ManualStopReason = _npc.PauseReason;
                    DebugLog.Info($"Braves report: {ManualStopReason}");
                    return ExecutorStatus.ManualStop;
                }
                if (p == InteractionPhase.Failed)
                    return ExecutorStatus.Failed;

                // Hand-over window has stayed disabled after multiple auto-fill passes -> the step
                // needs items we have not gathered (vendor/crafted/seals/HQ). Fail with guidance.
                if (_handOverBlockedSince != 0 && Environment.TickCount64 - _handOverBlockedSince > MissingItemsTimeoutMs)
                {
                    DebugLog.Warn($"Braves report ({_quest}): {NpcName()} 的递交窗口自动尝试填充全部槽位后「递交」仍不可用" +
                                  $"（已持续 {MissingItemsTimeoutMs / 1000}s）。背包中缺少必需材料（商店/军票/诗学/HQ制作物），请打开 /relic braves 检查缺口。");
                    return ExecutorStatus.Failed;
                }

                if (p == InteractionPhase.Done && !windowUp)
                {
                    // Dialog ended and no turn-in window is up; give the sequence a moment to change.
                    if (_doneDeadline == 0)
                        _doneDeadline = Environment.TickCount64 + AdvanceGraceMs;
                    else if (Environment.TickCount64 > _doneDeadline)
                    {
                        DebugLog.Warn($"Braves report ({_quest}): the {NpcName()} dialogue ended but the quest did not " +
                                      "advance. It likely needs the non-dungeon items (vendor/crafted/seals) -- see /relic braves.");
                        return ExecutorStatus.Failed;
                    }
                }
                else
                {
                    _doneDeadline = 0; // still talking, or a turn-in window is up
                }
                return ExecutorStatus.InProgress;

            default:
                return ExecutorStatus.Complete;
        }
    }

    // Drive quest selection, Request auto-fill (including normal/HQ items via ContextIconMenu /
    // ContextMenu), HQ confirmations (SelectYesno), SelectOk, JournalResult, and Talk subtitles.
    // Returns true while any turn-in or dialogue window is open.
    private bool DriveTurnIn()
    {
        var windowBusy = _handOver.Tick(
            $"Braves report ({_quest})",
            allowAccept: false,
            allowComplete: true,
            allowYesNo: true,
            preferHq: true);

        if (_handOver.AppearsMissingItems)
        {
            if (_handOverBlockedSince == 0)
            {
                _handOverBlockedSince = Environment.TickCount64;
                DebugLog.Info($"Braves report ({_quest}): 自动填充后「递交」仍不可用，等待确认是否缺少材料...");
            }
        }
        else
        {
            _handOverBlockedSince = 0;
        }

        if (windowBusy)
            return true;

        var now = Environment.TickCount64;
        var throttled = now - _lastAction < ActionCooldownMs;
        if (!throttled)
        {
            // NPC may open a quest list (SelectIconString / SelectString) when multiple quests are available.
            if (!string.IsNullOrEmpty(_quest))
            {
                if (DialogueMenu.IsOpen("SelectIconString") && DialogueMenu.SelectByTextSafe("SelectIconString", _quest))
                {
                    _lastAction = now;
                    return true;
                }
                if (DialogueMenu.IsOpen("SelectString") && DialogueMenu.SelectByTextSafe("SelectString", _quest))
                {
                    _lastAction = now;
                    return true;
                }
            }

            if (DialogueMenu.ClickTalkIfIdle())
            {
                _lastAction = now;
                return true;
            }
        }

        return RequestHandOverDriver.IsTurnInWindowOpen() || DialogueMenu.IsOpen("SelectIconString") || DialogueMenu.IsOpen("SelectString");
    }

    private string NpcName() => BravesData.TurnInNpc(_quest, _startSeq).Npc is { Length: > 0 } n ? n : "the quest";

    public void Stop(ExecutionContext ctx)
    {
        _teleport.Stop(ctx);
        ctx.Navmesh.Stop();
        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Disable();
    }
}
