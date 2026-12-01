using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Relicable.Diagnostics;
using Relicable.Model;

namespace Relicable.Steps;

// One-shot ground approach for targets behind a cave/level transition. Shared by the formal
// KillTargetExecutor and the debug runner so the debug path is the same code as production.
//
// Flow:
//   normal pathfind/mount/fly to P1 -> Path.MoveTo(P1..Pn, fly=false) -> landed -> done.
//
// Path.MoveTo does not pathfind; the caller must provide a safe ground polyline. This driver has
// NO retry-as-success: a short path, a stuck path, or a landing timeout is an explicit failure so
// the caller can replan or the debug UI can show exactly where it stopped.
internal sealed class ApproachPathDriver
{
    private const float ArriveRange = 5f;
    private const long EntryTimeoutMs = 60_000;
    private const long PathTimeoutMs = 60_000;
    // After the route ends, wait this long for the mount to settle on the ground.
    private const long LandWaitMs = 10_000;

    private bool _done;
    private bool _started;
    private bool _entryReached;
    private long _startedAt;
    private long _endedAt;
    private long _entrySince;
    private long _lastEntryLog;

    public bool Done => _done;
    public bool IsActive => !_done && (_started || _entrySince != 0);
    public bool Failed { get; private set; }
    public string Failure { get; private set; } = string.Empty;

    public void Reset()
    {
        _done = false;
        _started = false;
        _entryReached = false;
        _startedAt = 0;
        _endedAt = 0;
        _entrySince = 0;
        _lastEntryLog = 0;
        Failed = false;
        Failure = string.Empty;
    }

    // Target acquired or the step is stopping: don't let a Path.MoveTo list -- or the entry
    // MoveCloseTo leg -- keep moving us. This is also called before a step is stopped, when
    // _started may still be false but the entry leg is running.
    public void MarkDone(ExecutionContext ctx, string owner)
    {
        if (_done)
            return;
        ctx.Navmesh.Stop();
        // A target that loads while P1 is landing cancels the approach; the landing session must be
        // cancelled with it, or its GaveUp/Goal state leaks into the next landing attempt.
        ctx.Landing.Reset();
        _started = false;
        _done = true;
        Failed = false;
        Failure = string.Empty;
        if (DebugLog.On)
            DebugLog.Info($"{owner}: approach marked done");
    }

