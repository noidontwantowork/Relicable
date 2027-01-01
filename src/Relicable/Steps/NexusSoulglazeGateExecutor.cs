using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;
using Relicable.Steps.Combat;
using Relicable.Steps.Interaction;

namespace Relicable.Steps;

public static class NexusSoulglazeGate
{
    private static readonly HashSet<string> Acknowledged = new(StringComparer.Ordinal);

    public static bool IsComplete()
    {
        // Any Light > 0 on the equipped Novus proves it is already soulglazed.
        if (GameState.NexusLight() > 0)
            return true;
        var job = BaseRelicState.ActiveRelicJob();
        var ids = CurrentIds(job);
        return ids.Count == 0 || Acknowledged.Contains(Key(job, ids));
    }

    public static IReadOnlyList<uint> CurrentIds(RelicJob job)
        => GameState.FindHeldRelics(
                id => IsNovus(id) && (job == RelicJob.None || RelicWeaponStages.JobOf(id) == job),
                includeEquipped: true)
            .Select(p => p.ItemId)
            .Distinct()
            .OrderBy(id => id)
            .ToList();

    public static void Acknowledge(RelicJob job, IReadOnlyList<uint> ids)
    {
        if (ids.Count > 0)
            Acknowledged.Add(Key(job, ids));
    }

    public static void Forget(RelicJob job)
    {
        if (job == RelicJob.None)
            Acknowledged.Clear();
        else
            Acknowledged.RemoveWhere(k => k.StartsWith($"{(int)job}:", StringComparison.Ordinal));
    }

    private static string Key(RelicJob job, IReadOnlyList<uint> ids)
        => $"{(int)job}:{string.Join(",", ids)}";

    private static bool IsNovus(uint id)
        => GameState.NovusRelicItemIds.Contains(id) || RelicWeaponStages.StageOf(id) == RelicStage.Novus;
}

// Automated Novus soulglaze driver at Jalzahn (Hyrstmill, North Shroud):
//   1. Ensures the active job's Novus weapon(s) are equipped (Jalzahn requires Novus equipped to
//      soulglaze).
//   2. Teleports to Fallgourd Float and approaches Jalzahn via his two-stage ramp waypoint.
//   3. First weapon ever: accepts and completes quest 65742 ("注入武器的灵魂") at Jalzahn.
//   4. Selects "将“上古武器·新星”绝灵化" and soulglazes each Novus piece (Paladin: sword + shield).
public sealed class NexusSoulglazeGateExecutor : ITaskExecutor, IManualStop
{
    private const uint SoulglazeQuestId = 65742u;
    private const string SoulglazeQuestName = "注入武器的灵魂";
    private const string SoulglazeMenuNeedle = "将“上古武器·新星”绝灵化";
    private const long ActionCooldownMs = 450;
    private const long MenuStuckMs = 12_000;

    public StepType Handles => StepType.NexusSoulglaze;

    public string ManualStopReason { get; private set; } = string.Empty;

    private enum Phase { Done, WaitExit, Teleport, Interact }

    private readonly AetheryteTeleportExecutor _teleport = new();
    private readonly NpcInteractor _npc = new();
    private readonly RequestHandOverDriver _handOver = new();

    private Phase _phase;
    private RelicJob _job;
    private IReadOnlyList<uint> _ids = Array.Empty<uint>();
    private int _pieceIndex;
    private bool _confirmedCurrentPiece;
    private StepData? _teleStep;
    private bool _waypointDone;
    private long _waypointSince;
    private long _lastAction;
    private long _menuSince;
    private string _lastMenuSig = string.Empty;

    public void Start(StepData step, ExecutionContext ctx)
    {
        ManualStopReason = string.Empty;
        _teleStep = null;
        _pieceIndex = 0;
        _confirmedCurrentPiece = false;
        _waypointDone = false;
        _waypointSince = 0;
        _lastAction = 0;
        _menuSince = 0;
        _lastMenuSig = string.Empty;
        _npc.Reset();
        _handOver.Reset();

        _job = BaseRelicState.ActiveRelicJob();
        _ids = NexusSoulglazeGate.CurrentIds(_job);
        if (_ids.Count == 0 || NexusSoulglazeGate.IsComplete())
        {
            NexusSoulglazeGate.Acknowledge(_job, _ids);
            _phase = Phase.Done;
            return;
        }

        // Soulglaze requires the Novus weapon(s) to be equipped.
        MultiPieceRelic.EquipAll(id => _ids.Contains(id));

        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Enable();

        _phase = BoundByDuty() ? Phase.WaitExit : StartTrip(ctx);
    }

    private Phase StartTrip(ExecutionContext ctx)
    {
        if (Plugin.ClientState.TerritoryType != NexusData.JalzahnTerritory && NexusData.FallgourdAetheryte != 0)
        {
            _teleStep = new StepData { Type = StepType.AetheryteTeleport, AetheryteId = NexusData.FallgourdAetheryte };
            _teleport.Start(_teleStep, ctx);
            return Phase.Teleport;
        }
        _npc.Reset();
        return Phase.Interact;
    }

    public ExecutorStatus Update(StepData step, ExecutionContext ctx)
    {
        if (_phase == Phase.Done || NexusSoulglazeGate.IsComplete())
        {
            NexusSoulglazeGate.Acknowledge(_job, _ids);
            return ExecutorStatus.Complete;
        }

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
                    ctx.Landing.Reset();
                    _npc.Reset();
                    _waypointDone = false;
                    _waypointSince = 0;
                    _phase = Phase.Interact;
                }
                return ExecutorStatus.InProgress;

