using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Model;
using Relicable.Steps;

namespace Relicable.Windows;

// Comprehensive ARR Relic / Zodiac progress & full-container item-location window (modeled on
// Phantom's weapon progress matrix and tracked equipment location table, tailored to 2.x Zodiac):
//   Tab 1: 全职业进度矩阵 (10 jobs x 8 tiers, real vs replica vs achievement, exact storage spots)
//   Tab 2: 阶段任务与首把/重复状态 (9 one-time stage quests + live Atma/Animus/Novus/Nexus/Braves/Zeta details)
//   Tab 3: 道具存放总览 (bags, armoury/equipped, saddlebag, named retainers, glamour dresser, armoire)
public sealed class ZodiacProgressWindow : Window
{
    private static readonly Vector4 Green = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Cyan = new(0.45f, 0.85f, 0.90f, 1f);
    private static readonly Vector4 Yellow = new(0.95f, 0.80f, 0.35f, 1f);
    private static readonly Vector4 Orange = new(0.95f, 0.62f, 0.30f, 1f);
    private static readonly Vector4 Grey = new(0.68f, 0.68f, 0.68f, 1f);
    private static readonly Vector4 Blue = new(0.55f, 0.78f, 1.00f, 1f);

    private string _storageSearch = string.Empty;
    private bool _onlyOwned = true;
    private bool _onlyOffPerson;