    // Returns true once the approach reached a terminal state (success OR failure). The caller MUST
    // check Failed. False means the approach is still in progress.
    public bool Tick(ExecutionContext ctx, IReadOnlyList<Vector3> path, Vector3 me, string owner)
    {
        if (_done)
            return true;

        var now = System.Environment.TickCount64;

        // First reach P1 by normal pathfinding. Once reached, this flag stays set: P2/P3 are
        // legitimately far from P1, and re-running this leg caused the old P1 -> P2 -> P3 -> P1 loop.
        var entry = path[0];
        var toEntry = Vector3.Distance(me, entry);
        if (!_entryReached && toEntry > ArriveRange)
        {
            if (_entrySince == 0)
                _entrySince = now;
            if (now - _entrySince > EntryTimeoutMs)
            {
                Fail(ctx, owner, $"timed out travelling to approach entry P1 ({toEntry:0}y)");
                return true;
            }
            if (ctx.Navmesh.PathfindInProgress() || ctx.Navmesh.IsRunning())
                return false;

            Combat.Mount.EnsureMounted(ctx, toEntry);
            var fly = Flight.ShouldFly(ctx, toEntry);
            if (DebugLog.On && now - _lastEntryLog > 1000)
            {
                _lastEntryLog = now;
                DebugLog.Info($"{owner}: travelling to approach entry P1 ({toEntry:0}y, {(fly ? "fly" : "ground")})");
            }
            ctx.Navmesh.MoveCloseTo(entry, fly, ArriveRange);
            return false;
        }
        _entryReached = true;
        _entrySince = 0;

        if (!_started)
        {
            if (ctx.Navmesh.PathfindInProgress())
                return false;
            if (ctx.Navmesh.IsRunning())
            {
                ctx.Navmesh.Stop();
                return false;
            }
            // A mounted character IS the valid starting state for a ground Path.MoveTo, including
            // while in flight: the live trace shows the P1-P3 route itself descends the mount and
            // reaches P3 on foot. Do NOT require a separate landing/dismount here. The previous
            // EnsureGrounded gate got stuck flying at <70.8,58.0,-511> because its pad was only
            // 4.2y away and 2.4y below; vnav kept queuing a fly-to without moving.
            //
            // Only wait when the character is neither grounded nor mounted (falling / unmounting).
            if (!Combat.Mount.IsGrounded() && !Plugin.Condition[ConditionFlag.Mounted])
                return false;

            var route = RemainingApproach(path, me);
            if (route.Count == 0)
            {
                _done = true;
                if (DebugLog.On)
                    DebugLog.Info($"{owner}: approach already at the route end");
                return true;
            }

            ctx.Navmesh.Stop();
            if (!ctx.Navmesh.MovePath(route, fly: false))
            {
                Fail(ctx, owner, "Path.MoveTo unavailable");
                return true;
            }

            _started = true;
            _startedAt = now;
            _endedAt = 0;
            if (DebugLog.On)
                DebugLog.Info($"{owner}: Path.MoveTo {route.Count} ground waypoints");
            return false;
        }

        if (ctx.Navmesh.IsRunning())
        {
            if (now - _startedAt > PathTimeoutMs)
            {
                ctx.Navmesh.Stop();
                Fail(ctx, owner, $"Path.MoveTo still running after {PathTimeoutMs / 1000}s");
                return true;
            }
            return false;
        }

        // The list ended. It must have ended at P_n; anything else is a hard failure, never a
        // retry-as-success. The old MaxTries retry masked the self-inflicted P1 re-entry.
        var last = path[^1];
        var cur = Plugin.ObjectTable.LocalPlayer?.Position ?? last;
        var toEnd = Vector3.Distance(cur, last);
        if (toEnd > ArriveRange)
        {
            Fail(ctx, owner, $"Path.MoveTo ended {toEnd:0}y short of P{path.Count} at {Vec(cur)}");
            return true;
        }

        if (!Combat.Mount.IsLandedMounted() && !Combat.Mount.IsGrounded())
        {
            if (_endedAt == 0)
                _endedAt = now;
            if (now - _endedAt > LandWaitMs)
            {
                Fail(ctx, owner, "route finished but player is still airborne");
                return true;
            }
            return false;
        }

        _done = true;
        _started = false;
        if (DebugLog.On)
            DebugLog.Info($"{owner}: approach complete; continuing to the spawn anchor");
        return true;
    }

    private void Fail(ExecutionContext ctx, string owner, string reason)
    {
        // The entry leg uses MoveCloseTo, so a failure before _started still owns navigation.
        // Stop it here; the debug runner relies on Fail() being self-contained. Also clear the
        // landing session: a GaveUp session still holding P1 would make the next attempt return
        // Unreachable immediately instead of actually retrying.
        ctx.Navmesh.Stop();
        ctx.Landing.Reset();
        Failed = true;
        Failure = reason;
        _done = true;
        _started = false;
        DebugLog.Warn($"{owner}: approach failed: {reason}");
    }

    private static List<Vector3> RemainingApproach(IReadOnlyList<Vector3> path, Vector3 me)
    {
        if (path.Count == 0)
            return new List<Vector3>();

        var start = 0;
        while (start < path.Count - 1)
        {
            var dCur = Vector3.Distance(me, path[start]);
            var dNext = Vector3.Distance(me, path[start + 1]);
            if (dCur <= ArriveRange || dNext < dCur)
                start++;
            else
                break;
        }

        var result = new List<Vector3>(path.Count - start);
        for (var i = start; i < path.Count; i++)
            result.Add(path[i]);
        return result;
    }

    private static string Vec(Vector3 v)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{v.X:F1},{v.Y:F1},{v.Z:F1}");
}
