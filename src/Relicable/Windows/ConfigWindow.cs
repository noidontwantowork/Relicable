using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Utility;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Relicable.External;
using Relicable.Model;

namespace Relicable.Windows;

// Configuration surface mirroring Questionable: a Settings tab (combat backend,
// companion toggles, stop conditions, diagnostics) and a Dependencies tab that
// shows the live install/load/IPC status of every companion plugin with links to
// install anything missing.
public sealed class ConfigWindow : Window
{
    private static readonly Vector4 Green = new(0.40f, 0.85f, 0.40f, 1f);
    private static readonly Vector4 Yellow = new(0.95f, 0.80f, 0.30f, 1f);
    private static readonly Vector4 Red = new(0.95f, 0.45f, 0.45f, 1f);
    private static readonly Vector4 Grey = new(0.70f, 0.70f, 0.70f, 1f);

    private readonly Configuration _config;
    private readonly IDalamudPluginInterface _pi;
    private readonly DependencyRegistry _dependencies;
    private readonly External.IfritBurstRotationSwap _burstRotationSwap;
    private string _rsrProbeResult = string.Empty;

    // Names for the two BossMod Reborn preset dropdowns. Scraped from BMR's own preset files
    // because its IPC has no enumerate gate -- see BossModPresetCatalog.
    private readonly BossModPresetCatalog _presets;

    // Save-on-change (debounced): previously nothing persisted unless the Save button
    // was pressed, so toggles applied live silently reverted on reload -- and the
    // sibling windows (Novus/Braves) already save their shared settings on change.
    // The dirty flag is flushed once no widget is active, so slider drags and typing
    // do not write the config JSON every frame.
    private bool _dirty;

    public ConfigWindow(Configuration config, IDalamudPluginInterface pi, DependencyRegistry dependencies,
        External.IfritBurstRotationSwap burstRotationSwap)
        : base("Relicable 配置")
    {
        Size = new Vector2(460, 420);
        SizeCondition = ImGuiCond.FirstUseEver;
        _config = config;
        _pi = pi;
        _dependencies = dependencies;
        _burstRotationSwap = burstRotationSwap;
        _presets = new BossModPresetCatalog(pi);
    }

    // Pick up presets created in BossMod Reborn since the last time this window was open.
    public override void OnOpen() => _presets.Refresh();

    // Flush a pending debounced save if the window closes mid-edit, so nothing is lost.
    public override void OnClose()
    {
        if (!_dirty)
            return;
        _pi.SavePluginConfig(_config);
        _dirty = false;
    }

