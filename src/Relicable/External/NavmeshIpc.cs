using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Relicable.External.Ipc;

namespace Relicable.External;

// Hardened wrapper over the vnavmesh IPC surface (confirmed from IPCProvider.cs).
//
// Per-frame cost: status gates (IsReady, PathfindInProgress, IsRunning) are read
// through Cached so polling them every tick collapses to one call per TTL window.
//
// Command re-firing: MoveTo/MoveCloseTo are edge-triggered on destination, and a
// move is only re-issued when the destination changes OR movement has stopped
// short. Calling them every tick with the same destination is a no-op.
//
// Readiness: every gate is guarded by ICallGateSubscriber.HasFunction (Funcs) or
// HasAction (the void Path.Stop), so a
// missing or unloaded vnavmesh never throws; calls become no-ops/fallbacks.
//
// Navex native path: NavexBridge answers the vnavmesh gates by calling Navex's pure
// FlightPlanner directly, which has no takeoff/landing transitions and no ground
// fallback, so a valid ground destination fails with "Flight Failed ... steps=0,
// rejected". When Navex itself is loaded, drive Navex's MoveExecutor instead:
// Move.To with Hybrid mode runs Navex's HybridPlanner (the same path as a manual
// Navex flight) and handles takeoff/landing/ground fallback on its own.
public sealed class NavmeshIpc
{
    private readonly ICallGateSubscriber<bool> _isReady;
    private readonly ICallGateSubscriber<Vector3?> _flagToPoint;
    private readonly ICallGateSubscriber<Vector3, bool, bool> _moveTo;
    private readonly ICallGateSubscriber<Vector3, bool, float, bool> _moveCloseTo;
    private readonly ICallGateSubscriber<bool> _pathfindInProgress;
    private readonly ICallGateSubscriber<object> _stop;
    private readonly ICallGateSubscriber<bool> _isRunning;
    private readonly ICallGateSubscriber<List<Vector3>, bool, object> _pathMoveTo;
    private readonly ICallGateSubscriber<Vector3, bool, float, Vector3?> _pointOnFloor;
    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> _nearestPoint;
    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> _nearestPointReachable;
    private readonly ICallGateSubscriber<float> _buildProgress;
    private readonly ICallGateSubscriber<bool> _reload;

    // Navex native gates ("Navex." prefix, PluginIPC.cs). Values match
    // Navex.Core.Navigation.Enums.NavigationMode and Navex.Runtime.NavigationPlanState.
    private const int NavexModeHybrid = 0;
    private const int NavexModeGround = 1;
    private const int NavexStatePlanning = 1;
    private const int NavexStateReady = 2;
    private const int NavexStateMoving = 3;
    private const int NavexStatePaused = 4;
    private const int NavexStateArrived = 5;
    private const int NavexStatePlanFailed = 8;

    // Consecutive failed plan requests for the same destination before we give up on
    // that coordinate and head for the map flag Relicable placed instead.
    private const int PlanFailureThreshold = 5;
    // A non-Navex pathfind that neither reports in-progress nor starts moving after
    // this long counts as failed (the vnavmesh gate exposes no failure status).
    private const long PlanFailureGraceMs = 1500;
    // The existing map flag is treated as "ours" only when it sits this close
    // (horizontal) to the destination that failed; otherwise we place it first.
    private const float FlagFallbackSlack = 50f;

    private readonly ICallGateSubscriber<Vector3, int, float, ulong> _navexMoveTo;
    private readonly ICallGateSubscriber<object> _navexStop;
    private readonly ICallGateSubscriber<ulong> _navexCurrentPlanId;
    private readonly ICallGateSubscriber<ulong, (int State, int PathStatus, int CurrentStep, int TotalSteps, int CurrentAction, Vector3? Destination, List<Vector3> Waypoints)> _navexPlanInfo;
    private readonly ICallGateSubscriber<Vector3?> _navexResolveFlag;

