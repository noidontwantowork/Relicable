using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;
using Relicable.Steps.Combat;

namespace Relicable.Steps;

// Debug-only: one row per directory NPC, bound to the REAL objective that reaches that NPC. The row
// runs the objective's steps from the FIRST step through the step that interacts with the NPC, using
// the controller's own executors -- including the AetheryteTeleport step in front of the interaction
// (binding only the InteractNpc step was why running from another zone "kept pathing" instead of
// teleporting).
//
// If no loaded objective contains such a step, the row reports "无步骤" instead of inventing one.
// Requires the automation to be stopped (the controller owns the executors).
public static class NpcFlowTestRunner
{
    public enum Result
    {
        Pending,
        Complete,
        Failed,
        Timeout,
        NoStep,
    }

    public sealed class Entry
    {
        public NpcDirectoryEntry Npc;
        public Result Result;
        public float Horiz;
        public float Vert;
        public long ElapsedMs;
        public string Note = string.Empty;
    }

    private const long TimeoutMs = 300_000;

    private static List<Entry>? _board;
    private static Entry? _current;
    private static List<StepData> _steps = new();
    private static int _index;
    private static ITaskExecutor? _exec;
    private static StepData? _step;
    private static bool _running;
    private static long _startTicks;
    private static long _entryStart;

    public static bool IsRunning => _running;
    public static string Status = string.Empty;

    public static IReadOnlyList<Entry> Results => _board ??= BuildBoard();

    public static void Start(int index)
    {
        if (_running)
            return;
        if (Plugin.AutomationRunning)
        {
            Status = "自动化正在运行，先停止再测试。";
            return;
        }

        var board = (List<Entry>)Results;
        if (index < 0 || index >= board.Count)
            return;

        var entry = board[index];
        Flight.GroundOnly = entry.Npc.Territory == 156; // Mor Dhona: walk the plaza, no flight
        entry.Result = Result.Pending;
        entry.Horiz = 0;
        entry.Vert = 0;
        entry.ElapsedMs = 0;
        entry.Note = string.Empty;

        // Remon is self-contained (AttachMahatma drives its own teleport/approach) and the debug
        // row must be FORCED even when the Zeta objective is loaded: the objective step would hit
        // the executor's "nothing to attach" no-op and complete in 4ms. Use the synthesized step
        // (DebugForce=true) instead of the objective-bound one.
        var target = entry.Npc.DataId == ZetaData.RemonNpcId ? null : Resolve(entry.Npc);
        List<StepData> steps;
        string label;
        if (target is { } hit)
        {
            // The whole objective prefix: the travel steps (teleport/aethernet) run exactly as the
            // automation would run them, then the step that reaches this NPC.
            steps = hit.Objective.Steps.Take(hit.StepIndex + 1).ToList();
            label = hit.Objective.DisplayName;
        }
        else if (Synthesize(entry.Npc) is { } direct
                 && Plugin.Controller.ExecutorFor(direct.Type) is not null)
        {
            // No loaded objective carries this NPC (synthetic book objective, Braves quest not in
            // hand yet, ...). Call the SAME executor directly with the step the generator would
            // emit -- the executor validates its own preconditions and fails honestly.
            steps = new List<StepData>();

            // Cross-zone rows get the teleport leg the generators normally author in front of the
            // interaction (AttachMahatma/ParticipateFate drive their own travel).
            if (direct.Type is not (StepType.AttachMahatma or StepType.ParticipateFate)
                && Plugin.ClientState.TerritoryType != entry.Npc.Territory)
            {
                var aeth = Locations.AetheryteForTerritory(entry.Npc.Territory, entry.Npc.Position);
                if (aeth != 0)
                    steps.Add(new StepData { Type = StepType.AetheryteTeleport, AetheryteId = aeth });
            }

            steps.Add(direct);
            label = $"直接调用 {direct.Type}";
        }
        else
        {
            entry.Result = Result.NoStep;
            entry.Note = "没有可调用的正式执行器/步骤";
            Status = $"{entry.Npc.Name}（{entry.Npc.Stage}）：{entry.Note}。";
            return;
        }

        _steps = steps;
        _index = 0;
        _current = entry;
        _startTicks = Environment.TickCount64;
        _entryStart = _startTicks;
        _running = true;
        Status = $"开始（{label}）：{entry.Npc.Name}（{entry.Npc.Stage}）";
        DebugLog.Info($"[NPC测试] {Status}");
        BeginCurrent();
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
        if (Environment.TickCount64 - _startTicks > TimeoutMs)
        {
            End(Result.Timeout, "超时");
            return;
        }

        var st = _exec!.Update(_step!, Plugin.Context);
        if (st == ExecutorStatus.Complete)
        {
            _index++;
            if (_index >= _steps.Count)
            {
                End(Result.Complete, "完成");
                return;
            }
            BeginCurrent();
        }
        else if (st == ExecutorStatus.Failed)
        {
            End(Result.Failed, "失败");
        }
    }