    public ZodiacProgressWindow()
        : base("Relicable - 古武/黄道进度与道具存放")
    {
        Size = new Vector2(880, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(640, 420),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public override void Draw()
    {
        var snap = ZodiacProgressTracker.GetSnapshot();

        DrawTopSummary(snap);
        ImGui.Separator();

        if (!ImGui.BeginTabBar("zodiac_progress_tabs"))
            return;

        if (ImGui.BeginTabItem("全职业进度矩阵"))
        {
            DrawJobMatrixTab(snap);
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("阶段任务与实时子进度"))
        {
            DrawStageQuestsAndLiveProgressTab(snap);
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("道具存放地点总览"))
        {
            DrawStorageLocationsTab(snap);
            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

    private static void DrawTopSummary(ZodiacProgressSnapshot snap)
    {
        var cov = snap.Coverage;
        ImGui.TextColored(Cyan, $"本我完成：{snap.CompletedZetaJobs}/10 职业");
        ImGui.SameLine();
        ImGui.TextUnformatted("  |  ");
        ImGui.SameLine();
        ImGui.TextColored(Green, $"初阶古武完成：{snap.CompletedBaseJobs}/10 职业");
        ImGui.SameLine();
        ImGui.TextUnformatted("  |  ");
        ImGui.SameLine();
        var retColor = cov.TotalRetainers > 0 && cov.CurrentRetainers == cov.TotalRetainers ? Green : Yellow;
        ImGui.TextColored(retColor, $"雇员覆盖：本次已刷新 {cov.CurrentRetainers}/{cov.TotalRetainers}，缓存 {cov.CachedRetainers}/{cov.TotalRetainers}");

        ImGui.SameLine();
        if (ImGui.SmallButton("立即刷新扫描##zprog_refresh"))
            ZodiacProgressTracker.GetSnapshot(forceRefresh: true);
        Ui.Tooltip($"最近扫描：{snap.ScannedAtLocal:HH:mm:ss}\n" +
                   $"背包/兵装库/装备栏：实时读取\n" +
                   $"陆行鸟鞍囊缓存：{(cov.SaddleBagCached ? "已缓存" : "未缓存（打开一次鞍囊可刷新）")}\n" +
                   $"投影台缓存：{(cov.DresserCached ? "已缓存" : "未缓存（打开投影台或 /isearch 可刷新）")}\n" +
                   $"收藏柜：{(cov.CabinetLoaded ? "已加载" : "未加载")}");

        var firstOrRepeat = snap.StageQuests.Any(q => q.QuestId == 65897u && q.IsComplete)
            ? "已完成首把黄道（大器晚成），后续武器走加尔赞「再铸“黄道武器”」"
            : "尚未完成首把黄道终章「大器晚成」，首次到达各阶段会自动执行一次性开启任务";
        ImGui.TextColored(Grey, $"模式识别：{firstOrRepeat}");
    }

    private static void DrawJobMatrixTab(ZodiacProgressSnapshot snap)
    {
        ImGui.TextDisabled("说明：●实品 = 当前持有可继续升级的本体武器；○复制 = 仅持有复制品；★成就 = 已完成初始古武任务/成就。右键行可检索或复制。");

        var activeJob = BaseRelicState.ActiveRelicJob();
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY;
        var avail = ImGui.GetContentRegionAvail();
        if (!ImGui.BeginTable("zodiac_job_matrix", 11, flags, new Vector2(0f, MathF.Max(260f, avail.Y - 4f))))
            return;

        ImGui.TableSetupColumn("职业", ImGuiTableColumnFlags.WidthFixed, 86f);
        foreach (var (_, shortName, _) in ZodiacProgressTracker.Tiers)
            ImGui.TableSetupColumn(shortName, ImGuiTableColumnFlags.WidthFixed, 54f);
        ImGui.TableSetupColumn("实品当前存放地点", ImGuiTableColumnFlags.WidthStretch, 2.2f);
        ImGui.TableSetupColumn("初始任务", ImGuiTableColumnFlags.WidthFixed, 92f);
        ImGui.TableHeadersRow();

        foreach (var job in snap.Jobs)
        {
            ImGui.TableNextRow();
            var isCurrent = job.Job == activeJob;

            ImGui.TableNextColumn();
            var jobLabel = isCurrent ? $"▶ {job.JobName}" : job.JobName;
            ImGui.TextColored(isCurrent ? Cyan : new Vector4(1f, 1f, 1f, 1f), jobLabel);

            foreach (var cell in job.Cells)
            {
                ImGui.TableNextColumn();
                if (cell.HasReal)
                {
                    var col = cell.Tier == ZodiacWeaponTier.Zeta ? Green : Cyan;
                    ImGui.TextColored(col, "●实品");
                }
                else if (cell.HasReplica)
                {
                    ImGui.TextColored(Blue, "○复制");
                }
                else if (cell.ProvedByAchievementOrQuest)
                {
                    ImGui.TextColored(Yellow, "★已过");
                }
                else if ((int)cell.Tier < (int)job.HighestAnyTier)
                {
                    ImGui.TextColored(Grey, "✓");
                }
                else
                {
                    ImGui.TextDisabled("—");
                }

                if (ImGui.IsItemHovered())
                {
                    var tip = $"{job.JobName} · {ZodiacProgressTracker.TierDisplayName(cell.Tier)}";
                    if (cell.RealItemIds.Count > 0)
                        tip += "\n本体：" + string.Join(" / ", cell.RealItemIds.Select(GameState.ItemName));
                    if (cell.HasReal)
                        tip += $"\n本体位置：{cell.RealLocations}";
                    if (cell.HasReplica)
                        tip += $"\n复制品位置：{cell.ReplicaLocations}";
                    if (cell.ProvedByAchievementOrQuest && !cell.HasReal)
                        tip += "\n已通过任务/成就记录确认完成。";
                    ImGui.SetTooltip(tip);
                }
            }

            // Storage location of highest held real weapon
            ImGui.TableNextColumn();
            if (string.IsNullOrEmpty(job.ActiveWeaponLocations))
            {
                if (job.HighestAnyTier >= ZodiacWeaponTier.Zeta)
                    ImGui.TextColored(Green, "本我已完成（仅复制品/已消耗）");
                else if (job.BaseQuestSeq > 0)
                    ImGui.TextColored(Yellow, $"一阶段进行中（序列 {job.BaseQuestSeq}）");
                else
                    ImGui.TextDisabled("未持有实品");
            }
            else
            {
                var locColor = job.ActiveWeaponIsOffPerson ? Orange : Green;
                var prefix = job.ActiveWeaponIsOffPerson ? "[需取出] " : string.Empty;
                ImGui.TextColored(locColor, $"{prefix}{job.ActiveWeaponName}：{job.ActiveWeaponLocations}");
                if (ImGui.BeginPopupContextItem($"job_loc_ctx_{job.Job}"))
                {
                    var firstReal = job.Cells.LastOrDefault(c => c.HasReal)?.RealItemIds.FirstOrDefault() ?? 0u;
                    if (firstReal != 0 && ImGui.MenuItem("游戏内检索（/isearch）"))
                        ItemStorageScanner.RunInGameSearch(firstReal, job.ActiveWeaponName);
                    if (ImGui.MenuItem("复制武器名"))
                        ImGui.SetClipboardText(job.ActiveWeaponName);
                    ImGui.EndPopup();
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(job.ActiveWeaponIsOffPerson
                        ? "该武器当前不在背包/兵装库/装备栏中，自动化无法直接使用，请先取出。\n右键可触发游戏内检索。"
                        : "右键可触发游戏内检索或复制武器名。");
            }

            // Stage 1 quest status
            ImGui.TableNextColumn();
            if (job.BaseQuestComplete || job.BaseAchievementComplete)
                ImGui.TextColored(Green, "已完成");
            else if (job.BaseQuestSeq > 0)
                ImGui.TextColored(Yellow, $"进行中({job.BaseQuestSeq})");
            else
                ImGui.TextDisabled("未开始");
        }

        ImGui.EndTable();
    }

    private static void DrawStageQuestsAndLiveProgressTab(ZodiacProgressSnapshot snap)
    {
        var avail = ImGui.GetContentRegionAvail();
        if (ImGui.BeginChild("stage_quests_scroll", new Vector2(0f, avail.Y), false))
        {
            ImGui.TextColored(Cyan, "一次性阶段开启 / 终章任务（首把武器必做，完成后重复武器自动跳过）");
            if (ImGui.BeginTable("stage_quests_table", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("阶段", ImGuiTableColumnFlags.WidthFixed, 76f);
                ImGui.TableSetupColumn("任务名（ID）", ImGuiTableColumnFlags.WidthStretch, 1.4f);
                ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 96f);
                ImGui.TableSetupColumn("对应 NPC 与说明", ImGuiTableColumnFlags.WidthStretch, 2.2f);
                ImGui.TableHeadersRow();

                foreach (var q in snap.StageQuests)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(q.StageLabel);

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{q.Name}（{q.QuestId}）");

                    ImGui.TableNextColumn();
                    if (q.IsComplete)
                        ImGui.TextColored(Green, "已完成");
                    else if (q.LiveSequence > 0)
                        ImGui.TextColored(Yellow, $"进行中(seq {q.LiveSequence})");
                    else
                        ImGui.TextDisabled("未开始");

                    ImGui.TableNextColumn();
                    ImGui.TextColored(Grey, q.NpcHint);
                }
                ImGui.EndTable();
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.TextColored(Cyan, "实时子阶段进度");

            // Active job & parked weapon alert
            var activeJob = BaseRelicState.ActiveRelicJob();
            ImGui.BulletText($"当前职业：{(activeJob == RelicJob.None ? "非古武职业" : RelicJobs.DisplayName(activeJob))}  |  当前位置：{ZodiacQuestState.CurrentPositionLine()}");

            // Achievements milestones
            ImGui.BulletText(
                $"阶段成就里程碑：魂灵{(snap.MilestoneAnimus ? "✓" : "×")}  " +
                $"新星{(snap.MilestoneNovus ? "✓" : "×")}  " +
                $"镇魂{(snap.MilestoneNexus ? "✓" : "×")}  " +
                $"黄道{(snap.MilestoneBraves ? "✓" : "×")}  " +
                $"本我{(snap.MilestoneZeta ? "✓" : "×")}");

            // Atma count
            ImGui.BulletText($"魂晶收集（背包/兵装）：{GameState.AtmaCollectedCount()} / 12");

            // Animus active book
            var activeNote = GameState.ActiveRelicNoteId();
            if (activeNote != 0)
            {
                var inc = GameState.IncompleteActiveBookSlots();
                ImGui.BulletText(inc.Count == 0
                    ? $"黄道文书：当前持有第 {activeNote} 卷（全部槽位已完成）"
                    : $"黄道文书：当前持有第 {activeNote} 卷，剩余 {inc.Count} 项：{string.Join("、", inc)}");
            }
            else
            {
                ImGui.BulletText("黄道文书：当前未激活任何文书");
            }

            // Nexus Light
            if (GameState.TryGetNexusLight(out var light))
                ImGui.BulletText($"镇魂光之力（已装备新星）：{light} / {GameState.NexusLightMax}");

            // Braves 4 repeatable material quests + 4 rewards
            ImGui.Spacing();
            ImGui.TextColored(Yellow, "黄道（il125）四项可重复材料任务状态：");
            foreach (var quest in BravesData.MaterialQuests)
            {
                var qid = BravesData.MaterialQuestId(quest);
                var seq = GameState.QuestSequence(qid);
                var delivered = BravesData.QuestDelivered(quest);
                var rewardName = BravesData.RewardItemName(quest);
                var rewardId = BravesData.RewardItemId(quest);
                var rewardLoc = snap.TrackedItems.FirstOrDefault(t => t.ItemId == rewardId)?.Storage.FormatLocations() ?? string.Empty;

                var statusText = delivered
                    ? $"已交付（奖励「{rewardName}」位置：{(rewardLoc.Length > 0 ? rewardLoc : "背包")}）"
                    : seq > 0
                        ? $"进行中（序列 {seq}，目标 NPC：{BravesData.TurnInNpc(quest, seq).Npc}）"
                        : "未接取";
                var col = delivered ? Green : seq > 0 ? Yellow : Grey;
                ImGui.TextColored(col, $"  · {quest}（{qid}）：{statusText}");
            }

            // Zeta Mahatma
            if (GameState.TryGetMahatma(out var doneM, out var ptsM, out var attached))
            {
                var full = GameState.IsZetaFarmComplete();
                ImGui.Spacing();
                ImGui.TextColored(full ? Green : Cyan, full
                    ? "本我圣魂：12 / 12 已全部充满（可前往加尔赞「让“黄道武器”觉醒」）"
                    : $"本我圣魂：已完成 {doneM} / 12，当前圣魂 {(attached ? $"{ptsM}/40" : "未附加（需前往雷蒙附加）")}");
            }

            ImGui.EndChild();
        }
    }

    private void DrawStorageLocationsTab(ZodiacProgressSnapshot snap)
    {
        ImGui.SetNextItemWidth(220f);
        ImGui.InputTextWithHint("##storage_search", "按物品名或分类搜索...", ref _storageSearch, 64);
        ImGui.SameLine();
        ImGui.Checkbox("仅显示已持有", ref _onlyOwned);
        ImGui.SameLine();
        ImGui.Checkbox("仅显示在鞍囊/雇员/投影台", ref _onlyOffPerson);
        ImGui.SameLine();
        ImGui.TextDisabled("左键搜索市场/复制，右键游戏内检索（/isearch）");

        var query = _storageSearch.Trim();
        var rows = snap.TrackedItems.Where(e =>
        {
            if (_onlyOwned && !e.Storage.HasAny)
                return false;
            if (_onlyOffPerson && !e.Storage.HasOffPerson)
                return false;
            if (query.Length > 0
                && !e.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !e.Category.Contains(query, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }).ToList();

        ImGui.TextDisabled($"显示 {rows.Count} / {snap.TrackedItems.Count} 项关键道具（含古武武器、魂晶、星光变石、黄道材料与奖励）");

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY;
        var avail = ImGui.GetContentRegionAvail();
        if (!ImGui.BeginTable("zodiac_storage_table", 8, flags, new Vector2(0f, MathF.Max(220f, avail.Y - 4f))))
            return;

        ImGui.TableSetupColumn("分类", ImGuiTableColumnFlags.WidthFixed, 130f);
        ImGui.TableSetupColumn("物品", ImGuiTableColumnFlags.WidthStretch, 1.8f);
        ImGui.TableSetupColumn("总计", ImGuiTableColumnFlags.WidthFixed, 46f);
        ImGui.TableSetupColumn("背包", ImGuiTableColumnFlags.WidthFixed, 46f);
        ImGui.TableSetupColumn("装备/兵装", ImGuiTableColumnFlags.WidthFixed, 68f);
        ImGui.TableSetupColumn("陆行鸟鞍囊", ImGuiTableColumnFlags.WidthFixed, 76f);
        ImGui.TableSetupColumn("雇员（名称与数量）", ImGuiTableColumnFlags.WidthStretch, 2.0f);
        ImGui.TableSetupColumn("投影台/收藏柜", ImGuiTableColumnFlags.WidthFixed, 92f);
        ImGui.TableHeadersRow();

        foreach (var entry in rows)
        {
            var s = entry.Storage;
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.TextColored(Grey, entry.Category);

            ImGui.TableNextColumn();
            var nameColor = entry.IsReplica ? Blue : s.HasOffPerson && !s.HasOnPerson ? Orange : new Vector4(1f, 1f, 1f, 1f);
            ImGui.PushStyleColor(ImGuiCol.Text, nameColor);
            if (ImGui.Selectable($"{entry.Name}##stor_{entry.ItemId}"))
            {
                if (!GameState.TrySearchMarketBoard(entry.Name))
                    ImGui.SetClipboardText(entry.Name);
            }
            ImGui.PopStyleColor();
            if (ImGui.BeginPopupContextItem($"stor_ctx_{entry.ItemId}"))
            {
                if (ImGui.MenuItem("游戏内检索（/isearch）"))
                    ItemStorageScanner.RunInGameSearch(entry.ItemId, entry.Name);
                if (ImGui.MenuItem("搜索市场交易板"))
                {
                    if (!GameState.TrySearchMarketBoard(entry.Name))
                        ImGui.SetClipboardText(entry.Name);
                }
                if (ImGui.MenuItem("复制物品名"))
                    ImGui.SetClipboardText(entry.Name);
                ImGui.EndPopup();
            }

            ImGui.TableNextColumn();
            ImGui.TextColored(s.TotalQuantity > 0 ? Green : Grey, s.TotalQuantity.ToString());

            var bags = s.CountIn(StorageBucket.Bags);
            ImGui.TableNextColumn();
            DrawCountCell(bags, Green);

            var eqArm = s.CountIn(StorageBucket.Equipped) + s.CountIn(StorageBucket.Armoury);
            ImGui.TableNextColumn();
            DrawCountCell(eqArm, Cyan);

            var saddle = s.CountIn(StorageBucket.SaddleBag);
            ImGui.TableNextColumn();
            DrawCountCell(saddle, Yellow);

            ImGui.TableNextColumn();
            var retText = s.FormatRetainerColumn();
            if (retText.Length > 0)
                ImGui.TextColored(Yellow, retText);
            else
                ImGui.TextDisabled("—");

            ImGui.TableNextColumn();
            var dresser = s.CountIn(StorageBucket.GlamourDresser);
            var armoire = s.CountIn(StorageBucket.Armoire);
            if (dresser > 0 && armoire > 0)
                ImGui.TextColored(Blue, "投影台/收藏柜");
            else if (dresser > 0)
                ImGui.TextColored(Blue, "投影台");
            else if (armoire > 0)
                ImGui.TextColored(Blue, "收藏柜");
            else
                ImGui.TextDisabled("—");
        }

        ImGui.EndTable();
    }

    private static void DrawCountCell(int count, Vector4 color)
    {
        if (count > 0)
            ImGui.TextColored(color, count.ToString());
        else
            ImGui.TextDisabled("—");
    }
}
