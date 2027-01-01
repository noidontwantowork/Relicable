using System;
using System.Collections.Generic;
using ECommons.UIHelpers.AddonMasterImplementations;
using Relicable.Diagnostics;
using Relicable.External;
using Relicable.Steps.Interaction;
using static ECommons.GenericHelpers;

namespace Relicable.Steps;

// Drives the summoning bell to pull a caller-supplied set of items out of the player's
// retainers and into their bags.
//
// This is the engine the Novus "Fetch from Retainer" action grew up as; it is factored out
// here because nothing about it is materia-specific -- the Braves shopping list wants the
// same behaviour for its own materials, per item or per group. The caller supplies WHAT to
// fetch (item id -> the total it wants held), how to name an id for the status line, and the
// cached retainer snapshots used for the "which retainer holds what" hint. Everything else
// -- cycling retainers, opening the item window, issuing the native retrieve, backing out of
// the UI cleanly -- lives here.
//
// Two modes, selected by Configuration.AutoWithdrawFromRetainers:
//   on  -- Relicable drives the bell itself, visiting each retainer once and retrieving
//          every wanted stack it holds.
//   off -- nothing is moved; the open retainer is scanned and the status line lists what
//          to drag out by hand.
//
// Progress is judged by real inventory changes (a retrieve is not considered done until its
// stack lands in the bags), so an ineffective live-UI call stops fast rather than spinning.
public sealed class RetainerFetchRunner
{
    // One cached retainer's tracked contents, for the "in retainers: ..." hint. Callers
    // project their own snapshot type (RetainerMateriaSnapshot / RetainerItemSnapshot) onto
    // this so the runner does not need to know which cache it is reading.
    public readonly record struct RetainerStock(string Name, IReadOnlyDictionary<uint, int> Items);

    private const long FetchTimeoutMs = 300_000;

    // Auto-fetch (retainer -> player) pacing: one native retrieve per tick, and do not issue
    // the next until the previous stack has landed in the bags (or timed out), so back-to-back
    // retainer commands cannot desync the session (mirrors AutoRetainer).
    private const long RetrieveThrottleMs = 400;
    private const long RetrieveLandTimeoutMs = 5000;

    // The retainer action-menu entry that opens the item-transfer window. On the CN client this
    // entry is 道具管理 ("item management"); the older 委托/取出物品 wording and the EN text are
    // kept as fallbacks. Missing 道具管理 was why "从雇员取回" sat on the retainer menu forever
    // with the status "正在打开雇员的存取物品窗口...".
    private static readonly string[] EntrustItemsNeedles =
    {
        "道具管理", "委托或取出物品", "委托/取出物品", "取出物品",
        "Entrust or withdraw items", "Item Management",
    };
    // The retainer action-menu entry that dismisses the retainer back to the bell list. The CN
    // client says 让雇员返回 ("send the retainer back"); the shorter forms are fallbacks. Hiding
    // the Retainer agent only closes the item window BACK TO this action menu, so leaving a
    // retainer takes two steps -- hide, then this entry -- exactly as AutoRetainer's scheduler does.
    private static readonly string[] QuitNeedles =
        { "让雇员返回", "退出", "离开", "Quit", "Dismiss" };

    private static bool SelectAny(string addonName, string[] needles)
    {
        foreach (var needle in needles)
            if (DialogueMenu.SelectByTextSafe(addonName, needle))
                return true;
        return false;
    }

    private enum RetainerListState { NotReady, Selected, Exhausted }

    // Only one fetch may drive the bell at a time: two runners taking turns on the same
    // retainer UI would fight over the menus (the Novus panel and the Braves panel each own
    // an instance). Starting one stops whichever was running.
    private static RetainerFetchRunner? _active;

    private readonly Configuration _config;
    private readonly AutoRetainerIpc? _autoRetainer;
    private readonly string _label;

    private readonly Dictionary<uint, int> _needByItem = new();

    // Multi-retainer bell drive (AutoRetainer style): the retainers already emptied this run, so the
    // bell loop opens each retainer exactly once; the retainer currently being processed (for identity
    // when the game's active-retainer read is momentarily unavailable); and whether WE suppressed
    // AutoRetainer for this run (so Stop only restores what we changed).
    private readonly HashSet<string> _pulledFrom = new(StringComparer.Ordinal);
    private string _currentRetainer = string.Empty;
    private bool _suppressedAr;