    public static void Stop()
    {
        if (!_running)
            return;
        Cleanup();
        Status = "已停止";
        DebugLog.Info("[NPC测试] 已停止");
    }

    private static void BeginCurrent()
    {
        _step = _steps[_index];
        _exec = Plugin.Controller.ExecutorFor(_step.Type);
        if (_exec is null)
        {
            End(Result.Failed, $"没有 {_step.Type} 的执行器");
            return;
        }

        Status = $"步骤 {_index + 1}/{_steps.Count}：{_step.Type} — {_current?.Npc.Name}";
        DebugLog.Info($"[NPC测试] {Status}");
        _exec.Start(_step, Plugin.Context);
    }

    private static void End(Result result, string note)
    {
        if (_current is { } e)
        {
            var target = LiveNpcPosition(e.Npc) ?? e.Npc.Position;
            var me = Plugin.ObjectTable.LocalPlayer?.Position ?? target;
            e.Horiz = Vector2.Distance(new Vector2(me.X, me.Z), new Vector2(target.X, target.Z));
            e.Vert = Math.Abs(me.Y - target.Y);
            e.ElapsedMs = Environment.TickCount64 - _entryStart;
            e.Result = result;
            e.Note = note;
            Status = $"{e.Npc.Name}（{e.Npc.Stage}）：{note}";
        }

        Cleanup();
        DebugLog.Info($"[NPC测试] {Status}");
    }

    private static void Cleanup()
    {
        var ctx = Plugin.Context;
        try { _exec?.Stop(ctx); }
        catch (Exception ex) { DebugLog.Warn($"[NPC测试] Stop failed: {ex.Message}"); }

        Flight.GroundOnly = false;
        _running = false;
        _exec = null;
        _step = null;
        _steps = new List<StepData>();
        _index = 0;
        _current = null;
        ctx.Navmesh.Stop();
        Mount.ResetLanding(ctx);
    }

    private readonly record struct Hit(RelicObjective Objective, int StepIndex);

    // Bind a directory row to the REAL objective step: the active objective first, then the whole
    // loaded list. Returns the objective and the index of the matching step.
    private static Hit? Resolve(NpcDirectoryEntry npc)
    {
        var ordered = new List<RelicObjective>();
        if (Plugin.Controller.ActiveObjective is { } active)
            ordered.Add(active);
        foreach (var o in Plugin.Controller.Objectives)
            if (!ordered.Contains(o))
                ordered.Add(o);

        foreach (var objective in ordered)
        {
            for (var i = 0; i < objective.Steps.Count; i++)
            {
                if (Matches(npc, objective.Steps[i]))
                    return new Hit(objective, i);
            }
        }
        return null;
    }

    // Direct-call fallback: the step the formal generator would emit for this NPC, so the row
    // works even when the objective is generated at run time (book purchase) or the quest is not
    // in hand yet (Braves). The executor itself still enforces every precondition.
    private static StepData? Synthesize(NpcDirectoryEntry npc)
    {
        var id = npc.DataId;
        if (id == ZetaData.RemonNpcId)
            return new StepData { Type = StepType.AttachMahatma, DebugForce = true };
        if (id == AnimusBookData.GJusanaNpcId)
            return new StepData { Type = StepType.BuyRelicBook };
        if (id == NovusData.AurianaDataId)
            return new StepData { Type = StepType.BuyRadzOil };
        if (id == NexusData.JalzahnNpcId)
            return JalzahnUpgradeType() is { } upgrade ? new StepData { Type = upgrade } : null;
        if (id == 1188)
            return new StepData { Type = StepType.ParticipateFate, FateId = 611, PrerequisiteFateId = 610 };

        foreach (var quest in BravesData.MaterialQuests)
        {
            if (BravesData.QuestGiver(quest).DataId == id)
                return new StepData { Type = StepType.AcceptBravesQuest, BravesQuest = quest };
            var questId = BravesData.MaterialQuestId(quest);
            var seq = questId != 0 ? GameState.QuestSequence(questId) : 0;
            if (BravesData.TurnInNpc(quest, seq).DataId == id)
                return new StepData { Type = StepType.BravesReport, BravesQuest = quest };
        }

        if (id == 0)
            return null;

        return new StepData
        {
            Type = StepType.InteractNpc,
            NpcDataId = id,
            Position = npc.Position,
            AdvancesQuestFromSequence = BaseRelicState.RelicQuestSequenceFor(BaseRelicState.ActiveRelicJob()),
        };
    }