    private readonly Cached<bool> _isReadyCache;
    private readonly Cached<bool> _pathfindCache;
    private readonly Cached<bool> _runningCache;
    private readonly Cached<bool> _navexPlanningCache;
    private readonly Cached<bool> _navexMovingCache;

    // Edge-trigger keyed on the last move request. We re-issue only on change.
    private (Vector3 dest, bool fly, float range)? _lastMove;
    // When the destination is unchanged but vnav has stopped, re-issue at most this
    // often (ms) so a stopped-short move still recovers without per-tick re-path stutter.
    private const long RetryMs = 1000;
    private long _lastIssueTicks;

    // Pathfailure tracking for the current destination (see TryResolveFlagFallback).
    private Vector3? _planTrackDest;
    private int _planFailCount;
    private Vector3? _flagFallbackFor;
    private Vector3? _flagFallbackPoint;
    private Vector3? _pendingCallerDest;
    private Vector3? _pendingTarget;
    private float _pendingRange;
    private ulong _pendingPlanId;
    private long _pendingIssueTicks;
    private bool _pendingCounted;
    private long _lastFlagResolveTicks;

    public NavmeshIpc(IDalamudPluginInterface pi)
    {
        _isReady = pi.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
        _flagToPoint = pi.GetIpcSubscriber<Vector3?>("vnavmesh.Query.Mesh.FlagToPoint");
        _moveTo = pi.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo");
        _moveCloseTo = pi.GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo");
        _pathfindInProgress = pi.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress");
        _stop = pi.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
        _isRunning = pi.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
        _pathMoveTo = pi.GetIpcSubscriber<List<Vector3>, bool, object>("vnavmesh.Path.MoveTo");
        _pointOnFloor = pi.GetIpcSubscriber<Vector3, bool, float, Vector3?>("vnavmesh.Query.Mesh.PointOnFloor");
        _nearestPoint = pi.GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPoint");
        _nearestPointReachable = pi.GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPointReachable");
        _buildProgress = pi.GetIpcSubscriber<float>("vnavmesh.Nav.BuildProgress");
        _reload = pi.GetIpcSubscriber<bool>("vnavmesh.Nav.Reload");

        _navexMoveTo = pi.GetIpcSubscriber<Vector3, int, float, ulong>("Navex.Move.To");
        _navexStop = pi.GetIpcSubscriber<object>("Navex.Move.Stop");
        _navexCurrentPlanId = pi.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID");
        _navexPlanInfo = pi.GetIpcSubscriber<ulong, (int State, int PathStatus, int CurrentStep, int TotalSteps, int CurrentAction, Vector3? Destination, List<Vector3> Waypoints)>("Navex.Plan.GetInfo");
        _navexResolveFlag = pi.GetIpcSubscriber<Vector3?>("Navex.Query.ResolveFlag");

        _isReadyCache = new Cached<bool>(() => Safe(_isReady, false), 100);
        _navexPlanningCache = new Cached<bool>(NavexIsPlanning, 15);
        _navexMovingCache = new Cached<bool>(NavexIsMoving, 15);
        _pathfindCache = new Cached<bool>(() => Safe(_pathfindInProgress, false) || _navexPlanningCache.Value, 15);
        _runningCache = new Cached<bool>(() => Safe(_isRunning, false) || _navexMovingCache.Value, 15);
    }

    // True when the core gates are registered (vnavmesh loaded). Cheap; used by
    // the controller to decide whether navigation is available before starting.
    public bool Available => _moveCloseTo.HasFunction && _isReady.HasFunction;

    // True when Navex itself is loaded and exposes the MoveExecutor gates. NavexBridge
    // (the vnavmesh-compatible front) is useless without Navex, so this is also the
    // signal that the vnavmesh gates we speak to are backed by Navex.
    private bool NavexMoveAvailable =>
        _navexMoveTo.HasFunction && _navexStop.HasAction && _navexCurrentPlanId.HasFunction;

    // Public signal for the dependency page: Navex itself (not just the vnavmesh-compatible
    // bridge) is loaded and exposes its MoveExecutor IPC.
    public bool NavexAvailable => NavexMoveAvailable;

