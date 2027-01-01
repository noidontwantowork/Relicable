using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using CSCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using Relicable.Diagnostics;
using Relicable.Model;

namespace Relicable.Steps.Combat;

public enum GroundingResult
{
    Grounded,
    InProgress,
    Unreachable,
}

// Summons a mount for long-distance travel, and (the hard half) gets the character back onto a
// legal standing spot afterwards.
//
// The old implementation fired Dismount (GeneralAction 23) from wherever vnavmesh happened to
// leave the character and trusted PointOnFloor. In places where the client refuses an air
// dismount -- over a shaft, water, or a hole with no floor model -- that produced an endless
// mount/dismount twitch: the action was refused, the caller kept calling LandAndDismount, and
// every caller that also called Navmesh.Stop() each tick cancelled the descent path that had just
// been issued.
//
// The new contract is deliberately different:
//   * never dismount in the air until UIState.GetIsAirDismountable says the GAME will allow it;
//     that native call also returns the ground position the client would drop us onto;
//   * choose a landing PAD near the target, never the target's own position: an NPC can stand on
//     walkable ground behind an air wall, and its centre is then not somewhere we can stand;
//   * only use reachable navmesh polygons (vnavmesh NearestPointReachable / PointOnFloor(false));
//   * verify every dismount (Mounted actually flips false), and wait for the character to settle
//     before interaction, so "跳跃中无法进行该操作" cannot be triggered by freefall;
//   * a bounded number of pads; if none works, return Unreachable so the caller fails/rotates
//     instead of spinning forever.
//
// State lives in ExecutionContext.Landing, not in statics, so a step abort cannot leave a stale
// "landing in progress" latch behind.
internal static unsafe class Mount
{
    private const uint MountRouletteGeneralAction = 9;
    private const uint DismountGeneralAction = 23;
    private const float MinDistance = 30f;
    // Inside a FATE, only a leg this long is worth mounting for. The FATE ring is ~60y across, so
    // shorter legs are the ring itself; this kicks in for travelling INTO/THROUGH a FATE or a book
    // monster area that overlaps one ("跑得非常远" on foot).
    private const float FateLongLegDistance = 100f;
    private const long ThrottleMs = 3000;

    // A single pad gets this long to be flown to and tested. Enough for a cross-ring descent,
    // short enough that three bad pads still finish inside the overall budget.
    private const long PadTimeoutMs = 9000;
    // Budget for the whole pad search. Raised from 32s because the outdoor ring fallback can need a
    // few short hops (each bad interior pad is rejected in a fraction of a second, but flying to
    // the ring pads costs time). Successful landings never come near this.
    private const long LandingBudgetMs = 45000;
    private const long DismountThrottleMs = 900;
    private const long LogIntervalMs = 2000;

    private static long _last;
    private static long _lastDismount;
    private static long _summoningUntil;
    private static long _lastSkipLog;
    // One-shot permission to mount inside a FATE. Set when the FATE executor gives up on / skips a
    // FATE (a collection FATE, or the player's own exclusion list) so the run-away leg is not walked;
    // cleared once a mount is issued, or as soon as no FATE is current.
    private static bool _allowInsideFateOnce;

    // One Info line every 3s explaining WHY a long leg is not mounting -- "it walked instead of
    // flying" was otherwise invisible (EnsureMounted only logged on success, at Verbose).
    private static void SkipLog(string why)
    {
        var now = Environment.TickCount64;
        if (now - _lastSkipLog < 3000)
            return;
        _lastSkipLog = now;
        DebugLog.Info($"Mount: not mounting for a long leg -- {why}.");
    }

    // True between issuing Mount Roulette and the mount actually appearing. MoveCloseTo consults
    // this so a long leg does not first lay down a walking path.
    public static bool IsSummoning
        => Environment.TickCount64 < _summoningUntil
           && !Plugin.Condition[ConditionFlag.Mounted]
           && !Plugin.Condition[ConditionFlag.InFlight];

    // Allow ONE mount inside the FATE we are standing in, for the run-away after the executor
    // decides this FATE is not worth doing (collection FATE / the user's exclusion list / give-up).
    public static void AllowMountInsideFateOnce() => _allowInsideFateOnce = true;

