using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Relicable.Data;
using Relicable.External;
using Relicable.Model;
using Relicable.Novus;

namespace Relicable.Windows;

// The Novus materia panel. Shows what materia the player holds (bags + cached
// retainers), the cheapest valid melding route in order with a per-material-level
// (per-grade) price breakdown and totals from Universalis, and the controls that
// drive it (weapon profile, market scope, max stats, auto-withdraw, refresh).
public sealed class NovusWindow : Window
{
    private static readonly Vector4 Green = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Yellow = new(0.95f, 0.80f, 0.30f, 1f);
    private static readonly Vector4 Red = new(0.95f, 0.45f, 0.45f, 1f);
    private static readonly Vector4 Grey = new(0.70f, 0.70f, 0.70f, 1f);

    private readonly Configuration _config;
    private readonly MateriaPlanner _planner;
    private readonly NovusActionRunner _runner;
    private readonly Action _saveConfig;

    private MateriaRoute? _route;
    private long _lastComputeTicks;
    private DateTime _routePriceStamp = DateTime.MinValue;
    private bool _needsRecompute = true;
    // Route-relevant config last used for a compute, so edits made elsewhere (the
    // Config window shares NovusWeapon / MaxMateriaStats) also refresh the route.
    private (int Weapon, int MaxStats) _lastCfgSig = (-1, -1);

