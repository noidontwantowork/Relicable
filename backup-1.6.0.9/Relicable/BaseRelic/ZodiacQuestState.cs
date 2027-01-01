using System.Collections.Generic;
using Relicable.Data;
using Relicable.Model;
using Relicable.Steps;

namespace Relicable.BaseRelic;

// Reads the player's live position across the WHOLE Zodiac line -- every stage's one-time
// quest, not just the base "复苏的上古武器" quest. Purely observational: it reports state and
// derives a best-effort "current stage"; it does not drive the controller (the controller
// still selects work from the equipped weapon + objective completion). This is what makes
// "/relic questwork" recognize e.g. "寻找英雄的武器" (Atma) or "力量觉醒" (Zeta), which the
// old base-relic-only report could not see.
public static class ZodiacQuestState
{
    // The stage the player is CURRENTLY working, derived transparently:
    //   1) An accepted line quest (sequence > 0) pins the stage exactly.
    //   2) Otherwise the equipped weapon proves every tier up to its own complete, so the
    //      working stage is the next tier -- except a base/Unfinished/Zenith weapon (Relic
    //      tier) still counts as Relic while the base-relic quest is running. This mirrors the
    //      controller's own weapon-tier + base-relic gate, so display and automation agree.
    //   3) Nothing identifies it -> Relic if a base-relic quest is in progress OR a finished
    //      base relic is parked in the armoury chest / bags awaiting its Zenith trade (the
    //      weapon retains the step without being equipped), else None.
    public static RelicStage CurrentStage()
    {
        var active = ActiveLineQuest();
        if (active.HasValue)
            return active.Value.Stage;

        var weapon = GameState.EquippedRelicStage();
        if (weapon != RelicStage.None)
        {
            if (weapon == RelicStage.Relic && BaseRelicState.ShouldWorkBaseRelic())
                return RelicStage.Relic;
            return NextStage(weapon);
        }

        return BaseRelicState.ShouldWorkBaseRelic() || BaseRelicState.NeedsZenith()
            ? RelicStage.Relic : RelicStage.None;
    }

