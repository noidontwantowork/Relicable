using System;
using System.Collections.Generic;
using System.Numerics;
using Relicable.Diagnostics;
using Relicable.Model;

namespace Relicable.Steps;

// Debug-only driver for the U'Ghamaro approach. It uses the SAME ApproachPathDriver and the same
// authored ApproachAreas path as KillTargetExecutor, so testing does not depend on still having
// book 7/423 active. Modes:
//   navigate   - normal path to P1, then walk the authored P1-P3 route; no target/combat.
//   noPath     - the A control: same teleport and same P3 endpoint, but with NO ApproachPath;
//                normal navigation only, so the authored route is the only variable.
//   pull       - manual debug pull via FindNamed/manual travel; NOT KillTargetExecutor.
public static class ApproachPathTestRunner
{
    private enum Phase { Teleport, Approach, Target, NoPathControl, Done }

    private const uint OuterLaNoscea = 180;
    private const string TargetName = "精英巡逻员";
    private const long TargetWaitMs = 30_000;
    private const long NoPathTimeoutMs = 90_000;

    private static bool _running;
    private static bool _engage;
    private static bool _pull;
    private static bool _control;
    private static bool _noPathControl;
    private static Vector3 _noPathDestination;
    private static string _targetName = TargetName;
    private static Phase _phase;
    private static AetheryteTeleportExecutor? _teleport;
    private static StepData? _teleportStep;
    private static List<Vector3>? _path;
    private static Vector3 _targetPos;
    private static bool _hasMob;
    private static bool _engaged;
    private static Vector3 _mobPos;
    private static readonly ApproachPathDriver Driver = new();
    private static long _phaseAt;
    private static string _status = string.Empty;

    public static bool IsRunning => _running;
    public static string Status => _status;

    public static void Start(bool engage)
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

        var pos = Data.BraveBookPositions.MonsterWorld(423);
        var path = Data.ApproachAreas.PathFor(OuterLaNoscea, pos);
        if (path is null || path.Count == 0)
        {
            _status = "423 未命中 ApproachArea / 没有路径。";
            return;
        }

        var aetheryte = Data.Locations.AetheryteForTerritory(OuterLaNoscea, pos);
        if (aetheryte == 0)
        {
            _status = "找不到拉外以太之光。";
            return;
        }

