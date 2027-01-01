using Relicable.Model;

namespace Relicable.Steps;

// One executor per StepType. The controller resolves the executor by Handles and
// drives its lifecycle: Start once, Update every tick until Complete or Failed,
// Stop on completion or abort.
// 可选：执行器在失败时说明"这是前置条件没满足（例如战斗中/坐骑上无法换装）"，而不是
// NPC 真的拒绝了这次交互。控制器据此避免把可重试的前置条件失败误判成"加尔赞拒绝"。
public interface IPreconditionFailure
{
    bool PreconditionFailed { get; }
}

public interface IManualStop
{
    string ManualStopReason { get; }
}

public interface ITaskExecutor
{
    StepType Handles { get; }

    // Issue the action. Called once when the step becomes active.
    void Start(StepData step, ExecutionContext ctx);

    // Evaluate progress. Called every framework tick.
    ExecutorStatus Update(StepData step, ExecutionContext ctx);

    // Release any held resources (stop movement, disable combat backend).
    void Stop(ExecutionContext ctx);
}