    // Full-line quest scan for /relic questwork (and /relic quests): every stage's quest with
    // its live status, the equipped weapon's tier, a derived current position, and -- for
    // whichever line quest is currently accepted -- the six work bytes (for calibrating
    // per-part CompletionQuestVariablesFlags the same way base-relic parts were calibrated).
    public static IReadOnlyList<string> LineReport()
    {
        var lines = new List<string>
        {
            "Relicable —— 黄道任务线扫描（全部阶段）：",
            $"  [解锁] 传说中的武器工匠（ID {ZodiacQuestRegistry.WeaponsmithOfLegendId}）—— {StatusLabel(ZodiacQuestRegistry.WeaponsmithOfLegendId)}",
        };

        // Relic (base): the weapon quest is per job, resolved for the equipped job.
        var job = BaseRelicState.ActiveRelicJob();
        if (job == RelicJob.None)
        {
            lines.Add("  [上古武器] 初始古武：当前不是古武职业 —— 切换到某个古武职业以读取其 '复苏的上古武器 (<weapon>)' 任务。");
        }
        else
        {
            var bName = BaseRelicState.RelicQuestNameFor(job);
            var bId = BaseRelicState.RelicQuestIdFor(job);
            var bSeq = BaseRelicState.RelicQuestSequenceFor(job);
            var bStatus = bId != 0 && GameState.IsQuestComplete(bId) ? "已完成"
                : bSeq > 0 ? $"进行中（序列 {bSeq}）" : "未开始";
            lines.Add($"  [上古武器] {bName}（ID {bId}）—— {bStatus}");
        }

        // Zenith: a pure item gate, no quest. Report live which held weapons (equipped, in the
        // armoury chest, or in a bag -- all count) still await the Furnace trade.
        var zenithPending = BaseRelicState.ZenithPendingWeapons();
        lines.Add(zenithPending.Count == 0
            ? "  [天极 ] （无任务 —— 在 盖罗尔特 旁的冶炼炉用初始古武 + 3 个萨维奈灵药兑换）"
            : $"  [天极 ] 等待兑换：{BaseRelicState.DescribeZenithPending(zenithPending)} —— 在 盖罗尔特 旁的冶炼炉用萨维奈灵药（共 {BaseRelicState.ZenithMistNeeded(zenithPending)} 个）逐个兑换");

        // Atma..Zeta from the registry.
        foreach (var q in ZodiacQuestRegistry.Quests)
        {
            if (q.Role == ZodiacQuestRole.LineUnlock)
                continue;
            var tag = q.Role switch
            {
                ZodiacQuestRole.StageSecondary => $"{RelicStageNames.Display(q.Stage)}+",
                ZodiacQuestRole.Subquest => $"{RelicStageNames.Display(q.Stage)} 支线",
                ZodiacQuestRole.Finisher => $"{RelicStageNames.Display(q.Stage)} 终章",
                _ => RelicStageNames.Display(q.Stage),
            };
            lines.Add($"  [{tag,-8}] {q.Name}（ID {q.QuestId}）—— {StatusLabel(q.QuestId)}");
        }

        // Equipped weapon + derived position.
        var weapon = GameState.EquippedRelicStage();
        lines.Add(weapon == RelicStage.None
            ? "已装备主手：（不是可识别的古武武器）"
            : $"已装备主手：'{GameState.EquippedMainHandName()}' -> 可证明已达成 {RelicStageNames.Display(weapon)} 阶段");
        lines.Add($"-> 当前位置：{DescribeCurrentPosition()}");
        lines.Add($"   （当前处理阶段，依据武器/任务推导：{RelicStageNames.Display(CurrentStage())}）");

        // Calibration payload: the active line quest's work bytes, if one is accepted.
        var activeQuest = ActiveLineQuest();
        if (activeQuest.HasValue)
        {
            var vars = GameState.QuestWorkVariables(activeQuest.Value.QuestId);
            if (vars != null)
            {
                lines.Add($"当前任务 '{activeQuest.Value.Name}' 的工作字节（掩码 {activeQuest.Value.QuestId & 0xFFFF}）：");
                for (var i = 0; i < vars.Length; i++)
                    lines.Add($"  变量[{i}] = {vars[i]} (0x{vars[i]:X2})  high={vars[i] >> 4} low={vars[i] & 0x0F}");
            }
            else
            {
                lines.Add("无法读取当前任务的工作字节（未登录？）。");
            }
        }
        else
        {
            lines.Add("当前没有已接取的黄道任务线任务（校准工作字节需要一个已接取的任务）。");
        }

        return lines;
    }

    // A concise one-liner for the main window: where the player is on the line right now.
    // Same signals as DescribeCurrentPosition (an accepted quest > the Zenith/first-book
    // item-gate seams > the derived stage), trimmed for a single UI line.
    public static string CurrentPositionLine()
    {
        var active = ActiveLineQuest();
        if (active.HasValue)
        {
            var seq = GameState.QuestSequence(active.Value.QuestId);
            return $"{active.Value.Name}（{RelicStageNames.Display(active.Value.Stage)}）{(seq == 255 ? " - 刷取中" : " - 进行中")}";
        }

        var stage = CurrentStage();
        if (stage == RelicStage.None)
            return "不在古武任务线上";
        if (BaseRelicState.NeedsZenith())
        {
            // Several weapons parked at the stage report their count ("x3"): each one keeps
            // the Zenith step (equipped or in the armoury) until traded at the Furnace.
            var count = BaseRelicState.CountZenithPending(BaseRelicState.ZenithPendingWeapons());
            return count > 1
                ? $"初始古武已完成 —— 下一步：在冶炼炉兑换天极（共 {count} 把武器）"
                : "初始古武已完成 —— 下一步：在冶炼炉兑换天极";
        }
        if (BaseRelicState.NeedsFirstBook())
            return "魂晶阶段已完成 —— 下一步：购买第一本魂灵之书";
        return $"{RelicStageNames.Display(stage)} 阶段进行中";
    }

