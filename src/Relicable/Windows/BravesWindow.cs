using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Relicable.Braves;
using Relicable.Data;
using Relicable.External;
using Relicable.Model;
using Relicable.Steps;

namespace Relicable.Windows;

// The Zodiac Braves (il125) shopping panel. The Braves stage is a quest + materials
// grind (not combat content), so rather than automate it this window prices every
// required material on the market board via Universalis, shows a grand total to buy
// what is listed, and reports the Grand Company seal / Poetics / dungeon-farm
// requirements that gil cannot satisfy. The eight HQ crafted items can be bought HQ on
// the board or, if Artisan is installed, crafted from here. Mirrors NovusWindow.
public sealed class BravesWindow : Window
{
    private static readonly Vector4 Green = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Yellow = new(0.95f, 0.80f, 0.30f, 1f);
    private static readonly Vector4 Red = new(0.95f, 0.45f, 0.45f, 1f);
    private static readonly Vector4 Grey = new(0.70f, 0.70f, 0.70f, 1f);

    private readonly Configuration _config;
    private readonly BravesPlanner _planner;
    private readonly ArtisanIpc _artisan;
    private readonly RetainerFetchRunner _fetch;
    private readonly Action _saveConfig;

    // The plan is memoized (NovusWindow's MaybeRecompute pattern): rebuilding all ~38
    // lines with inventory counts every frame -- even while the window sat collapsed --
    // was pure per-frame churn. Recomputed when prices land or on a short throttle
    // (inventory can change any time, so it still refreshes near-live).
    private BravesPlan? _plan;
    private Dictionary<uint, ItemStorageSummary> _storage = new();
    private long _lastComputeTicks;
    private DateTime _planPriceStamp = DateTime.MinValue;
    private const long RecomputeMs = 500;