    // Mount up when the remaining travel distance is long, mounting is allowed, and the character
    // is not already mounted/landing/otherwise busy.
    public static void EnsureMounted(ExecutionContext ctx, float distance)
    {
        if (!ctx.Config.UseMount)
        {
            SkipLog("UseMount is off");
            return;
        }
        if (distance < MinDistance)
        {
            DebugLog.Verbose($"Mount: not mounting (leg {distance:0.0}y < {MinDistance}y).");
            return;
        }
        if (Plugin.Condition[ConditionFlag.Mounted])
        {
            _allowInsideFateOnce = false;
            return;
        }
        // A landing session owns navigation. Re-mounting here would fight the descent.
        if (!IsGrounded())
        {
            SkipLog($"not grounded (mounted={Plugin.Condition[ConditionFlag.Mounted]} " +
                    $"inFlight={Plugin.Condition[ConditionFlag.InFlight]} " +
                    $"jumping={Plugin.Condition[ConditionFlag.Jumping]} " +
                    $"diving={Plugin.Condition[ConditionFlag.Diving]} " +
                    $"mounting={Plugin.Condition[ConditionFlag.Mounting]})");
            return;
        }
        if (ctx.Landing.Busy)
        {
            // We only reach here when IsGrounded() (the branch above returns otherwise), so any
            // Busy session left now is STALE: the descent completed but was never SETTLED because
            // the step immediately started walking to the next goal. It would otherwise block every
            // later EnsureMounted for the whole step ("not mounting for a long leg -- a landing
            // session is still active"), which is the reported "landed once, then walked everywhere".
            DebugLog.Verbose("Mount: clearing a stale landing session (on foot); re-enabling mounts.");
            ctx.Landing.Reset();
        }
        // Inside an active FATE, mounting is usually pointless: the next goal is a ring mob a few
        // yalms away. Two exceptions still mount: a genuinely LONG haul (travelling into/through a
        // FATE), and the ONE-SHOT permission the FATE executor sets when it abandons the FATE we are
        // standing in (the run-away would otherwise be walked for hundreds of yalms). The combat /
        // duty gates below still apply, so a fight on the way is never mounted through.
        if (GameState.CurrentFateId() is var fateId)
        {
            if (fateId == 0)
            {
                _allowInsideFateOnce = false;
            }
            else if (distance < FateLongLegDistance && !_allowInsideFateOnce)
            {
                SkipLog($"in a FATE ({fateId}) on a short leg ({distance:0}y)");
                return;
            }
        }
        if (Plugin.Condition[ConditionFlag.InCombat]
            || Plugin.Condition[ConditionFlag.BoundByDuty]
            || Plugin.Condition[ConditionFlag.Casting])
        {
            SkipLog($"inCombat={Plugin.Condition[ConditionFlag.InCombat]} " +
                    $"boundByDuty={Plugin.Condition[ConditionFlag.BoundByDuty]} " +
                    $"casting={Plugin.Condition[ConditionFlag.Casting]}");
            return;
        }
        if (Environment.TickCount64 - _last < ThrottleMs)
            return;

        _last = Environment.TickCount64;
        var am = ActionManager.Instance();
        if (am == null)
            return;
        var issued = am->UseAction(ActionType.GeneralAction, MountRouletteGeneralAction);
        DebugLog.Verbose($"Mount: summoning (Mount Roulette) -> {issued}");
        if (issued)
        {
            _summoningUntil = Environment.TickCount64 + 3000;
            _allowInsideFateOnce = false; // one-shot spent
            ctx.Navmesh.Stop();
        }
    }

    // Context-free variant for the window helpers (LocationNavigator's teleport -> flyflag flow),
    // which have no ExecutionContext and therefore no per-run landing session. Same gates as
    // EnsureMounted, minus the distance test: the caller has already decided this leg is worth it.
    // Returns true once mounted or airborne.
    public static bool EnsureMountedForTravel(bool useMount)
    {
        if (Plugin.Condition[ConditionFlag.Mounted] || Plugin.Condition[ConditionFlag.InFlight])
            return true;
        if (!useMount)
        {
            SkipLog("UseMount is off");
            return false;
        }
        if (!IsGrounded())
        {
            SkipLog("not grounded");
            return false;
        }
        if (IsSummoning)
            return false;
        if (GameState.CurrentFateId() != 0)
        {
            SkipLog($"in a FATE ({GameState.CurrentFateId()})");
            return false;
        }
        if (Plugin.Condition[ConditionFlag.InCombat]
            || Plugin.Condition[ConditionFlag.BoundByDuty]
            || Plugin.Condition[ConditionFlag.Casting])
        {
            SkipLog($"inCombat={Plugin.Condition[ConditionFlag.InCombat]} " +
                    $"boundByDuty={Plugin.Condition[ConditionFlag.BoundByDuty]} " +
                    $"casting={Plugin.Condition[ConditionFlag.Casting]}");
            return false;
        }
        if (Environment.TickCount64 - _last < ThrottleMs)
            return false;

        _last = Environment.TickCount64;
        var am = ActionManager.Instance();
        if (am == null)
            return false;
        var issued = am->UseAction(ActionType.GeneralAction, MountRouletteGeneralAction);
        DebugLog.Verbose($"Mount: summoning for travel (Mount Roulette) -> {issued}");
        if (issued)
            _summoningUntil = Environment.TickCount64 + 3000;
        return Plugin.Condition[ConditionFlag.Mounted];
    }

    // Flags-only "on the ground and not mounted". Does NOT require the character to be stationary:
    // callers use this for travel/mount decisions, where running on a slope is still grounded.
    public static bool IsGrounded()
        => !Plugin.Condition[ConditionFlag.Mounted]
        && !Plugin.Condition[ConditionFlag.InFlight]
        && !Plugin.Condition[ConditionFlag.Diving]
        && !Plugin.Condition[ConditionFlag.Jumping]
        && !Plugin.Condition[ConditionFlag.Mounting]
        && !Plugin.Condition[ConditionFlag.Mounting71]
        && !Plugin.Condition[ConditionFlag.MountOrOrnamentTransition];