            case Phase.Interact:
                if (!_waypointDone && !NearJalzahn())
                {
                    if (TickJalzahnWaypoint(ctx))
                        return ExecutorStatus.InProgress;
                }

                var p = _npc.Tick(
                    NexusData.JalzahnNpcId,
                    NexusData.JalzahnPosition,
                    ctx,
                    pauseBeforeInteract: dataId => JalzahnInteractionGate.PauseBeforeInteract(dataId, ctx));
                if (p == InteractionPhase.Paused)
                {
                    ManualStopReason = _npc.PauseReason;
                    DebugLog.Info($"新星绝灵化（加尔赞）: {ManualStopReason}");
                    return ExecutorStatus.ManualStop;
                }
                if (p == InteractionPhase.Failed)
                    return ExecutorStatus.Failed;

                var questDone = GameState.IsQuestComplete(SoulglazeQuestId);
                var questSeq = GameState.QuestSequence(SoulglazeQuestId);

                // Drive quest accept / complete / YesNo / Ok / Request windows first.
                var windowBusy = _handOver.Tick(
                    "新星绝灵化（加尔赞）",
                    allowAccept: !questDone && questSeq == 0,
                    allowComplete: true,
                    allowYesNo: true,
                    preferHq: false);

                if (questDone && DialogueMenu.IsOpen("SelectYesno"))
                    _confirmedCurrentPiece = true;

                if (windowBusy)
                {
                    _menuSince = Environment.TickCount64;
                    return ExecutorStatus.InProgress;
                }

                if (DialogueMenu.AnyOpen())
                {
                    var sig = DialogueMenu.OpenSignature();
                    if (sig.Length > 0 && sig != _lastMenuSig)
                    {
                        DialogueMenu.LogOpenMenus("新星绝灵化（加尔赞）");
                        _lastMenuSig = sig;
                        _menuSince = Environment.TickCount64;
                    }
                    if (_menuSince != 0 && Environment.TickCount64 - _menuSince > MenuStuckMs)
                    {
                        DebugLog.Warn("新星绝灵化（加尔赞）: 菜单长时间未推进，中止本次尝试。");
                        return ExecutorStatus.Failed;
                    }

                    var now = Environment.TickCount64;
                    if (now - _lastAction >= ActionCooldownMs)
                    {
                        _lastAction = now;
                        if (DialogueMenu.ClickTalkIfIdle())
                        {
                            _menuSince = now;
                        }
                        else if (!questDone)
                        {
                            SelectOnAnyMenu(SoulglazeQuestName);
                        }
                        else
                        {
                            var pieceName = _pieceIndex < _ids.Count ? GameState.ItemName(_ids[_pieceIndex]) : string.Empty;
                            if (!SelectOnAnyMenu(SoulglazeMenuNeedle)
                                && !string.IsNullOrEmpty(pieceName)
                                && SelectOnAnyMenu(pieceName))
                            {
                                _confirmedCurrentPiece = true;
                            }
                        }
                    }
                    return ExecutorStatus.InProgress;
                }

                if (p == InteractionPhase.Done)
                {
                    if (!GameState.IsQuestComplete(SoulglazeQuestId))
                    {
                        // Quest 65742 still needs another talk/completion step -> re-interact right away.
                        _npc.Reset();
                        _lastMenuSig = string.Empty;
                        _menuSince = 0;
                        return ExecutorStatus.InProgress;
                    }

                    if (_confirmedCurrentPiece)
                    {
                        _pieceIndex++;
                        _confirmedCurrentPiece = false;
                        if (_pieceIndex < _ids.Count)
                        {
                            DebugLog.Info($"新星绝灵化（加尔赞）: 继续对下一件武器（{_pieceIndex + 1}/{_ids.Count}）绝灵化。");
                            _npc.Reset();
                            _lastMenuSig = string.Empty;
                            _menuSince = 0;
                            return ExecutorStatus.InProgress;
                        }
                        NexusSoulglazeGate.Acknowledge(_job, _ids);
                        DebugLog.Info("新星绝灵化（加尔赞）: 绝灵化流程已完成，准备开始刷光（0/2000）。");
                        return ExecutorStatus.Complete;
                    }

                    // Quest 65742 just finished in this conversation -> re-open Jalzahn to perform soulglaze
                    // (note: on the first weapon, completing 65742 may already soulglaze the equipped weapon,
                    // in which case re-checking or selecting soulglaze safely confirms or skips).
                    if (!questDone && GameState.IsQuestComplete(SoulglazeQuestId))
                    {
                        _npc.Reset();
                        _lastMenuSig = string.Empty;
                        _menuSince = 0;
                        return ExecutorStatus.InProgress;
                    }

                    // If we talked with quest already done and Jalzahn gave no soulglaze option (e.g.
                    // weapon was already soulglazed before), acknowledge and move to Light farm!
                    NexusSoulglazeGate.Acknowledge(_job, _ids);
                    DebugLog.Info("新星绝灵化（加尔赞）: 对话结束（武器可能已完成绝灵化），继续进入光之力刷取。");
                    return ExecutorStatus.Complete;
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
    }

    private static bool SelectOnAnyMenu(string needle)
    {
        if (DialogueMenu.IsOpen("SelectIconString") && DialogueMenu.SelectByTextSafe("SelectIconString", needle))
            return true;
        if (DialogueMenu.IsOpen("SelectString") && DialogueMenu.SelectByTextSafe("SelectString", needle))
            return true;
        return false;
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
                    Mount.EnsureMounted(ctx, leg);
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

    private static bool BoundByDuty()
        => Plugin.Condition[ConditionFlag.BoundByDuty]
           || Plugin.Condition[ConditionFlag.BoundByDuty56]
           || Plugin.Condition[ConditionFlag.BoundByDuty95];
}