    private int NavexPlanState(out ulong planId)
    {
        planId = 0;
        if (!_navexCurrentPlanId.HasFunction)
            return 0;
        try
        {
            planId = _navexCurrentPlanId.InvokeFunc();
            if (planId == 0)
                return 0;
            if (!_navexPlanInfo.HasFunction)
                return NavexStateMoving;
            return _navexPlanInfo.InvokeFunc(planId).State;
        }
        catch
        {
            return planId != 0 ? NavexStateMoving : 0;
        }
    }

    private bool NavexIsPlanning() => NavexMoveAvailable && NavexPlanState(out _) == NavexStatePlanning;

    // Ready is the transient state between planning and the first execution frame; count it
    // as moving so callers that wait for "not moving" never race the transition.
    private bool NavexIsMoving() =>
        NavexMoveAvailable && NavexPlanState(out _) is NavexStateReady or NavexStateMoving or NavexStatePaused;

    public bool IsReady() => _isReadyCache.Value;
    public bool PathfindInProgress() => _pathfindCache.Value;
    public bool IsRunning() => _runningCache.Value;

    // Navmesh build progress for the current zone: negative when no build is running,
    // otherwise a fraction in [0, 1] while the mesh is being built. The UI uses this
    // to show a "building X%" indicator so the player knows why navigation is waiting.
    public float BuildProgress()
    {
        if (!_buildProgress.HasFunction)
            return -1f;
        try { return _buildProgress.InvokeFunc(); }
        catch { return -1f; }
    }

    // Reload the current zone's navmesh (from cache when available). Cancels in-flight
    // pathfinds and swaps in a fresh mesh, which clears most "stuck" states without a
    // full from-scratch rebuild. Returns false if vnavmesh is unavailable.
    public bool Reload()
    {
        if (!_reload.HasFunction)
            return false;
        try { return _reload.InvokeFunc(); }
        catch { return false; }
    }

    public Vector3? FlagToPoint()
    {
        if (!_flagToPoint.HasFunction)
            return null;
        try { return _flagToPoint.InvokeFunc(); }
        catch { return null; }
    }

    // Re-path only when the destination moves more than this (yalms). Chasing a live
    // target jitters its position slightly every tick; without a deadband we restart
    // pathfinding constantly and vnav rejects the overlapping requests with
    // "Pathfinding task is in progress". 2y is well inside the executors' stop range.
    private const float RepathThreshold = 2f;

    private static bool SameTrack(Vector3 a, Vector3 b) =>
        Vector3.DistanceSquared(a, b) <= RepathThreshold * RepathThreshold;

    // Tracks the destination being planned for. A different destination (beyond the repath
    // deadband) is a fresh attempt: reset the failure streak and any flag fallback.
    private void TrackDestination(Vector3 dest)
    {
        if (_planTrackDest is { } tracked && SameTrack(tracked, dest))
            return;
        _planTrackDest = dest;
        _planFailCount = 0;
        _flagFallbackFor = null;
        _flagFallbackPoint = null;
    }

    // Classifies the outcome of the plan request we last issued to this destination.
    // Navex reports failure through Plan.GetInfo (State == PlanFailed) and success through
    // Ready/Moving/Paused/Arrived. The plain vnavmesh gate has no status IPC, so a request
    // that neither reports in-progress nor starts moving after a grace period, with the
    // player still not at the target, is counted as a failed pathfind as well.
    private void PollPendingPlan(Vector3 dest)
    {
        if (_pendingCallerDest is not { } caller || !SameTrack(caller, dest) || _pendingCounted)
            return;
        if (_pendingPlanId != 0)
        {
            if (!_navexPlanInfo.HasFunction)
                return;
            int state;
            try { state = _navexPlanInfo.InvokeFunc(_pendingPlanId).State; }
            catch { return; }
            if (state == NavexStatePlanFailed)
            {
                _pendingCounted = true;
                RecordPlanFailure(dest);
            }
            else if (state is NavexStateReady or NavexStateMoving or NavexStatePaused or NavexStateArrived)
            {
                _pendingCounted = true;
                _planFailCount = 0;
            }
            return;
        }
        if (Environment.TickCount64 - _pendingIssueTicks < PlanFailureGraceMs)
            return;
        if (PathfindInProgress() || IsRunning())
            return;
        if (Plugin.ObjectTable.LocalPlayer?.Position is { } pos
            && _pendingTarget is { } target
            && Vector3.Distance(pos, target) <= _pendingRange + 2f)
            return; // already there: arrival, not a failure
        _pendingCounted = true;
        RecordPlanFailure(dest);
    }

