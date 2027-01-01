using System;
using System.Collections.Generic;
using System.Numerics;

namespace Relicable.Model;

// 一次"落地并下坐骑"过程的全部可变状态。
//
// 之前这些状态是 Mount 里的 static 字段，任何一个步骤中途失败都会把 Landing 状态泄漏给
// 下一步（EnsureMounted 被永久挡住、上次的 Stop 抑制了新路径等）。现在它挂在 ExecutionContext
// 上：同一时刻只有一个步骤在跑，BeginStep/Stop 时重置，既保留了"一次只落地一次"的好处，
// 又不会跨步骤串状态。
public sealed class LandingSession
{
    // 参考目标（NPC/怪物/宝箱的坐标）。它只用于找落点和算距离，绝不直接当落点。
    public Vector3 Goal;
    public long StartedAt;
    public long PadStartedAt;
    public long LastMoveAt;
    public long LastMoveTicks;
    public long NavCompletedAt;
    public long LastBuildAt;
    public long LastDismount;
    public long LastLogAt;
    public long LastSettleAt;
    public float LastSettleY;
    public int SettleStable;
    public int DismountAttempts;
    public int CandidateIndex;
    public Vector3? Pad;
    public Vector3? AirGround;
    public Vector3? LastMoveDest;
    public bool StopIssued;
    public bool NeedStop;
    public bool GaveUp;
    public string Reason = string.Empty;

    public List<Vector3> Candidates = new();
    public List<Vector3> Rejected = new();

    // 正在落地：其他分支不要再上坐骑/下发旅行路径。
    public bool Busy => StartedAt != 0 && !GaveUp;

    public bool GoalMatches(Vector3 near)
        => Goal != default && Vector3.Distance(Goal, near) <= 8f;

    public void Reset(Vector3 goal = default)
    {
        Goal = goal;
        StartedAt = goal == default ? 0 : Environment.TickCount64;
        PadStartedAt = 0;
        LastMoveAt = 0;
        LastMoveTicks = 0;
        NavCompletedAt = 0;
        LastBuildAt = 0;
        LastDismount = 0;
        LastLogAt = 0;
        LastSettleAt = 0;
        LastSettleY = 0f;
        SettleStable = 0;
        DismountAttempts = 0;
        CandidateIndex = 0;
        Pad = null;
        AirGround = null;
        LastMoveDest = null;
        StopIssued = false;
        NeedStop = false;
        GaveUp = false;
        Reason = string.Empty;
        Candidates.Clear();
        Rejected.Clear();
    }
}