    private Func<uint, string> _nameOf = id => $"物品 {id}";
    private Func<IEnumerable<RetainerStock>> _stock = () => Array.Empty<RetainerStock>();
    private string _what = "物品";

    private long _startTicks, _lastAction, _lastRetrieveTicks;
    private uint _pendingRetrieveItem;
    private int _pendingRetrieveBefore;

    // label names the caller in log lines ("Novus", "Braves"); it never reaches the UI.
    public RetainerFetchRunner(Configuration config, string label, AutoRetainerIpc? autoRetainer = null)
    {
        _config = config;
        _label = label;
        _autoRetainer = autoRetainer;
    }

    public bool Busy { get; private set; }
    public string Status { get; private set; } = "空闲";

    // Begin a fetch. needByItem maps an item id to the TOTAL the caller wants held in the
    // player's bags (not the shortfall) -- what is already held is subtracted live, so the run
    // finishes as soon as the bags reach the target. what is a short human phrase for the set
    // ("the route's materia", "4x Sacred Spring Water") used in the status line. Returns false,
    // without starting, when there is nothing outstanding.
    public bool Start(IReadOnlyDictionary<uint, int> needByItem, string what,
                      Func<uint, string> nameOf, Func<IEnumerable<RetainerStock>> stock)
    {
        _needByItem.Clear();
        foreach (var kv in needByItem)
            if (kv.Key != 0 && kv.Value > 0)
                _needByItem[kv.Key] = kv.Value;

        _nameOf = nameOf;
        _stock = stock;
        _what = string.IsNullOrWhiteSpace(what) ? "物品" : what;

        if (_needByItem.Count == 0 || !AnyOutstanding())
        {
            Status = $"无需取回（{_what}已在背包中）。";
            return false;
        }

        // Another panel's fetch is mid-run: it owns the bell UI, so end it before taking over.
        if (_active != null && !ReferenceEquals(_active, this))
            _active.Stop("已停止：另一项雇员取回已接管。");
        _active = this;

        _startTicks = Environment.TickCount64;
        _lastAction = 0;
        _pendingRetrieveItem = 0;
        _pulledFrom.Clear();
        _currentRetainer = string.Empty;

        // Pause AutoRetainer's own automation while we drive the bell, so the two do not fight over the
        // retainer UI. Only when it is not already suppressed by the user, and restore exactly that on Stop.
        if (_autoRetainer?.Available == true && !_autoRetainer.IsSuppressed())
        {
            _autoRetainer.SetSuppressed(true);
            _suppressedAr = true;
        }

        Busy = true;
        Status = _config.AutoWithdrawFromRetainers
            ? $"取回：打开召唤铃，将从每个雇员处取出{_what}。"
            : "取回：在召唤铃处打开一个雇员，以列出需要取出的物品。";
        DebugLog.Warn($"{_label} Fetch started ({_needByItem.Count} item type(s) needed: {_what}). " +
                      (_config.AutoWithdrawFromRetainers
                          ? "Open the summoning bell; Relicable will cycle through every retainer and pull them."
                          : "Open a retainer at the summoning bell; it will list what to drag out."));
        return true;
    }

    public void Stop(string status = "空闲")
    {
        if (_suppressedAr)
        {
            _autoRetainer?.SetSuppressed(false);
            _suppressedAr = false;
        }
        if (ReferenceEquals(_active, this))
            _active = null;
        Busy = false;
        Status = status;
        _needByItem.Clear();
        _pulledFrom.Clear();
        _currentRetainer = string.Empty;
        _pendingRetrieveItem = 0;
    }