    private void RecordPlanFailure(Vector3 dest)
    {
        _planFailCount++;
        Diagnostics.DebugLog.Verbose($"pathfind failed ({_planFailCount}/{PlanFailureThreshold}) for {dest:0.0}");
        if (_planFailCount < PlanFailureThreshold)
            return;
        if (_flagFallbackFor is { } forDest && SameTrack(forDest, dest))
            return;
        if (Environment.TickCount64 - _lastFlagResolveTicks < RetryMs)
            return;
        _lastFlagResolveTicks = Environment.TickCount64;
        if (ResolveFlagPoint(dest) is not { } flagPoint)
            return;
        _flagFallbackFor = dest;
        _flagFallbackPoint = flagPoint;
        Diagnostics.DebugLog.Info(
            $"pathfind failed {_planFailCount} times for {dest:0.0}; heading to the map flag instead ({flagPoint:0.0})");
    }

    // The failed coordinate is commonly a map-spawn height probe that resolves to a point the
    // planner cannot connect. The map flag Relicable already placed has only XZ, which both
    // Navex (ResolveFlag / TryResolveFlagPoint) and vnavmesh (FlagToPoint) resolve to a reachable
    // point. If the current flag is not near the failed destination, place it there first.
    private Vector3? ResolveFlagPoint(Vector3 failedDest)
    {
        if (!MapFlagMatchesDestination(failedDest))
            Steps.MapFlag.Set(failedDest);
        if (NavexMoveAvailable && _navexResolveFlag.HasFunction)
        {
            try
            {
                if (_navexResolveFlag.InvokeFunc() is { } p)
                    return p;
            }
            catch { /* fall back to the vnavmesh flag query */ }
        }
        return FlagToPoint();
    }

    private static bool MapFlagMatchesDestination(Vector3 dest)
    {
        if (!Steps.MapFlag.TryGetFlag(out var territory, out _, out var flagWorld))
            return false;
        if (territory != (uint)Plugin.ClientState.TerritoryType)
            return false;
        var dx = flagWorld.X - dest.X;
        var dz = flagWorld.Z - dest.Z;
        return dx * dx + dz * dz <= FlagFallbackSlack * FlagFallbackSlack;
    }

    private void ResetPlanTracking()
    {
        _planTrackDest = null;
        _planFailCount = 0;
        _flagFallbackFor = null;
        _flagFallbackPoint = null;
        _pendingCallerDest = null;
        _pendingTarget = null;
        _pendingPlanId = 0;
        _pendingCounted = true;
    }