    // Mounted but not flying/jumping: the state a ground Path.MoveTo can start from without
    // dismounting. IsGrounded() deliberately excludes mounted characters, so it must not be used
    // for this check (EnsureGrounded would press Dismount).
    public static bool IsLandedMounted()
        => Plugin.Condition[ConditionFlag.Mounted]
        && !Plugin.Condition[ConditionFlag.InFlight]
        && !Plugin.Condition[ConditionFlag.Diving]
        && !Plugin.Condition[ConditionFlag.Jumping]
        && !Plugin.Condition[ConditionFlag.Mounting]
        && !Plugin.Condition[ConditionFlag.Mounting71]
        && !Plugin.Condition[ConditionFlag.MountOrOrnamentTransition];


    // Stronger than IsGrounded: also requires the character to have stopped moving vertically.
    // A dismount in mid-air leaves the player FALLING without necessarily setting Jumping, which is
    // exactly how "跳跃中无法进行该操作" was produced at 23:34:49 in the reported run. Sampling Y
    // over ~300ms catches that without ever blocking normal running on a slope (freefall is far
    // faster than any walkable slope).
    public static bool IsSettled(ExecutionContext ctx)
    {
        if (!IsGrounded() || IsUnmounting())
        {
            ctx.Landing.SettleStable = 0;
            return false;
        }

        var pos = Plugin.ObjectTable.LocalPlayer?.Position;
        if (pos is not { } p)
            return false;

        var s = ctx.Landing;
        var now = Environment.TickCount64;
        if (s.LastSettleAt == 0)
        {
            s.LastSettleAt = now;
            s.LastSettleY = p.Y;
            s.SettleStable = 0;
            return false;
        }
        if (now - s.LastSettleAt < 150)
            return s.SettleStable >= 2;

        var dy = Math.Abs(p.Y - s.LastSettleY);
        s.SettleStable = dy <= 1.5f ? s.SettleStable + 1 : 0;
        s.LastSettleY = p.Y;
        s.LastSettleAt = now;
        return s.SettleStable >= 2;
    }

    // The game's own test for "can I change equipment right now". The three cases that produced
    // the reported error were combat, mounted, and mid-jump/freefall. Gear writes must be gated
    // on this instead of firing MoveItemSlot and assuming it worked (it has no return value).
    public static bool CanChangeEquipment(ExecutionContext ctx, out string reason)
    {
        if (Plugin.Condition[ConditionFlag.Mounted])
            reason = "坐骑上";
        else if (Plugin.Condition[ConditionFlag.InFlight]
                 || Plugin.Condition[ConditionFlag.Diving]
                 || Plugin.Condition[ConditionFlag.Jumping]
                 || Plugin.Condition[ConditionFlag.Mounting]
                 || Plugin.Condition[ConditionFlag.Mounting71]
                 || Plugin.Condition[ConditionFlag.MountOrOrnamentTransition])
            reason = "空中/跳跃/坐骑过渡中";
        else if (Plugin.Condition[ConditionFlag.InCombat])
            reason = "战斗中";
        else if (Plugin.Condition[ConditionFlag.BetweenAreas]
                 || Plugin.Condition[ConditionFlag.BetweenAreas51])
            reason = "过图中";
        else if (Plugin.Condition[ConditionFlag.OccupiedInEvent]
                 || Plugin.Condition[ConditionFlag.WatchingCutscene]
                 || Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent])
            reason = "事件/过场中";
        else if (Plugin.Condition[ConditionFlag.Casting])
            reason = "咏唱中";
        else if (IsUnmounting())
            reason = "下坐骑动画中";
        else if (!IsSettled(ctx))
            reason = "下落/未站稳";
        else
            reason = string.Empty;

