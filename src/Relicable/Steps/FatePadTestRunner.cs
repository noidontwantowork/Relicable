using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Relicable.Data;
using Relicable.Model;
using Relicable.Steps.Combat;

namespace Relicable.Steps;

// Debug-only: walk ONE authored FATE staging point at a time (BraveBookPositions.Fates) and check
// that the executor's own path can actually reach it in game.
//
// The flow is the REAL one, not a shortcut:
//   * travel      -> AetheryteTeleportExecutor (the same step the objectives run);
//   * staging     -> the exact branch of ParticipateFateExecutor: MapFlag.Set(stagePos), resolve
//                    NavmeshIpc.LandableFloorForMapPoint, >5y => Mount.EnsureMounted + MoveCloseTo
//                    with Flight.ShouldFly, <=5y => Mount.EnsureGrounded (which owns the landing
//                    pads and the dismount checks).
// So a point that flies but refuses to dismount is reported as a failure, and the position that
// ends up under the character is the one the automation would stand on.
//
// Driven from Plugin.OnUpdate on the framework thread. Refuses to run while the automation is
// active: both sides would issue teleports/landing commands against the same LandingSession.
//
// The board (one Entry per authored FATE) is persistent, so testing entries one by one keeps the
// earlier results on screen.
public static class FatePadTestRunner
{
    public enum Result
    {
        Pending,
        Arrived,
        NoFloor,
        Timeout,
        Unreachable,
    }

    public sealed class Entry
    {
        public uint FateId;
        public string Name = string.Empty;
        public uint Territory;
        public Vector3 Target;
        public bool HasTarget = true;
        public Vector3? Floor;
        public float Horiz;
        public float Vert;
        public long ElapsedMs;
        public Result Result;
        public string Note = string.Empty;
    }

    private const long PointTimeoutMs = 90_000;
    private const long SettleMs = 2_000;
    private const long NoFloorWaitMs = 20_000;
    private const float ArriveRange = 3f;
    // ParticipateFateExecutor's own staging threshold: beyond this it mounts and moves, inside it
    // lands. Kept identical so the test stands where the real objective stands.
    private const float StagingMoveDistance = 5f;

    private static readonly AetheryteTeleportExecutor Tele = new();

    private static List<Entry>? _board;
    private static bool _running;
    private static List<Entry> _queue = new();
    private static int _index;
    private static Entry? _current;
    private static int _phase; // 0 teleport, 1 stage (move/land)
    private static long _phaseStart;
    private static long _entryStart;
    private static StepData? _teleStep;
    private static bool _teleStarted;
    private static bool _flagged;

    public static bool IsRunning => _running;
    public static string Status = string.Empty;

    // Every authored point, in display order. Built once; results survive between single runs.
    public static IReadOnlyList<Entry> Results => _board ??= BuildBoard();

    public static void StartSingle(uint fateId)
    {
        if (_running)
            return;
        if (Plugin.AutomationRunning)
        {
            Status = "自动化正在运行，先停止再测试。";
            return;
        }
        if (Plugin.ObjectTable.LocalPlayer is null)
        {
            Status = "未登录。";
            return;
        }
        if (Results.FirstOrDefault(x => x.FateId == fateId) is not { } entry)
        {
            Status = $"FATE {fateId} 没有可用点位。";
            return;
        }
        if (!entry.HasTarget)
        {
            Status = $"FATE {fateId} {entry.Name}：没有可解析的世界坐标。";
            return;
        }

        entry.Result = Result.Pending;
        entry.Floor = null;
        entry.Horiz = 0;
        entry.Vert = 0;
        entry.ElapsedMs = 0;
        entry.Note = string.Empty;

        _queue = new List<Entry> { entry };
        _index = 0;
        _current = null;
        _phase = 0;
        _phaseStart = 0;
        _entryStart = 0;
        _teleStep = null;
        _teleStarted = false;
        _flagged = false;
        _running = true;
        Status = $"开始测试 FATE {entry.FateId} {entry.Name}（区域 {entry.Territory}）";
        Diagnostics.DebugLog.Info($"[FATE测试] {Status}");
    }

    public static void Stop()
    {
        if (!_running)
            return;
        _running = false;
        _current = null;
        StopExecutors();
        Status = "已停止";
        Diagnostics.DebugLog.Info("[FATE测试] 已停止");
    }