    // "complete" / "ACTIVE (seq N)" / "not started" for a full Quest-sheet row id.
    private static string StatusLabel(uint questId)
    {
        if (questId == 0)
            return "ID 未解析";
        if (GameState.IsQuestComplete(questId))
            return "已完成";
        var seq = GameState.QuestSequence(questId);
        return seq > 0 ? $"进行中（序列 {seq}）" : "未开始";
    }

    // A human line describing exactly where the player is, using the most precise signal
    // available (an accepted quest > the Zenith/first-book item-gate seams > the derived stage).
    private static string DescribeCurrentPosition()
    {
        var active = ActiveLineQuest();
        if (active.HasValue)
        {
            var seq = GameState.QuestSequence(active.Value.QuestId);
            // 0xFF (255) is the game's final/turn-in sequence: the umbrella quest parks there for
            // the whole stage grind (e.g. Up in Arms sits at 255 through the 12-Atma farm), so it
            // is a "still working this stage" signal, not an intro step.
            var where = seq == 255 ? "处于最终/刷取步骤（序列 255）" : $"处于序列 {seq}";
            return $"正在进行任务 '{active.Value.Name}' —— {RelicStageNames.Display(active.Value.Stage)} 阶段，{where}。";
        }

        var stage = CurrentStage();
        if (stage == RelicStage.None)
            return "未检测到黄道任务线（没有古武武器，也没有进行中的古武任务）。";
        if (BaseRelicState.NeedsZenith())
        {
            var pending = BaseRelicState.ZenithPendingWeapons();
            if (pending.Count == 0)
                return "上古武器阶段 —— 初始古武已完成；下一步是天极物品门槛（在冶炼炉用初始武器 + 3 个萨维奈灵药兑换）。";
            return $"上古武器阶段 —— 初始古武已完成；下一步是天极物品门槛（在冶炼炉用 {BaseRelicState.DescribeZenithPending(pending)} + {BaseRelicState.ZenithMistNeeded(pending)} 个萨维奈灵药兑换）。";
        }
        if (BaseRelicState.NeedsFirstBook())
            return "魂灵阶段 —— 魂晶武器已完成；下一步是购买第一本 '黄道文书' 书。";
        return $"{RelicStageNames.Display(stage)} 阶段（当前没有已接取的任务线任务；处于刷取/物品步骤）。";
    }

    // The line quest currently accepted (sequence > 0), if any. Base per-job quest first;
    // then the registry, highest stage winning in the (unexpected) case two are active.
    private static (RelicStage Stage, string Name, uint QuestId)? ActiveLineQuest()
    {
        var job = BaseRelicState.ActiveRelicJob();
        if (job != RelicJob.None && BaseRelicState.RelicQuestSequenceFor(job) > 0)
            return (RelicStage.Relic, BaseRelicState.RelicQuestNameFor(job), BaseRelicState.RelicQuestIdFor(job));

        (RelicStage Stage, string Name, uint QuestId)? best = null;
        foreach (var q in ZodiacQuestRegistry.Quests)
        {
            if (q.Role == ZodiacQuestRole.LineUnlock)
                continue;
            if (GameState.QuestSequence(q.QuestId) > 0 && (best == null || (int)q.Stage > (int)best.Value.Stage))
                best = (q.Stage, q.Name, q.QuestId);
        }
        return best;
    }

    private static RelicStage NextStage(RelicStage s) => s switch
    {
        RelicStage.Relic => RelicStage.Atma,
        RelicStage.Atma => RelicStage.Animus,
        RelicStage.Animus => RelicStage.Novus,
        RelicStage.Novus => RelicStage.Nexus,
        RelicStage.Nexus => RelicStage.Braves,
        RelicStage.Braves => RelicStage.Zeta,
        RelicStage.Zeta => RelicStage.Complete,
        _ => s,
    };
}
