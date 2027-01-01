using System.Collections.Generic;
using System.Linq;
using Relicable.Model;
using Relicable.Steps;

namespace Relicable.BaseRelic;

// Evaluates "复苏的上古武器" readiness against live game state for one job, the
// Questionable-style "is it done?" engine for the base relic. Everything it reports is
// read from game memory at call time (quest flags, inventory, the cached retainer
// scan, the active job and level); nothing is persisted as progress.
//
// What is authoritative now:
//   - Global prerequisite quests        -> QuestManager.IsQuestComplete (exact)
//   - Level 50 on the relic job          -> ClassJob + Level (exact when on the job)
//   - Material availability (shopping)   -> inventory + retainer cache (exact)
//   - Live relic-quest sequence          -> QuestManager.GetQuestSequence (exact)
//   - Per-part drop possession           -> inventory / key-item count (positive-only)
//
// What is a documented seam (see BaseRelicData.GlobalParts): the exact quest-sequence
// value at which each part finishes. Until those are calibrated in-game, fine-grained
// per-part completion for the parts without a drop item is reported as Unknown and the
// raw live sequence is surfaced so the values can be read off and filled in.
public sealed class PrerequisiteChecker
{
    private readonly Configuration _config;

    public PrerequisiteChecker(Configuration config) => _config = config;

    // The job the report is for: the override if set, otherwise auto-detected from the
    // equipped job. 'detected' is true when a concrete job was resolved either way.
    public RelicJob ResolveJob(out bool detected)
    {
        if (_config.BaseRelicJobOverride != RelicJob.None)
        {
            detected = true;
            return _config.BaseRelicJobOverride;
        }
        var job = RelicJobs.FromClassJobId(GameState.ActiveClassJobId());
        detected = job != RelicJob.None;
        return job;
    }

    public PrerequisiteReport Build()
    {
        var job = ResolveJob(out var detected);
        return BuildReport(job, detected);
    }

    // Build the report for an EXPLICIT job (the questmap job selector), so a first-timer can
    // preview any job's line without switching to it or setting the config override. Level is
    // still only readable for the active job, so a previewed non-active job reports its level
    // requirement as Unknown -- the same as the auto path when not on the job.
    public PrerequisiteReport BuildFor(RelicJob job)
        => BuildReport(job, job != RelicJob.None);

    private PrerequisiteReport BuildReport(RelicJob job, bool detected)
    {
        var activeJob = RelicJobs.FromClassJobId(GameState.ActiveClassJobId());
        var isActive = job != RelicJob.None && job == activeJob;
        var level = isActive ? GameState.ActiveJobLevel() : 0;

        var levelReq = BuildLevelRequirement(job, isActive, level);
        var globals = BuildGlobalPrerequisites();
        var materials = BuildMaterials(job);

        var relicQuestName = BaseRelicState.RelicQuestNameFor(job);
        var relicQuestId = BaseRelicState.RelicQuestIdFor(job);
        var liveSeq = BaseRelicState.RelicQuestSequenceFor(job);
        var everComplete = relicQuestId != 0 && GameState.IsQuestComplete(relicQuestId);
        var parts = BuildParts(job, liveSeq, everComplete);

        // Gating: the relic line can begin when every prerequisite quest is complete
        // and the level requirement is satisfied. Material and per-part readiness are
        // reported but do not gate this flag.
        var gatingMet = levelReq.State == RequirementState.Satisfied
            && QuestComplete(BaseRelicData.UnlockQuestName)
            && BaseRelicData.GlobalPrerequisites.All(p => QuestComplete(p.QuestName));

        return new PrerequisiteReport
        {
            Job = job,
            JobWasDetected = detected,
            JobIsActive = isActive,
            JobLevel = level,
            JobLevelRequirement = levelReq,
            GlobalPrerequisites = globals,
            Materials = materials,
            RelicQuestName = relicQuestName,
            RelicQuestId = relicQuestId,
            LiveQuestSequence = liveSeq,
            RelicQuestEverCompleted = everComplete,
            Parts = parts,
            PrerequisitesMet = gatingMet,
        };
    }