    public void Tick()
    {
        if (!Busy)
            return;
        if (Environment.TickCount64 - _startTicks > FetchTimeoutMs) { Stop("取回超时。"); return; }

        // Wait for a just-issued retrieve to actually land (its bag count rose) or time
        // out before issuing the next, so back-to-back native commands cannot desync the
        // retainer session.
        if (_pendingRetrieveItem != 0)
        {
            var landed = GameState.InventoryCount(_pendingRetrieveItem) > _pendingRetrieveBefore;
            if (!landed && Environment.TickCount64 - _lastRetrieveTicks < RetrieveLandTimeoutMs)
            {
                Status = $"正在取回 {_nameOf(_pendingRetrieveItem)}...";
                return;
            }
            _pendingRetrieveItem = 0;
        }

        // Auto-pull off: guide the player to drag items out of the open retainer (finish when stocked).
        if (!_config.AutoWithdrawFromRetainers)
        {
            if (!AnyOutstanding()) { Stop($"取回完成 —— {_what}已在背包中。"); return; }
            ReportManualDrag();
            return;
        }

        // Human-ish spacing between UI actions (select / entrust / retrieve / dismiss).
        if (Environment.TickCount64 - _lastAction < RetrieveThrottleMs)
            return;
        _lastAction = Environment.TickCount64;

        // Fully stocked: back OUT of the retainer UI before finishing, one level per tick. Leaving a
        // retainer is two steps (hide the item window back to the action menu, then Quit to the list),
        // then close the bell list -- otherwise the run ends one menu too deep.
        if (!AnyOutstanding())
        {
            if (RetainerWithdraw.IsItemWindowOpen())
            {
                RetainerWithdraw.CloseRetainerAgent();
                Status = "已取回全部；正在关闭雇员窗口...";
                return;
            }
            if (DialogueMenu.IsOpen("SelectString"))
            {
                SelectAny("SelectString", QuitNeedles);
                Status = "已取回全部；正在退出雇员界面...";
                return;
            }
            if (DialogueMenu.IsOpen("RetainerList"))
                DialogueMenu.FireClose("RetainerList");
            Stop($"取回完成 —— {_what}已在背包中。");
            return;
        }

        var wanted = OutstandingItemIds();

        // A) A retainer's "Entrust or withdraw items" window is open: pull the next needed stack this
        //    retainer holds (one per tick); when it holds none, remember it and hide the item window
        //    (which returns to the action menu, where step B then Quits back to the bell list).
        if (RetainerWithdraw.IsItemWindowOpen())
        {
            if (wanted.Count > 0 && GameState.TryFindRetainerSlot(wanted, out var page, out var slot, out var itemId))
            {
                _pendingRetrieveItem = itemId;
                _pendingRetrieveBefore = GameState.InventoryCount(itemId);
                _lastRetrieveTicks = Environment.TickCount64;
                if (RetainerWithdraw.TryRetrieveSlot(page, slot))
                    Status = $"正在取回 {_nameOf(itemId)}" +
                             $"（{GameState.InventoryCount(itemId)}/{_needByItem.GetValueOrDefault(itemId)}）...";
                else
                {
                    _pendingRetrieveItem = 0;
                    Status = "无法取回（雇员窗口尚未就绪）。";
                }
                return;
            }
            // This retainer holds nothing more we need -> mark it done and hide the item window
            // (back to the action menu; step B then Quits to the list).
            MarkCurrentRetainerDone();
            RetainerWithdraw.CloseRetainerAgent();
            Status = "该雇员已处理完毕；正在退出...";
            return;
        }

        // B) A retainer's action menu is open (SelectString, or SelectIconString on some clients).
        //    If we have already emptied this retainer, select the "send retainer back" entry to go
        //    back to the bell list (hiding the item window in step A only returns here, not to the
        //    list). Otherwise open its item window via 道具管理.
        var actionMenu = DialogueMenu.IsOpen("SelectString") ? "SelectString"
            : DialogueMenu.IsOpen("SelectIconString") ? "SelectIconString"
            : null;
        if (actionMenu != null)
        {
            var who = ActiveRetainerName();
            if (who.Length > 0 && _pulledFrom.Contains(who))
            {
                SelectAny(actionMenu, QuitNeedles);
                Status = "该雇员已处理完毕；正在返回列表...";
                return;
            }
            if (SelectAny(actionMenu, EntrustItemsNeedles))
            {
                Status = "正在打开雇员的存取物品窗口...";
            }
            else
            {
                Status = $"未在雇员菜单中找到「道具管理」；菜单项：{string.Join(" | ", DialogueMenu.EntryTexts(actionMenu))}";
                DebugLog.Warn($"{_label} fetch: retainer action menu has no item-management entry; " +
                              $"entries: {string.Join(" | ", DialogueMenu.EntryTexts(actionMenu))}");
            }
            return;
        }

        // C) The summoning bell's retainer list is up: open the next retainer we have not pulled from.
        switch (TrySelectNextRetainer(out var opened))
        {
            case RetainerListState.Selected:
                _currentRetainer = opened;
                Status = $"正在打开雇员 {opened}...";
                return;
            case RetainerListState.Exhausted:
                Stop(AnyOutstanding()
                    ? $"已检查所有雇员 —— {_what}仍不足；请购买或刷取缺少的部分。"
                    : $"取回完成 —— {_what}已在背包中。");
                return;
        }

        // D) Nothing recognized open. Distinguish "between retainers" from "not at a bell yet".
        Status = _pulledFrom.Count > 0
            ? "正在前往下一个雇员..."
            : $"打开召唤铃，将从每个雇员处取出{_what}。" + RetainerLocationsHint();
    }

