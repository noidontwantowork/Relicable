using System;
using System.Collections.Generic;
using System.Numerics;
using Relicable.Diagnostics;
using Relicable.Model;

namespace Relicable.Steps;

// Formal end-to-end test for the 423 KillTarget step. It builds the SAME StepData/objective shape as
// RelicNoteDataGenerator (same Position/ApproachPath/TargetName), but uses an AllStepsDone completion
// so the formal executor acquires 423 by name instead of requiring book 7 to still be active. This
// deliberately tests the executor's non-note path: once book 7 is complete, RelicNote no longer
// reports 423 as a current note target, so a MonsterSlot synthetic objective would search forever.
// It then runs the REAL KillTargetExecutor -- ApproachPathDriver, TryAcquireKillTarget, landing,
// engagement -- and stops on the executor's OWN local kill tally, not on any same-named object
// disappearing from the object table.
public static class KillTargetFormalTestRunner
{
    private enum Phase { Teleport, Kill, Done }

    private const uint MonsterRow = 423;
    private const uint OuterLaNoscea = 180;
    private const string TargetName = "精英巡逻员";
    private const int SyntheticCount = 999;
    private const long TimeoutMs = 180_000;

    private static bool _running;
    private static Phase _phase;
    private static AetheryteTeleportExecutor? _teleport;
    private static StepData? _teleportStep;
    private static KillTargetExecutor? _kill;
    private static StepData? _killStep;
    private static RelicObjective? _objective;
    private static RelicObjective? _previousObjective;
    private static long _startedAt;
    private static string _status = string.Empty;

    public static bool IsRunning => _running;
    public static string Status => _status;

    public static void Start()
    {
        if (_running)
            return;
        if (Plugin.AutomationRunning)
        {
            _status = "自动化正在运行，先停止再测试。";
            return;
        }
        if (Plugin.ObjectTable.LocalPlayer is null)
        {
            _status = "未登录。";
            return;
        }

        var pos = Data.BraveBookPositions.MonsterWorld(MonsterRow);
        if (pos is null)
        {
            _status = "423 没有 authored 坐标。";
            return;
        }
        var path = Data.ApproachAreas.PathFor(OuterLaNoscea, pos);
        if (path is null || path.Count == 0)
        {
            _status = "423 没有 ApproachPath。";
            return;
        }
        var aetheryte = Data.Locations.AetheryteForTerritory(OuterLaNoscea, pos);
        if (aetheryte == 0)
        {
            _status = "找不到拉外以太之光。";
            return;
        }

        _killStep = new StepData
        {
            Type = StepType.KillTarget,
            Count = SyntheticCount,
            TargetName = TargetName,
            Position = pos,
            ApproachPath = path,
        };
        _objective = new RelicObjective
        {
            Stage = RelicStage.Animus,
            Book = 7,
            Id = "debug-formal-kill-423",
            DisplayName = "合成 KillTarget 测试：精英巡逻员",
            TargetName = TargetName,
            Steps = new List<StepData> { _killStep },
            Completion = new CompletionCondition
            {
                // AllStepsDone is deliberately non-authoritative for KillTargetExecutor: it makes
                // the executor use TryAcquireKillTarget(useNote:false, TargetName), count the kills
                // it actually latches in _localKills, and never complete early (step.Count is 999).
                // Book 7 is already finished on the test character, so RelicNote no longer accepts
                // 423 as a current note target; MonsterSlot would search forever.
                Kind = CompletionKind.AllStepsDone,
                Threshold = 0,
                Book = 7,
            },
        };

        _previousObjective = Plugin.Context.CurrentObjective;
        Plugin.Context.CurrentObjective = _objective;
        Plugin.Context.StepStartTicks = Environment.TickCount64;

        _teleport = new AetheryteTeleportExecutor();
        _teleportStep = new StepData { Type = StepType.AetheryteTeleport, AetheryteId = aetheryte };
        _teleport.Start(_teleportStep, Plugin.Context);

        _phase = Phase.Teleport;
        _startedAt = Environment.TickCount64;
        _running = true;
        _status = $"传送拉外（aetheryte {aetheryte}），然后运行合成 KillTarget...";
        DebugLog.Info("[合成KillTarget测试] 开始 423");
    }