    public void MoveCloseTo(Vector3 dest, bool fly, float range)
    {
        // Mount Roulette was just issued: stand still until the mount exists instead of
        // starting a walking path that the next tick has to replace with a flying one.
        if (Steps.Combat.Mount.IsSummoning)
            return;

        var useNavex = NavexMoveAvailable;

        TrackDestination(dest);
        PollPendingPlan(dest);

        // A pathfind is still being computed. Issuing another now is what produces
        // vnav's "Pathfinding task is in progress" error, so wait for it to finish
        // before sending a new request. With Navex driving the move, only a pending
        // bridge/vnavmesh pathfind blocks us: Navex Move.To cleanly replaces its own
        // pending plan, so a changed destination can be re-issued immediately.
        if (useNavex ? Safe(_pathfindInProgress, false) : PathfindInProgress())
            return;

        // After repeated plan failures the coordinate itself is considered unreachable;
        // head for the map flag instead until the requested destination changes.
        var target = _flagFallbackFor is { } fallbackFor
            && _flagFallbackPoint is { } flagPoint
            && SameTrack(fallbackFor, dest)
                ? flagPoint
                : dest;

        var req = (dest: target, fly, range);
        // Re-issue only when the request meaningfully changed (destination moved past
        // the deadband, or flight/range changed) or movement has stopped short. While
        // still running toward an effectively-unchanged destination, leave it be.
        var changed = _lastMove is not { } l
            || Vector3.DistanceSquared(l.dest, target) > RepathThreshold * RepathThreshold
            || l.fly != fly
            || Math.Abs(l.range - range) > 0.5f;
        if (!changed)
        {
            // Already following this destination: leave it be.
            if (IsRunning() || _navexPlanningCache.Value)
                return;
            // Stopped with an unchanged destination (arrived within range, or vnav gave
            // up short). Re-issuing every tick re-paths a hair repeatedly and is what
            // shows up as the back-and-forth stutter; nudge at most once a second so a
            // genuine stopped-short still recovers without the spam.
            if (Environment.TickCount64 - _lastIssueTicks < RetryMs)
                return;
        }

        var issued = false;
        var planId = 0UL;
        if (useNavex)
            issued = TryIssueNavex(target, fly, range, out planId);
        if (!issued)
        {
            if (!_moveCloseTo.HasFunction)
                return;
            try
            {
                _moveCloseTo.InvokeFunc(target, fly, range);
                issued = true;
                planId = 0;
            }
            catch { /* unavailable; retry next tick */ }
        }
        if (!issued)
            return;

        _lastMove = req;
        _lastIssueTicks = Environment.TickCount64;
        _pendingCallerDest = dest;
        _pendingTarget = target;
        _pendingRange = range;
        _pendingPlanId = planId;
        _pendingIssueTicks = _lastIssueTicks;
        _pendingCounted = false;
        InvalidateStatus();
        Diagnostics.DebugLog.Verbose($"vnav -> MoveCloseTo {target:0.0} fly={fly} range={range:0.0}");
        TraceMove(useNavex ? "Navex.Move.To" : "MoveCloseTo", target, fly,
            $"range={range:0.0} changed={changed}{(target != dest ? " flag-fallback" : string.Empty)}");
    }

    // Ask Navex's own MoveExecutor to plan and execute: Hybrid (takeoff/landing transitions
    // plus ground fallback, the same path as a manual Navex flight) when flight is wanted,
    // Ground otherwise. Move.To returns 0 when the request is rejected (e.g. flight not
    // allowed here); when a flight request is rejected, retry on the ground before letting
    // the caller fall back to the vnavmesh gate.
    private bool TryIssueNavex(Vector3 dest, bool fly, float range, out ulong planId)
    {
        planId = 0;
        if (!NavexMoveAvailable)
            return false;
        try
        {
            planId = _navexMoveTo.InvokeFunc(dest, fly ? NavexModeHybrid : NavexModeGround, range);
            if (planId == 0 && fly)
                planId = _navexMoveTo.InvokeFunc(dest, NavexModeGround, range);
            return planId != 0;
        }
        catch
        {
            planId = 0;
            return false;
        }
    }

    private void InvalidateStatus()
    {
        _pathfindCache.Invalidate();
        _runningCache.Invalidate();
        _navexPlanningCache.Invalidate();
        _navexMovingCache.Invalidate();
    }