    public static void Tick()
    {
        if (!_running)
            return;
        if (!Plugin.ClientState.IsLoggedIn)
        {
            Stop();
            return;
        }

        var ctx = Plugin.Context;
        var now = Environment.TickCount64;

        if (_current is null)
        {
            if (_index >= _queue.Count)
            {
                Finish();
                return;
            }

            _current = _queue[_index];
            _phase = 0;
            _phaseStart = now;
            _entryStart = now;
            _teleStep = null;
            _teleStarted = false;
            _flagged = false;
            ctx.Navmesh.Stop();
            Mount.ResetLanding(ctx);
            Status = $"FATE {_current.FateId} {_current.Name}：前往区域 {_current.Territory}";
            Diagnostics.DebugLog.Info($"[FATE测试] {Status}");
            return;
        }

        var e = _current;
        if (Plugin.ObjectTable.LocalPlayer is not { } player)
            return;
        var pos = player.Position;

        // Travel: the real AetheryteTeleport step (it handles cast/zone/retry, and refuses in combat).
        if (_phase == 0)
        {
            if (Plugin.ClientState.TerritoryType == e.Territory && !InTransition)
            {
                _phase = 1;
                _phaseStart = now;
                Status = $"FATE {e.FateId} {e.Name}：已到区域，解析落点";
                return;
            }

            if (!_teleStarted)
            {
                var aeth = Locations.NearestAetheryteToWorld(
                               e.Territory, Locations.MapForTerritory(e.Territory), e.Target)?.AetheryteId
                           ?? Locations.AetheryteForTerritory(e.Territory, e.Target);
                if (aeth == 0)
                {
                    Fail(e, Result.Timeout, "没有可用的以太之光");
                    return;
                }
                _teleStep = new StepData { Type = StepType.AetheryteTeleport, AetheryteId = aeth };
                Tele.Start(_teleStep, ctx);
                _teleStarted = true;
                Diagnostics.DebugLog.Info($"[FATE测试] 传送步骤 -> 以太之光 {aeth}（区域 {e.Territory}）");
                return;
            }

            var ts = Tele.Update(_teleStep!, ctx);
            if (ts == ExecutorStatus.Failed)
            {
                Fail(e, Result.Timeout, "传送步骤失败");
                return;
            }
            if (ts == ExecutorStatus.Complete)
            {
                _phase = 1;
                _phaseStart = now;
                Status = $"FATE {e.FateId} {e.Name}：已到区域，解析落点";
            }
            return;
        }

        // Staging: the exact ParticipateFateExecutor branch.
        if (_phase == 1)
        {
            if (now - _phaseStart < SettleMs)
                return;

            if (!_flagged)
            {
                if (MapFlag.Set(e.Target))
                    _flagged = true;
            }

            // Direct-staging FATEs: mirror the formal branch -- fly to the configured point
            // verbatim and dismount there (no floor snap / pad search).
            if (BraveBookPositions.UseDirectStaging(e.FateId))
            {
                var d633 = Vector3.Distance(pos, e.Target);
                if (d633 > 3f)
                {
                    Mount.EnsureMounted(ctx, d633);
                    ctx.Navmesh.MoveCloseTo(e.Target, Flight.ZoneAllowsFlight(ctx), 2f);
                    if (now - _phaseStart > PointTimeoutMs)
                        Fail(e, Result.Timeout, $"飞行超时（剩余 {d633:0.0}y）");
                    return;
                }

                if (Mount.IsGrounded())
                {
                    e.Horiz = Horiz(pos, e.Target);
                    e.Vert = Math.Abs(pos.Y - e.Target.Y);
                    e.ElapsedMs = now - _entryStart;
                    e.Result = Result.Arrived;
                    Advance();
                    return;
                }

                Mount.EnsureDismounted();
                if (now - _phaseStart > PointTimeoutMs)
                    Fail(e, Result.Timeout, "下坐骑超时");
                return;
            }

            e.Floor ??= ctx.Navmesh.LandableFloorForMapPoint(e.Target);
            if (e.Floor is not { } floor)
            {
                if (now - _phaseStart > NoFloorWaitMs)
                    Fail(e, Result.NoFloor, "落点 XZ 无可用网格");
                return;
            }

            var d = Vector3.Distance(pos, floor);
            if (d > StagingMoveDistance)
            {
                Mount.EnsureMounted(ctx, d);
                ctx.Navmesh.MoveCloseTo(floor, Flight.ShouldFly(ctx, d), ArriveRange);
                if (now - _phaseStart > PointTimeoutMs)
                    Fail(e, Result.Timeout, $"飞行超时（剩余 {d:0.0}y）");
                return;
            }

            // At the staging spot: LAND + dismount exactly as the real objective does, then report.
            var g = Mount.EnsureGrounded(ctx, floor, out _);
            if (g == GroundingResult.Grounded && Mount.IsGrounded())
            {
                e.Horiz = Horiz(pos, floor);
                e.Vert = Math.Abs(pos.Y - floor.Y);
                e.ElapsedMs = now - _entryStart;
                e.Result = Result.Arrived;
                e.Note = string.Empty;
                Diagnostics.DebugLog.Info(
                    $"[FATE测试] 到达 FATE {e.FateId} {e.Name} (horiz={e.Horiz:0.0} vert={e.Vert:0.0} {e.ElapsedMs / 1000.0:0.0}s)");
                Advance();
                return;
            }

            if (g == GroundingResult.Unreachable)
            {
                Fail(e, Result.Unreachable, "落点拒绝落地/下坐骑");
                return;
            }

            if (now - _phaseStart > PointTimeoutMs)
                Fail(e, Result.Timeout, "落地超时");
        }
    }