    // finalStatus is preserved instead of being overwritten, so a timeout/failure/kill remains
    // visible in the debug UI after the runner tears down. A plain Stop() from the button uses
    // "已停止"; internal terminal paths pass their own result.
    public static void Stop(string? finalStatus = null)
    {
        if (!_running)
        {
            if (finalStatus is not null)
                _status = finalStatus;
            return;
        }
        _running = false;
        _phase = Phase.Done;
        try
        {
            _kill?.Stop(Plugin.Context);
            _teleport?.Stop(Plugin.Context);
            Plugin.Context.Navmesh.Stop();
            Plugin.Context.Rotation.Disable();
            Combat.CombatAssist.Disengage(Plugin.Context);
        }
        catch
        {
            // Debug cleanup must not throw.
        }
        Plugin.Context.CurrentObjective = _previousObjective;
        _previousObjective = null;
        _teleport = null;
        _teleportStep = null;
        _kill = null;
        _killStep = null;
        _objective = null;
        _status = finalStatus ?? (_status.Length > 0 ? _status : "已停止");
        DebugLog.Info($"[合成KillTarget测试] 结束：{_status}");
    }

    public static void Tick()
    {
        if (!_running)
            return;
        if (!Plugin.ClientState.IsLoggedIn)
        {
            Stop("未登录，已停止");
            return;
        }

        var ctx = Plugin.Context;
        var now = Environment.TickCount64;
        if (now - _startedAt > TimeoutMs)
        {
            Stop("合成 KillTarget 测试超时");
            return;
        }

        switch (_phase)
        {
            case Phase.Teleport:
                if (_teleport is null || _teleportStep is null)
                {
                    Stop("传送流程丢失");
                    return;
                }
                var ts = _teleport.Update(_teleportStep, ctx);
                if (ts == ExecutorStatus.Failed)
                {
                    Stop("传送失败");
                }
                else if (ts == ExecutorStatus.Complete)
                {
                    _teleport.Stop(ctx);
                    _teleport = null;
                    _teleportStep = null;
                    _kill = new KillTargetExecutor();
                    _kill.Start(_killStep!, ctx);
                    _phase = Phase.Kill;
                    _status = "合成 KillTarget 运行中（Approach + TryAcquireKillTarget）...";
                    DebugLog.Info("[合成KillTarget测试] 开始合成 KillTarget");
                }
                break;

            case Phase.Kill:
                if (_kill is null || _killStep is null)
                {
                    Stop("KillTarget 流程丢失");
                    return;
                }

                var ks = _kill.Update(_killStep, ctx);
                if (ks == ExecutorStatus.Failed)
                {
                    Stop("合成 KillTarget 失败");
                    break;
                }
                if (ks == ExecutorStatus.Complete)
                {
                    Stop("合成 KillTarget 报告完成（合成目标不应发生）");
                    break;
                }

                // The formal executor owns target acquisition and combat. Stop on its OWN kill of
                // a step target: observing any same-named object disappear is not proof this
                // executor killed it, and LocalKills alone would also count an aggroed add.
                var targetKills = _kill.KillsFor(TargetName);
                if (targetKills > 0)
                {
                    Stop($"合成目标已击杀（{TargetName} 本地计数 {targetKills}）");
                    break;
                }

                if (_kill.EngagedId != 0)
                {
                    var target = Plugin.TargetManager.Target;
                    var dist = target is null
                        ? 0f
                        : Vector3.Distance(Plugin.ObjectTable.LocalPlayer?.Position ?? default, target.Position);
                    _status = $"合成目标已交战：{TargetName}（{dist:0.0}y）...";
                }
                break;
        }
    }
}