    public void MoveTo(Vector3 dest, bool fly)
    {
        // A direct move supersedes the close-to tracking state; stale pending plan info from
        // a previous MoveCloseTo must not be attributed to the new request.
        ResetPlanTracking();
        if (NavexMoveAvailable && TryIssueNavex(dest, fly, 0f, out var planId) && planId != 0)
        {
            _lastMove = (dest, fly, 0f);
            _lastIssueTicks = Environment.TickCount64;
            InvalidateStatus();
            TraceMove("Navex.Move.To", dest, fly, "no-range");
            return;
        }
        if (!_moveTo.HasFunction)
            return;
        try
        {
            _moveTo.InvokeFunc(dest, fly);
            _lastMove = (dest, fly, 0f);
            _lastIssueTicks = Environment.TickCount64;
            TraceMove("MoveTo", dest, fly, "no-range");
        }
        catch { /* unavailable */ }
    }

    // One-shot direct waypoint list (vnavmesh Path.MoveTo). This does NOT pathfind: the caller must
    // provide a safe ground polyline. Wait for pending SimpleMove first; Path.Stop does not cancel a
    // pending SimpleMove pathfind, so wait for PathfindInProgress to clear before calling this.
    public bool MovePath(IReadOnlyList<Vector3> path, bool fly)
    {
        if (path.Count == 0 || !_pathMoveTo.HasAction)
            return false;
        var list = new List<Vector3>(path);
        try
        {
            _pathMoveTo.InvokeAction(list, fly);
            TraceMove("MovePath", list[^1], fly, $"waypoints={list.Count}");
            return true;
        }
        catch
        {
            return false;
        }
    }

    // Highest navmesh floor at or below 'near' within the search box.
    //
    // vnavmesh's own parameter is `allowUnreachable`, NOT "allow unlandable": false uses
    // FloodFillAwareFilter, which rejects polygons flagged FLAG_UNREACHABLE. That is the flag
    // produced by the mesh's reachability flood fill, so it is the closest thing vnav has to
    // "the player can actually get there". It still does not guarantee the game will let you
    // dismount (a no-dismount volume is not a mesh concept) -- Mount asks
    // UIState.GetIsAirDismountable for that. The old name here was misleading and hid the fact
    // that the previous landing code happily accepted unreachable islands.
    public Vector3? PointOnFloor(Vector3 near, bool allowUnreachable, float halfExtentXZ)
    {
        if (!_pointOnFloor.HasFunction)
            return null;
        try { return _pointOnFloor.InvokeFunc(near, allowUnreachable, halfExtentXZ); }
        catch { return null; }
    }

    // Nearest point on the navmesh within the given search box; a looser fallback
    // than PointOnFloor when no floor point is found.
    public Vector3? NearestPoint(Vector3 near, float halfExtentXZ, float halfExtentY)
    {
        if (!_nearestPoint.HasFunction)
            return null;
        try { return _nearestPoint.InvokeFunc(near, halfExtentXZ, halfExtentY); }
        catch { return null; }
    }

    // Nearest point on a REACHABLE navmesh polygon (vnavmesh Query.Mesh.NearestPointReachable).
    // Used to find a landing pad that is not an isolated island / behind a closed navmesh link.
    public Vector3? NearestPointReachable(Vector3 near, float halfExtentXZ, float halfExtentY)
    {
        if (!_nearestPointReachable.HasFunction)
            return null;
        try { return _nearestPointReachable.InvokeFunc(near, halfExtentXZ, halfExtentY); }
        catch { return null; }
    }

    // Sentinel probe height for resolving a MAP-derived coordinate (authored spawn or
    // flag world position) to a real navmesh floor. Such coordinates carry no usable
    // height and arrive with Y = 0.
    //
    // vnavmesh's Query.FindPointOnFloor searches a tall column but keeps only floor
    // polygons at or below the probe's Y, returning the highest one; probing from
    // Y = 0 therefore rejects every floor above sea level (most of the game) and the
    // snap fails. vnavmesh's own MapUtils.FlagToPoint avoids this by probing from
    // Y = 1024, so we match that value for consistency.
    private const float FloorProbeHeight = 1024f;