    public NovusWindow(Configuration config, MateriaPlanner planner, NovusActionRunner runner, Action saveConfig)
        : base("Relicable 新星")
    {
        Size = new Vector2(640, 560);
        SizeCondition = ImGuiCond.FirstUseEver;
        // Without a floor the window can be dragged narrower than the route table's columns need.
        // The table scrolls horizontally now, so that is no longer destructive, but a minimum keeps
        // the plan readable without scrubbing sideways.
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480, 320),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        _config = config;
        _planner = planner;
        _runner = runner;
        _saveConfig = saveConfig;
    }

    public override void Draw()
    {
        // Keep prices warm and the route current while the window is open.
        _planner.EnsurePrices();
        MaybeRecompute();

        DrawControls();
        ImGui.Separator();
        DrawActions();
        ImGui.Separator();
        DrawPriceStatus();
        ImGui.Separator();
        DrawRoute();
        ImGui.Separator();
        DrawRetainers();
    }

    private void DrawControls()
    {
        ImGui.TextDisabled("规划");

        var weapon = (int)_config.NovusWeapon;
        if (ImGui.Combo("武器", ref weapon, "标准\0治疗\0骑士（Curtana + Holy Shield）\0"))
        {
            _config.NovusWeapon = (NovusWeaponProfile)weapon;
            // A different weapon is a different scroll (or two) with different caps; drop all
            // per-scroll progress so it does not carry across (it is persisted otherwise).
            _config.ScrollProgressByScroll.Clear();
            Changed();
        }

        var scope = (int)_config.MarketScope;
        if (ImGui.Combo("市场范围", ref scope, "世界\0数据中心\0区域\0"))
        {
            _config.MarketScope = (UniversalisScope)scope;
            _planner.EnsurePrices(force: true);
            Changed();
        }

        // Continuous widgets (slider, int/text inputs) fire their change every frame of
        // a drag and every keystroke; mutate + recompute live, but hit the disk (a
        // synchronous JSON write) only once, when the edit finishes.
        var maxStats = _config.MaxMateriaStats;
        if (ImGui.SliderInt("最大属性数", ref maxStats, 2, 7))
        {
            _config.MaxMateriaStats = maxStats;
            _needsRecompute = true;
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            _saveConfig();
        Ui.Tooltip("路线可分配镶嵌的最大属性数量。\n\n" +
            "属性越多，越会留在便宜的低阶魔晶石；属性越少，则被迫使用昂贵的高阶魔晶石。" +
            "仅影响已镶嵌属性之外的新增属性（见下方）。");

        // Why 'Max stats' can look inert: the route always CONTINUES stats that already have infused
        // points (below), and Max stats only bounds how many NEW stats it may add on top. So if the
        // persisted 'Already infused' values occupy >= Max stats (commonly stale ones left from a
        // previous scroll/job -- that section is collapsed, so they are easy to miss), every Max-stats
        // value in that range yields the identical plan. Surface it and offer a one-click reset.
        var (infusedSum, infusedCount) = InfusedProgress();
        if (infusedSum > 0)
        {
            ImGui.TextColored(Yellow, $"路线将延续 {infusedSum} 点，涉及 {infusedCount} 项已镶嵌属性；" +
                                      "「最大属性数」只会在其之上新增属性。");
            ImGui.SameLine();
            if (ImGui.SmallButton("重置##infusedinline"))
                ResetInfused();
            Ui.Tooltip("清除各属性的「已镶嵌」值。新卷轴应从 0 开始——" +
                "上次卷轴残留的旧值会锁定规划，让「最大属性数」看起来无效。");
        }

        var autoWithdraw = _config.AutoWithdrawFromRetainers;
        if (ImGui.Checkbox("从雇员取出物品", ref autoWithdraw))
        {
            _config.AutoWithdrawFromRetainers = autoWithdraw;
            _saveConfig();
        }
        Ui.Tooltip("「从雇员取回」会直接驱动召唤铃，依次遍历每个雇员，" +
            "把路线所需的魔晶石取入你的背包。\n\n" +
            "关闭后只列出需要取出的物品。无论哪种方式，路线都会显示雇员库存，" +
            "而镶嵌始终从背包取材。与黄道规划器的取回按钮共用。");

        var alexTarget = _config.AlexandriteTarget;
        if (ImGui.InputInt("星光变石目标数量", ref alexTarget))
        {
            _config.AlexandriteTarget = alexTarget < 0 ? 0 : alexTarget;
            _needsRecompute = true;
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            _saveConfig();
        Ui.Tooltip("宝藏图刷取停止前要持有的星光变石数量（每次镶嵌消耗 1 个；75 个填满" +
            "一张卷轴）。提高此值会重新启动刷取。0 表示禁用目标。");

        // '###infused' fixes the header's identity so its open/closed state survives the label
        // changing with the sum; the sum shows even while collapsed, so stale progress is visible.
        var infusedHeader = infusedSum > 0
            ? $"已镶嵌（按属性）：{infusedSum} 点，涉及 {infusedCount} 项属性###infused"
            : "已镶嵌（按属性）###infused";
        if (ImGui.CollapsingHeader(infusedHeader))
        {
            ImGui.TextWrapped("设置卷轴上每项属性已有的点数。路线会从各属性当前阶数继续，" +
                "并跳过已满的属性。镶嵌过程中请保持更新。");
            if (ImGui.Button("全部重置为 0（新卷轴）##resetinfused"))
                ResetInfused();
            Ui.Tooltip("将所有属性归零。开始新卷轴时这样做，让规划从头开始。");

            // Per scroll: Paladin has TWO (Curtana + Holy Shield), each tracked separately; every other
            // job has one. Each stat's cap is per-scroll, and edits bind to that scroll's own progress.
            var scrolls = MateriaCatalog.GetScrolls(MateriaCatalog.ResolveProfile(_config));
            foreach (var scroll in scrolls)
            {
                if (scrolls.Count > 1)
                    ImGui.TextColored(Yellow, scroll.Name);
                var prog = ScrollProgress(scroll.Name);
                foreach (var t in MateriaCatalog.AllTypes)
                {
                    var cap = scroll.Cap(t);
                    if (cap <= 0)
                        continue;
                    var v = prog.GetValueOrDefault(t);
                    if (ImGui.InputInt($"{MateriaCatalog.Stat(t)}（上限 {cap}）##prog{scroll.Name}{t}", ref v))
                    {
                        prog[t] = Math.Clamp(v, 0, cap);
                        _needsRecompute = true;
                    }
                    if (ImGui.IsItemDeactivatedAfterEdit())
                        _saveConfig();
                }
            }
        }

        var autoMeld = _config.EnableAutoMeld;
        if (ImGui.Checkbox("自动镶嵌路线（实验性）", ref autoMeld))
        {
            _config.EnableAutoMeld = autoMeld;
            _saveConfig();
        }
        Ui.Tooltip("实验性：驱动镶嵌魔晶石窗口自动执行路线。" +
            "请先打开球体卷轴的镶嵌窗口，并用廉价魔晶石测试——确认错误可能毁掉魔晶石。\n\n" +
            "关闭时只计算并备好路线，由你自行镶嵌。");

        // The forced Universalis fetch fires when the edit FINISHES, not per keystroke:
        // per-keystroke forcing launched an HTTP request per partial name ("Aet",
        // "Aeth", ...), producing 404 error-flicker and needless API traffic.
        var overrideName = _config.MarketNameOverride;
        if (ImGui.InputText("市场名称覆盖", ref overrideName, 64))
            _config.MarketNameOverride = overrideName;
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            _planner.EnsurePrices(force: true);
            Changed();
        }
        Ui.Tooltip("留空则使用你的所在世界，也可填写世界、数据中心或区域名称。");

        if (ImGui.Button("刷新价格"))
        {
            _planner.EnsurePrices(force: true);
            _needsRecompute = true;
        }
        ImGui.SameLine();
        if (ImGui.Button("重新计算路线"))
            _needsRecompute = true;
        ImGui.SameLine();
        if (ImGui.Button("保存设置"))
            _saveConfig();
        ImGui.SameLine();
        if (ImGui.Button("市场交易板（海都）##novusmb"))
            Steps.LocationNavigator.GoWorld(ClassWeaponSteps.MarketBoardTerritory, ClassWeaponSteps.MarketBoardWorld);
        Ui.Tooltip("传送至利姆萨·罗敏萨下层甲板并直接走向市场交易板（打开市场后点击下方魔晶石名即可一键搜索）。");
    }

    // Infuse / Fetch run via the NovusActionRunner, ticked by the plugin independently
    // of the main controller -- so these work without pressing Start on the main window.
    private void DrawActions()
    {
        ImGui.TextDisabled("操作（无需启动主自动化即可运行）");

        // All three buttons are always shown so an action is always one click away
        // (previously Infuse/Fetch were hidden while busy, so clicks landed on nothing).
        if (ImGui.Button("镶嵌新星"))
            _runner.StartInfuse();
        Ui.Tooltip("请先在你的天球书卷上打开镶嵌魔晶石窗口，然后点击。" +
            "进度显示在下方状态行。");
        ImGui.SameLine();
        if (ImGui.Button("从雇员取回"))
            _runner.StartFetch();
        Ui.Tooltip("在召唤铃处打开一个雇员（「寄存或取出物品」），然后点击。\n\n" +
            "开启「从雇员取出物品」时，路线所需的魔晶石会逐叠取入你的背包；" +
            "关闭时只列出需要取出的物品。未打开雇员时，会报告哪些雇员持有你仍需要的物品。");
        ImGui.SameLine();
        if (ImGui.Button("停止"))
            _runner.Stop();

        Ui.Wrapped(_runner.Busy ? Yellow : Grey, "状态：" + _runner.Status);
        DrawScrollProgress();
    }

    // The scroll's own infused counter, as last read from its open window (NovusScrollState). This is
    // the value the engine acts on: at the cap it is what ends the melding work and sends the run to
    // Jalzahn for the Animus -> Novus enhancement, so it is worth showing rather than leaving the
    // player guessing why (or why not) the trip happened.
    private void DrawScrollProgress()
    {
        var (current, max) = NovusScrollState.Progress(_config);
        if (max <= 0)
            return;

        var full = NovusScrollState.IsScrollFull(_config);
        if (!full && current == 0)
        {
            ImGui.TextColored(Grey, "天球书卷：尚未读取——请先打开一次卷轴的镶嵌窗口。");
            Ui.Tooltip("镶嵌计数只能在 RelicSphereScroll 窗口打开时读取。打开一次（即使不镶嵌），" +
                "之后就会记住该计数，包括你手动镶嵌的卷轴。");
            return;
        }

        ImGui.TextColored(full ? Green : Yellow, $"天球书卷：已镶嵌 {current}/{max}" +
            (full ? "——可以交给 加尔赞 了。" : "。"));
        Ui.Tooltip(full
            ? "卷轴已达上限。在主窗口点击开始，运行会前往 加尔赞 进行「Relic Weapon 魂灵 Enhancement」" +
              "（上交时会卸下魂灵武器，随后重新装备魂灵武器），或用按钮自行前往。"
            : "数值来自上次卷轴窗口打开时其自身的计数器。镶嵌会自动更新；" +
              "到达上限后，运行会自动前往 加尔赞。");

        if (!full)
            return;
        ImGui.SameLine();
        if (ImGui.SmallButton("前往 加尔赞##novusjalzahn"))
            Steps.LocationNavigator.GoWorld(Data.NexusData.JalzahnTerritory, Data.NexusData.JalzahnPosition);
        Ui.Tooltip("标记 加尔赞（林场水车, 黑衣森林北部林区），传送至 秋瓜浮村 并飞往该处。");
    }

    private void DrawPriceStatus()
    {
        var u = _planner.Universalis;
        var market = _planner.ResolveMarketName();
        ImGui.TextUnformatted("Universalis:");
        ImGui.SameLine();
        switch (u.State)
        {
            case UniversalisClient.FetchState.Loaded:
                ImGui.TextColored(Green, $"已加载 {Market(market)}（{u.LastUpdatedUtc.ToLocalTime():HH:mm}）");
                break;
            case UniversalisClient.FetchState.Loading:
                ImGui.TextColored(Yellow, $"正在加载 {Market(market)}...");
                break;
            case UniversalisClient.FetchState.Error:
                ImGui.TextColored(Red, "价格查询失败");
                Ui.Tooltip($"请检查网络连接并点击「刷新价格」。\n\n详情：{u.LastError}");
                break;
            default:
                ImGui.TextColored(Grey, string.IsNullOrEmpty(market) ? "等待登录 / 市场" : "空闲");
                break;
        }
    }

    private static string Market(string m) => string.IsNullOrEmpty(m) ? "（未知市场）" : m;

    private void DrawRoute()
    {
        ImGui.TextDisabled("路线：优先使用自有魔晶石，其次按价格从低到高");

        if (_route == null || _route.TotalMelds == 0)
        {
            ImGui.TextColored(Grey, "暂无路线。价格可能仍在加载。");
            return;
        }

        foreach (var scroll in _route.Scrolls)
            DrawScroll(scroll);

        ImGui.Spacing();
        ImGui.TextUnformatted("按魔晶石等级合计：");
        for (var g = 1; g <= MateriaCatalog.MaxGrade; g++)
            if (_route.CostByGrade.TryGetValue(g, out var c) && c > 0)
            {
                ImGui.SameLine();
                ImGui.TextUnformatted($" {Roman(g)}: {Gil(c)}");
            }

        ImGui.Spacing();
        var costLabel = _route.FullyPriced ? Gil(_route.KnownCost) : $"{Gil(_route.KnownCost)}（部分价格缺失）";
        ImGui.TextColored(_route.FullyPriced ? Green : Yellow,
            $"购买总价：{costLabel}   |   {_route.TotalMelds} 次镶嵌，{_route.TotalAlexandrite} 个星光变石");
        Ui.Tooltip("在你已拥有的魔晶石（背包 + 雇员）之外，按当前最低上架价格仍需购买的部分。\n\n" +
            "镶嵌失败会毁掉魔晶石，因此数量为期望值——对易损的高阶魔晶石多备几个。" +
            "「（部分价格缺失）」表示所需等级没有上架记录。");
    }

    private void DrawScroll(ScrollRoute scroll)
    {
        ImGui.Spacing();
        ImGui.TextColored(Yellow, $"{scroll.ScrollName} - {scroll.TotalPoints} 点，{Gil(scroll.KnownCost)}");

        // Column sizing, and why the last column ("Line") could come up EMPTY: the table used
        // SizingStretchProp with seven hard-coded pixel widths and no ScrollX. Those widths are raw
        // pixels, so they do not follow Dalamud's UI scale, and ImGui never shrinks a WidthFixed
        // column -- once their sum plus the stretch column's minimum exceeds the table's width (a
        // narrowed window, a vertical scrollbar, a scaled-up style), the overflow falls off the right
        // edge. A column clipped out that way has IsVisibleX false, so ImGui SKIPS its cells and its
        // header entirely: the Line column renders nothing, even though LineCost always has text to
        // draw (a gil amount, "0 gil", or a red "no listing").
        //
        // Fixed by matching the Braves planner's tables, which never lost a column: SizingFixedFit +
        // ScrollX means every column keeps its width and the overflow becomes a horizontal scrollbar
        // instead of a silently dropped column, and Resizable lets the user retune it. The two gil
        // columns are sized from real text metrics so they fit their widest value at any font scale;
        // everything else auto-fits its own contents.
        var gilWidth = ImGui.CalcTextSize("8,888,888 金币").X + ImGui.GetStyle().CellPadding.X * 2f;
        var tableSize = new Vector2(0f, (scroll.Lines.Count + 2.5f) * ImGui.GetTextLineHeightWithSpacing());
        if (!ImGui.BeginTable($"route_{scroll.ScrollName}", 8,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit |
                ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollX, tableSize))
            return;

        ImGui.TableSetupColumn("#");
        ImGui.TableSetupColumn("魔晶石");
        ImGui.TableSetupColumn("等级");
        ImGui.TableSetupColumn("镶嵌");
        ImGui.TableSetupColumn("购买");
        ImGui.TableSetupColumn("持有");
        ImGui.TableSetupColumn("单价", ImGuiTableColumnFlags.WidthFixed, gilWidth);
        ImGui.TableSetupColumn("小计", ImGuiTableColumnFlags.WidthFixed, gilWidth);
        ImGui.TableHeadersRow();

        var order = 1;
        foreach (var line in scroll.Lines)
        {
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(order.ToString());

            ImGui.TableNextColumn();
            DrawMateriaNameCell(line);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(Roman(line.Grade));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(line.SuccessfulMelds.ToString());

            ImGui.TableNextColumn();
            var need = _planner.StillNeeded(line);
            ImGui.TextUnformatted(need.ToString());

            ImGui.TableNextColumn();
            // Materia this line draws from your own stock (bags + retainers). Held + Buy == the line's
            // total, so a line you fully own shows Buy 0. line.Held (not HeldTotal) so Paladin's two
            // scrolls each show only their share of a stack they split.
            var have = line.Held;
            ImGui.TextColored(have > 0 ? Green : Grey, have.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(line.UnitPrice.HasValue ? Gil(line.UnitPrice.Value) : "-");

            ImGui.TableNextColumn();
            if (line.LineCost.HasValue)
                ImGui.TextUnformatted(Gil(line.LineCost.Value));
            else
                ImGui.TextColored(Red, "无上架");

            order++;
        }

        ImGui.EndTable();
    }

    // The Materia cell: click to search the market board for the exact grade this line
    // needs (like HaselTweaks' "Search the Markets"). If no market board window is open
    // the search is unavailable, so the full item name is copied to the clipboard
    // instead -- paste that into the market board search yourself.
    private static void DrawMateriaNameCell(RouteLine line)
    {
        var baseName = MateriaCatalog.MateriaBaseName(line.Type);
        var fullName = MateriaCatalog.MateriaName(line.Type, line.Grade);
        if (ImGui.Selectable($"{baseName}##novusmat{line.Type}{line.Grade}"))
        {
            if (!Steps.GameState.TrySearchMarketBoard(fullName))
                ImGui.SetClipboardText(fullName);
        }
        Ui.Tooltip($"提升 {MateriaCatalog.Stat(line.Type)}。\n" +
            $"点击在已打开的市场交易板搜索 {fullName}；未打开时，名称会复制到剪贴板。");
    }

    private long _lastStorageScanTicks;
    private Dictionary<string, int> _finderMateriaByLocation = new();

    private void DrawRetainers()
    {
        ImGui.TextDisabled("雇员与鞍囊魔晶石（召唤铃扫描 + 游戏内 ItemFinder 缓存）");

        var now = Environment.TickCount64;
        if (now - _lastStorageScanTicks >= 1500)
        {
            _lastStorageScanTicks = now;
            var scanned = ItemStorageScanner.ScanItems(new List<uint>(MateriaCatalog.AllMateriaItemIds()));
            var byLoc = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var sum in scanned.Values)
            {
                foreach (var hit in sum.Hits)
                {
                    if (hit.Bucket is not (StorageBucket.Retainer or StorageBucket.SaddleBag))
                        continue;
                    byLoc[hit.Label] = byLoc.GetValueOrDefault(hit.Label) + hit.Quantity;
                }
            }
            _finderMateriaByLocation = byLoc;
        }

        if (_finderMateriaByLocation.Count > 0)
        {
            foreach (var kv in _finderMateriaByLocation)
                ImGui.BulletText($"[游戏缓存] {kv.Key}：{kv.Value} 颗目录内魔晶石");
        }

        var cache = _config.RetainerMateria;
        if (cache.Retainers.Count == 0)
        {
            if (_finderMateriaByLocation.Count == 0)
                ImGui.TextColored(Grey, "尚未扫描到雇员/鞍囊魔晶石。在召唤铃处依次打开每个雇员一次（或让 AutoRetainer 运行）以记录精确库存。");
            return;
        }

        foreach (var r in cache.Retainers.Values)
        {
            var total = 0;
            foreach (var v in r.Materia.Values)
                total += v;
            var when = DateTimeOffset.FromUnixTimeSeconds(r.ScannedAtUnix).ToLocalTime();
            ImGui.BulletText($"[召唤铃扫描] {r.RetainerName}：{total} 个目录内魔晶石（{r.Materia.Count} 叠），扫描于 {when:MM-dd HH:mm}");
        }
    }

    private void MaybeRecompute()
    {
        var now = Environment.TickCount64;
        var priceStamp = _planner.Universalis.LastUpdatedUtc;
        var priceChanged = priceStamp != _routePriceStamp;

        // Catch route-relevant settings edited outside this window (Config window).
        var cfgSig = ((int)_config.NovusWeapon, _config.MaxMateriaStats);
        if (cfgSig != _lastCfgSig)
        {
            _lastCfgSig = cfgSig;
            _needsRecompute = true;
        }

        if (!_needsRecompute && !priceChanged)
            return;
        // Throttle so control spam does not recompute every frame.
        if (now - _lastComputeTicks < 400 && !priceChanged)
            return;

        _route = _planner.ComputeRoute();
        _routePriceStamp = priceStamp;
        _lastComputeTicks = now;
        _needsRecompute = false;
    }

    private void Changed()
    {
        _needsRecompute = true;
        _saveConfig();
    }

    // Total infused points and how many stats carry any, summed across ALL of the profile's scrolls
    // (Paladin has two). Drives the "route continues N stats" note and the header sum.
    private (int Sum, int Count) InfusedProgress()
    {
        var sum = 0;
        var count = 0;
        foreach (var scroll in _config.ScrollProgressByScroll.Values)
            foreach (var v in scroll.Values)
                if (v > 0) { sum += v; count++; }
        return (sum, count);
    }

    // Get (creating if needed) the mutable per-stat progress dict for one scroll (by spec name).
    private System.Collections.Generic.Dictionary<Model.MateriaType, int> ScrollProgress(string scrollName)
    {
        if (!_config.ScrollProgressByScroll.TryGetValue(scrollName, out var d))
        {
            d = new System.Collections.Generic.Dictionary<Model.MateriaType, int>();
            _config.ScrollProgressByScroll[scrollName] = d;
        }
        return d;
    }

    // Clear ALL per-scroll "Already infused" progress (a fresh scroll), then recompute + persist. This
    // un-pins a plan that stale progress had frozen (the "Max stats does nothing" report).
    private void ResetInfused()
    {
        _config.ScrollProgressByScroll.Clear();
        _needsRecompute = true;
        _saveConfig();
    }

    // Per-stat cap for the configured weapon (for clamping the per-stat progress
    // inputs): standard 44, Piety 31, Paladin Curtana 31, etc.
    private int StatCap(MateriaType t)
    {
        var scrolls = MateriaCatalog.GetScrolls(MateriaCatalog.ResolveProfile(_config));
        return scrolls.Count > 0 ? scrolls[0].Cap(t) : 44;
    }

    private static string Roman(int grade) => grade switch
    {
        1 => "I", 2 => "II", 3 => "III", 4 => "IV", 5 => "V", _ => grade.ToString(),
    };

    // ASCII gil formatting with thousands separators, e.g. "1,234,567 gil".
    // Invariant culture: "N0" under some client cultures inserts U+00A0/U+202F group
    // separators, which are not ASCII and can render as tofu in the ImGui font.
    private static string Gil(long value)
        => value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " 金币";
}