    private static CheckedRequirement BuildLevelRequirement(RelicJob job, bool isActive, int level)
    {
        if (job == RelicJob.None)
            return new CheckedRequirement
            {
                Label = "古武职业达到 50 级",
                State = RequirementState.Unknown,
                Detail = "未检测到职业。请切换到古武职业，或设置职业覆盖。",
            };
        if (!isActive)
            return new CheckedRequirement
            {
                Label = $"50 级 {RelicJobs.DisplayName(job)}",
                State = RequirementState.Unknown,
                Detail = "切换到此职业以核实等级（只有当前职业的等级可读取）。",
            };
        return new CheckedRequirement
        {
            Label = $"50 级 {RelicJobs.DisplayName(job)}",
            State = level >= 50 ? RequirementState.Satisfied : RequirementState.Unsatisfied,
            Detail = $"当前等级 {level}。",
        };
    }

    private static List<CheckedRequirement> BuildGlobalPrerequisites()
    {
        // The one-time quests directly attached to the Zodiac line: the line unlock, then the
        // three content-unlocks the parts require. These are checked and they gate readiness.
        var list = new List<CheckedRequirement>
        {
            QuestRequirement(BaseRelicData.UnlockQuestName, "解锁古武任务线（一次性，奈德里克·艾恩哈特）"),
        };
        foreach (var p in BaseRelicData.GlobalPrerequisites)
            list.Add(QuestRequirement(p.QuestName, p.Purpose));

        // MSQ finale: informational context ONLY. Per scope it is excluded from the readiness
        // gate (it is a general story gate, not a quest attached to the Zodiac line); shown so a
        // first-timer understands why the line may not yet be acceptable in-game.
        var msqId = BaseRelicCatalog.QuestId(BaseRelicData.MsqGateQuestName);
        list.Add(new CheckedRequirement
        {
            Label = $"{BaseRelicData.MsqGateQuestName}（ARR 主线终章）",
            State = msqId == 0
                ? RequirementState.Unknown
                : GameState.IsQuestComplete(msqId) ? RequirementState.Satisfied : RequirementState.Unsatisfied,
            Detail = "仅供参考 —— 它只影响游戏内能否接取该任务线，不参与 Relicable 的就绪检查。",
        });

        // Informational: the full class/job quest chain to 50 is not individually
        // tracked here, so it is surfaced as Unknown with guidance rather than asserted.
        list.Add(new CheckedRequirement
        {
            Label = "50 级职业任务",
            State = RequirementState.Unknown,
            Detail = "未逐项跟踪；请确认 50 级职业任务已完成。",
        });
        return list;
    }

    private static CheckedRequirement QuestRequirement(string questName, string purpose)
    {
        var id = BaseRelicCatalog.QuestId(questName);
        if (id == 0)
            return new CheckedRequirement
            {
                Label = questName,
                State = RequirementState.Unknown,
                Detail = $"任务 ID 未解析。{purpose}",
            };
        return new CheckedRequirement
        {
            Label = questName,
            State = GameState.IsQuestComplete(id) ? RequirementState.Satisfied : RequirementState.Unsatisfied,
            Detail = purpose,
        };
    }

    private static bool QuestComplete(string questName)
    {
        var id = BaseRelicCatalog.QuestId(questName);
        return id != 0 && GameState.IsQuestComplete(id);
    }

    private List<CheckedMaterial> BuildMaterials(RelicJob job)
    {
        var result = new List<CheckedMaterial>();
        if (job == RelicJob.None)
            return result;

        foreach (var m in BaseRelicData.MaterialsFor(job))
        {
            var id = BaseRelicCatalog.ItemId(m.ItemName);
            result.Add(new CheckedMaterial
            {
                ItemName = m.ItemName,
                ItemId = id,
                Needed = m.Quantity,
                InInventory = id == 0 ? 0 : GameState.InventoryCount(id),
                OnRetainers = id == 0 ? 0 : _config.RetainerBaseRelicItems.TotalFor(id),
                Source = m.Source,
                SourceDetail = m.SourceDetail,
            });
        }
        return result;
    }