    public override void Draw()
    {
        if (ImGui.BeginTabBar("relicable_tabs"))
        {
            if (ImGui.BeginTabItem("设置"))
            {
                DrawSettings();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("依赖"))
            {
                DrawDependencies();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("调试"))
            {
                DrawDebug();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    // Debug-only: one row per authored FATE staging point, each with its own "测试" button. A press
    // drives the executor's staging path (LandableFloorForMapPoint + MoveCloseTo + EnsureGrounded)
    // for that single point, so a point that flies but refuses to dismount is reported as a failure.
    private void DrawDebug()
    {
        // The tab is taller than the default window; one outer scroll keeps every section
        // (path/executor sections and the FATE/NPC tables) reachable regardless of the window height.
        ImGui.BeginChild("debugscroll", new Vector2(0, 0), false);

        // Diagnostics are a tester utility, not a debug test: keep them as a standalone section at
        // the very top of the 调试 tab, independent from the path/executor/FATE/NPC tests below.
        DrawDiagnostics();
        ImGui.Separator();

        ImGui.TextDisabled("RSR 循环检测");
        ImGui.TextWrapped("只读：列出当前职业 RSR 已加载的 PvE 循环，检查自定义 Ifrit EX Burst 是否存在；" +
                          "不会切换循环，也不会修改 Rotation Solver 设置。");
        if (ImGui.Button("检测当前职业的 RSR 循环##rsrprobe"))
            _rsrProbeResult = _burstRotationSwap.ProbeCurrentJobRotations();
        if (_rsrProbeResult.Length > 0)
        {
            var probeColor = _rsrProbeResult.Contains("未找到")
                             || _rsrProbeResult.Contains("失败")
                             || _rsrProbeResult.Contains("未加载")
                ? Red
                : Grey;
            Ui.Wrapped(probeColor, _rsrProbeResult);
        }

        ImGui.Separator();

        var approachRunning = Steps.ApproachPathTestRunner.IsRunning;
        var formalRunning = Steps.KillTargetFormalTestRunner.IsRunning;
        var stepRunning = Steps.StepFlowTestRunner.IsRunning;
        var running = Steps.FatePadTestRunner.IsRunning;
        var npcRunning = Steps.NpcFlowTestRunner.IsRunning;
        var navActive = Steps.LocationNavigator.IsActive;
        var busy = running || npcRunning || approachRunning || formalRunning || stepRunning || navActive;

        ImGui.TextDisabled("调试测试（只用于定位；每项只验证标题声明的层）");
        ImGui.TextWrapped("路径测试 ≠ 目标获取 ≠ 合成 executor ≠ 真实步骤。任何一项通过都不能替代另一项；" +
                          "“正式”只用于第 3 项（controller 的真实 objective/step）。");
        ImGui.BeginDisabled(!busy);
        if (ImGui.Button("停止所有调试测试##debugstopall"))
        {
            Steps.FatePadTestRunner.Stop();
            Steps.NpcFlowTestRunner.Stop();
            Steps.StepFlowTestRunner.Stop();
            Steps.ApproachPathTestRunner.Stop();
            Steps.KillTargetFormalTestRunner.Stop();
            Steps.LocationNavigator.Stop();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextDisabled(Plugin.DebugTestRunning ? "有调试测试在运行" : "无调试测试");
        ImGui.Separator();

        ImGui.TextDisabled("1. 423 进洞路径（只验证导航，不获取目标/不战斗）");
        ImGui.TextWrapped("A1 使用 authored ApproachPath：传送拉外 → 普通寻路到 P1 → P1-P3 地面路线。" +
                          "A0 是同终点对照：同一区域、同一 P3 终点，但去掉 ApproachPath，只做普通寻路。" +
                          "两者只比较“能不能到 P3”，不进入 KillTarget/战斗。");
        ImGui.BeginDisabled(Plugin.AutomationRunning || busy);
        if (ImGui.Button("A1：P1-P3 路径##approachnav"))
            Steps.ApproachPathTestRunner.Start(engage: false);
        ImGui.SameLine();
        if (ImGui.Button("A0：同终点对照（无路径）##approachcontrol"))
            Steps.ApproachPathTestRunner.StartNoPathControl();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(!approachRunning);
        if (ImGui.Button("停止路径测试##approachstop"))
            Steps.ApproachPathTestRunner.Stop();
        ImGui.EndDisabled();
        if (Steps.ApproachPathTestRunner.Status.Length > 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, approachRunning ? Yellow : Grey);
            ImGui.TextWrapped(Steps.ApproachPathTestRunner.Status);
            ImGui.PopStyleColor();
        }

        ImGui.Separator();
        ImGui.TextDisabled("2. KillTargetExecutor 集成（合成目标，非 RelicNote）");
        ImGui.TextWrapped("真实 KillTargetExecutor + AllStepsDone/按名称；验证 ApproachPath → 获取 → " +
                          "落地/engage → 执行器本地击杀计数。它绕过了 RelicNote，所以通过不代表第7本真实 note 步骤通过；" +
                          "真正的生产验证用第 3 项。");
        ImGui.BeginDisabled(Plugin.AutomationRunning || busy);
        if (ImGui.Button("运行合成 KillTarget 423##formalkill"))
            Steps.KillTargetFormalTestRunner.Start();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(!formalRunning);
        if (ImGui.Button("停止合成测试##formalkillstop"))
            Steps.KillTargetFormalTestRunner.Stop("已停止");
        ImGui.EndDisabled();
        if (Steps.KillTargetFormalTestRunner.Status.Length > 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, formalRunning ? Yellow : Grey);
            ImGui.TextWrapped(Steps.KillTargetFormalTestRunner.Status);
            ImGui.PopStyleColor();
        }

        ImGui.Separator();
        ImGui.TextDisabled("3. 真实步骤重跑（生产，唯一使用 controller 真实 objective/step）");
        ImGui.TextWrapped("先启动自动化走到要测的步骤，再点重跑：它会停止自动化并把当前真实 StepData 交给同一个执行器。" +
                          "合成测试不能替代这一项。");
        var activeStep = Plugin.Controller.ActiveStep;
        var activeObjective = Plugin.Controller.ActiveObjective;
        if (activeStep is null)
            ImGui.TextWrapped("没有可重跑的步骤：先启动自动化；走到要测的步骤后点「重跑这一步」（会自动停止并重跑该步）。");
        else
            ImGui.TextWrapped($"当前：{activeObjective?.DisplayName} · 步骤 {Plugin.Controller.ActiveStepIndex + 1} · {activeStep.Type}");
        ImGui.BeginDisabled(stepRunning || activeStep is null);
        if (ImGui.Button("重跑这一步##stepflow"))
            Steps.StepFlowTestRunner.Start();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(!stepRunning);
        if (ImGui.Button("停止步骤##stepflowstop"))
            Steps.StepFlowTestRunner.Stop();
        ImGui.EndDisabled();
        if (Steps.StepFlowTestRunner.Status.Length > 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, stepRunning ? Yellow : Grey);
            ImGui.TextWrapped(Steps.StepFlowTestRunner.Status);
            ImGui.PopStyleColor();
        }

        ImGui.Separator();
        ImGui.TextDisabled("4. FATE / NPC 点位");
        if (ImGui.BeginTabBar("debuglowertabs"))
        {
            if (ImGui.BeginTabItem("FATE 点位"))
            {
                ImGui.TextWrapped("每行单独测试：以太之光传送 → 设标记 → 解析落点 → 飞行 → 落地/下坐骑。" +
                                  "单点超时 90 秒；自动化运行中、或已有测试在跑时按钮不可用。");
                var results = Steps.FatePadTestRunner.Results;
                ImGui.BeginDisabled(!running);
                if (ImGui.Button("停止 FATE##fatestop"))
                    Steps.FatePadTestRunner.Stop();
                ImGui.EndDisabled();
                ImGui.SameLine();
                var arrived = results.Count(e => e.Result == Steps.FatePadTestRunner.Result.Arrived);
                var failed = results.Count(e => e.Result is Steps.FatePadTestRunner.Result.NoFloor
                    or Steps.FatePadTestRunner.Result.Timeout
                    or Steps.FatePadTestRunner.Result.Unreachable);
                ImGui.TextDisabled($"共 {results.Count}：到达 {arrived}，失败 {failed}，" +
                                   $"未测 {results.Count - arrived - failed}");
                if (Steps.FatePadTestRunner.Status.Length > 0)
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, running ? Yellow : Grey);
                    ImGui.TextWrapped(Steps.FatePadTestRunner.Status);
                    ImGui.PopStyleColor();
                }

                if (results.Count > 0)
                {
                    const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg
                        | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
                    if (ImGui.BeginTable("fatepadtable", 8, flags, new Vector2(0, 420)))
                    {
                        ImGui.TableSetupScrollFreeze(0, 1);
                        ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 44);
                        ImGui.TableSetupColumn("ID", ImGuiTableColumnFlags.WidthFixed, 40);
                        ImGui.TableSetupColumn("名称", ImGuiTableColumnFlags.WidthStretch);
                        ImGui.TableSetupColumn("区域", ImGuiTableColumnFlags.WidthFixed, 38);
                        ImGui.TableSetupColumn("目标 X/Z", ImGuiTableColumnFlags.WidthFixed, 96);
                        ImGui.TableSetupColumn("距离/高差", ImGuiTableColumnFlags.WidthFixed, 92);
                        ImGui.TableSetupColumn("用时", ImGuiTableColumnFlags.WidthFixed, 46);
                        ImGui.TableSetupColumn("结果", ImGuiTableColumnFlags.WidthFixed, 84);
                        ImGui.TableHeadersRow();

                        ImGui.BeginDisabled(busy || Plugin.AutomationRunning);
                        foreach (var e in results)
                        {
                            ImGui.TableNextRow();
                            ImGui.TableNextColumn();
                            if (ImGui.SmallButton($"测试##{e.FateId}"))
                                Steps.FatePadTestRunner.StartSingle(e.FateId);
                            ImGui.TableNextColumn();
                            ImGui.Text(e.FateId.ToString());
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(e.Name);
                            if (ImGui.IsItemHovered())
                                ImGui.SetTooltip(e.Name);
                            ImGui.TableNextColumn();
                            ImGui.Text(e.Territory.ToString());
                            ImGui.TableNextColumn();
                            if (e.HasTarget)
                                ImGui.Text($"{e.Target.X:0.0} / {e.Target.Z:0.0}");
                            else
                                ImGui.TextDisabled("无坐标");
                            ImGui.TableNextColumn();
                            if (e.Result == Steps.FatePadTestRunner.Result.Pending)
                                ImGui.TextDisabled("—");
                            else
                                ImGui.Text($"{e.Horiz:0.0} / {e.Vert:0.0}");
                            ImGui.TableNextColumn();
                            ImGui.Text(e.ElapsedMs > 0 ? $"{e.ElapsedMs / 1000.0:0.0}s" : "—");
                            ImGui.TableNextColumn();
                            var (text, color) = e.Result switch
                            {
                                Steps.FatePadTestRunner.Result.Arrived => ("到达", Green),
                                Steps.FatePadTestRunner.Result.NoFloor => ("无网格", Red),
                                Steps.FatePadTestRunner.Result.Timeout => ("超时", Yellow),
                                Steps.FatePadTestRunner.Result.Unreachable => ("无法落地", Red),
                                _ => ("—", Grey),
                            };
                            ImGui.TextColored(color, text);
                            if (e.Note.Length > 0 && ImGui.IsItemHovered())
                                ImGui.SetTooltip(e.Note);
                        }
                        ImGui.EndDisabled();

                        ImGui.EndTable();
                    }
                }
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("NPC 目录"))
            {
                ImGui.TextWrapped("坐标为插件实际使用的站位/接近点；「测试」走正式流程（以太之光传送 → 走近 → 对话/菜单），" +
                                  "菜单由各阶段自己选择。理符的受理与交纳 NPC 随所选理符动态解析，不在本表。");
                var npcs = Steps.NpcFlowTestRunner.Results;
                ImGui.BeginDisabled(!npcRunning);
                if (ImGui.Button("停止 NPC##npcstop"))
                    Steps.NpcFlowTestRunner.Stop();
                ImGui.EndDisabled();
                ImGui.SameLine();
                var npcDone = npcs.Count(e => e.Result == Steps.NpcFlowTestRunner.Result.Complete);
                var npcFailed = npcs.Count(e => e.Result is Steps.NpcFlowTestRunner.Result.Failed
                    or Steps.NpcFlowTestRunner.Result.Timeout);
                ImGui.TextDisabled($"共 {npcs.Count}：完成 {npcDone}，失败 {npcFailed}，" +
                                   $"未测 {npcs.Count - npcDone - npcFailed}");
                if (Steps.NpcFlowTestRunner.Status.Length > 0)
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, npcRunning ? Yellow : Grey);
                    ImGui.TextWrapped(Steps.NpcFlowTestRunner.Status);
                    ImGui.PopStyleColor();
                }

                var npcBlocked = busy || Plugin.AutomationRunning;
                if (ImGui.BeginTable("npcdirectorytable", 9,
                        ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable
                        | ImGuiTableFlags.ScrollY, new Vector2(0, 420)))
                {
                    ImGui.TableSetupScrollFreeze(0, 1);
                    ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 44);
                    ImGui.TableSetupColumn("阶段/用途", ImGuiTableColumnFlags.WidthFixed, 150);
                    ImGui.TableSetupColumn("NPC", ImGuiTableColumnFlags.WidthFixed, 100);
                    ImGui.TableSetupColumn("地点", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn("区域", ImGuiTableColumnFlags.WidthFixed, 38);
                    ImGui.TableSetupColumn("坐标 X/Z", ImGuiTableColumnFlags.WidthFixed, 100);
                    ImGui.TableSetupColumn("距离/高差", ImGuiTableColumnFlags.WidthFixed, 84);
                    ImGui.TableSetupColumn("用时", ImGuiTableColumnFlags.WidthFixed, 48);
                    ImGui.TableSetupColumn("结果", ImGuiTableColumnFlags.WidthFixed, 84);
                    ImGui.TableHeadersRow();

                    for (var i = 0; i < npcs.Count; i++)
                    {
                        var e = npcs[i];
                        var n = e.Npc;
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.BeginDisabled(npcBlocked);
                        var npcButton = n.DataId != 0 ? $"测试##npc{i}" : $"寻路##npc{i}";
                        if (ImGui.SmallButton(npcButton))
                        {
                            if (n.DataId != 0)
                                Steps.NpcFlowTestRunner.Start(i);
                            else
                                Steps.LocationNavigator.GoWorld(n.Territory, n.Position);
                        }
                        if (n.DataId == 0 && ImGui.IsItemHovered())
                            ImGui.SetTooltip("NPC id 未解析，只能寻路。");
                        ImGui.EndDisabled();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(n.Stage);
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(n.Stage);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(n.Name);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(n.Place);
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(n.Place);
                        ImGui.TableNextColumn();
                        ImGui.Text(n.Territory.ToString());
                        ImGui.TableNextColumn();
                        ImGui.Text($"{n.Position.X:0.0} / {n.Position.Z:0.0}");
                        ImGui.TableNextColumn();
                        if (e.Result is Steps.NpcFlowTestRunner.Result.Pending or Steps.NpcFlowTestRunner.Result.NoStep)
                            ImGui.TextDisabled("—");
                        else
                            ImGui.Text($"{e.Horiz:0.0} / {e.Vert:0.0}");
                        ImGui.TableNextColumn();
                        ImGui.Text(e.ElapsedMs > 0 ? $"{e.ElapsedMs / 1000.0:0.0}s" : "—");
                        ImGui.TableNextColumn();
                        var (text, color) = e.Result switch
                        {
                            Steps.NpcFlowTestRunner.Result.Complete => ("完成", Green),
                            Steps.NpcFlowTestRunner.Result.Failed => ("失败", Red),
                            Steps.NpcFlowTestRunner.Result.Timeout => ("超时", Yellow),
                            Steps.NpcFlowTestRunner.Result.NoStep => ("无步骤", Grey),
                            _ => ("—", Grey),
                        };
                        ImGui.TextColored(color, text);
                        if (e.Note.Length > 0 && ImGui.IsItemHovered())
                            ImGui.SetTooltip(e.Note);
                    }

                    ImGui.EndTable();
                }
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        ImGui.EndChild();
    }

    // Diagnostics are a tester utility, not a debug test: independent tab at the top, so they do
    // not get buried under the FATE/NPC tables and are reachable without starting any test.
    private void DrawDiagnostics()
    {
        ImGui.TextDisabled("调试日志与诊断包");
        ImGui.TextWrapped("独立于调试测试：开启后会写 trace；打包生成到桌面，包含当前 trace 与轮转后的 .1。");
        Checkbox("启用调试日志", _config.EnableDebugLog, v =>
        {
            _config.EnableDebugLog = v;
            Diagnostics.DebugLog.Enabled = v; // apply live
        });

        var canPack = _config.EnableDebugLog;
        ImGui.BeginDisabled(!canPack);
        if (ImGui.Button("打包诊断日志##diagpack") && canPack)
            Diagnostics.DiagnosticsPack.StartPack();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextDisabled(!canPack
            ? "需先勾选「启用调试日志」"
            : Diagnostics.DiagnosticsPack.IsPackaging ? "打包中…" : "生成到桌面");

        if (!Diagnostics.DiagnosticsPack.IsPackaging
            && Diagnostics.DiagnosticsPack.StatusText.Length > 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Grey);
            ImGui.TextWrapped(Diagnostics.DiagnosticsPack.StatusText);
            ImGui.PopStyleColor();
        }
    }
    private void DrawSettings()
    {
        ImGui.TextDisabled("要制作多少把古武");

        var relicTarget = _config.RelicTargetCount;
        if (ImGui.InputInt("要制作的古武数量", ref relicTarget))
        {
            _config.RelicTargetCount = relicTarget < 1 ? 1 : relicTarget;
            _dirty = true;
        }
        Ui.Tooltip("当你「持有」某阶段的最终物品时，该阶段才算完成；已完成阶段的任务不会再次接取。\n\n" +
            "判断依据必须是武器本身，而不是任务：四个黄道材料任务可重复接取，所以已完成的任务看起来" +
            "与你从未接过的一模一样 —— 这也是以前刚完成「滴水之恩」就又立刻重新接取它的原因。\n\n" +
            "只做一把古武就保持为 1。要再做一把（第二个职业的任务线，或第二把复制品）就调大它，" +
            "该阶段会重新开放，直到你持有相应数量。");

        Checkbox("重复已完成阶段", _config.RepeatCompletedStages,
            v => _config.RepeatCompletedStages = v);
        Ui.Tooltip("忽略上面的数量，始终提供阶段工作。\n\n" +
            "用于故意重跑已有武器上的某个阶段，或已完成的武器放在数量看不到的地方 —— 比如雇员身上" +
            "或 幻化柜 里，而不是背包或兵装库。\n\n" +
            "开启后，已完成的阶段不会被阻止重复。");

        ImGui.Separator();
        ImGui.TextDisabled("魂晶刷取");
        var atmaBackend = (int)_config.AtmaBackend;
        if (ImGui.Combo("魂晶后端", ref atmaBackend, "内置\0CBT Fate Tool Kit\0"))
        {
            _config.AtmaBackend = (Configuration.AtmaFarmBackend)atmaBackend;
            _dirty = true;
        }
        Ui.Tooltip("由谁执行魂晶 FATE 刷取。\n\n" +
            "内置：Relicable 自带的逐区刷取。\n\n" +
            "CBT Fate Tool Kit：把刷取交给 Bundle of Tweaks。先在 CBT 自己的窗口里选一次它的 " +
            "'魂晶 (Zodiac)' 模式；Relicable 负责开始与停止刷取，并在魂晶收齐后继续。");
        if (_config.AtmaBackend == Configuration.AtmaFarmBackend.CbtFateToolKit)
            Ui.Note("需要 Bundle of Tweaks。先在它的 Fate Tool Kit 窗口里选一次 '魂晶 (Zodiac)'；" +
                "魂晶强化本身由你自行处理，就绪时会给出提示。");
        else
        {
            var atmaPerZone = _config.AtmaPerZone;
            if (ImGui.InputInt("每区魂晶数量，达标后换区", ref atmaPerZone))
            {
                _config.AtmaPerZone = atmaPerZone < 1 ? 1 : atmaPerZone;
                _dirty = true;
            }
            Ui.Tooltip("在刷取换到下一个区域之前，每个区域要收集多少个魂晶。\n\n" +
                "只做一把古武时每种只需一个（默认值）。调大它可以为同一趟里的重复古武储备多余套数；" +
                "强化会等每个区域都达到该目标后才进行。");
        }

        // FATE exclusion list lives HERE: the Atma ("魂晶") farm is the only place that picks an
        // arbitrary active FATE -- the Animus book FATEs are fixed objectives and are never filtered.
        // Pipe-separated keywords, contains-match, case-insensitive.
        ImGui.Spacing();
        ImGui.TextUnformatted("排除的 FATE（关键词，| 分隔）");
        ImGui.SetNextItemWidth(-1);
        var excludedFates = _config.FateExclusionList ?? string.Empty;
        if (ImGui.InputText("##fateexcl", ref excludedFates, 4096))
        {
            _config.FateExclusionList = excludedFates;
            _dirty = true;
        }
        Ui.Tooltip("FATE 名称包含任一关键词就会被跳过（不区分大小写）。\n" +
            "例如：仙人掌|吉田直树 会排除「营养丰富的仙人掌」。\n\n" +
            "只影响魂晶刷取的“任意 FATE”选择。\n" +
            "若当前正站在被排除的 FATE 里，会允许一次上坐骑再离开。\n\n" +
            "收集类FATE（向目标NPC交道具）\n" +
            "已在本阶段全部自动排除。");
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ImGui.TextWrapped("收集类 FATE 在本阶段已全部自动排除，无需填写。\n" +
            "关键词按 | 分隔；名称包含任一关键词即排除，不区分大小写。");
        ImGui.PopStyleColor();
        ImGui.Separator();

        ImGui.TextDisabled("战斗");
        var backend = (int)_config.Backend;
        if (ImGui.Combo("战斗后端", ref backend, "无\0Rotation Solver Reborn\0BossMod Reborn\0Wrath Combo\0"))
        {
            _config.Backend = (Configuration.CombatBackend)backend;
            _dirty = true;
        }
        if (_config.Backend == Configuration.CombatBackend.BossModReborn)
        {
            Ui.Note("BossMod Reborn 负责输出循环，不需要 Rotation Solver。Relicable 默认会安装并使用" +
                "自带的 \"" + BossModRebornRelicPreset.Name + "\" 预设 —— 把下面的字段保持为内置。");
            PresetCombo("战斗预设", BossModRebornRelicPreset.Name,
                _config.BossModRebornCombatPreset, v => _config.BossModRebornCombatPreset = v,
                "保持「内置」（推荐）：Relicable 自带的循环预设会让 BossMod Reborn " +
                "攻击当前的硬目标，包括中立的书籍敌人 —— 下面的 AoE 闪避设置也会合并进这个预设。\n\n" +
                "只有在你自行制作了只含循环的预设（Targeting 设为 Manual）时才另选。" +
                "AI 预设如 'VBM Multibox' 会自行选择目标并跳过中立敌人。");

            // Guard the exact misconfiguration that stops the BossMod Reborn backend attacking neutral
            // relic mobs during the beastmen hunt: pointing the COMBAT preset at an AI/movement
            // preset ("VBM Multibox", or the same name as the avoidance preset). Those let BMR
            // pick its own target (skipping non-aggroed mobs) and drive movement against vnavmesh.
            // Also flag reusing the AVOIDANCE preset name here: that one is movement-only,
            // so as a combat preset it would run no rotation at all. Combat-specific, hence
            // checked here rather than inside LooksLikeAiPreset.
            if (LooksLikeAiPreset(_config.BossModRebornCombatPreset))
                Ui.Wrapped(Red,
                    "这看起来像 AI/移动预设。请在此使用只含循环的预设，否则 BossMod Reborn " +
                    "会自行选择目标（跳过中立敌人）并与导航争夺移动控制。");
            else if (!string.IsNullOrWhiteSpace(_config.BossModRebornCombatPreset)
                     && string.Equals(_config.BossModRebornCombatPreset, _config.BossModRebornAvoidancePreset,
                         System.StringComparison.OrdinalIgnoreCase))
                Ui.Wrapped(Red,
                    "这是你的闪避预设，其中不含循环。留空该字段即可使用 Relicable 内置的战斗预设。");
        }
        else if (_config.Backend == Configuration.CombatBackend.RotationSolverReborn)
        {
            Ui.Note("在 FATE 中，Rotation Solver 会自行选择并攻击 FATE 敌人；Relicable " +
                "只负责走进范围并同步等级。以下选项用于调整该目标选择。");

            var hostile = (int)_config.RsrFateHostileType;
            if (ImGui.Combo("FATE 目标选择", ref hostile,
                    "单人时所有 FATE 怪物\0范围内所有目标\0仅已进入战斗的\0"))
            {
                _config.RsrFateHostileType = (Configuration.FateHostility)hostile;
                _dirty = true;
            }
            Ui.Tooltip("Rotation Solver 在 FATE 内如何选择目标。\n\n" +
                "'单人时所有 FATE 怪物'（推荐）会攻击所有有效的 FATE 敌人。" +
                "'仅已进入战斗的' 会先等敌人主动仇恨 —— 适合组队时使用。");

            Checkbox("在 FATE 中忽略非 FATE 怪物", _config.RsrFateIgnoreNonFateTargets,
                v => _config.RsrFateIgnoreNonFateTargets = v);
            Ui.Tooltip("只在 FATE 内锁定 FATE 敌人，避免战斗跑去打无关的野外敌人。建议开启。");

            Checkbox("优先 FATE 怪物", _config.RsrFateTargetFatePriority,
                v => _config.RsrFateTargetFatePriority = v);
            Ui.Tooltip("选择目标时优先 FATE 敌人。");

            Checkbox("自动拉取最近的 FATE 怪物", _config.RsrFateTargetFreely,
                v => _config.RsrFateTargetFreely = v);
            Ui.Tooltip("自动拉取最近的 FATE 敌人。只在 FATE 内生效，且不会写入你已保存的 " +
                "Rotation Solver 设置。需要较新的 Rotation Solver；旧版本会忽略该设置。");
        }
        else if (_config.Backend == Configuration.CombatBackend.WrathCombo)
        {
            Ui.Note("Wrath Combo 采用租约机制：Relicable 运行时申请控制权，卸载时归还。" +
                "Wrath 自己的窗口会标出 Relicable 正在驱动的设置。");

            Checkbox("允许 Relicable 配置 Wrath 的自动循环", _config.WrathManageAutoRotationConfig,
                v => _config.WrathManageAutoRotationConfig = v);
            Ui.Tooltip("建议开启。Relicable 会解除 Wrath 的战斗中限制，使循环能在中立的古武书籍敌人" +
                "身上启动，并在 FATE 内设置 FATE 目标选择。\n\n" +
                "关闭后，Relicable 只会开关自动循环，其余 Wrath 配置完全保持你设定的样子。");

            if (!_config.WrathManageAutoRotationConfig)
                Ui.Wrapped(Yellow,
                    "关闭此项后，除非你已在 Wrath 中自行关闭 'In combat only' 与 " +
                    "'Only attack in combat'，否则 Wrath 不会在中立的书籍敌人身上启动 —— 古武刷取会卡住。");

            var wrathTargeting = (int)_config.WrathFateTargeting;
            if (ImGui.Combo("FATE 目标选择", ref wrathTargeting,
                    "手动（由 Relicable 选择）\0最大生命上限最高\0最大生命上限最低\0当前生命最高\0当前生命最低\0坦克的目标\0最近\0最远\0"))
            {
                _config.WrathFateTargeting = (Configuration.WrathDpsTargeting)wrathTargeting;
                _dirty = true;
            }
            Ui.Tooltip("Wrath 在 FATE 内如何选择目标。\n\n" +
                "'最大生命上限最高' 偏向 FATE 首领；怪物较多时 '最近' 更稳定。" +
                "'手动' 会把目标选择交回 Relicable，由它逐个硬锁敌人。");

            Ui.Note("古武书籍刷取始终会把 Wrath 固定为手动目标选择，无论此设置如何 —— 那些" +
                "敌人是中立的，必须通过硬目标拉取。");
        }

        Checkbox("在「伊弗利特歼殛战」中优先攻击伊弗利特的火狱之楔",
            _config.PrioritiseIfritNailTargeting, v => _config.PrioritiseIfritNailTargeting = v);
        Ui.Tooltip("在伊弗利特本体之前攻击火狱之楔 —— 在所有火狱之楔被破坏前他处于无敌状态，" +
            "而默认目标顺序会先选他。\n\n" +
            "仅在火狱之楔存在时生效，离开即解除，且不会改动你已保存的 Rotation Solver 设置。" +
            "适用于标准 Rotation Solver 插件。");

        Checkbox("在「伊弗利特歼殛战」中使用 Ifrit EX 爆发循环",
            _config.AutoSwapIfritBurstRotation, v => _config.AutoSwapIfritBurstRotation = v);
        Ui.Tooltip("需要捆绑了 'Ifrit EX Burst' 循环的自定义 Rotation Solver 版本；" +
            "官方插件会忽略此设置。\n\n" +
            "这是 ACR（自定义循环），必须编入自定义 RSR 分发，因此与 RSR 版本绑定。" +
            "启用后，进入副本时会切换到你这个职业的爆发循环（针对古武单人解除限制" +
            "击杀调校），离开时恢复你自己的循环选择。如果你在副本内另选了其他循环，" +
            "Relicable 本次不会干预。");

        // Surface the live state. Without this the only signal that the feature is doing nothing is
        // a single debug-log line per session, while the checkbox still reads as enabled.
        var burstStatus = _burstRotationSwap.LastStatus;
        if (!string.IsNullOrEmpty(burstStatus))
        {
            ImGui.Indent();
            Ui.Wrapped(_burstRotationSwap.LastStatusIsError ? Red : Grey, burstStatus);
            ImGui.Unindent();
        }

        ImGui.Separator();
        ImGui.TextDisabled("伴随插件");
        Checkbox("导航（vnavmesh）", _config.EnableNavmesh, v => _config.EnableNavmesh = v);
        Checkbox("允许飞行", _config.AllowFlight, v => _config.AllowFlight = v);
        Checkbox("赶路时使用坐骑", _config.UseMount, v => _config.UseMount = v);
        Checkbox("交互（TextAdvance）", _config.EnableTextAdvance, v => _config.EnableTextAdvance = v);
        Checkbox("通过 AutoDuty 运行副本", _config.EnableAutoDuty, v => _config.EnableAutoDuty = v);
        Ui.Tooltip("古武的试炼与迷宫由 AutoDuty 排队并通关。\n\n" +
            "关闭后，副本步骤无法执行，古武将无法推进到之后的阶段。");
        Checkbox("副本前自动装备古武", _config.AutoEquipRelicInDuty, v => _config.AutoEquipRelicInDuty = v);
        Ui.Tooltip("在每次古武副本或狩猎前，从兵装库或背包装备古武，让掉落计入。若无法装备 —— " +
            "或关闭此项 —— 运行会暂停并询问你。");
        Checkbox("城内移动（Lifestream）", _config.EnableLifestream, v => _config.EnableLifestream = v);
        Checkbox("击杀 FATE 中的书籍怪物", _config.AllowFateNoteKills, v => _config.AllowFateNoteKills = v);
        Ui.Tooltip("同时击杀属于 FATE 的书籍敌人，并同步等级以便战斗能打到它们。" +
            "FATE 内的击杀与野外击杀一样计入书籍。\n\n" +
            "关闭后完全跳过 FATE 刷新。");

        ImGui.Separator();
        ImGui.TextDisabled("手动辅助");
        Checkbox("点击黄道文书 书籍条目以标记并传送", _config.BookClickNavigate, v => _config.BookClickNavigate = v);
        Ui.Tooltip("打开游戏内书籍后，点击敌人、FATE 或理符条目即可在地图上标记并传送到对应区域。" +
            "副本条目会打开任务搜索器。自动化停止时也可使用。");
        Checkbox("在加尔赞交互前暂停，等待手动缴纳", _config.PauseBeforeJalzahnInteraction,
            v => _config.PauseBeforeJalzahnInteraction = v);
        Ui.Tooltip("开启后，Relicable 仍会传送到秋瓜浮村并走到加尔赞面前，但在真正打开对话前停止。" +
            "请手动完成缴纳后点击继续。选项保持开启时，未完成的加尔赞交互会再次停在这里；" +
            "完成后继续会自动进入下一目标。");

        ImGui.Separator();
        ImGui.TextDisabled("死亡处理");
        Checkbox("死亡后恢复（返回并继续）", _config.RecoverOnDeath, v => _config.RecoverOnDeath = v);

        ImGui.Separator();
        ImGui.TextDisabled("战斗辅助");
        Checkbox("被仇恨且无人处理时自动反击", _config.AggroWatchdog,
            v => _config.AggroWatchdog = v);
        Ui.Tooltip("这是对每个步骤都生效的安全网，不只战斗步骤。若有敌人正在攻击你，而 " +
            "Relicable 正对着别的目标 —— 或没有目标 —— 它会停下、锁定攻击者并反击。\n\n" +
            "它覆盖了那些本来只会干等的步骤：等待传送（战斗中游戏会拒绝传送）、走向地图标记，" +
            "或在理符锚点待命。\n\n" +
            "若已有其他目标锁定了攻击者，它不会触发；在 FATE 内它也会让位，因为 FATE " +
            "步骤自己负责目标选择与等级同步。");

        if (_config.AggroWatchdog)
        {
            var aggroSeconds = _config.AggroWatchdogSeconds;
            if (ImGui.SliderInt("多久后反击（秒）", ref aggroSeconds, 2, 30))
            {
                _config.AggroWatchdogSeconds = aggroSeconds;
                _dirty = true;
            }
            Ui.Tooltip("在 Relicable 停下处理它之前，容许一个未被处理的攻击者存在多久。从敌人" +
                "开始攻击你时计起。\n\n" +
                "移动中会是该值的三倍，因为路过营地时拉到的怪通常会自己放弃，不值得为此停下。" +
                "默认 5。");
        }

        Checkbox("自动召唤陆行鸟", _config.AutoSummonChocobo, v => _config.AutoSummonChocobo = v);
        Checkbox("将陆行鸟设为治疗姿态", _config.ChocoboHealerStance, v => _config.ChocoboHealerStance = v);
        Checkbox("使用 BossMod Reborn AoE 闪避", _config.UseBossModRebornAvoidance, v => _config.UseBossModRebornAvoidance = v);
        // The preset NAME only exists under the other backends. Under BossMod Reborn there is no
        // second preset to name: SetActive is exclusive, so the same movement module is merged
        // into the combat preset above instead, and the checkbox alone drives it.
        if (_config.Backend == Configuration.CombatBackend.BossModReborn)
            Ui.Note("在 BossMod Reborn 后端下，闪避移动会合并进上面的战斗预设，因为同一时间只能" +
                "有一个预设生效。请在那里选择战斗预设。");
        else
        {
            PresetCombo("闪避预设", BossModRebornAvoidancePreset.Name,
                _config.BossModRebornAvoidancePreset, v => _config.BossModRebornAvoidancePreset = v,
                "保持「内置」（推荐）：Relicable 会安装并使用自带的 \"" +
                BossModRebornAvoidancePreset.Name + "\" 预设，其中只含移动 —— 它会闪避 " +
                "AoE，但从不改动你的目标。\n\n" +
                "只有在你自行制作了只含移动的预设时才另选。切勿选择 'VBM Multibox' 这类 AI " +
                "预设：它们包含 AutoTarget，会每帧覆盖你的目标，并与正在执行循环的插件冲突。");

            // The exact misconfiguration this field shipped as its own default until 1.5.2.0.
            // AutoTarget writes TargetSystem->Target every frame, so under the RSR and Wrath
            // backends it takes the hard target away from the plugin that owns the rotation.
            if (LooksLikeAiPreset(_config.BossModRebornAvoidancePreset))
                Ui.Wrapped(Red,
                    "这看起来像 AI/移动预设。它会每帧覆盖你的目标，并与战斗插件争夺控制权。" +
                    "请选择「内置」以改用 Relicable 自带的闪避预设。");

            // New hazard the dropdown creates: the rotation preset is now one click away in a field
            // that never validates what it is handed (EnableAvoidance passes the name straight to
            // SetActive, unlike the combat path, which probes Presets.Get first).
            if (string.Equals(_config.BossModRebornAvoidancePreset, BossModRebornRelicPreset.Name,
                    StringComparison.OrdinalIgnoreCase))
                Ui.Wrapped(Red,
                    "这是 Relicable 的循环预设 —— 其中不含移动，等于完全没有闪避。请选择「内置」。");
        }

        Ui.Note("闪避只在你静止时生效，vnavmesh 移动你时会让位 —— 因此它只在各段导航之间" +
            "闪避，而不是在赶路途中。\n\n" +
            "BossMod Reborn 没有为 ARR 野外内容提供脚本化时间轴，所以在 FATE 中它只能" +
            "根据敌人的实时咏唱来推断并侧移。覆盖范围有限，别指望能完美躲开一切。");

        ImGui.Separator();
        ImGui.TextDisabled("刷取");
        Checkbox("无限制刷取星光变石（不在达标后停止）",
            _config.EndlessTreasureMapFarm, v => _config.EndlessTreasureMapFarm = v);
        Ui.Tooltip("在达到星光变石目标后仍继续 神秘地图刷取与补货，直到你按下停止。");

        DrawInventory();

        ImGui.Separator();
        ImGui.TextDisabled("魂灵（书籍 / 黄道文书）");
        var fateRotate = _config.FateRotateSeconds;
        if (ImGui.InputInt("FATE 轮换等待（秒）", ref fateRotate))
        {
            _config.FateRotateSeconds = fateRotate;
            _dirty = true;
        }
        Ui.Tooltip("在未刷新的书籍 FATE 处等待多久后轮换到下一个。\n\n" +
            "第一轮只是快速查看每个 FATE；后续轮次会等待这么多秒。" +
            "0 表示无限等待。默认 120。");

        Checkbox("在即将失败的 FATE 中解除等级同步以求生", _config.FateUnsyncOnLowHp,
            v => _config.FateUnsyncOnLowHp = v);
        Ui.Tooltip("等级同步让你能打 FATE —— 也让 FATE 首领能杀死你。低于生命阈值时，" +
            "Relicable 会解除同步：你恢复满级、满生命与完整减伤，而敌人远低于你。\n\n" +
            "该 FATE 将不会计入，这正是目的 —— 死亡的代价大得多，因为恢复会把你送回" +
            "返回点以太之光，并让目标从传送那一步重新开始。若敌人会先死，则不会触发。");

        if (_config.FateUnsyncOnLowHp)
        {
            var bail = _config.FateUnsyncHpPercent;
            if (ImGui.SliderInt("低于此生命值时解除同步（%）", ref bail, 1, 50))
            {
                _config.FateUnsyncHpPercent = bail;
                _dirty = true;
            }
            var back = _config.FateResyncHpPercent;
            if (ImGui.SliderInt("高于此生命值时重新同步（%）", ref back, 20, 100))
            {
                _config.FateResyncHpPercent = back;
                _dirty = true;
            }
            Ui.Tooltip("达到该生命值时，运行会重新同步并继续 FATE。请让它与解除阈值保持足够" +
                "距离，以免几下回复就把你弹回刚刚出问题的那场战斗。");
            if (_config.FateResyncHpPercent <= _config.FateUnsyncHpPercent)
                Ui.Wrapped(Red, "重新同步阈值必须高于解除阈值，否则运行会在刚解除时的" +
                    "生命值就立刻同步回去。");
        }

        Checkbox("优先接取附近已刷新的 FATE",
            _config.PreferCoLocatedFates, v => _config.PreferCoLocatedFates = v);
        Ui.Tooltip("在前往别处之前，先接取你「当前所在」区域中已刷新的书籍 FATE；若某区域" +
            "同时还有敌人工作，也优先接取那里的 FATE，让一次传送兼顾两者。" +
            "仅当 FATE 剩余时间足够抵达并完成时才会触发。\n\n" +
            "关闭后，将严格按敌人、理符、副本、FATE 的顺序执行，不考虑当前刷新情况。");
        if (_config.PreferCoLocatedFates)
        {
            var coMin = Math.Clamp(_config.PreferCoLocatedFateMinMinutes, 0, 15);
            var coFmt = coMin <= 0 ? "不限剩余时间（刷新即打）" : "剩余 > %d 分钟";
            if (ImGui.SliderInt("同区优先 FATE 剩余门槛##coFateMin", ref coMin, 0, 15, coFmt))
            {
                _config.PreferCoLocatedFateMinMinutes = coMin;
                _dirty = true;
            }
            Ui.Tooltip("优先切去打书籍 FATE 所需的剩余时间门槛（0–15 分钟）。\n" +
                "0 表示不限制剩余时间，只要刷新且未满 100% 就会去打。默认 2 分钟。");
        }

        Checkbox("仅剩 FATE 时自动跨服巡查（Lifestream）",
            _config.AutoWorldHopForBookFates, v => _config.AutoWorldHopForBookFates = v);
        Ui.Tooltip("当前黄道文书只剩下 FATE 未完成且本服未刷新时，等待设定时长后自动通过 " +
            "Lifestream 按不重复顺序巡查同大区全部服务器，抵达新服后自动传送目标地图检查。" +
            "取消勾选则只在本服等待轮换。");
        if (_config.AutoWorldHopForBookFates && !Plugin.Lifestream.CanWorldHop)
            Ui.Wrapped(Red, "未检测到 Lifestream 跨服 IPC，请确认已启用 Lifestream 插件。");
        if (_config.AutoWorldHopForBookFates)
        {
            var hopMin = Math.Clamp(_config.WorldHopWaitMinutes, 0, 15);
            var hopFmt = hopMin <= 0 ? "确认未刷后立即跨服（15秒）" : "无 FATE 等 %d 分钟跨服";
            if (ImGui.SliderInt("跨服等待时长（分钟）##worldHopWait", ref hopMin, 0, 15, hopFmt))
            {
                _config.WorldHopWaitMinutes = hopMin;
                _dirty = true;
            }
            Ui.Tooltip("在当前服务器未发现目标 FATE 时等待多久后自动跨服（0–15 分钟）。\n" +
                "0 表示进图确认 15 秒未刷新即刻换服；跨服顺序每轮不重复遍历全大区服务器。");
        }

        ImGui.Separator();
        ImGui.TextDisabled("传送");
        Ui.Note("传送由 Lifestream 执行；传送券与优先水晶等选项请在 Lifestream 自己的设置中配置。");

        ImGui.Separator();
        ImGui.TextDisabled("镇魂（光刷取）");
        var nexusTt = (int)_config.NexusFarmTerritoryType;
        if (ImGui.InputInt("刷取副本（区域 ID）", ref nexusTt))
        {
            _config.NexusFarmTerritoryType = (uint)(nexusTt < 0 ? 0 : nexusTt);
            _dirty = true;
        }
        Ui.Tooltip("AutoDuty 用来刷取光的副本。295 = 伊弗利特歼殛战，" +
            "标准的快速刷法。\n\n" +
            "可用 AutoDuty 的 '/autoduty tt <duty name>' 查询其他副本的 id。");
        var nexusLoops = _config.NexusFarmLoops;
        if (ImGui.InputInt("循环上限", ref nexusLoops))
        {
            _config.NexusFarmLoops = nexusLoops < 1 ? 1 : nexusLoops;
            _dirty = true;
        }
        Ui.Tooltip("每次交给 AutoDuty 的循环次数上限。光满后无论如何都会自动停止刷取。");
        Checkbox("解除限制运行（满级单人）", _config.NexusFarmUnsynced,
            v => _config.NexusFarmUnsynced = v);
        Ui.Tooltip("解除限制运行副本，让单个满级角色也能单刷。组队同步时请关闭。");

        ImGui.Separator();
        ImGui.TextDisabled("究极（魂晶刷取）");
        var zetaTt = (int)_config.ZetaFarmTerritoryType;
        if (ImGui.InputInt("刷取副本（区域 ID）##zeta", ref zetaTt))
        {
            _config.ZetaFarmTerritoryType = (uint)(zetaTt < 0 ? 0 : zetaTt);
            _dirty = true;
        }
        Ui.Tooltip("AutoDuty 用来充能每个圣魂的副本。295 = 伊弗利特歼殛战，" +
            "最快的刷法。172 = 毒雾洞窟黄金谷，另一种迷宫选择。AutoDuty 需要所选副本的路径。");
        var zetaLoops = _config.ZetaFarmLoops;
        if (ImGui.InputInt("每次交接的通关次数##zeta", ref zetaLoops))
        {
            _config.ZetaFarmLoops = zetaLoops < 1 ? 1 : zetaLoops;
            _dirty = true;
        }
        Ui.Tooltip("每次交给 AutoDuty 的副本次数。1 让循环更紧凑；无论设置如何，" +
            "只要有圣魂觉醒就会立刻停止刷取。");
        Checkbox("解除限制运行（满级单人）##zeta", _config.ZetaFarmUnsynced,
            v => _config.ZetaFarmUnsynced = v);
        Ui.Tooltip("解除限制运行副本，让单个满级角色也能单刷。每个圣魂会在 雷蒙 处" +
            "自动附着；最后在 加尔赞 的步骤由你自行完成（需要卸下古武）。");

        Checkbox("火狱之楔出现时放弃伊弗利特歼殛战", _config.AbandonOnIfritNails,
            v => _config.AbandonOnIfritNails = v);
        Ui.Tooltip("刷取伊弗利特歼殛战时，若火狱之楔出现就离开并" +
            "重新进入，而不是干等伊弗利特的无敌结束。AutoDuty 会自动重新排队。\n\n" +
            "关闭后改为攻击火狱之楔 —— 适合无法先爆发秒掉他的职业或装备。");

        ImGui.Separator();
        ImGui.TextDisabled("新星魔晶石");
        var weapon = (int)_config.NovusWeapon;
        if (ImGui.Combo("新星武器", ref weapon, "标准\0治疗\0骑士（Curtana + Holy Shield）\0"))
        {
            _config.NovusWeapon = (NovusWeaponProfile)weapon;
            // A different weapon is a different scroll (or two) with different caps; drop all
            // per-scroll progress so it does not carry across (it is persisted otherwise).
            _config.ScrollProgressByScroll.Clear();
            _dirty = true;
        }
        var scope = (int)_config.MarketScope;
        if (ImGui.Combo("Universalis 范围", ref scope, "服务器\0大区\0区域\0"))
        {
            _config.MarketScope = (UniversalisScope)scope;
            _dirty = true;
        }
        var maxStats = _config.MaxMateriaStats;
        if (ImGui.SliderInt("魔晶石属性上限", ref maxStats, 2, 7))
        {
            _config.MaxMateriaStats = maxStats;
            _dirty = true;
        }
        Checkbox("让套装保持在当前古武上", _config.SyncGearsetToLatestRelic,
            v => _config.SyncGearsetToLatestRelic = v);
        Ui.Tooltip("每次升级都会用新物品替换古武，因此指定了旧武器的那套套装之后会出现" +
            "主手空缺。\n\n" +
            "开启后，升级后会把你正在使用的套装更新为新武器 —— 仅当该套装属于当前职业，" +
            "且除了武器不会有其他变化时。");

        Checkbox("从雇员处取出物品", _config.AutoWithdrawFromRetainers,
            v => _config.AutoWithdrawFromRetainers = v);
        Ui.Tooltip("「从雇员处取出物品」操作（新星路线的魔晶石、黄道购物清单）会" +
            "自行使用召唤铃，依次遍历每个雇员并把所需物品取进背包。\n\n" +
            "关闭后只列出需要取出的物品。");

        // Footer: spacing on BOTH sides of the separator so it never looks like the Save button's
        // own border (the reported "分割线有问题").
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        if (ImGui.Button("保存"))
        {
            _pi.SavePluginConfig(_config);
            _dirty = false;
        }
        ImGui.SameLine();
        ImGui.TextDisabled(_dirty ? "有改动待保存…" : "设置会自动保存");

        // Debounced auto-save: flush once the user is done interacting (no widget
        // active), so drags/typing do not write the JSON every frame.
        if (_dirty && !ImGui.IsAnyItemActive())
        {
            _pi.SavePluginConfig(_config);
            _dirty = false;
        }
    }

    // ---- Auto-discard ----
    //
    // Discarding is permanent and, by design, silent -- so this section is built around showing the
    // consequence BEFORE it is switched on: the table is the live output of the same rules the
    // engine runs, i.e. exactly what would be deleted right now. The two per-row buttons write the
    // always/never lists, which is also how you correct a verdict you disagree with.
    private List<Steps.AutoDiscard.BagEntry>? _bagPreview;
    private long _bagPreviewAt;

    // The bag scan touches ~140 slots and an Excel row each; refresh it about once a second rather
    // than every frame the window is open.
    private const long BagPreviewRefreshMs = 1000;

    private void DrawInventory()
    {
        ImGui.Separator();
        ImGui.TextDisabled("背包");

        Checkbox("自动丢弃怪物掉落", _config.AutoDiscardDrops, v =>
        {
            _config.AutoDiscardDrops = v;
            Steps.AutoDiscard.ClearRefused();
        });
        Ui.Tooltip("自动清理背包中不断累积的掉落杂物，避免长时间无人值守时因背包满而" +
            "停止拾取。\n\n" +
            "只有已知会从敌人身上掉落的物品才符合条件。制作、采集、钓鱼、购买、分解或" +
            "无法识别的物品，无论怎么配置都不会被处理。\n\n" +
            "没有确认窗口，也不需要应答 —— 物品会立即且永久消失。下表显示的就是此刻" +
            "会被丢弃的内容。");

        if (!_config.AutoDiscardDrops)
        {
            Ui.Note("已关闭。未勾选此项时不会删除任何物品。");
            return;
        }

        // A missing or unreadable catalogue disables the feature outright. Say so here rather than
        // letting it look like the rules simply found nothing to do.
        var known = Data.MobDropCatalog.Count;
        if (known == 0)
        {
            Ui.Wrapped(Red, "无法加载敌人掉落目录（Data/catalogs/mob_drop_items.json），因此不会" +
                "丢弃任何物品。请重装插件，或用 tools/gen_mob_drops.py 重新生成。");
            return;
        }

        Ui.Wrapped(Red, "被丢弃的物品将永久消失 —— 没有确认，也无法找回。" +
            "长时间无人值守前请先查看下表。");
        Ui.Wrapped(Grey, $"符合条件的物品仅限于 {known} 种已知敌人掉落；背包中的其他物品" +
            "无论下面的设置如何都会受到保护。");

        var mode = (int)_config.AutoDiscardMode;
        if (ImGui.Combo("丢弃范围", ref mode, "仅我的丢弃清单\0所有低价值材料\0"))
        {
            _config.AutoDiscardMode = (Configuration.DiscardMode)mode;
            Steps.AutoDiscard.ClearRefused();
            _bagPreviewAt = 0;
            _dirty = true;
        }
        Ui.Tooltip("两种设置都只作用于已知的敌人掉落物品。\n\n" +
            "'仅我的丢弃清单' 除你在下面勾选的物品外不删除任何东西 —— 可预测，" +
            "但需要先手动添加一次。\n\n" +
            "'所有低价值材料' 是完全放手的选择：既是敌人掉落，又是普通" +
            "白色、可堆叠、不可使用的材料，且价值不超过下面的收购价。" +
            "装备、任何可使用物品、HQ、收藏品、魔晶石以及所有古武材料，" +
            "无论如何都不会被处理。");

        Checkbox("仅在自动化运行时", _config.AutoDiscardOnlyWhileRunning,
            v => _config.AutoDiscardOnlyWhileRunning = v);
        Ui.Tooltip("建议开启：正常游玩时不会删除任何东西，只在运行期间生效。" +
            "关闭后会始终清理背包。");

        if (_config.AutoDiscardMode == Configuration.DiscardMode.LowValueMaterials)
        {
            var cap = _config.AutoDiscardMaxVendorPrice;
            if (ImGui.InputInt("丢弃此价格及以下（商人收购价）", ref cap))
            {
                _config.AutoDiscardMaxVendorPrice = cap < 0 ? 0 : cap;
                Steps.AutoDiscard.ClearRefused();
                _bagPreviewAt = 0;
                _dirty = true;
            }
            Ui.Tooltip("与商人收购该物品的价格比较。ARR 怪物掉落多在个位数到两位数，" +
                "因此默认的 100 会保留任何真正值得携带的东西。\n\n" +
                "这是商人收购价，不是市场价格 —— 调高时请谨慎。");
        }

        var status = Steps.AutoDiscard.LastAction;
        Ui.Wrapped(Grey, $"本次会话已丢弃：{Steps.AutoDiscard.DiscardedThisSession}"
            + (string.IsNullOrEmpty(status) ? string.Empty : $"  —  最近：{status}"));

        DrawBagPreview();
    }

    private void DrawBagPreview()
    {
        var now = System.Environment.TickCount64;
        if (_bagPreview == null || now - _bagPreviewAt > BagPreviewRefreshMs)
        {
            _bagPreview = Steps.AutoDiscard.Preview();
            _bagPreviewAt = now;
        }

        var going = 0;
        foreach (var e in _bagPreview)
            if (e.WouldDiscard)
                going++;

        if (!ImGui.CollapsingHeader($"你的背包 —— 现在会丢弃 {going} 组###relicable_discard_preview"))
            return;

        Ui.Note("'保留' 会让该物品永不再被删除。'丢弃' 则始终删除它，即使在仅清单模式下" +
            "也一样。受保护的行是规则拒绝处理的对象 —— 最常见的原因是该物品不是已知" +
            "敌人掉落（制作、采集、购买、分解），此外还有装备、可使用物品、HQ、" +
            "魔晶石与古武材料。受保护的物品无法被强制加入丢弃清单。");

        if (!ImGui.BeginTable("relicable_discard_tbl", 5,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY,
                new Vector2(0, 220)))
            return;

        ImGui.TableSetupColumn("物品", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("数量", ImGuiTableColumnFlags.WidthFixed, 40);
        ImGui.TableSetupColumn("收购价", ImGuiTableColumnFlags.WidthFixed, 55);
        ImGui.TableSetupColumn("判定", ImGuiTableColumnFlags.WidthFixed, 75);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableHeadersRow();

        foreach (var e in _bagPreview)
        {
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(string.IsNullOrEmpty(e.Name) ? $"#{e.ItemId}" : e.Name);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(e.Quantity.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(e.VendorPrice.ToString());

            ImGui.TableNextColumn();
            if (e.WouldDiscard)
                ImGui.TextColored(Red, "丢弃");
            else if (_config.NeverDiscardItemIds.Contains(e.ItemId))
                ImGui.TextColored(Green, "保留");
            else if (e.Safe)
                ImGui.TextColored(Grey, "可丢弃");
            else
                ImGui.TextColored(Grey, "受保护");

            ImGui.TableNextColumn();
            // Only offer the buttons where they mean something: an item the rules protect outright
            // cannot be forced onto the discard list, so showing the button would be a lie.
            if (e.Safe)
            {
                if (ImGui.SmallButton($"保留##k{e.ItemId}"))
                {
                    _config.DiscardItemIds.Remove(e.ItemId);
                    if (!_config.NeverDiscardItemIds.Contains(e.ItemId))
                        _config.NeverDiscardItemIds.Add(e.ItemId);
                    Steps.AutoDiscard.ClearRefused();
                    _bagPreviewAt = 0;
                    _dirty = true;
                }
                ImGui.SameLine();
                if (ImGui.SmallButton($"丢弃##d{e.ItemId}"))
                {
                    _config.NeverDiscardItemIds.Remove(e.ItemId);
                    if (!_config.DiscardItemIds.Contains(e.ItemId))
                        _config.DiscardItemIds.Add(e.ItemId);
                    Steps.AutoDiscard.ClearRefused();
                    _bagPreviewAt = 0;
                    _dirty = true;
                }
            }
            else
            {
                ImGui.TextColored(Grey, "-");
            }
        }

        ImGui.EndTable();

        DrawIdList("始终丢弃", _config.DiscardItemIds, "ad");
        DrawIdList("从不丢弃", _config.NeverDiscardItemIds, "nd");
    }

    // The saved lists, so an entry for an item that is not in your bags right now (and so has no
    // row in the table above) can still be seen and removed.
    private void DrawIdList(string label, List<uint> ids, string tag)
    {
        if (ids.Count == 0)
            return;
        ImGui.Spacing();
        ImGui.TextDisabled($"{label} ({ids.Count})");
        for (var i = ids.Count - 1; i >= 0; i--)
        {
            var id = ids[i];
            if (ImGui.SmallButton($"x##{tag}{id}"))
            {
                ids.RemoveAt(i);
                Steps.AutoDiscard.ClearRefused();
                _bagPreviewAt = 0;
                _dirty = true;
                continue;
            }
            ImGui.SameLine();
            var name = Steps.GameState.ItemName(id);
            ImGui.TextUnformatted(string.IsNullOrEmpty(name) ? $"#{id}" : name);
        }
    }

    // True when a preset NAME looks like one of BossMod Reborn's AI/movement presets rather
    // than a purpose-built one. Those bundle MiscAI.AutoTarget (which writes
    // TargetSystem->Target every frame) and MiscAI.FollowSlot (which walks the character
    // into melee), so they are the wrong answer for BOTH of Relicable's preset fields:
    // as a combat preset BMR then picks its own targets and never pulls a neutral relic
    // mob; as an avoidance preset it steals the hard target from whichever plugin is
    // actually running the rotation.
    //
    // Name-only on purpose, so it can be asked about either field. The "combat preset
    // reuses the avoidance preset" check is a separate, combat-specific mistake and lives
    // at that call site -- folding it in here would make the avoidance field flag itself.
    private static bool LooksLikeAiPreset(string presetName)
        => !string.IsNullOrWhiteSpace(presetName)
           && presetName.Contains("Multibox", System.StringComparison.OrdinalIgnoreCase);

    private void DrawDependencies()
    {
        ImGui.TextWrapped("Relicable 所驱动插件的状态。必需项必须已安装「且」暴露其 IPC，自动化才会启动。");
        ImGui.Spacing();

        if (ImGui.BeginTable("relicable_deps", 3,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
        {
            ImGui.TableSetupColumn("插件", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 150);
            ImGui.TableSetupColumn("安装", ImGuiTableColumnFlags.WidthFixed, 150);
            ImGui.TableHeadersRow();

            foreach (var dep in _dependencies.Evaluate())
            {
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(dep.Name);
                ImGui.SameLine();
                ImGui.TextColored(dep.Required ? Yellow : Grey, dep.Required ? "(必需)" : "(可选)");

                ImGui.TableNextColumn();
                DrawStatusCell(dep);

                ImGui.TableNextColumn();
                DrawInstallCell(dep);
            }

            ImGui.EndTable();
        }

        ImGui.Spacing();
        ImGui.TextDisabled("仓库链接会打开项目主页。复制会把 Dalamud 自定义仓库地址放入剪贴板；在 /xlsettings > Experimental > Custom Plugin Repositories 中粘贴。");
    }

    private static void DrawStatusCell(DependencyStatus dep)
    {
        // The live IPC gate is the source of truth (internal names vary between
        // forks), so a live gate means Ready regardless of the installed-name match.
        if (dep.GateLive)
            ImGui.TextColored(Green, dep.Loaded ? $"就绪 ({dep.Version})" : "就绪 (IPC)");
        else if (dep.Loaded)
            ImGui.TextColored(Green, $"已加载 ({dep.Version})");
        else if (dep.Installed)
            ImGui.TextColored(Yellow, "已安装，未启用");
        else
            ImGui.TextColored(dep.Required ? Red : Grey, "未找到");
    }

    private void DrawInstallCell(DependencyStatus dep)
    {
        // Only offer install links when the plugin is neither live nor loaded.
        if (dep.GateLive || dep.Loaded)
        {
            ImGui.TextColored(Grey, "-");
            return;
        }

        if (ImGui.SmallButton($"GitHub##{dep.Name}"))
            Util.OpenLink(dep.GitHubUrl);
        ImGui.SameLine();
        if (ImGui.SmallButton($"复制仓库##{dep.Name}"))
            ImGui.SetClipboardText(dep.RepoUrl);
    }

    // Preset chooser shared by the combat and avoidance fields.
    //
    // BossMod Reborn exposes no "list presets" IPC (Get/Create/Delete/SetActive/ClearActive/
    // GetActive and the transient gates -- Get can only confirm a name you already know), so the
    // names come from BossModPresetCatalog, which reads BMR's own preset files. When it finds
    // nothing -- BMR not installed, an unexpected layout, an unreadable file -- this degrades to
    // the free-text box these fields used before. An empty dropdown would be a dead end that
    // could not even preserve what the user already had.
    //
    // The first row is always "Built-in", mapping to the EMPTY string, and that is load-bearing
    // rather than cosmetic: empty is the only value that makes the wrappers install/refresh
    // Relicable's own shipped preset (BossModRebornIpc.EnableAvoidance returns early on any
    // non-empty name, and BossModRebornCombatBackend.ResolvePreset branches the same way).
    // Picking a row literally named "Relicable Avoidance" would activate the same preset but
    // skip the install, so the shipped name is folded into the built-in row instead of listed
    // twice.
    //
    // The hover text is passed in rather than written by the caller: ImGui tooltips attach to the
    // LAST submitted item, and this draws a Refresh button after the combo, so a Ui.Tooltip at the
    // call site would silently land on that button instead of the field it describes.
    private void PresetCombo(string label, string builtInName, string current, Action<string> set,
        string tooltip)
    {
        _presets.EnsureFresh();
        current ??= string.Empty;
        var builtInLabel = $"内置 ({builtInName})";

        if (!_presets.Available)
        {
            var typed = current;
            if (ImGui.InputText($"{label}（留空 = 内置）", ref typed, 64))
            {
                set(typed);
                _dirty = true;
            }
            Ui.Tooltip(tooltip);
            return;
        }

        ImGui.SetNextItemWidth(230f);
        if (ImGui.BeginCombo(label, current.Length == 0 ? builtInLabel : current))
        {
            if (ImGui.Selectable(builtInLabel, current.Length == 0))
            {
                set(string.Empty);
                _dirty = true;
            }

            // A configured name BMR no longer has stays listed and selected: merely OPENING the
            // combo must not silently discard a setting (the preset may be in a profile the user
            // has not loaded yet, or BMR may simply be mid-save).
            if (current.Length > 0 && !_presets.Names.Contains(current, StringComparer.OrdinalIgnoreCase))
                ImGui.Selectable($"{current}  （未找到）", true);

            foreach (var name in _presets.Names)
            {
                if (name.Equals(builtInName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (ImGui.Selectable(name, name.Equals(current, StringComparison.OrdinalIgnoreCase)))
                {
                    set(name);
                    _dirty = true;
                }
            }
            ImGui.EndCombo();
        }
        // Anchored to the combo, before the Refresh button is submitted.
        Ui.Tooltip(tooltip);

        ImGui.SameLine();
        if (ImGui.SmallButton($"刷新##{label}"))
            _presets.Refresh();
        Ui.Tooltip("重新读取 BossMod Reborn 的预设列表。如果你在本窗口打开期间于 BossMod " +
            "Reborn 中新建了预设，可用此按钮。");
    }

    // Auto-properties cannot be passed to ImGui.Checkbox by ref, so use a local
    // and write back through the setter only when the value changes. Instance
    // method so a change also marks the config dirty for the debounced auto-save.
    private void Checkbox(string label, bool current, System.Action<bool> setter)
    {
        var value = current;
        if (ImGui.Checkbox(label, ref value) && value != current)
        {
            setter(value);
            _dirty = true;
        }
    }
}



