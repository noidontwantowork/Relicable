using System;
using System.Collections.Generic;
using System.Linq;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;

namespace Relicable.Steps;

public static class NexusSoulglazeGate
{
    private static readonly HashSet<string> Acknowledged = new(StringComparer.Ordinal);

    public static bool IsComplete()
    {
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

public sealed class NexusSoulglazeGateExecutor : ITaskExecutor, IManualStop
{
    public StepType Handles => StepType.NexusSoulglaze;

    public string ManualStopReason { get; private set; } = string.Empty;

    private bool _stop;

    public void Start(StepData step, ExecutionContext ctx)
    {
        _stop = false;
        ManualStopReason = string.Empty;

        if (NexusSoulglazeGate.IsComplete())
            return;

        var job = BaseRelicState.ActiveRelicJob();
        var ids = NexusSoulglazeGate.CurrentIds(job);
        if (ids.Count == 0)
            return;

        NexusSoulglazeGate.Acknowledge(job, ids);

        var names = string.Join("、", ids
            .Select(GameState.ItemName)
            .Where(n => !string.IsNullOrWhiteSpace(n)));
        var paladin = job == RelicJob.Paladin ? "；骑士的剑和盾都要绝灵化" : string.Empty;
        ManualStopReason =
            $"新星武器已取得{(names.Length == 0 ? string.Empty : $"：{names}")}。" +
            "请到加尔赞（林场水车，黑衣森林北部林区）接取/推进「注入武器的灵魂」，" +
            "并选择「将“上古武器·新星”绝灵化」（重复武器可直接选此项）" + paladin +
            "。完成后再次 /relic start 开始刷光（2000 点）。";
        _stop = true;
        DebugLog.Info("Nexus soulglaze gate: " + ManualStopReason);
    }

    public ExecutorStatus Update(StepData step, ExecutionContext ctx)
        => _stop ? ExecutorStatus.ManualStop : ExecutorStatus.Complete;

    public void Stop(ExecutionContext ctx) { }
}
