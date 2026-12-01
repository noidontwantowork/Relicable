using System;
using Relicable.Diagnostics;
using Relicable.Model;

namespace Relicable.Steps;

// Debug-only: rerun the controller's LAST active step through its REAL executor, with the REAL
// StepData and the shared ExecutionContext -- the same Start/Update/Stop lifecycle the controller
// drives. This is the only debug button whose logic is guaranteed identical to a live run; the
// generic NPC "测试" only shares travel/approach/Talk and does not drive stage menus.
//
// Requires the automation to be stopped: RelicController.Stop stops the active executor and leaves
// _objective/_stepIndex intact, so the step that was running is still available.
public static class StepFlowTestRunner
{
    private const long TimeoutMs = 300_000;

    private static ITaskExecutor? _exec;
    private static StepData? _step;
    private static string _label = string.Empty;
    private static long _start;

    public static bool IsRunning { get; private set; }
    public static string Status = string.Empty;

    public static void Start()
    {
        if (IsRunning)
            return;
        if (Plugin.AutomationRunning)
        {
            // Stop the controller but keep its objective/step index (Stop only stops the active
            // executor), then drive that exact step again below.
            DebugLog.Info("[步骤测试] 自动化运行中：先停止控制器，保留当前步骤再重跑。");
            Plugin.Controller.Stop();
        }

        var controller = Plugin.Controller;
        var step = controller.ActiveStep;
        if (step is null)
        {
            Status = "没有可重跑的步骤（先启动自动化，停在被测步骤上）。";
            return;
        }

        var exec = controller.ExecutorFor(step.Type);
        if (exec is null)
        {
            Status = $"没有 {step.Type} 对应的执行器。";
            return;
        }

        _exec = exec;
        _step = step;
        _start = Environment.TickCount64;
        _label = $"{controller.ActiveObjective?.DisplayName} · 步骤 {controller.ActiveStepIndex + 1} · {step.Type}";
        Status = $"开始：{_label}";
        IsRunning = true;
        exec.Start(step, Plugin.Context);
        DebugLog.Info($"[步骤测试] {Status}");
    }

    public static void Tick()
    {
        if (!IsRunning)
            return;
        if (!Plugin.ClientState.IsLoggedIn)
        {
            Stop();
            return;
        }
        if (Environment.TickCount64 - _start > TimeoutMs)
        {
            Fail("超时");
            return;
        }

        var status = _exec!.Update(_step!, Plugin.Context);
        if (status == ExecutorStatus.Complete)
            Finish("完成");
        else if (status == ExecutorStatus.Failed)
            Fail("失败");
    }

    public static void Stop()
    {
        if (!IsRunning)
            return;
        Cleanup();
        Status = "已停止";
        DebugLog.Info("[步骤测试] 已停止");
    }

    private static void Finish(string note)
    {
        var label = _label;
        Cleanup();
        Status = $"{label}：{note}";
        DebugLog.Info($"[步骤测试] {Status}");
    }

    private static void Fail(string note)
    {
        var label = _label;
        Cleanup();
        Status = $"{label}：{note}";
        DebugLog.Warn($"[步骤测试] {Status}");
    }

    private static void Cleanup()
    {
        IsRunning = false;
        var ctx = Plugin.Context;
        try { _exec?.Stop(ctx); }
        catch (Exception ex) { DebugLog.Warn($"[步骤测试] Stop failed: {ex.Message}"); }
        _exec = null;
        _step = null;
        ctx.Navmesh.Stop();
    }
}