    public BravesWindow(Configuration config, BravesPlanner planner, ArtisanIpc artisan,
        RetainerFetchRunner fetch, Action saveConfig)
        : base("Relicable 黄道")
    {
        Size = new Vector2(820, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        _config = config;
        _planner = planner;
        _artisan = artisan;
        _fetch = fetch;
        _saveConfig = saveConfig;
    }

    public override void Draw()
    {
        _planner.EnsurePrices();
        var plan = MaybeRecompute();

        ImGui.TextDisabled("黄道（il125）购物清单");
        ImGui.TextWrapped(
            "黄道阶段是任务与材料刷取，而非战斗内容，因此这里不做自动化，而是标价：" +
            "列出每种所需材料的市场价格，并给出一次性购齐的总价。大国防联军徽章、诗学与副本" +
            "掉落无法用金币购买，单独列出。八件制作物品可在交易板购买 HQ，或在下方通过 Artisan 制作。");

        ImGui.Separator();
        DrawControls();
        ImGui.Separator();
        DrawRetainerActions(plan);
        ImGui.Separator();
        DrawPriceStatus();
        ImGui.Separator();
        DrawTotals(plan);
        ImGui.Separator();
        DrawCraftables(plan);
        DrawGroup(plan, BravesSource.VendorGil, "金币商人物品（每件 100,000 金币）", "金币商人物品");
        DrawGroup(plan, BravesSource.VendorSeals, "大国防联军徽章（大炎兽核心）", "徽章物品");
        DrawGroup(plan, BravesSource.VendorPoetics, "诗学（灵峰泉水）", "诗学物品");
        DrawGroup(plan, BravesSource.DesynthSource, "分解来源（仅自行制作时；每件 3,000 金币）", "分解来源");
        DrawGroup(plan, BravesSource.DungeonDrop, "副本掉落（需刷取）", string.Empty);
    }

    // "Fetch from retainers" for the whole shopping list, plus the shared auto-pull mode and the
    // engine's status line. Individual rows and each group have their own buttons further down --
    // one retainer trip for everything, or a targeted pull for one item.
    private void DrawRetainerActions(BravesPlan plan)
    {
        ImGui.TextDisabled("雇员");

        var fetchAll = plan.Lines.Where(l => l.ItemId != 0 && l.Need > 0).ToList();
        if (fetchAll.Count == 0)
            ImGui.BeginDisabled();
        if (ImGui.Button("从雇员取回全部"))
            StartFetch(fetchAll, "黄道材料");
        if (fetchAll.Count == 0)
            ImGui.EndDisabled();
        Ui.Tooltip(fetchAll.Count == 0
            ? "没有待补物品：清单上所有市场/商人物品都已在你的背包里。"
            : "打开召唤铃后点击：Relicable 会依次访问每个雇员，取回其持有的所有仍需要的" +
              "材料。\n\n" +
              $"仍有 {fetchAll.Count} 种材料待补；上次雇员扫描发现其中 {plan.FetchableLines} 种" +
              "在雇员处。副本掉落属于关键物品，不可能放在雇员身上。",
            whenDisabled: true);

        ImGui.SameLine();
        if (ImGui.Button("停止##fetch"))
            _fetch.Stop();
        Ui.Tooltip("停止雇员取回。它会让雇员界面保持原样；请自行关闭。");

        ImGui.SameLine();
        var autoWithdraw = _config.AutoWithdrawFromRetainers;
        if (ImGui.Checkbox("自动取出物品", ref autoWithdraw))
        {
            _config.AutoWithdrawFromRetainers = autoWithdraw;
            _saveConfig();
        }
        Ui.Tooltip("开：取回流程自行驱动召唤铃并取出整叠物品。\n" +
            "关：不移动任何物品——打开雇员后，状态行会列出需要拖出的物品。\n\n" +
            "与新星规划器的取回共用。");

        Ui.Wrapped(_fetch.Busy ? Yellow : Grey, "状态：" + _fetch.Status);
    }

    // Hand a set of rows to the shared retainer engine. Needs are the TOTAL quantity each material
    // wants held (the engine subtracts what is already in the bags live), so a fetch stops the moment
    // the bags are stocked. Key-item rows (dungeon drops) carry no Item id and are skipped.
    private void StartFetch(IEnumerable<BravesLine> lines, string what)
    {
        var needs = new Dictionary<uint, int>();
        foreach (var l in lines)
        {
            if (l.ItemId == 0 || l.Need <= 0)
                continue;
            // Have + Need is the plan's DELIVERED-ADJUSTED total (see BravesPlanner.ComputePlan),
            // not the authored Quantity: a stage-wide row (Bombard Core / Sacred Spring Water)
            // shrinks as quests are delivered, and pulling to the authored 4 would withdraw the
            // very items the finished turn-ins already consumed their share of.
            needs[l.ItemId] = needs.GetValueOrDefault(l.ItemId) + l.Have + l.Need;
        }
        _fetch.Start(needs, what, BravesData.GameName,
            () => _config.RetainerBravesItems.Retainers.Values
                .Select(r => new RetainerFetchRunner.RetainerStock(r.RetainerName, r.Items)));
    }

    // Per-row fetch: pulls just this material out of whichever retainer holds it. Shown for every
    // Item-sheet row; key items (dungeon drops) never reach here.
    private void DrawFetchButton(BravesLine line)
    {
        if (line.ItemId == 0)
        {
            ImGui.TextDisabled("-");
            Ui.Tooltip("关键物品——关键物品无法交给雇员保管。");
            return;
        }
        if (line.Need <= 0)
        {
            ImGui.TextColored(Green, "已完成");
            return;
        }
        if (ImGui.SmallButton($"取回##fetch{line.ItemId}"))
            StartFetch(new[] { line }, $"{line.Need}x {DisplayName(line)}");
        Ui.Tooltip(line.OnRetainers > 0
            ? $"打开召唤铃后点击：取回 {line.Need}x {DisplayName(line)} " +
              $"（上次扫描发现你的雇员处有 {line.OnRetainers} 个）。\n\n" +
              "游戏按整叠取出，因此可能拿到超过所需数量。"
            : "打开召唤铃后点击：Relicable 会检查每个雇员是否有该物品。\n\n" +
              "尚无雇员扫描记录到它——在召唤铃处把每个雇员各打开一次（或让 AutoRetainer " +
              "运行），规划器才能在不跑一趟的情况下显示雇员库存。");
    }

    private void DrawControls()
    {
        ImGui.TextDisabled("市场");

        var scope = (int)_config.MarketScope;
        if (ImGui.Combo("市场范围", ref scope, "世界\0数据中心\0区域\0"))
        {
            _config.MarketScope = (UniversalisScope)scope;
            _planner.EnsurePrices(force: true);
            _saveConfig();
        }

        // Fetch + save when the edit finishes, not per keystroke (a forced fetch per
        // partial name hammered Universalis with 404s; a save per keystroke hit disk).
        var overrideName = _config.MarketNameOverride;
        if (ImGui.InputText("市场名称覆盖", ref overrideName, 64))
            _config.MarketNameOverride = overrideName;
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            _planner.EnsurePrices(force: true);
            _saveConfig();
        }
        Ui.Tooltip("留空则使用你的所在世界，也可填写世界、数据中心或区域名称。" +
            "与新星规划器共用。");

        if (ImGui.Button("刷新价格"))
            _planner.EnsurePrices(force: true);
        ImGui.SameLine();
        if (ImGui.Button("市场交易板（海都）##bravesmb"))
            LocationNavigator.GoWorld(ClassWeaponSteps.MarketBoardTerritory, ClassWeaponSteps.MarketBoardWorld);
        Ui.Tooltip("传送至利姆萨·罗敏萨下层甲板并直接走向市场交易板（打开市场后点击下方物品名即可一键搜索）。");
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

    private void DrawTotals(BravesPlan plan)
    {
        if (!ImGui.CollapsingHeader("合计（按剩余数量）##totals", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        var headlineColor = plan.Unpriced == 0 ? Green : Yellow;
        ImGui.TextColored(headlineColor, $"购买市场在售物品 + 金币商人：{Gil(plan.GrandGilBuyable)}");
        Ui.Tooltip("市场在售物品（制作物品为 HQ）加上四件金币商人物品。" +
            "徽章、诗学与副本掉落无法用金币购买，列在下方。");

        ImGui.BulletText($"市场交易板（在售物品）：{Gil(plan.MarketGilListed)}");
        ImGui.BulletText($"金币商人（4 件区域物品）：{Gil(plan.VendorGil)}");
        ImGui.BulletText($"大国防联军徽章：{N(plan.Seals)}  （4x Bombard Core；或在交易板购买）");
        ImGui.BulletText($"亚拉戈诗学神典石：{N(plan.Poetics)}  （4x Sacred Spring Water）");
        ImGui.BulletText($"需刷取的副本掉落：{plan.DungeonDropsToFarm}");
        ImGui.BulletText($"制作物品（购买 HQ 或自行制作）：{plan.Craftables}   （若自行制作，分解来源另需 {Gil(plan.DesynthSourceGil)}）");

        // The totals count only what is in your BAGS as held, because that is what the quests
        // consume -- so anything sitting on a retainer is still being counted as "buy this".
        // Say so, rather than quietly folding retainer stock into a number you would then have
        // to fetch anyway.
        if (plan.FetchableLines > 0)
            ImGui.TextColored(Yellow,
                $"{plan.FetchableLines} 种仍需要的材料在你的雇员处——请取回，不必购买。");

        if (plan.Unpriced > 0)
            ImGui.TextColored(Yellow, $"{plan.Unpriced} 种可交易物品当前没有上架记录，因此市场总价偏低。");
        if (!plan.PricesReady)
            ImGui.TextColored(Grey, "价格仍在加载；合计将稍后补全。");
    }

    private void DrawCraftables(BravesPlan plan)
    {
        if (!ImGui.CollapsingHeader("制作物品（HQ，50 级 3 星）##craft", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        if (ImGui.Button("复制制作清单"))
        {
            var sb = new StringBuilder();
            foreach (var l in plan.Lines.Where(l => l.Material.Source == BravesSource.Craft))
                sb.AppendLine($"{l.Material.ItemName} (HQ) - {l.Material.CraftJob}");
            ImGui.SetClipboardText(sb.ToString());
        }
        Ui.Tooltip("将制作物品及其制作职业复制到剪贴板。");
        ImGui.SameLine();
        ImGui.TextColored(_artisan.Available ? Green : Grey,
            _artisan.Available ? (_artisan.IsBusy() ? "Artisan：忙碌" : "Artisan：就绪") : "Artisan：未安装");

        var craftLines = plan.Lines.Where(l => l.Material.Source == BravesSource.Craft).ToList();
        ImGui.SameLine();
        DrawGroupFetchButton(craftLines, "制作物品", "craft");

        var craftSize = new Vector2(0f, (craftLines.Count + 2.5f) * ImGui.GetTextLineHeightWithSpacing());
        if (!ImGui.BeginTable("braves_craft", 9,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit |
                ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollX, craftSize))
            return;

        ImGui.TableSetupColumn("物品");
        ImGui.TableSetupColumn("需要", ImGuiTableColumnFlags.WidthFixed, 44);
        ImGui.TableSetupColumn("持有", ImGuiTableColumnFlags.WidthFixed, 44);
        ImGui.TableSetupColumn("雇员", ImGuiTableColumnFlags.WidthFixed, 62);
        ImGui.TableSetupColumn("HQ 单价", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("HQ 小计", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("制作职业", ImGuiTableColumnFlags.WidthFixed, 96);
        ImGui.TableSetupColumn("制作", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("取回", ImGuiTableColumnFlags.WidthFixed, 62);
        ImGui.TableHeadersRow();

        foreach (var line in craftLines)
        {
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            DrawItemName(line, string.Empty,
                $"用于「{line.Material.Quest}」。制作（分解 {line.Material.DesynthFrom} 获取材料）或在交易板购买 HQ。点击在市场交易板搜索（未打开则复制名称）。");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(line.Need.ToString());

            ImGui.TableNextColumn();
            ImGui.TextColored(line.Have > 0 ? Green : Grey, line.Have.ToString());

            ImGui.TableNextColumn();
            DrawRetainerCount(line);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(line.UnitMarket.HasValue ? Gil(line.UnitMarket.Value) : "-");

            ImGui.TableNextColumn();
            if (line.LineMarket is { } lc)
                ImGui.TextUnformatted(Gil(lc));
            else
                ImGui.TextColored(Red, "无 HQ 上架");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(line.Material.CraftJob);

            ImGui.TableNextColumn();
            DrawCraftButton(line);

            ImGui.TableNextColumn();
            DrawFetchButton(line);
        }

        ImGui.EndTable();
    }

    // "Fetch group from retainers" for one section of the list. Disabled (with the reason in the
    // tooltip) when the group has nothing outstanding that could live on a retainer.
    private void DrawGroupFetchButton(IReadOnlyList<BravesLine> lines, string what, string id)
    {
        var outstanding = lines.Where(l => l.ItemId != 0 && l.Need > 0).ToList();
        if (outstanding.Count == 0)
            ImGui.BeginDisabled();
        if (ImGui.SmallButton($"取回整组##fetchgrp{id}"))
            StartFetch(outstanding, what);
        if (outstanding.Count == 0)
            ImGui.EndDisabled();
        Ui.Tooltip(outstanding.Count == 0
            ? "本组没有待补物品。"
            : $"打开召唤铃后点击：从持有它们的雇员处取回本组 {outstanding.Count} 种" +
              "待补材料。",
            whenDisabled: true);
    }

    // The "Retainer" cell: combines the live ItemFinderModule cache (exact named retainers +
    // saddlebag without visiting the bell) with the last bell scan.
    private void DrawRetainerCount(BravesLine line)
    {
        if (line.ItemId == 0)
        {
            ImGui.TextDisabled("-");
            return;
        }
        _storage.TryGetValue(line.ItemId, out var sum);
        var finderRet = sum?.CountIn(StorageBucket.Retainer) ?? 0;
        var finderSaddle = sum?.CountIn(StorageBucket.SaddleBag) ?? 0;
        var shown = Math.Max(line.OnRetainers, finderRet);
        var label = finderSaddle > 0 ? $"{shown}(+{finderSaddle}鞍)" : shown.ToString();
        ImGui.TextColored(shown > 0 || finderSaddle > 0 ? Green : Grey, label);

        var offLocs = sum?.FormatOffPersonLocations() ?? string.Empty;
        Ui.Tooltip(offLocs.Length > 0
            ? $"存放位置：{offLocs}。\n雇员物品可点击「取回」放入背包；陆行鸟鞍囊物品需手动取出。"
            : line.OnRetainers > 0
                ? $"上次扫描时你的雇员处有 {line.OnRetainers} 个。点击「取回」放入背包。"
                : "在雇员与陆行鸟鞍囊缓存中均未发现该物品。若刚存放过，请在召唤铃打开雇员或刷新缓存。");
    }

    private void DrawCraftButton(BravesLine line)
    {
        if (line.Need <= 0)
        {
            ImGui.TextColored(Green, "已完成");
            return;
        }
        if (!_artisan.Available)
        {
            ImGui.TextDisabled("-");
            return;
        }
        var recipe = BravesData.RecipeId(line.ItemId);
        if (recipe == 0)
        {
            ImGui.TextColored(Grey, "无配方");
            return;
        }
        if (ImGui.Button($"制作##{line.ItemId}"))
            _artisan.CraftItem(recipe, Math.Max(1, line.Need));
        Ui.Tooltip($"让 Artisan 排队制作 {line.Need}x {line.Material.ItemName}（{line.Material.CraftJob}）。" +
            "需要相应材料与已练级的制作职业。");
    }

    // fetchWhat names this group in the fetch status line; empty means the group can never be on
    // a retainer (the key-item dungeon drops), which also drops its Retainer and Fetch columns.
    private void DrawGroup(BravesPlan plan, BravesSource source, string title, string fetchWhat)
    {
        var lines = plan.Lines.Where(l => l.Material.Source == source).ToList();
        if (lines.Count == 0)
            return;

        ImGui.Spacing();
        if (!ImGui.CollapsingHeader($"{title}##grp{source}", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        // Untradable groups (dungeon drops) have no market price, so drop the Market and Native
        // cost columns and show just what is needed and where to get it. They are key items, so
        // they get no retainer columns either.
        var tradable = source != BravesSource.DungeonDrop;
        var fetchable = fetchWhat.Length > 0;
        if (fetchable)
            DrawGroupFetchButton(lines, fetchWhat, source.ToString());

        var columns = 4 + (tradable ? 2 : 0) + (fetchable ? 2 : 0);
        var size = new Vector2(0f, (lines.Count + 2.5f) * ImGui.GetTextLineHeightWithSpacing());
        if (!ImGui.BeginTable($"braves_{source}", columns,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit |
                ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollX, size))
            return;

        ImGui.TableSetupColumn("物品");
        ImGui.TableSetupColumn("需要", ImGuiTableColumnFlags.WidthFixed, 44);
        ImGui.TableSetupColumn("持有", ImGuiTableColumnFlags.WidthFixed, 44);
        if (fetchable)
            ImGui.TableSetupColumn("雇员", ImGuiTableColumnFlags.WidthFixed, 62);
        if (tradable)
        {
            ImGui.TableSetupColumn("市场", ImGuiTableColumnFlags.WidthFixed, 90);
            ImGui.TableSetupColumn("兑换成本", ImGuiTableColumnFlags.WidthFixed, 120);
        }
        ImGui.TableSetupColumn("位置");
        if (fetchable)
            ImGui.TableSetupColumn("取回", ImGuiTableColumnFlags.WidthFixed, 62);
        ImGui.TableHeadersRow();

        foreach (var line in lines)
        {
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            DrawItemName(line, line.Material.Quantity > 1 ? $" x{line.Material.Quantity}" : string.Empty,
                "点击在已打开的市场交易板搜索；未打开时将物品名复制到剪贴板。");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(line.Need.ToString());

            ImGui.TableNextColumn();
            ImGui.TextColored(line.Have > 0 ? Green : Grey, line.Have.ToString());

            if (fetchable)
            {
                ImGui.TableNextColumn();
                DrawRetainerCount(line);
            }

            if (tradable)
            {
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(line.LineMarket is { } lc ? Gil(lc) : (line.UnitMarket.HasValue ? Gil(line.UnitMarket.Value) : "-"));

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(NativeCost(line.Material));
            }

            ImGui.TableNextColumn();
            DrawWhere(line);

            if (fetchable)
            {
                ImGui.TableNextColumn();
                DrawFetchButton(line);
            }
        }

        ImGui.EndTable();
    }

    // The "Where" cell: a clickable vendor location (map flag + teleport) or dungeon (opens the
    // Duty Finder, does not queue), falling back to plain text when neither applies.
    private void DrawWhere(BravesLine line)
    {
        var m = line.Material;
        if (m.Source == BravesSource.DungeonDrop)
        {
            var cfc = BravesData.DungeonCfcId(m.Where);
            if (cfc != 0)
            {
                if (ImGui.Selectable($"{m.Where}##df{m.ItemName}"))
                    GameActions.OpenDutyFinder(cfc);
                Ui.Tooltip("打开该副本的副本查找器（不会排队）。");
                return;
            }
        }
        else if (m.Territory != 0)
        {
            if (ImGui.Selectable($"{m.Where}##loc{m.ItemName}"))
                LocationNavigator.Go(m.Territory, m.MapX, m.MapY);
            Ui.Tooltip("在地图上标记该商人，传送至该区域，然后飞向标记。" +
                "需要 vnavmesh，且该区域已解锁飞行。");
            return;
        }
        ImGui.TextUnformatted(m.Where);
    }

    // The Item cell: searches an open market board for the exact in-game name, falling back to
    // copying it to the clipboard when no board is open.
    private static void DrawItemName(BravesLine line, string quantitySuffix, string tooltip)
    {
        var name = DisplayName(line);
        if (ImGui.Selectable($"{name}{quantitySuffix}##copy{line.Material.ItemName}"))
        {
            if (!GameState.TrySearchMarketBoard(name))
                ImGui.SetClipboardText(name);
        }
        if (tooltip.Length > 0)
            Ui.Tooltip(tooltip);
    }

    // The canonical in-game name for a row, falling back to the catalog's own spelling for
    // anything that did not resolve (and for the key-item drops, which carry no Item id).
    private static string DisplayName(BravesLine line)
    {
        var name = BravesData.GameName(line.ItemId);
        return string.IsNullOrEmpty(name) ? line.Material.ItemName : name;
    }

    private static string NativeCost(BravesMaterial m) => m.Source switch
    {
        BravesSource.VendorGil => Gil(m.FixedCost),
        BravesSource.DesynthSource => Gil(m.FixedCost),
        BravesSource.VendorSeals => $"{N(m.FixedCost)} 徽章/个",
        BravesSource.VendorPoetics => $"{N(m.FixedCost)} 诗学/个",
        BravesSource.DungeonDrop => "副本掉落",
        _ => "-",
    };

    private static string Market(string m) => string.IsNullOrEmpty(m) ? "（未知市场）" : m;

    private BravesPlan MaybeRecompute()
    {
        var now = Environment.TickCount64;
        var priceStamp = _planner.Universalis.LastUpdatedUtc;
        var priceChanged = priceStamp != _planPriceStamp;

        if (_plan == null || priceChanged || now - _lastComputeTicks >= RecomputeMs)
        {
            _plan = _planner.ComputePlan();
            _storage = ItemStorageScanner.ScanItems(BravesData.AllItemIds());
            _planPriceStamp = priceStamp;
            _lastComputeTicks = now;
        }
        return _plan;
    }

    // ASCII number formatting (see NovusWindow.Gil): invariant culture so "N0" never
    // emits non-ASCII group separators on non-English clients.
    private static string N(long value)
        => value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    private static string Gil(long value) => N(value) + " 金币";
}