    // Resolve a map-derived world XZ (Y ignored) to a real, landable navmesh floor
    // point. This is the correct way to consume an authored spawn coordinate or a flag
    // world position, both of which have no meaningful Y. It probes from a high Y so
    // FindPointOnFloor returns the true ground, preferring a reachable floor, then an
    // unreachable one, then the nearest mesh point across the full vertical range.
    //
    // Returns null only when the XZ column contains no navmesh at all. Callers must NOT
    // substitute the raw Y = 0 point in that case: navigating there is exactly what
    // sent the character underground and onto non-landable terrain.
    public Vector3? FloorForMapPoint(Vector3 worldXZ, float halfExtentXZ = 30f)
    {
        var probe = new Vector3(worldXZ.X, FloorProbeHeight, worldXZ.Z);
        return PointOnFloor(probe, false, halfExtentXZ)
            ?? PointOnFloor(probe, true, halfExtentXZ)
            ?? NearestPoint(probe, halfExtentXZ, FloorProbeHeight);
    }

    // Resolve a map-derived world XZ to a LANDABLE navmesh floor ONLY -- the correct resolver for a
    // NAVIGATION destination. Unlike FloorForMapPoint, it never falls back to an unreachable floor or
    // the nearest mesh point: those fallbacks can return an out-of-bounds spot (e.g. a lake bottom far
    // below the shore), and flying to it sends the character out of bounds. When the authored point
    // sits just off the walkable area (over water/void) the landable floor is nearby, so the search is
    // widened before giving up; a null result means the caller must NOT navigate (hold / ask for a
    // flag) rather than head to a guessed point.
    public Vector3? LandableFloorForMapPoint(Vector3 worldXZ)
    {
        var probe = new Vector3(worldXZ.X, FloorProbeHeight, worldXZ.Z);
        foreach (var ext in LandableSearchExtents)
        {
            var hit = PointOnFloor(probe, false, ext);
            if (hit is { } p)
                return p;
        }
        return null;
    }

    // Widening XZ half-extents for the landable-floor search: start tight (the authored point is
    // usually on or beside the spawn), then widen to catch a coordinate that sits over a water/void
    // gap next to the walkable shore. Kept modest so it snaps to the NEARBY shore, not a distant
    // unrelated floor.
    private static readonly float[] LandableSearchExtents = { 30f, 60f, 90f };

    public void Stop()
    {
        var hadActive = _lastMove != null || IsRunning() || PathfindInProgress();
        _lastMove = null;
        ResetPlanTracking();
        var stopped = false;
        // Both fronts must be stopped: Navex MoveExecutor owns the plans started through
        // Navex.Move.To, while the vnavmesh gate stops any NavexBridge/bridge-executed path.
        if (_navexStop.HasAction)
        {
            try
            {
                _navexStop.InvokeAction();
                stopped = true;
            }
            catch { /* unavailable */ }
        }
        if (_stop.HasAction)
        {
            try
            {
                _stop.InvokeAction();
                stopped = true;
            }
            catch { /* unavailable */ }
        }
        if (hadActive && stopped)
            TraceMove("Stop", null, false, "stop");
        InvalidateStatus();
    }

    // Debug-only movement decision trace. Records the request exactly as it was handed to vnav;
    // reading it back from the plugin config directory shows whether a destination was reissued,
    // whether a ground/fly flag flipped, and whether a Stop left a pending path alive.
    private void TraceMove(string caller, Vector3? dest, bool fly, string note)
    {
        if (!Diagnostics.DebugLog.On)
            return;
        var me = Plugin.ObjectTable.LocalPlayer?.Position;
        Diagnostics.DiagnosticsTrace.Record(
            caller, me, dest,
            me is { } p && dest is { } d ? Vector3.Distance(p, d) : 0f,
            fly,
            Plugin.Condition[ConditionFlag.Mounted],
            Plugin.Condition[ConditionFlag.InFlight],
            PathfindInProgress(),
            IsRunning(),
            string.Empty,
            note);
    }

    private static bool Safe(ICallGateSubscriber<bool> gate, bool fallback)
    {
        if (!gate.HasFunction)
            return fallback;
        try { return gate.InvokeFunc(); }
        catch { return fallback; }
    }
}