    // The name of the retainer currently being processed: the game's own active-retainer read
    // (authoritative while a retainer is summoned), falling back to the one we selected from the list.
    private string ActiveRetainerName()
        => GameState.TryGetActiveRetainer(out _, out var n) && !string.IsNullOrWhiteSpace(n)
            ? n.Trim()
            : _currentRetainer;

    // Mark the retainer we are on as emptied, so the bell loop never re-opens it this run.
    private void MarkCurrentRetainerDone()
    {
        var who = ActiveRetainerName();
        if (who.Length > 0)
            _pulledFrom.Add(who);
        _currentRetainer = string.Empty;
    }

    // Drive the summoning bell's retainer list: select the first retainer we have not pulled from yet
    // (marking any that cannot be selected so the loop always advances). Returns NotReady when the list
    // is not up, Selected when a retainer was opened, Exhausted when every retainer has been visited.
    private RetainerListState TrySelectNextRetainer(out string name)
    {
        name = string.Empty;
        if (!TryGetAddonMaster<AddonMaster.RetainerList>("RetainerList", out var list) || !list.IsAddonReady)
            return RetainerListState.NotReady;
        foreach (var entry in list.Retainers)
        {
            var n = (entry.Name ?? string.Empty).Trim();
            if (n.Length == 0 || _pulledFrom.Contains(n))
                continue;
            if (entry.Select())
            {
                name = n;
                return RetainerListState.Selected;
            }
            _pulledFrom.Add(n); // could not select (e.g. unavailable) -> skip it for this run
        }
        return RetainerListState.Exhausted;
    }

    private bool AnyOutstanding()
    {
        foreach (var kv in _needByItem)
            if (GameState.InventoryCount(kv.Key) < kv.Value)
                return true;
        return false;
    }

    private List<uint> OutstandingItemIds()
    {
        var list = new List<uint>();
        foreach (var kv in _needByItem)
            if (GameState.InventoryCount(kv.Key) < kv.Value)
                list.Add(kv.Key);
        return list;
    }

    // The manual (auto-pull off) path: scan the open retainer and list what to drag out.
    private void ReportManualDrag()
    {
        if (!GameState.IsRetainerInventoryOpen())
        {
            Status = "在召唤铃处打开一个雇员；这里会列出需要拖出的物品。" + RetainerLocationsHint();
            return;
        }
        if (Environment.TickCount64 - _lastAction < 500)
            return;
        _lastAction = Environment.TickCount64;

        var held = GameState.ScanOpenRetainerItems(new List<uint>(_needByItem.Keys));
        var parts = new List<string>();
        foreach (var kv in _needByItem)
        {
            var stillNeed = kv.Value - GameState.InventoryCount(kv.Key);
            if (stillNeed <= 0)
                continue;
            var have = held.GetValueOrDefault(kv.Key);
            if (have <= 0)
                continue;
            parts.Add($"{Math.Min(have, stillNeed)}x {_nameOf(kv.Key)}");
        }

        Status = parts.Count == 0
            ? "该雇员没有本清单所需物品 —— 请打开另一个雇员，或按「停止」。"
            : "从该雇员取出：" + string.Join(", ", parts);
    }

    // From the caller's cached retainer scans, which retainers hold what is still needed, so the
    // player knows which bell/retainer to open.
    private string RetainerLocationsHint()
    {
        var parts = new List<string>();
        foreach (var r in _stock())
        {
            var items = new List<string>();
            foreach (var kv in _needByItem)
            {
                if (GameState.InventoryCount(kv.Key) >= kv.Value)
                    continue;
                var have = r.Items.TryGetValue(kv.Key, out var n) ? n : 0;
                if (have > 0)
                    items.Add($"{have}x {_nameOf(kv.Key)}");
            }
            if (items.Count > 0)
                parts.Add($"{r.Name} ({string.Join(", ", items)})");
        }
        return parts.Count == 0 ? string.Empty : "雇员持有：" + string.Join("; ", parts) + "。";
    }
}