    private static StepType? JalzahnUpgradeType()
        => GameState.HighestHeldRelicStage() switch
        {
            RelicStage.Relic => StepType.AtmaUpgrade,
            RelicStage.Atma => StepType.AnimusUpgrade,
            RelicStage.Animus => StepType.NovusUpgrade,
            RelicStage.Novus => StepType.NexusUpgrade,
            _ => null,
        };

    private static bool Matches(NpcDirectoryEntry npc, StepData s)
    {
        switch (s.Type)
        {
            case StepType.InteractNpc:
                return s.NpcDataId == npc.DataId;

            case StepType.AttachMahatma:
                return npc.DataId == ZetaData.RemonNpcId;

            case StepType.BuyRelicBook:
                return npc.DataId == AnimusBookData.GJusanaNpcId;

            case StepType.BuyRadzOil:
            case StepType.AcquireZenithMist:
            case StepType.RunTreasureMaps:
                return npc.DataId == NovusData.AurianaDataId;

            case StepType.AtmaUpgrade:
            case StepType.AnimusUpgrade:
            case StepType.NovusUpgrade:
            case StepType.NexusUpgrade:
            case StepType.UpgradeRelic:
            {
                // Only the upgrade that applies to the weapon actually held. Binding the FIRST
                // upgrade step in the list made the row select 「魂晶强化」 while the character was
                // past Atma: the menu opened, the talk ended, and no weapon appeared (xllog 10:32).
                if (npc.DataId != NexusData.JalzahnNpcId)
                    return false;
                var held = GameState.HighestHeldRelicStage();
                return (held, s.Type) switch
                {
                    (RelicStage.Relic, StepType.AtmaUpgrade) => true,   // Zenith -> Atma
                    (RelicStage.Atma, StepType.AnimusUpgrade) => true,  // Atma -> Animus
                    (RelicStage.Animus, StepType.NovusUpgrade) => true, // Animus -> Novus
                    (RelicStage.Novus, StepType.NexusUpgrade) => true,  // Novus -> Nexus
                    _ => false,
                };
            }

            case StepType.AcceptBravesQuest:
                return BravesData.QuestGiver(s.BravesQuest).DataId == npc.DataId;

            case StepType.BravesReport:
            {
                var questId = BravesData.MaterialQuestId(s.BravesQuest);
                var seq = questId != 0 ? GameState.QuestSequence(questId) : 0;
                return BravesData.TurnInNpc(s.BravesQuest, seq).DataId == npc.DataId
                       || BravesData.QuestGiver(s.BravesQuest).DataId == npc.DataId;
            }

            case StepType.ParticipateFate:
                return npc.DataId == 1188 && (s.PrerequisiteFateId == 610 || s.FateId == 610);
        }

        return false;
    }

    private static Vector3? LiveNpcPosition(NpcDirectoryEntry npc)
    {
        if (npc.DataId == 0 || Plugin.ObjectTable.LocalPlayer is not { } me)
            return null;

        IGameObject? best = null;
        var bestDist = float.MaxValue;
        foreach (var o in Plugin.ObjectTable)
        {
            if (o.BaseId != npc.DataId)
                continue;
            var d = Vector3.DistanceSquared(me.Position, o.Position);
            if (d < bestDist)
            {
                bestDist = d;
                best = o;
            }
        }
        return best?.Position;
    }

    private static List<Entry> BuildBoard()
    {
        var list = new List<Entry>();
        foreach (var npc in NpcDirectory.All)
            list.Add(new Entry { Npc = npc, Result = Result.Pending });
        return list;
    }
}