        Begin(aetheryte, pos ?? default, path, engage, pull: engage, control: false, TargetName);
    }

    // Non-拉外 control: uses a known MonsterNoteTarget outside the ApproachArea and must NOT take
    // the cave approach. It simply teleports and travels to that target.
    public static void StartControl()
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

        const uint row = 416;
        var territory = Data.BraveBookPositions.MonsterTerritory(row);
        var pos = Data.BraveBookPositions.MonsterWorld(row);
        if (territory == 0 || pos is null)
        {
            _status = "非拉外对照目标 416 没有坐标。";
            return;
        }
        if (Data.ApproachAreas.PathFor(territory, pos) is not null)
        {
            _status = "对照目标 416 意外命中 ApproachArea，跳过。";
            return;
        }

        var aetheryte = Data.Locations.AetheryteForTerritory(territory, pos);
        if (aetheryte == 0)
        {
            _status = "非拉外对照目标找不到以太之光。";
            return;
        }

        var name = Data.Sheets.MonsterName(row);
        if (string.IsNullOrWhiteSpace(name))
        {
            _status = $"对照目标 {row} 名称解析失败，无法验证。";
            return;
        }
        // The 416 smoke test only validates that normal navigation reaches a target; it must not
        // keep a pull running (which would block the main automation until the user stops it).
        Begin(aetheryte, pos.Value, path: null, engage: true, pull: false, control: true, name);
    }

    // The actual control for the approach test: SAME territory, SAME aetheryte, SAME P3 endpoint,
    // but no ApproachPath. The authored route is the only variable. It only navigates; it never
    // acquires a target or enters combat.
    public static void StartNoPathControl()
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

        var pos = Data.BraveBookPositions.MonsterWorld(423);
        var path = Data.ApproachAreas.PathFor(OuterLaNoscea, pos);
        if (pos is null || path is null || path.Count == 0)
        {
            _status = "423 没有 authored 坐标或 ApproachPath，无法建立同终点对照。";
            return;
        }

        var aetheryte = Data.Locations.AetheryteForTerritory(OuterLaNoscea, pos);
        if (aetheryte == 0)
        {
            _status = "找不到拉外以太之光。";
            return;
        }

        Begin(aetheryte, pos.Value, path: null, engage: false, pull: false, control: true,
            targetName: "423 P3（无路径对照）");
        _noPathControl = true;
        _noPathDestination = path[^1];
        _status = $"对照：传送拉外，不使用 ApproachPath，普通寻路到 P3 <{_noPathDestination.X:0.0}, " +
                  $"{_noPathDestination.Y:0.0}, {_noPathDestination.Z:0.0}>...";
        DebugLog.Info("[拉外对照] 开始：无 ApproachPath，普通寻路到 P3");
    }

    private static void Begin(uint aetheryte, Vector3 pos, List<Vector3>? path,
        bool engage, bool pull, bool control, string targetName)
    {
        _engage = engage;
        _pull = pull;
        _control = control;
        _targetName = targetName;
        _path = path;
        _targetPos = pos;
        _hasMob = false;
        _engaged = false;
        _noPathControl = false;
        _noPathDestination = default;
        _mobPos = default;
        Driver.Reset();
        _phase = Phase.Teleport;
        _phaseAt = Environment.TickCount64;
        _running = true;
        _teleport = new AetheryteTeleportExecutor();
        _teleportStep = new StepData { Type = StepType.AetheryteTeleport, AetheryteId = aetheryte };
        _teleport.Start(_teleportStep, Plugin.Context);
        _status = control
            ? $"非拉外对照：传送 {aetheryte} → {targetName}..."
            : $"传送拉外（aetheryte {aetheryte}）...";
        DebugLog.Info($"[拉外测试] 开始：{(control ? "非拉外对照" : engage ? "拉怪" : "只导航")}，目标 {targetName}");
    }

    public static void Stop()
    {
        if (!_running)
            return;
        Finish("已停止");
    }

    // Every terminal path goes through here: a debug test must never leave navigation, the
    // rotation, or CombatAssist engaged after its button/row is no longer running.
    private static void Finish(string status)
    {
        _running = false;
        _phase = Phase.Done;
        try
        {
            _teleport?.Stop(Plugin.Context);
            Driver.MarkDone(Plugin.Context, "DebugApproach");
            Plugin.Context.Navmesh.Stop();
            Plugin.Context.Rotation.Disable();
            Combat.CombatAssist.Disengage(Plugin.Context);
        }
        catch
        {
            // Debug cleanup must not throw.
        }
        _teleport = null;
        _teleportStep = null;
        _path = null;
        _engaged = false;
        _noPathControl = false;
        _noPathDestination = default;
        _status = status;
        DebugLog.Info($"[拉外测试] 结束：{status}");
    }

    public static void Tick()
    {
        if (!_running)
            return;
        if (!Plugin.ClientState.IsLoggedIn)
        {
            Finish("未登录，已停止");
            return;
        }

        var ctx = Plugin.Context;
        var now = Environment.TickCount64;

        switch (_phase)
        {
            case Phase.Teleport:
                if (_teleport is null || _teleportStep is null)
                {
                    Finish("传送流程丢失");
                    return;
                }
                var ts = _teleport.Update(_teleportStep, ctx);
                if (ts == ExecutorStatus.Failed)
                {
                    Finish("传送失败");
                }
                else if (ts == ExecutorStatus.Complete)
                {
                    _teleport.Stop(ctx);
                    _teleport = null;
                    _teleportStep = null;
                    _phase = _control
                        ? (_noPathControl ? Phase.NoPathControl : Phase.Target)
                        : Phase.Approach;
                    _phaseAt = now;
                    _status = _noPathControl
                        ? $"对照：普通寻路到 P3 <{_noPathDestination.X:0.0}, {_noPathDestination.Y:0.0}, {_noPathDestination.Z:0.0}>（无 ApproachPath）..."
                        : _control
                            ? $"非拉外对照：前往 {_targetName}..."
                            : "到达拉外；前往 P1（远距离会骑乘/飞行）...";
                    DebugLog.Info(_noPathControl
                        ? "[拉外对照] 到达区域，普通寻路到 P3（无 ApproachPath）"
                        : _control
                            ? "[拉外测试] 非拉外对照，前往目标"
                            : "[拉外测试] 到达区域，前往 P1");
                }
                break;

            case Phase.Approach:
                var me = Plugin.ObjectTable.LocalPlayer?.Position ?? _targetPos;
                if (Driver.Tick(ctx, _path!, me, "DebugApproach"))
                {
                    if (Driver.Failed)
                    {
                        Finish($"Approach 失败：{Driver.Failure}");
                        break;
                    }
                    Driver.MarkDone(ctx, "DebugApproach");
                    if (!_engage)
                    {
                        Finish($"P1-P3 完成（距 P3 {Vector3.Distance(me, _path![^1]):0}y）；" +
                               $"目标搜索点距离 {Vector3.Distance(me, _targetPos):0}y（未拉怪）");
                        break;
                    }
                    _phase = Phase.Target;
                    _phaseAt = now;
                    _status = "Approach 完成；等待目标下发...";
                    DebugLog.Info("[拉外测试] Approach 完成，等待目标");
                }
                break;

            case Phase.NoPathControl:
                var noPathMe = meOrTarget();
                var noPathDist = Vector3.Distance(noPathMe, _noPathDestination);
                if (noPathDist <= 5f)
                {
                    Finish($"对照到达 P3（无 ApproachPath）：距终点 {noPathDist:0}y，未拉怪");
                    break;
                }

                Combat.Mount.EnsureMounted(ctx, noPathDist);
                ctx.Navmesh.MoveCloseTo(_noPathDestination, Flight.ShouldFly(ctx, noPathDist), 3f);
                _status = $"对照：普通寻路到 P3 {noPathDist:0}y（无 ApproachPath，不拉怪）";
                if (now - _phaseAt > NoPathTimeoutMs)
                    Finish($"对照超时：距 P3 {noPathDist:0}y（无 ApproachPath，未到达）");
                break;

            case Phase.Target:
                var mob = ctx.Targeting.FindNamed(_targetName);
                if (mob is not null)
                {
                    _hasMob = true;
                    _mobPos = mob.Position;
                    ctx.Targeting.SetTarget(mob);
                }

                // Once the mob has streamed in, commit to it. Do NOT alternate back to the
                // authored search anchor on a tick where FindNamed briefly returns null; that is
                // what made the character shuttle between 141,-699 and 177,-654 forever.
                if (_hasMob)
                {
                    var target = mob?.Position ?? _mobPos;
                    var dist = Vector3.Distance(meOrTarget(), target);

                    if (dist <= 5f)
                    {
                        // The control only proves the target is reachable by normal navigation;
                        // it must not leave a live pull running and block the main automation.
                        if (!_pull)
                        {
                            Finish($"已到达 {_targetName} 附近（对照，未拉怪）");
                            break;
                        }

                        // Stay in the pull instead of ending the test in the same tick it reaches
                        // the mob: the button is a "pull" test, so the character must actually
                        // fight until the user presses Stop (which runs Finish and cleans up).
                        if (mob is not null && !_engaged)
                        {
                            // RSR cannot act while mounted/airborne. Ground first so "拉怪中"
                            // is a real combat state; landing may dismount, which is required.
                            if (!Combat.Mount.IsGrounded())
                            {
                                var grounding = Combat.Mount.EnsureGrounded(ctx, target, out _);
                                if (grounding == Combat.GroundingResult.Unreachable)
                                {
                                    Finish($"到达 {_targetName} 但无法落地：{ctx.Landing.Reason}");
                                    break;
                                }
                                _status = $"到达 {_targetName}，落地中...";
                                break;
                            }

                            _engaged = true;
                            ctx.Navmesh.Stop();
                            ctx.Rotation.EnableManual();
                            Combat.CombatAssist.Engage(ctx);
                            DebugLog.Info("[拉外测试] 已落地，开始拉怪；保持到停止");
                        }
                        _status = mob is not null
                            ? (_engaged
                                ? $"拉怪中：{_targetName}（{dist:0}y），点击停止结束"
                                : $"到达 {_targetName}，等待落地...")
                            : $"{_targetName} 暂时不可选；保持拉怪，点击停止结束";
                        break;
                    }

                    if (_engaged)
                        ctx.Navmesh.MoveCloseTo(target, false, 3f);
                    else
                        TravelTo(ctx, target);
                    _status = mob is not null
                        ? $"发现 {_targetName}：{dist:0}y；靠近中"
                        : $"目标暂时不可选；继续前往最后位置 {dist:0}y";
                    break;
                }

                // Never seen yet: go to the authored search anchor so the server streams it in.
                var anchor = ctx.Navmesh.LandableFloorForMapPoint(_targetPos) ?? _targetPos;
                if (Vector3.Distance(meOrTarget(), anchor) > 5f)
                {
                    TravelTo(ctx, anchor);
                    _status = $"目标未出现；前往搜索点 {Vector3.Distance(meOrTarget(), anchor):0}y";
                }
                else
                {
                    _status = "目标搜索点已到达；等待目标下发";
                }

                if (now - _phaseAt > TargetWaitMs)
                    Finish("Approach 完成，但目标未在探测范围内出现");
                break;
        }
    }

    private static void TravelTo(ExecutionContext ctx, Vector3 dest)
    {
        var me = Plugin.ObjectTable.LocalPlayer?.Position ?? dest;
        var dist = Vector3.Distance(me, dest);
        Combat.Mount.EnsureMounted(ctx, dist);
        ctx.Navmesh.MoveCloseTo(dest, Flight.ShouldFly(ctx, dist), 3f);
    }

    private static Vector3 meOrTarget()
        => Plugin.ObjectTable.LocalPlayer?.Position ?? _targetPos;
}