        return reason.Length == 0;
    }

    // Legacy one-shot: press Dismount if the game says it is usable. Never used for airborne
    // landing any more; kept for the handful of "already grounded but still mounted" call sites.
    public static void EnsureDismounted()
    {
        if (!Plugin.Condition[ConditionFlag.Mounted]
            && !Plugin.Condition[ConditionFlag.InFlight])
            return;
        if (!CanDismountNow(out var status))
        {
            DebugLog.Verbose($"Mount: dismount not usable right now (status {status})");
            return;
        }
        if (Environment.TickCount64 - _lastDismount < 1000)
            return;
        _lastDismount = Environment.TickCount64;
        var am = ActionManager.Instance();
        if (am == null)
            return;
        var ok = am->UseAction(ActionType.GeneralAction, DismountGeneralAction);
        DebugLog.Verbose($"Mount: dismounting -> {ok}");
    }

    // Compatibility wrapper for the call sites being migrated. New code should use the result.
    public static bool LandAndDismount(ExecutionContext ctx, Vector3 near)
        => EnsureGrounded(ctx, near, out _) == GroundingResult.Grounded;

    public static void ResetLanding(ExecutionContext ctx) => ctx.Landing.Reset();

    // Main entry point. 'near' is the target reference (NPC/monster/object), NOT the landing pad:
    // the pad is chosen around it, on the player's side, and on a reachable floor.
    public static GroundingResult EnsureGrounded(ExecutionContext ctx, Vector3 near, out Vector3 ground)
        => EnsureGrounded(ctx, ctx.Landing, near, out ground);

    public static GroundingResult EnsureGrounded(
        ExecutionContext ctx, LandingSession s, Vector3 near, out Vector3 ground)
    {
        ground = default;
        var now = Environment.TickCount64;

        // Already on foot. No IPC, no logs, no pad search: this must stay free for ordinary steps.
        if (IsGrounded())
        {
            if (s.StartedAt == 0)
                return GroundingResult.Grounded;
            if (IsSettled(ctx))
            {
                DebugLog.Info("Mount: grounded and settled; landing complete.");
                s.Reset();
                return GroundingResult.Grounded;
            }
            return GroundingResult.InProgress;
        }

        if (!s.GoalMatches(near))
            s.Reset(near);
        s.Goal = near;
        if (s.StartedAt == 0)
            s.StartedAt = now;

        if (s.GaveUp)
            return GroundingResult.Unreachable;
        if (now - s.StartedAt > LandingBudgetMs)
        {
            GiveUp(s, $"超过落地总预算 {LandingBudgetMs / 1000}s");
            return GroundingResult.Unreachable;
        }

        var me = Plugin.ObjectTable.LocalPlayer?.Position ?? near;

        // Mount transition / jump / dive: wait for it to finish. Pressing Dismount here is exactly
        // the "跳跃中无法进行该操作" case.
        if (Plugin.Condition[ConditionFlag.Jumping]
            || Plugin.Condition[ConditionFlag.Diving]
            || Plugin.Condition[ConditionFlag.Mounting]
            || Plugin.Condition[ConditionFlag.Mounting71]
            || Plugin.Condition[ConditionFlag.MountOrOrnamentTransition])
        {
            LogState(ctx, s, me, s.Pad ?? near, "waiting for jump/mount transition", now);
            return GroundingResult.InProgress;
        }

        // A dismount is already animating. Questionable watches the same native flag; pressing 23
        // again or starting a walk path here only fights the animation.
        if (IsUnmounting())
        {
            LogState(ctx, s, me, s.Pad ?? near, "waiting for dismount animation", now);
            return GroundingResult.InProgress;
        }

        if (Plugin.Condition[ConditionFlag.InFlight])
            return Airborne(ctx, s, near, me, now, out ground);

        // Mounted on the ground (or no longer in flight but still mounted).
        if (Plugin.Condition[ConditionFlag.Mounted])
            return GroundMounted(ctx, s, near, me, now);

        // Not mounted, not in flight, but IsGrounded() was false: falling or in a transition.
        // IsSettled/Settle will finish this on a later tick.
        LogState(ctx, s, me, s.Pad ?? near, "descending after dismount", now);
        return GroundingResult.InProgress;
    }

    private static GroundingResult GroundMounted(
        ExecutionContext ctx, LandingSession s, Vector3 near, Vector3 me, long now)
    {
        // 已经接近落点时，先等 vnav 真正停止，避免在移动中请求下坐骑。
        if (NavigationInProgress(ctx, s, now))
        {
            if (s.PadStartedAt != 0 && now - s.PadStartedAt > PadTimeoutMs)
                RejectPad(ctx, s, "等待 vnav 导航完成超时", now);
            LogState(ctx, s, me, s.Pad ?? near, "waiting for vnav to finish", now);
            return GroundingResult.InProgress;
        }

        // On the ground and the game allows a normal dismount: do it in place, then wait for settle.
        if (s.Pad is null && CanDismountNow(out var status))
        {
            // Three presses with no dismount animation = this spot silently refuses. Check BEFORE
            // issuing: the old guard compared against the timestamp IssueDismount just set, so it
            // never fired and the character pressed 23 forever at the same pad.
            if (s.DismountAttempts >= 3)
            {
                GiveUp(s, "下坐骑动作已发出但角色仍是骑乘状态");
                return GroundingResult.Unreachable;
            }
            IssueDismount(s, now);
            LogState(ctx, s, me, near, "dismounting on the ground", now);
            return GroundingResult.InProgress;
        }

        // A no-dismount spot on the ground is rare, but walking a few yalms is enough to escape it.
        if (!ctx.Navmesh.IsReady())
        {
            if (s.Candidates.Count == 0 && now - s.LastBuildAt >= 1000)
            {
                s.LastBuildAt = now;
                DebugLog.Info("Mount: ground dismount blocked and navmesh is still building; waiting.");
            }
            return GroundingResult.InProgress;
        }
        if (s.Candidates.Count == 0 && now - s.LastBuildAt >= 1000)
        {
            s.LastBuildAt = now;
            BuildCandidates(ctx, near, s);
        }
        if (s.CandidateIndex >= s.Candidates.Count)
        {
            // 刚传送/刚加载时 mesh 可能还没可用，给几秒钟再判死。
            if (now - s.StartedAt < 6000)
            {
                LogState(ctx, s, me, near, "no ground candidate yet; retrying", now);
                return GroundingResult.InProgress;
            }
            GiveUp(s, "地面上也没有可下坐骑的落点");
            return GroundingResult.Unreachable;
        }

        var pad = s.Pad ?? s.Candidates[s.CandidateIndex];
        s.Pad ??= pad;
        if (s.PadStartedAt == 0)
            s.PadStartedAt = now;

        var horiz = Vector2.Distance(new(me.X, me.Z), new(pad.X, pad.Z));
        var vert = Math.Abs(me.Y - pad.Y);
        if (horiz > 1.8f || vert > 2f)
        {
            // A GROUNDED mount cannot WALK to a pad on another tier. Observed live: it landed 3.5y
            // above the pad and sat there for the whole pad timeout because no walk path exists.
            // Reject and let the next candidate (an outdoor ring point) be tried.
            if (vert > 2f)
            {
                RejectPad(ctx, s, $"落地位置与落点不同高度 (horiz={horiz:0.0} vert={vert:0.0})", now);
                return GroundingResult.InProgress;
            }
            IssueMove(ctx, s, pad, fly: false, 1.0f, now);
            if (now - s.PadStartedAt > PadTimeoutMs)
                RejectPad(ctx, s, $"走到落点超时 (horiz={horiz:0.0} vert={vert:0.0})", now);
            LogState(ctx, s, me, pad, "walking to ground pad", now);
            return GroundingResult.InProgress;
        }

        if (CanDismountNow(out var st))
        {
            if (s.DismountAttempts >= 3)
            {
                RejectPad(ctx, s, "下坐骑动作已发出但角色仍是骑乘状态", now);
                return GroundingResult.InProgress;
            }
            IssueDismount(s, now);
            LogState(ctx, s, me, pad, "dismounting at ground pad", now);
            return GroundingResult.InProgress;
        }

        if (s.NavCompletedAt != 0 && now - s.NavCompletedAt > 2500)
            RejectPad(ctx, s, $"地面上仍不允许下坐骑 (status={st})", now);
        return GroundingResult.InProgress;
    }

    private static GroundingResult Airborne(
        ExecutionContext ctx, LandingSession s, Vector3 near, Vector3 me, long now, out Vector3 ground)
    {
        ground = default;

        // A freshly loaded zone / indoor spot can have no usable mesh for a moment. Do not call
        // this "no landing pad" on the first tick; wait for the navmesh and retry the ring.
        if (!ctx.Navmesh.IsReady())
        {
            if (s.Candidates.Count == 0 && now - s.LastBuildAt >= 1000)
            {
                s.LastBuildAt = now;
                DebugLog.Info("Mount: navmesh still building; waiting before choosing an air pad.");
            }
            return GroundingResult.InProgress;
        }
        if (s.Candidates.Count == 0 && now - s.LastBuildAt >= 1000)
        {
            s.LastBuildAt = now;
            BuildCandidates(ctx, near, s);
        }
        if (s.CandidateIndex >= s.Candidates.Count)
        {
            if (now - s.StartedAt < 6000)
            {
                LogState(ctx, s, me, near, "no air candidate yet; retrying", now);
                return GroundingResult.InProgress;
            }
            GiveUp(s, "附近没有可达的落点");
            return GroundingResult.Unreachable;
        }

        var pad = s.Pad ?? s.Candidates[s.CandidateIndex];
        s.Pad ??= pad;
        if (s.PadStartedAt == 0)
            s.PadStartedAt = now;

        var horiz = Vector2.Distance(new(me.X, me.Z), new(pad.X, pad.Z));
        var vert = me.Y - pad.Y;

        // Get essentially DIRECTLY above the pad before asking the game. GetIsAirDismountable checks
        // the ground below the PLAYER's current position, so calling it 1.7y off the pad (over the
        // awning edge) returned false and we rejected a perfectly good pad. Fly in tight first.
        if (horiz > 0.8f || vert > 2.0f)
        {
            IssueMove(ctx, s, pad, fly: true, 0.5f, now);
            if (now - s.PadStartedAt > PadTimeoutMs)
                RejectPad(ctx, s, $"vnav 未能飞到落点 (horiz={horiz:0.0} vert={vert:0.0})", now);
            LogState(ctx, s, me, pad, "flying to pad", now);
            return GroundingResult.InProgress;
        }

        // 已经接近落点时，先等 vnav 真正停止，避免在移动中请求下坐骑导致动作不可用。
        if (NavigationInProgress(ctx, s, now))
        {
            if (now - s.PadStartedAt > PadTimeoutMs)
                RejectPad(ctx, s, "等待 vnav 导航完成超时", now);
            LogState(ctx, s, me, pad, "waiting for vnav to finish", now);
            return GroundingResult.InProgress;
        }

        // Near the pad. Ask the GAME, not the mesh, whether an air dismount is legal here.
        if (!TryGetAirDismountGround(out var airGround))
        {
            // Still high: descend toward the pad and ask again. This avoids rejecting a good pad
            // merely because the query was made from too far up.
            if (vert > 2.5f)
            {
                IssueMove(ctx, s, pad, fly: true, 0.5f, now);
                if (now - s.PadStartedAt > PadTimeoutMs)
                    RejectPad(ctx, s, "游戏判定此处不能空中下坐骑", now);
                LogState(ctx, s, me, pad, "descending to test air dismount", now);
                return GroundingResult.InProgress;
            }

            // Close to the pad but the AIR query still refuses. It is not authoritative everywhere:
            // at Adkin (Blackbrush Station) it returns false even with the character 0.1y above the
            // pad, so every one of 14 candidates was rejected and the run gave up while hovering.
            // Fall back to the game's DISMOUNT-ACTION status -- if pressing Dismount is legal, press
            // it; the mount lands and dismounts from there.
            if (CanDismountNow(out var dismountStatus))
            {
                if (s.DismountAttempts >= 3)
                {
                    RejectPad(ctx, s, "下坐骑动作已发出但角色仍是骑乘状态", now);
                    return GroundingResult.InProgress;
                }
                IssueDismount(s, now);
                LogState(ctx, s, me, pad, "air query refused but Dismount is legal; pressing it", now);
                return GroundingResult.InProgress;
            }

            // vnav 刚结束时动作状态可能还会短暂不可用，给一个宽限窗口再拒绝。
            if (s.NavCompletedAt != 0 && now - s.NavCompletedAt > 2500)
            {
                RejectPad(ctx, s,
                    $"GetIsAirDismountable=false (horiz={horiz:0.0} vert={vert:0.0}) " +
                    $"and GetActionStatus(23)={dismountStatus}", now);
                return GroundingResult.InProgress;
            }

            LogState(ctx, s, me, pad, $"waiting for dismount action (status {dismountStatus})", now);
            return GroundingResult.InProgress;
        }

        s.AirGround = airGround;
        ground = airGround;

        // The game says where we will land. Descend to just above it before pressing Dismount, so
        // the character does not free-fall for a long time (and cannot be interacted with while
        // falling).
        if (me.Y - airGround.Y > 2.0f)
        {
            IssueMove(ctx, s, airGround, fly: true, 0.5f, now);
            if (now - s.PadStartedAt > PadTimeoutMs)
                RejectPad(ctx, s, "游戏给出了落点，但角色降不下去", now);
            LogState(ctx, s, me, airGround, "descending to air-dismount ground", now);
            return GroundingResult.InProgress;
        }

        if (!CanDismountNow(out var status))
        {
            if (s.NavCompletedAt != 0 && now - s.NavCompletedAt > 2500)
                RejectPad(ctx, s, $"GetActionStatus(23)={status}", now);
            LogState(ctx, s, me, pad, $"waiting for dismount action (status {status})", now);
            return GroundingResult.InProgress;
        }

        // Verification happens on the next ticks (the action is not instant). Three accepted-but-
        // ineffective attempts at the same pad means this spot is lying to us; move on. Checked
        // BEFORE issuing: comparing now against the timestamp IssueDismount just wrote never fires.
        if (s.DismountAttempts >= 3)
        {
            RejectPad(ctx, s, "下坐骑动作已发出但角色仍是骑乘状态", now);
            return GroundingResult.InProgress;
        }
        IssueDismount(s, now);
        LogState(ctx, s, me, airGround, "air-dismount issued", now);

        return GroundingResult.InProgress;
    }

    // Landing candidates. Deliberately NOT a random ring around the target: that made the character
    // circle the objective and produced the "keeps flying around" twitch. Instead ask vnavmesh for
    // the nearest REACHABLE mesh point (Query.Mesh.NearestPointReachable), which is exactly the
    // landable spot closest to where we want to be -- and, for an NPC behind an air wall, the
    // nearest reachable point is on the player's side of it.
    private static void BuildCandidates(ExecutionContext ctx, Vector3 near, LandingSession s)
    {
        var list = new List<Vector3>();
        var player = Plugin.ObjectTable.LocalPlayer?.Position ?? near;

        // 1) FIRST: the floor the TARGET stands on, probed from the target's own Y so it can only
        //    resolve at or BELOW the target. NearestPointReachable would happily snap to a roof or
        //    awning ABOVE Jalzahn (the reported "dismounted on the awning and got stuck").
        //    If the reachable-only query misses (Jalzahn's ground under the awning is not flagged
        //    reachable), fall back to the same column allowing unreachable -- the game's own
        //    GetIsAirDismountable is the authority and will reject a genuinely bad spot.
        var targetProbe = new Vector3(near.X, near.Y + 0.5f, near.Z);
        AddCandidate(ctx, near, list, s,
            ctx.Navmesh.PointOnFloor(targetProbe, allowUnreachable: false, 4f)
            ?? ctx.Navmesh.PointOnFloor(targetProbe, allowUnreachable: true, 4f));
        // 2) Nearest reachable point to the target (fallback when its own column has no floor).
        AddCandidate(ctx, near, list, s, ctx.Navmesh.NearestPointReachable(near, 4f, 6f));
        // 3) Short escape: nearest reachable point to the player (when the target itself is unreachable).
        AddCandidate(ctx, near, list, s, ctx.Navmesh.NearestPointReachable(player, 4f, 20f));
        // 4) Reachable floor under the player.
        AddCandidate(ctx, near, list, s,
            ctx.Navmesh.PointOnFloor(new Vector3(player.X, player.Y + 2f, player.Z), allowUnreachable: false, 4f));
        // 5) A ring of reachable points farther out. Some NPCs stand under a roof / on an interior
        //    floor (Adkin at Blackbrush Station): the floor under him is NOT air-dismountable from
        //    above (the game refuses, GetIsAirDismountable=false), and NearestPointReachable hands
        //    back that same interior floor. Sampling the surrounding ground gives a legal OUTDOOR
        //    pad to land on; the NPC interactor then walks the last few yalms in. Kept as ordered
        //    CANDIDATES (the sort still prefers the closest), never as a circling movement path.
        for (var ring = 8f; ring <= 24f; ring += 8f)
        {
            for (var a = 0; a < 8; a++)
            {
                var ang = a * MathF.PI / 4f;
                var probe = new Vector3(near.X + MathF.Cos(ang) * ring, near.Y + 2f,
                                        near.Z + MathF.Sin(ang) * ring);
                AddCandidate(ctx, near, list, s,
                    ctx.Navmesh.PointOnFloor(probe, allowUnreachable: false, 4f));
            }
        }

        list.Sort((a, b) => Score(a, near, player).CompareTo(Score(b, near, player)));
        s.Candidates = list;
        s.CandidateIndex = 0;
        s.Pad = null;
        s.PadStartedAt = 0;
        s.NavCompletedAt = 0;
        s.StopIssued = false;
        s.NeedStop = true;
        s.DismountAttempts = 0;
        s.AirGround = null;

        DebugLog.Info($"Mount: {list.Count} landing candidate(s) near {near:0.0}; " +
                      $"first={(list.Count > 0 ? list[0].ToString("0.0") : "none")}");
    }

    private static void AddCandidate(
        ExecutionContext ctx, Vector3 near, List<Vector3> list, LandingSession s, Vector3? candidate)
    {
        if (candidate is not { } p)
            return;

        // Must actually be near the target (the reachable query can snap a long way across a wall).
        var horizNear = Vector2.Distance(new(p.X, p.Z), new(near.X, near.Z));
        if (horizNear > 30f)
            return;
        // Never land on a roof/awning ABOVE the target. Jalzahn stands under an awning; a
        // NearestPointReachable/pure-mesh pick there made the character dismount onto the roof and
        // get stuck. Landing at or below the target's feet is the only useful spot.
        if (p.Y > near.Y + 1.0f)
            return;
        if (p.Y < near.Y - 20f)
            return;

        // Never reuse a pad the game already refused.
        foreach (var r in s.Rejected)
            if (Vector3.Distance(r, p) < 7f)
                return;
        foreach (var q in list)
            if (Vector3.Distance(q, p) < 2.5f)
                return;

        list.Add(p);
    }

    private static float Score(Vector3 pad, Vector3 near, Vector3 player)
    {
        var horiz = Vector2.Distance(new(pad.X, pad.Z), new(near.X, near.Z));
        var dy = Math.Abs(pad.Y - near.Y);
        var dp = Vector2.Distance(new(pad.X, pad.Z), new(player.X, player.Z));
        // Same tier is much more important than absolute proximity: a floor on another storey is
        // usually the wrong side of a ceiling.
        return horiz * 2f + dy * 4f + dp * 0.05f;
    }

    /// <summary>
    /// vnav 仍在寻路/移动时为 true。刚落点/刚下发路径后给 350ms 缓冲，
    /// 避免路径还没真正启动就请求下坐骑。
    /// </summary>
    private static bool NavigationInProgress(ExecutionContext ctx, LandingSession s, long now)
    {
        if (ctx.Navmesh.PathfindInProgress() || ctx.Navmesh.IsRunning())
        {
            s.NavCompletedAt = 0;
            return true;
        }

        if (s.LastMoveAt != 0 && now - s.LastMoveAt < 350)
        {
            s.NavCompletedAt = 0;
            return true;
        }

        if (s.NavCompletedAt == 0)
            s.NavCompletedAt = now;

        return false;
    }

    private static void IssueMove(
        ExecutionContext ctx, LandingSession s, Vector3 dest, bool fly, float range, long now)
    {
        // Stop once when entering a new pad/path, never every tick. NavmeshIpc.Stop clears its
        // edge-trigger key, so a per-tick Stop would make every MoveCloseTo a fresh pathfind --
        // the 10ms "Queueing move-to" spam that preceded the old 6s landing timeout.
        if (s.NeedStop || !s.StopIssued)
        {
            ctx.Navmesh.Stop();
            s.NeedStop = false;
            s.StopIssued = true;
            s.LastMoveDest = null;
            s.LastMoveAt = 0;
        }

        if (ctx.Navmesh.PathfindInProgress())
            return;

        // 同一目标已经在跑：等它跑完；NavmeshIpc 也会去重，这里避免重置它的重试计时。
        if (ctx.Navmesh.IsRunning()
            && s.LastMoveDest is { } runningDest
            && Vector3.Distance(runningDest, dest) < 2f)
            return;

        // Same destination already being followed: leave it alone. NavmeshIpc also de-dupes, but
        // this keeps us from resetting its retry timer every tick.
        if (s.LastMoveDest is { } last
            && Vector3.Distance(last, dest) < 2f
            && now - s.LastMoveAt < 1000)
            return;

        ctx.Navmesh.MoveCloseTo(dest, fly, range);
        s.LastMoveDest = dest;
        s.LastMoveAt = now;
        s.LastMoveTicks = now;
        s.NavCompletedAt = 0;
        DebugLog.Verbose($"Mount: vnav -> {dest:0.0} fly={fly} range={range:0.0}");
    }

    private static void RejectPad(
        ExecutionContext ctx, LandingSession s, string why, long now)
    {
        var pad = s.Pad ?? default;
        if (pad != default)
            s.Rejected.Add(pad);

        DebugLog.Warn($"Mount: landing pad rejected ({why}) at {pad:0.0}; " +
                      $"trying next ({s.CandidateIndex + 2}/{s.Candidates.Count}).");

        s.CandidateIndex++;
        s.Pad = null;
        s.PadStartedAt = 0;
        s.NavCompletedAt = 0;
        s.DismountAttempts = 0;
        s.AirGround = null;
        s.NeedStop = true;
        s.StopIssued = false;

        if (s.CandidateIndex >= s.Candidates.Count)
            GiveUp(s, why);
        else
            ctx.Navmesh.Stop();
    }

    private static void GiveUp(LandingSession s, string why)
    {
        s.GaveUp = true;
        s.Reason = why;
        s.Pad = null;
        s.AirGround = null;
        DebugLog.Warn($"Mount: no landing pad available ({why}); " +
                      "leaving the character mounted rather than looping on a refused dismount.");
    }

    // Questionable uses the same native signal (Mount.Flags & 1) to know that a dismount is
    // already animating; pressing 23 again during it only queues a second, ignored action.
    private static bool IsUnmounting()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null || player.Address == nint.Zero)
            return false;
        var character = (CSCharacter*)player.Address;
        return (character->Mount.Flags & 1) == 1;
    }

    private static void IssueDismount(LandingSession s, long now)
    {
        if (IsUnmounting())
            return;
        if (now - s.LastDismount < DismountThrottleMs)
            return;

        s.LastDismount = now;
        s.DismountAttempts++;
        var am = ActionManager.Instance();
        var ok = am != null && am->UseAction(ActionType.GeneralAction, DismountGeneralAction);
        DebugLog.Info($"Mount: dismount attempt {s.DismountAttempts} at " +
                      $"{Plugin.ObjectTable.LocalPlayer?.Position:0.0} -> {ok}");
    }

    // The game's authoritative air-dismount check. Returns the ground position the client would
    // put the character on. False means "do not press Dismount here".
    private static bool TryGetAirDismountGround(out Vector3 ground)
    {
        ground = default;
        var ui = UIState.Instance();
        if (ui == null)
            return false;
        FFXIVClientStructs.FFXIV.Common.Math.Vector3 probe = default;
        try
        {
            if (!ui->GetIsAirDismountable(&probe))
                return false;
        }
        catch
        {
            return false;
        }
        ground = new Vector3(probe.X, probe.Y, probe.Z);
        return true;
    }

    private static bool CanDismountNow(out uint status)
    {
        status = 0;
        var am = ActionManager.Instance();
        if (am == null)
            return false;
        try { status = am->GetActionStatus(ActionType.GeneralAction, DismountGeneralAction); }
        catch { return false; }
        return status == 0;
    }

    private static void LogState(
        ExecutionContext ctx, LandingSession s, Vector3 me, Vector3 pad, string label, long now)
    {
        if (now - s.LastLogAt < LogIntervalMs)
            return;
        s.LastLogAt = now;

        var horiz = Vector2.Distance(new(me.X, me.Z), new(pad.X, pad.Z));
        var vert = me.Y - pad.Y;
        DebugLog.Info($"Mount: {label}; pos={me:0.0} pad={pad:0.0} " +
                      $"horiz={horiz:0.0} vert={vert:0.0} " +
                      $"mounted={Plugin.Condition[ConditionFlag.Mounted]} " +
                      $"inFlight={Plugin.Condition[ConditionFlag.InFlight]} " +
                      $"jumping={Plugin.Condition[ConditionFlag.Jumping]} " +
                      $"diving={Plugin.Condition[ConditionFlag.Diving]} " +
                      $"airGround={(s.AirGround is { } g ? g.ToString("0.0") : "none")} " +
                      $"padIdx={(s.CandidateIndex + 1)}/{s.Candidates.Count} " +
                      $"attempts={s.DismountAttempts}");
    }
}


