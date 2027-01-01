using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Relicable.BaseRelic;
using Relicable.Model;

namespace Relicable.Windows;

// A Questionable-style "questmap" for the base ARR relic (A Relic Reborn): the whole Zodiac
// line laid out for a first-timer -- the one-time prerequisite quests directly attached to
// the line, the per-job relic quest and its live state, the ten ordered parts with
// live-verified checkmarks, and the materials to stock -- all read live from game state each
// frame (this draws only while open). The MSQ finale is shown as informational context, not
// a checked gate (per scope). Everything here is the PrerequisiteChecker report rendered
// visually, so the panel and the /relic prereq log agree.
public sealed class BaseRelicWindow : Window
{
    private static readonly Vector4 Green = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Red = new(0.95f, 0.45f, 0.45f, 1f);
    private static readonly Vector4 Grey = new(0.70f, 0.70f, 0.70f, 1f);
    private static readonly Vector4 Amber = new(0.95f, 0.80f, 0.35f, 1f);

    private readonly PrerequisiteChecker _checker;
    private readonly Configuration _config;
    private readonly Relicable.External.ArtisanCraftingList _artisanLists;

    // The job the questmap is showing. None = follow the active/overridden job automatically.
    private RelicJob _viewJob = RelicJob.None;

    public BaseRelicWindow(PrerequisiteChecker checker, Configuration config,
        Relicable.External.ArtisanCraftingList artisanLists)
        : base("Relicable - 复苏的上古武器任务地图")
    {
        Size = new Vector2(580, 660);
        SizeCondition = ImGuiCond.FirstUseEver;
        _checker = checker;
        _config = config;
        _artisanLists = artisanLists;
    }

    public override void Draw()
    {
        DrawJobSelector();

        var report = _viewJob == RelicJob.None ? _checker.Build() : _checker.BuildFor(_viewJob);

        DrawHeader(report);
        ImGui.Separator();
        DrawPrerequisites(report);
        ImGui.Separator();
        DrawRelicQuest(report);
        DrawParts(report);
        ImGui.Separator();
        DrawMaterials(report);
    }

    // Preview any job's line, or follow the active/overridden job automatically. This is a
    // view-only selection (it does not change the config job override or the controller).
    private void DrawJobSelector()
    {
        var current = _viewJob == RelicJob.None ? "当前职业（自动）" : RelicJobs.DisplayName(_viewJob);
        ImGui.SetNextItemWidth(220f);
        if (ImGui.BeginCombo("查看职业", current))
        {
            if (ImGui.Selectable("当前职业（自动）", _viewJob == RelicJob.None))
                _viewJob = RelicJob.None;
            foreach (var job in RelicJobs.All)
                if (ImGui.Selectable(RelicJobs.DisplayName(job), _viewJob == job))
                    _viewJob = job;
            ImGui.EndCombo();
        }
        Ui.Tooltip("预览任意职业的黄道任务线，或自动跟随当前职业。");
    }

    private static void DrawHeader(PrerequisiteReport r)
    {
        var jobLabel = r.Job == RelicJob.None ? "未选择古武职业" : RelicJobs.DisplayName(r.Job);
        ImGui.TextUnformatted($"职业：{jobLabel}");
        ImGui.SameLine();
        if (r.Job == RelicJob.None)
            ImGui.TextColored(Grey, "（在上方选择职业，或切换到古武职业）");
        else if (r.PrerequisitesMet)
            ImGui.TextColored(Green, "[可以开始]");
        else
            ImGui.TextColored(Amber, "[前置条件尚未满足]");
    }

    private static void DrawPrerequisites(PrerequisiteReport r)
    {
        ImGui.TextDisabled("前置条件（黄道任务线的一次性任务）");
        StateLine(r.JobLevelRequirement.State, r.JobLevelRequirement.Label, r.JobLevelRequirement.Detail);
        foreach (var g in r.GlobalPrerequisites)
            StateLine(g.State, g.Label, g.Detail);
    }