    private static void Advance()
    {
        _current = null;
        _index++;
        if (_index >= _queue.Count)
            Finish();
    }

    private static void Fail(Entry e, Result result, string note)
    {
        var target = e.Floor ?? e.Target;
        var pos = Plugin.ObjectTable.LocalPlayer?.Position ?? target;
        e.Horiz = Horiz(pos, target);
        e.Vert = Math.Abs(pos.Y - target.Y);
        e.ElapsedMs = Environment.TickCount64 - _entryStart;
        e.Result = result;
        e.Note = note;
        Diagnostics.DebugLog.Warn(
            $"[FATE测试] 失败 FATE {e.FateId} {e.Name}：{note} (horiz={e.Horiz:0.0} vert={e.Vert:0.0} {e.ElapsedMs / 1000.0:0.0}s)");
        Advance();
    }

    private static void Finish()
    {
        _running = false;
        _current = null;
        StopExecutors();
        var ok = _queue.Count(x => x.Result == Result.Arrived);
        Status = $"完成：{ok}/{_queue.Count} 到达";
        Diagnostics.DebugLog.Info($"[FATE测试] {Status}");
    }

    private static void StopExecutors()
    {
        var ctx = Plugin.Context;
        if (_teleStarted)
            Tele.Stop(ctx);
        _teleStarted = false;
        ctx.Navmesh.Stop();
        Mount.ResetLanding(ctx);
    }

    private static List<Entry> BuildBoard()
    {
        var list = new List<Entry>();
        var noTarget = 0;
        foreach (var kv in BraveBookPositions.Fates.OrderBy(k => k.Value.Territory).ThenBy(k => k.Key))
        {
            // Every authored FATE gets a row. FateWorld is the authoritative resolver; if it cannot
            // convert (sheet row unavailable) fall back to the raw map conversion so the entry is
            // still listed -- a missing row here would read as "this FATE has no point" when the
            // real problem is the lookup, and the UI reports the no-coordinate case explicitly.
            var world = BraveBookPositions.FateWorld(kv.Key);
            var hasTarget = world is not null;
            if (world is null)
            {
                try
                {
                    world = MapCoords.MapToWorld(kv.Value.Territory, kv.Value.X, kv.Value.Y);
                    hasTarget = true;
                }
                catch
                {
                    world = Vector3.Zero;
                    noTarget++;
                }
            }

            list.Add(new Entry
            {
                FateId = kv.Key,
                Name = Sheets.FateName(kv.Key),
                Territory = kv.Value.Territory,
                Target = world!.Value,
                HasTarget = hasTarget,
                Result = Result.Pending,
            });
        }

        Diagnostics.DebugLog.Info(
            $"[FATE测试] 点位清单 {list.Count} 条" + (noTarget > 0 ? $"（{noTarget} 条无坐标）" : string.Empty));
        return list;
    }

    private static bool InTransition
        => Plugin.Condition[ConditionFlag.BetweenAreas]
           || Plugin.Condition[ConditionFlag.BetweenAreas51];

    private static float Horiz(Vector3 a, Vector3 b)
        => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));
}