    private static List<CheckedPart> BuildParts(RelicJob job, int liveSeq, bool everComplete)
    {
        var parts = new List<CheckedPart>();
        foreach (var part in BaseRelicData.GlobalParts)
        {
            RequirementState state;
            string detail;

            if (part.CompletedAtSequence > 0 && liveSeq >= part.CompletedAtSequence)
            {
                state = RequirementState.Satisfied;
                detail = $"任务序列 {liveSeq} 已达该部分的完成阈值 {part.CompletedAtSequence}。";
            }
            else if (part.HaveItemName != null && HoldsPartItem(part))
            {
                state = RequirementState.Satisfied;
                detail = $"已持有 {part.HaveItemName}（目标已完成，待上交）。";
            }
            else if (liveSeq > 0)
            {
                state = RequirementState.Unknown;
                // With a calibrated threshold the part is genuinely still open (the quest has not
                // reached it yet), which is a different statement from "we cannot tell"; say which.
                var where = part.CompletedAtSequence > 0
                    ? $"古武进行中（当前序列 {liveSeq}）；该部分在序列 {part.CompletedAtSequence} 完成。"
                    : $"古武进行中（当前序列 {liveSeq}）；该部分的序列尚未校准。";
                detail = part.HaveItemName != null
                    ? $"古武进行中（当前序列 {liveSeq}）；未持有 {part.HaveItemName}（尚未获得或已上交）。"
                    : where;
            }
            else if (everComplete)
            {
                state = RequirementState.Unknown;
                detail = "当前没有进行中的古武（此前已完成古武任务）。";
            }
            else
            {
                state = RequirementState.Unsatisfied;
                detail = "古武任务尚未开始。";
            }

            parts.Add(new CheckedPart
            {
                Part = part.Part,
                Name = part.Name,
                State = state,
                Detail = detail + StepHint(part) + JobObjectiveHint(job, part),
            });
        }
        return parts;
    }

    // Appends the navigation target (label + map coords, with Z when known) and, for the
    // trial parts, whether the duty is already unlocked (just queue it) or still needs
    // its entrance examined. This is what turns each part line into an actionable step.
    private static string StepHint(QuestPart part)
    {
        var bits = new List<string>();

        if (part.Location is { } loc)
        {
            // Invariant culture: "0.0" under a comma-decimal culture prints "13,8, 27,0",
            // which is ambiguous inside the comma-separated coordinate list.
            var coords = loc.HasHeight
                ? $"{Coord(loc.MapX)}, {Coord(loc.MapY)}, Z {Coord(loc.MapZ)}"
                : $"{Coord(loc.MapX)}, {Coord(loc.MapY)}";
            bits.Add($"{loc.Label} ({coords})");
        }

        if (part.DutyName is { } duty)
        {
            var iid = BaseRelicCatalog.DutyInstanceContentId(duty);
            if (iid == 0)
                bits.Add($"副本 '{duty}'：解锁状态未知");
            else if (GameState.IsDutyUnlocked(iid))
                bits.Add($"副本 '{duty}'：已解锁 —— 可从任务搜索器排队");
            else
                bits.Add($"副本 '{duty}'：未解锁 —— 到入口处调查以解锁");
        }

        return bits.Count == 0 ? string.Empty : "  |  " + string.Join("; ", bits);
    }