    private static void DrawRelicQuest(PrerequisiteReport r)
    {
        ImGui.TextDisabled("古武任务");
        var status = r.LiveQuestSequence > 0
            ? "进行中"
            : r.RelicQuestEverCompleted ? "已完成" : "未开始";
        var name = string.IsNullOrEmpty(r.RelicQuestName) ? "（选择职业）" : r.RelicQuestName;

        var color = r.RelicQuestEverCompleted ? Green : r.LiveQuestSequence > 0 ? Amber : Grey;
        ImGui.TextColored(color, $"{name}  （{status}）");
        if (r.RelicQuestId != 0)
            ImGui.TextColored(Grey, "   在 盖罗尔特 处接取（林场水车, 黑衣森林北部林区）。");
    }

    private void DrawParts(PrerequisiteReport r)
    {
        if (r.Parts.Count == 0)
            return;
        ImGui.TextDisabled("任务步骤");
        foreach (var p in r.Parts)
        {
            // Part 2 carries the job-specific annotation "<Job>: <Weapon> (<Materia> x2)" on the
            // part line itself, and the interactive step (market-board search, travel, Artisan
            // crafting list) directly beneath it -- it is the only part that is not automated.
            if (p.Part == 2 && Data.ClassWeaponSteps.For(r.Job) is { } cw)
            {
                StateLine(p.State, $"{p.Part}. {p.Name} -- {cw.Annotation}", p.Detail);
                ImGui.Indent(20f);
                ClassWeaponPanel.Draw(r.Job, _artisanLists, string.Empty, "questmap");
                ImGui.Unindent(20f);
                continue;
            }
            StateLine(p.State, $"{p.Part}. {p.Name}", p.Detail);
        }
    }

    private static void DrawMaterials(PrerequisiteReport r)
    {
        ImGui.TextDisabled("材料（持有 / 需要，含鞍囊与雇员缓存位置）");
        if (r.Materials.Count == 0)
        {
            ImGui.TextColored(Grey, "选择职业以查看其材料清单。");
            return;
        }

        var itemIds = new System.Collections.Generic.List<uint>();
        foreach (var m in r.Materials)
        {
            var id = BaseRelicCatalog.ItemId(m.ItemName);
            if (id != 0)
                itemIds.Add(id);
        }
        var storage = Data.ItemStorageScanner.ScanItems(itemIds);

        foreach (var m in r.Materials)
        {
            var id = BaseRelicCatalog.ItemId(m.ItemName);
            storage.TryGetValue(id, out var sum);
            var totalAll = sum != null ? System.Math.Max(m.Total, sum.TotalQuantity) : m.Total;
            var effectiveState = totalAll >= m.Needed ? RequirementState.Satisfied : m.State;
            var (glyph, color) = Mark(effectiveState);

            var locText = sum is { HasAny: true }
                ? sum.FormatLocations()
                : $"背包 {m.InInventory} / 雇员 {m.OnRetainers}";
            ImGui.TextColored(color, $"{glyph}  {m.ItemName}: {totalAll} / {m.Needed}  （{locText}）");
            if (!string.IsNullOrEmpty(m.SourceDetail))
                SubText(m.SourceDetail);
        }
    }

    // A colour-coded requirement line: the label in the state colour, an optional wrapped
    // grey detail beneath it. Mirrors the [x]/[ ]/[?] the /relic prereq log prints.
    private static void StateLine(RequirementState state, string label, string? detail = null)
    {
        var (glyph, color) = Mark(state);
        ImGui.TextColored(color, $"{glyph}  {label}");
        if (!string.IsNullOrEmpty(detail))
            SubText(detail);
    }

    private static void SubText(string text)
    {
        ImGui.Indent(20f);
        ImGui.PushStyleColor(ImGuiCol.Text, Grey);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
        ImGui.Unindent(20f);
    }

    private static (string Glyph, Vector4 Color) Mark(RequirementState state) => state switch
    {
        RequirementState.Satisfied => ("[x]", Green),
        RequirementState.Unsatisfied => ("[ ]", Red),
        _ => ("[?]", Amber),
    };
}