    // Job-specific objectives surfaced on the relevant parts: the Part 1 broken-weapon
    // stronghold and the Part 5 beastmen targets (8 each), so the report shows exactly
    // what to do for the equipped job.
    private static string JobObjectiveHint(RelicJob job, QuestPart part)
    {
        var data = BaseRelicData.For(job);
        if (data == null)
            return string.Empty;

        if (part.Part == 1)
        {
            var bw = data.BrokenWeapon;
            return $"  |  {bw.Label} ({Coord(bw.MapX)}, {Coord(bw.MapY)})";
        }
        if (part.Part == 5)
        {
            var hunt = data.BeastmenHunt;
            var mobs = string.Join(", ", data.Beastmen.Select(b => $"{b.Name} x{b.Count}"));
            return $"  |  {hunt.Label} ({Coord(hunt.MapX)}, {Coord(hunt.MapY)})：{mobs}";
        }
        return string.Empty;
    }

    // ASCII, dot-decimal map coordinate (see StepHint).
    private static string Coord(float v)
        => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    // Positive-only possession check for a part's quest item (drop or key item). Holding
    // it proves the part's objective was done (pending turn-in); not holding it does not
    // prove the opposite (it may already be turned in), hence positive-only.
    private static bool HoldsPartItem(QuestPart part)
    {
        if (part.HaveItemName == null)
            return false;
        if (part.ItemIsKeyItem)
        {
            foreach (var kid in BaseRelicCatalog.KeyItemIds(part.HaveItemName))
                if (kid != 0 && GameState.KeyItemCount(kid) > 0)
                    return true;
            return false;
        }
        var id = BaseRelicCatalog.ItemId(part.HaveItemName);
        return id != 0 && GameState.InventoryCount(id) > 0;
    }
}

// Renders a PrerequisiteReport as plain ASCII lines for the log / chat. (The visual
// configuration window is a later pass; this keeps the foundation testable in-game via
// the /relic prereq command.)
public static class PrerequisiteReportFormatter
{
    public static IReadOnlyList<string> ToLines(PrerequisiteReport r)
    {
        var lines = new List<string>();

        var jobLabel = r.Job == RelicJob.None ? "未知职业" : RelicJobs.DisplayName(r.Job);
        var src = r.Job == RelicJob.None
            ? "未检测到职业"
            : r.JobWasDetected ? (r.JobIsActive ? "当前职业" : "覆盖指定 / 非当前职业") : "已检测";
        lines.Add($"Relicable 初始古武就绪检查 —— {jobLabel}（{src}）");
        lines.Add($"开始前置条件：{(r.PrerequisitesMet ? "已满足" : "未满足")}");

        lines.Add("前置条件：");
        lines.Add($"  {Box(r.JobLevelRequirement.State)} {r.JobLevelRequirement.Label} —— {r.JobLevelRequirement.Detail}");
        foreach (var g in r.GlobalPrerequisites)
            lines.Add($"  {Box(g.State)} {g.Label} —— {g.Detail}");

        lines.Add("材料（需要 / 背包 / 雇员）：");
        if (r.Materials.Count == 0)
            lines.Add("  （未选择职业）");
        foreach (var m in r.Materials)
            lines.Add($"  {Box(m.State)} {m.ItemName}  需要 {m.Needed}，持有 {m.Total}（背包 {m.InInventory} / 雇员 {m.OnRetainers}）" +
                      (string.IsNullOrEmpty(m.SourceDetail) ? string.Empty : $"  —— {m.SourceDetail}"));

        var questState = r.LiveQuestSequence > 0
            ? $"进行中（序列 {r.LiveQuestSequence}）"
            : r.RelicQuestEverCompleted ? "未进行（此前已完成）" : "未开始";
        var questLabel = string.IsNullOrEmpty(r.RelicQuestName) ? "（未选择职业）" : r.RelicQuestName;
        lines.Add($"古武任务 '{questLabel}'（ID {r.RelicQuestId}）：{questState}");
        lines.Add("任务部分：");
        foreach (var p in r.Parts)
            lines.Add($"  {Box(p.State)} {p.Part}. {p.Name} —— {p.Detail}");

        return lines;
    }

    private static string Box(RequirementState state) => state switch
    {
        RequirementState.Satisfied => "[x]",
        RequirementState.Unsatisfied => "[ ]",
        _ => "[?]",
    };
}
