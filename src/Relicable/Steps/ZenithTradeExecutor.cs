using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.Automation.UIInput;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;
using Relicable.Steps.Combat;
using Relicable.Steps.Interaction;
using static ECommons.GenericHelpers;

namespace Relicable.Steps;

// Zenith step 2: the Furnace beside Gerolt in Hyrstmill (North Shroud). Trades the finished bare
// base relic plus Thavnairian Mist for its il90 "<weapon> Zenith" form -- the last thing standing
// between a finished base relic and the Atma stage.
//
// ONE TRADE PER WEAPON. SpecialShop 1769484 gives every solo main hand its own 3-mist entry, and
// splits the Paladin's set into two (Curtana + 2, Holy Shield + 1). So this walks the weapons it
// found at Start and trades them one at a time, rather than assuming a single exchange.
//
// UNEQUIP FIRST, RE-EQUIP AFTER, exactly as the Atma turn-in at Jalzahn does: a trade lists what
// is in your bags, not what is in your hands, and the result is handed back unequipped. While the
// weapon is out of the hands the engine's stage read would collapse to None and widen Auto
// selection back to finished stages, so the tier is pinned through RelicStageMemo for the trip.
//
// SEAM -- THE FURNACE'S UI. Which shape the Furnace presents (a SelectString weapon list, or a
// shop grid) is not derivable from anything this plugin reads offline, so BOTH are driven, and
// both by POSITIVE IDENTIFICATION rather than a guessed row:
//   * a list menu is picked by the weapon's own NAME (text match), and
//   * a shop grid is picked by the ITEM ID of the Zenith weapon the row yields
//     (RelicWeaponStages.ZenithFormFor).
// Nothing is ever fired at a row that could not be identified. Each distinct menu is logged once,
// and if nothing matches, the step FAILS with that log rather than clicking something arbitrary --
// the same discipline JalzahnUpgradeExecutorBase and the Auriana purchase already use.
public sealed class ZenithTradeExecutor : ITaskExecutor
{
    private const long MenuActionCooldownMs = 500;
    private const long MenuStuckMs = 15000;
    private const long InteractCooldownMs = 600;
    private const long TradeRegisterGraceMs = 4000;
    private const long EquipGraceMs = 5000;
    private const float SearchRadius = 100f;
    private const float ArriveHorizontal = 2.0f;
    private const float ApproachStop = 1.0f;
    private const float LandHorizontal = 8.0f;
    private const float FlyMinDistance = 30.0f;
    private const long OverallTimeoutMs = 180_000;
    private const long DiagMs = 5000;
    private const long BagMoveThrottleMs = 500;

    // 国服对象名优先，英文名兜底（同一客户端只有其中之一会命中）。
    private static readonly string[] FurnaceObjectNames = { ZenithData.FurnaceObjectName, "冶炼炉", "Furnace" };

    public StepType Handles => StepType.ZenithTrade;

    private enum Phase { WaitExit, Teleport, Approach, Trade, Equipping, Done, Failed }

    private readonly AetheryteTeleportExecutor _teleport = new();

    private Phase _phase;
    private StepData? _teleStep;
    private long _startTicks;
    private long _lastMenuAction;
    private long _lastBagMove;
    private long _lastInteract;
    private long _lastDiag;
    private long _lastRowDiag;
    private long _menuSince;
    private long _doneDeadline;
    private long _equipDeadline;
    private string _lastMenuSig = string.Empty;
    private bool _landing;
    private bool _unequipped;
    private Vector3? _resolvedAnchor;

    // The bare relics this run set out to trade, captured at Start. Completion is "none of THESE
    // are held any more", so an alt job's parked base relic sitting in the armoury can neither
    // block the step nor make it run forever.
    private readonly List<uint> _targets = new();

    public void Start(StepData step, ExecutionContext ctx)
    {
        _teleStep = null;
        _startTicks = Environment.TickCount64;
        _lastMenuAction = 0;
        _lastBagMove = 0;
        _lastInteract = 0;
        _lastDiag = 0;
        _lastRowDiag = 0;
        _menuSince = 0;
        _doneDeadline = 0;
        _equipDeadline = 0;
        _lastMenuSig = string.Empty;
        _landing = false;
        _unequipped = false;
        _resolvedAnchor = null;
        _targets.Clear();

        // Every pending relic of the ACTIVE job, wherever it sits. The base quest hands the
        // finished relic back unequipped, so filtering to the hands alone would find nothing and
        // this step would mark itself Done without ever trading.
        var job = BaseRelic.BaseRelicState.ActiveRelicJob();
        foreach (var (_, itemId) in ZenithData.PendingTrades(job))
            _targets.Add(itemId);

        if (_targets.Count == 0)
        {
            _phase = Phase.Done;
            return;
        }

        var need = 0;
        foreach (var id in _targets)
            need += RelicWeaponStages.ZenithMistCost(id);
        var mist = ZenithData.MistItemId;
        var have = mist == 0 ? 0 : GameState.InventoryCount(mist);
        if (have < need)
        {
            DebugLog.Warn($"Zenith trade: only {have}/{need} {ZenithData.MistItemName} held for " +
                          $"{string.Join(" + ", _targets.Select(GameState.ItemName))}. Buy the rest from " +
                          "奥里亚娜 (丧灵钟), then /relic start.");
            _phase = Phase.Failed;
            return;
        }

        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Enable();

        // The trade lists what is in the BAGS, so anything still in the hands comes off first.
        // Pin the tier before it leaves: the stage read is taken off the equipped weapon, and for
        // the length of this trip it would otherwise read None (see RelicStageMemo).
        foreach (var (slot, _) in ZenithData.PendingTrades(job))
        {
            if (slot == ushort.MaxValue)
                continue; // already in a bag/armoury: the Furnace list sees it, nothing to unequip
            RelicStageMemo.Note(RelicStage.Relic);
            if (GameState.TryUnequipWeapon(slot, out _) is GameState.UnequipResult.Applied or GameState.UnequipResult.Requested)
                _unequipped = true;
            else
                RelicStageMemo.Clear(); // nothing moved; the live read is still authoritative
        }

        DebugLog.Info($"Zenith trade: {string.Join(" + ", _targets.Select(GameState.ItemName))} for " +
                      $"{need}x {ZenithData.MistItemName} at 冶炼炉 (林场水车, 黑衣森林北部林区).");

        _phase = BoundByDuty() ? Phase.WaitExit : StartTrip(ctx);
    }

    private Phase StartTrip(ExecutionContext ctx)
    {
        if (ZenithData.FurnaceAetheryte != 0)
        {
            _teleStep = new StepData
            {
                Type = StepType.AetheryteTeleport,
                AetheryteId = ZenithData.FurnaceAetheryte,
            };
            _teleport.Start(_teleStep, ctx);
            return Phase.Teleport;
        }
        return Phase.Approach;
    }

    private static bool BoundByDuty()
        => Plugin.Condition[ConditionFlag.BoundByDuty]
           || Plugin.Condition[ConditionFlag.BoundByDuty56]
           || Plugin.Condition[ConditionFlag.BoundByDuty95];

    // Every weapon this run set out to trade is gone from the bags/hands -> the trades landed.
    private bool AllTraded()
        => _targets.All(id => !GameState.TryFindHeldRelic(x => x == id, includeEquipped: true,
            out _, out _, out _));

    public ExecutorStatus Update(StepData step, ExecutionContext ctx)
    {
        switch (_phase)
        {
            case Phase.Done:
                return ExecutorStatus.Complete;
            case Phase.Failed:
                return ExecutorStatus.Failed;
        }

        var now = Environment.TickCount64;

        // Authoritative completion: the bare relics are gone AND their Zenith forms are back in
        // the hands. Both halves matter -- "gone" alone is also true one frame after the trade
        // while the result sits unequipped, and finishing there would leave the run bare-handed
        // with the stage read collapsed.
        if (AllTraded())
        {
            // The trade landed. The result comes back UNEQUIPPED, so completion is not "the bare
            // relic is gone" -- it is the Zenith form actually being in the hands, otherwise the
            // step would finish with the run bare-handed and the stage read collapsed to None.
            if (RelicWeaponStages.IsZenithWeapon(GameState.EquippedRelicItemId()))
            {
                CloseFurnaceUi();
                RelicStageMemo.Clear();
                DebugLog.Info("Zenith trade: the Zenith weapon is equipped; the Atma stage is next.");
                _phase = Phase.Done;
                return ExecutorStatus.Complete;
            }
            // Arm the grace ONCE. Re-arming it each tick would make a weapon that can never be
            // equipped hang the step InProgress forever, which no failure counter can catch (this
            // branch returns before the overall timeout below).
            //
            // The trade window (ShopExchangeItem and its confirm dialog) is still up at this point
            // and the game refuses equipment changes while it is open -- that produced a machine-gun
            // of "现在无法更换装备。" and left the run bare-handed. Close it first, and only start
            // the equip grace once the window is actually gone.
            if (FurnaceUiOpen())
            {
                CloseFurnaceUi();
                return ExecutorStatus.InProgress;
            }

            if (_phase != Phase.Equipping)
            {
                _phase = Phase.Equipping;
                _equipDeadline = now + EquipGraceMs;
            }
            EquipHeldZenith();
            if (now > _equipDeadline)
            {
                DebugLog.Warn("Zenith trade: the trade went through but the Zenith weapon could not be equipped " +
                              "(wrong job for it, or the slot was blocked). Equip it yourself, then /relic start.");
                return ExecutorStatus.Failed;
            }
            return ExecutorStatus.InProgress;
        }

        // 军械库里的裸古武对冶炼炉交易列表不可见（交易只列背包）——主手 swap 在背包
        // 无替身时会落进军械库、副手（骑士圣盾）卸下必落军械库。持续搬进背包，交易窗口
        // 打开时武器已在背包可被列出。只搬本 run 要交易的武器。
        if (now - _lastBagMove >= BagMoveThrottleMs)
        {
            _lastBagMove = now;
            GameState.MoveRelicsToBags(id => _targets.Contains(id));
        }

        if (now - _startTicks > OverallTimeoutMs)
        {
            DebugLog.Warn($"Zenith trade: timed out in phase {_phase}. The 冶炼炉 stands beside 盖罗尔特 " +
                          "(林场水车, 黑衣森林北部林区); trade the relic + 萨维奈灵药 there manually if " +
                          "this persists (see any menu logged above).");
            return ExecutorStatus.Failed;
        }

        switch (_phase)
        {
            case Phase.WaitExit:
                if (BoundByDuty())
                    return ExecutorStatus.InProgress;
                _phase = StartTrip(ctx);
                return ExecutorStatus.InProgress;

            case Phase.Teleport:
                var t = _teleport.Update(_teleStep!, ctx);
                if (t == ExecutorStatus.Failed)
                    return ExecutorStatus.Failed;
                if (t == ExecutorStatus.Complete)
                {
                    _teleport.Stop(ctx);
                    _phase = Phase.Approach;
                }
                return ExecutorStatus.InProgress;

            default:
                return TickFurnace(ctx, now);
        }
    }

    // Walk to the Furnace and drive whatever it opens.
    private ExecutorStatus TickFurnace(ExecutionContext ctx, long now)
    {
        // A shop/menu is up -> drive it. Checked before the approach so an already-open window is
        // never abandoned to go stand somewhere.
        if (AnyFurnaceUiOpen())
        {
            _phase = Phase.Trade;
            ctx.Navmesh.Stop();
            return DriveTrade(now);
        }

        if (_phase == Phase.Trade)
        {
            // The window closed without the trade registering; give it a moment to land (the
            // completion check at the top of Update ends the step the instant it does).
            if (_doneDeadline == 0)
                _doneDeadline = now + TradeRegisterGraceMs;
            else if (now > _doneDeadline)
            {
                DebugLog.Warn("Zenith trade: 冶炼炉's window closed but no Zenith weapon appeared. " +
                              "Check that the base relic is UNEQUIPPED and the 萨维奈灵药 is in your " +
                              "bags, then /relic start (the menu wording was logged above).");
                return ExecutorStatus.Failed;
            }
            return ExecutorStatus.InProgress;
        }

        if (!ctx.Navmesh.IsReady())
        {
            _startTicks = now; // mesh build must not count against the budget
            return ExecutorStatus.InProgress;
        }

        IGameObject? furnace = null;
        var targetable = false;
        foreach (var furnaceName in FurnaceObjectNames)
        {
            furnace = WorldObject.FindNearest(furnaceName, 0, SearchRadius, out targetable);
            if (furnace != null)
                break;
        }
        if (furnace == null)
        {
            TravelToAnchor(ctx, now);
            return ExecutorStatus.InProgress;
        }

        var me = Plugin.ObjectTable.LocalPlayer?.Position ?? furnace.Position;
        var horiz = Vector2.Distance(new(me.X, me.Z), new(furnace.Position.X, furnace.Position.Z));

        if (!Combat.Mount.IsGrounded() && (_landing || horiz <= LandHorizontal))
        {
            _landing = true;
            var landing = Combat.Mount.EnsureGrounded(ctx, furnace.Position, out _);
            if (landing == GroundingResult.Unreachable)
            {
                DebugLog.Warn($"Zenith trade: no legal landing pad near the furnace " +
                              $"({ctx.Landing.Reason}).");
                return ExecutorStatus.Failed;
            }
            return ExecutorStatus.InProgress;
        }
        _landing = false;

        if (horiz > ArriveHorizontal)
        {
            _phase = Phase.Approach;
            if (horiz > FlyMinDistance)
                Combat.Mount.EnsureMounted(ctx, horiz);
            ctx.Navmesh.MoveCloseTo(furnace.Position, Plugin.Condition[ConditionFlag.InFlight], ApproachStop);
            if (now - _lastDiag > DiagMs)
            {
                _lastDiag = now;
                DebugLog.Info($"Zenith trade: approaching 冶炼炉 ({horiz:0.0}y, targetable {targetable}).");
            }
            return ExecutorStatus.InProgress;
        }

        ctx.Navmesh.Stop();
        if (!Combat.Mount.IsGrounded())
        {
            var landing = Combat.Mount.EnsureGrounded(ctx, furnace.Position, out _);
            if (landing == GroundingResult.Unreachable)
            {
                DebugLog.Warn($"Zenith trade: no legal landing pad near the furnace " +
                              $"({ctx.Landing.Reason}).");
                return ExecutorStatus.Failed;
            }
            return ExecutorStatus.InProgress;
        }
        if (!Combat.Mount.IsSettled(ctx))
            return ExecutorStatus.InProgress;
        if (now - _lastInteract >= InteractCooldownMs)
        {
            _lastInteract = now;
            DebugLog.Info($"Zenith trade: interacting with 冶炼炉 (targetable {targetable}).");
            WorldObject.Interact(furnace);
        }
        return ExecutorStatus.InProgress;
    }

    private void TravelToAnchor(ExecutionContext ctx, long now)
    {
        var ap = ZenithData.FurnaceAnchor;
        if (ap.Y == 0f)
        {
            _resolvedAnchor ??= ctx.Navmesh.LandableFloorForMapPoint(ap) ?? ctx.Navmesh.FloorForMapPoint(ap);
            if (_resolvedAnchor is { } snapped)
                ap = snapped;
        }
        var me = Plugin.ObjectTable.LocalPlayer?.Position ?? ap;
        var d = Vector3.Distance(me, ap);
        Combat.Mount.EnsureMounted(ctx, d);
        ctx.Navmesh.MoveCloseTo(ap, Flight.Allowed(ctx), 2.0f);
        if (now - _lastDiag > DiagMs)
        {
            _lastDiag = now;
            DebugLog.Info($"Zenith trade: 冶炼炉 has not streamed in; travelling to 盖罗尔特的 spot ({d:0.0}y).");
        }
    }

    private static bool AnyFurnaceUiOpen()
        => DialogueMenu.AnyOpen()
           || DialogueMenu.IsOpen("ShopExchangeCurrency")
           || DialogueMenu.IsOpen("ShopExchangeCurrencyDialog")
           || DialogueMenu.IsOpen("ShopExchangeItem")
           || DialogueMenu.IsOpen("ShopExchangeItemDialog");

    // Drive whatever the Furnace opened. Every pick is a positive identification: a list entry by
    // the weapon's NAME, a shop row by the ITEM ID it yields. Throttled so a list addon is not
    // re-fired every frame, with a stuck timer so an unmatched menu fails instead of looping.
    private ExecutorStatus DriveTrade(long now)
    {
        var sig = DialogueMenu.OpenSignature();
        if (sig.Length > 0 && sig != _lastMenuSig)
        {
            DialogueMenu.LogOpenMenus("Zenith trade (冶炼炉)");
            _lastMenuSig = sig;
            _menuSince = now;
        }
        if (_menuSince != 0 && now - _menuSince > MenuStuckMs)
        {
            DebugLog.Warn($"Zenith trade: stuck on the same 冶炼炉 window for {MenuStuckMs / 1000}s without the " +
                          "trade registering -- nothing in it matched the weapon by name or the Zenith weapon by " +
                          "item id. The window was logged above; tell me its exact wording to wire it.");
            return ExecutorStatus.Failed;
        }

        if (now - _lastMenuAction < MenuActionCooldownMs)
            return ExecutorStatus.InProgress;
        _lastMenuAction = now;

        // A confirmation ALWAYS follows picking a trade, and it opens on top of a window that stays
        // open underneath it -- so it is answered FIRST. Re-firing the selection underneath while
        // the prompt is up is what would double-trade or cancel it.
        if (DialogueMenu.IsOpen("SelectYesno"))
        {
            if (DialogueMenu.ConfirmYes())
                DebugLog.Info("Zenith trade: confirming the trade prompt");
            return ExecutorStatus.InProgress;
        }

        // Quantity/confirm dialog of an item exchange.
        if (TryGetAddonMaster<AddonMaster.ShopExchangeItemDialog>("ShopExchangeItemDialog", out var itemDlg)
            && itemDlg.IsAddonReady)
        {
            itemDlg.Exchange();
            DebugLog.Info("Zenith trade: confirming the exchange");
            return ExecutorStatus.InProgress;
        }
        if (TryGetAddonMaster<AddonMaster.ShopExchangeCurrencyDialog>("ShopExchangeCurrencyDialog", out var curDlg)
            && curDlg.IsAddonReady)
        {
            curDlg.Exchange();
            DebugLog.Info("Zenith trade: confirming the exchange");
            return ExecutorStatus.InProgress;
        }

        // The CN 冶炼炉 opens an item-exchange list ("ShopExchangeItem") -- one row per trade,
        // paid in items (the finished relic + Thavnairian Mist) rather than gil. It has no
        // dedicated FFXIVClientStructs type, so its rows are driven as an AtkComponentList:
        // pick the row whose label names the Zenith form, which pops the quantity dialog above.
        if (DialogueMenu.IsOpen("ShopExchangeItem"))
            return DriveShopExchangeItem(now);

        // A shop grid: pick the row whose RESULT is the Zenith form of a weapon we are trading.
        // Matching on the yielded item id (never a row index) is what makes this safe to fire --
        // it cannot select a neighbouring job's trade or the wrong half of the Paladin pair.
        if (TryGetAddonMaster<AddonMaster.ShopExchangeCurrency>("ShopExchangeCurrency", out var shop)
            && shop.IsAddonReady)
        {
            foreach (var bare in _targets)
            {
                if (!GameState.TryFindHeldRelic(x => x == bare, includeEquipped: true, out _, out _, out _))
                    continue; // already traded
                var want = RelicWeaponStages.ZenithFormFor(bare);
                var entry = shop.BasicShopItems.FirstOrDefault(x => x.ItemId == want);
                if (want != 0 && entry != null)
                {
                    entry.Select(1);
                    DebugLog.Info($"Zenith trade: selecting {GameState.ItemName(want)} in 冶炼炉's list.");
                    return ExecutorStatus.InProgress;
                }
            }
        }

        // A list menu: pick the entry naming the weapon we are trading (or its Zenith result).
        foreach (var addon in new[] { "SelectString", "SelectIconString" })
        {
            if (!DialogueMenu.IsOpen(addon))
                continue;
            foreach (var bare in _targets)
            {
                if (!GameState.TryFindHeldRelic(x => x == bare, includeEquipped: true, out _, out _, out _))
                    continue; // already traded
                var bareName = GameState.ItemName(bare);
                if (bareName.Length > 0 && DialogueMenu.SelectByTextSafe(addon, bareName))
                {
                    DebugLog.Info($"Zenith trade: selecting '{bareName}' in 冶炼炉's menu.");
                    return ExecutorStatus.InProgress;
                }
                var zenName = GameState.ItemName(RelicWeaponStages.ZenithFormFor(bare));
                if (zenName.Length > 0 && DialogueMenu.SelectByTextSafe(addon, zenName))
                {
                    DebugLog.Info($"Zenith trade: selecting '{zenName}' in 冶炼炉's menu.");
                    return ExecutorStatus.InProgress;
                }
            }
        }

        return ExecutorStatus.InProgress;
    }

    // The CN 冶炼炉's item-exchange window is "ShopExchangeItem". Its rows live in an
    // AtkComponentTreeList (ComponentType 12), and the per-row data is exposed on AgentShop:
    // ItemReceive[i].ItemId is the item row i yields, in list order. So the row is identified by
    // ITEM ID (never a guessed index or label), selected through the tree list, and the click is
    // dispatched so the game opens its quantity/confirm dialog above -- which DriveTrade answers.
    private unsafe ExecutorStatus DriveShopExchangeItem(long now)
    {
        var addon = DialogueMenu.GetVisible("ShopExchangeItem");
        if (addon == null)
            return ExecutorStatus.InProgress;

        var list = FindFurnaceList(addon);
        if (list != null)
            DumpFurnaceList(list, now);

        // Match the row by the item it yields: AgentShop lists every row's receive item in order.
        var agent = AgentShop.Instance();
        var targetRow = -1;
        if (agent != null && agent->ItemReceive != null)
        {
            for (var i = 0; i < agent->ItemReceiveCount; i++)
            {
                var receiveId = agent->ItemReceive[i].ItemId;
                if (receiveId != 0 && _targets.Any(bare => RelicWeaponStages.ZenithFormFor(bare) == receiveId))
                {
                    targetRow = i;
                    break;
                }
            }
        }

        if (list != null && targetRow >= 0 && targetRow < list->GetItemCount())
        {
            list->SelectItem(targetRow, true);
            list->DispatchItemEvent(targetRow, AtkEventType.ListItemClick);
            DebugLog.Info($"Zenith trade: selected ShopExchangeItem row {targetRow} by item id.");
            return ExecutorStatus.InProgress;
        }

        // Fallbacks: a widget-level row/button walk (kept for clients whose list is not a tree
        // list), then a diagnostics dump.
        if (ClickFurnaceRow(addon, now))
            return ExecutorStatus.InProgress;
        if (ClickExchangeButton(addon, now))
            return ExecutorStatus.InProgress;
        DumpFurnaceNodes(addon, now);
        return ExecutorStatus.InProgress;
    }

    private static unsafe AtkComponentList* FindFurnaceList(AtkUnitBase* addon)
    {
        var uld = &addon->UldManager;
        if (uld->NodeList == null)
            return null;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || (int)node->Type < 1000)
                continue;
            var component = ((AtkComponentNode*)node)->Component;
            if (component == null)
                continue;
            var type = component->GetComponentType();
            if (type == ComponentType.List || type == ComponentType.TreeList)
                return (AtkComponentList*)component;
        }
        return null;
    }

    private unsafe void DumpFurnaceList(AtkComponentList* list, long now)
    {
        if (now - _lastRowDiag < DiagMs)
            return;
        _lastRowDiag = now;
        var count = list->GetItemCount();
        var rows = new List<string>();
        for (var i = 0; i < count && i < 24; i++)
            rows.Add($"[{i}]='{list->GetItemLabel(i)}'");
        DebugLog.Info($"Zenith trade (ShopExchangeItem rows={count}): {string.Join(", ", rows)}");
        Plugin.ChatGui.PrintError($"[Relicable] ShopExchangeItem rows={count}: {string.Join(", ", rows)}");
    }

    // The list rows are AtkComponentListItemRenderer (a button subclass). Its own ButtonTextNode
    // carries the row text on the CN client; match it against the Zenith form name, or fall back to
    // the literal "天极" tag that every Zenith form carries. Clicking selects the row (AgentShop then
    // reflects it in ItemReceive), which the caller turns into an exchange press.
    private unsafe bool ClickFurnaceRow(AtkUnitBase* addon, long now)
    {
        var uld = &addon->UldManager;
        if (uld->NodeList == null)
            return false;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || (int)node->Type < 1000)
                continue;
            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.ListItemRenderer)
                continue;
            var row = (AtkComponentListItemRenderer*)component;
            var rowButton = (AtkComponentButton*)row;
            if (rowButton->AtkComponentBase.OwnerNode == null)
                continue;
            var label = rowButton->ButtonTextNode != null ? rowButton->ButtonTextNode->NodeText.ToString() : string.Empty;
            if (string.IsNullOrEmpty(label))
                continue;
            var matches = _targets.Any(bare =>
            {
                var want = RelicWeaponStages.ZenithFormFor(bare);
                var wantName = want == 0 ? string.Empty : GameState.ItemName(want);
                return (wantName.Length > 0 && label.Contains(wantName, StringComparison.Ordinal))
                       || label.Contains("天极", StringComparison.Ordinal);
            });
            if (!matches)
                continue;
            rowButton->ClickAddonButton(addon);
            DebugLog.Info($"Zenith trade: clicked ShopExchangeItem row '{label}'.");
            return true;
        }
        return false;
    }

    // The exchange/confirm button of the CN item-exchange windows sits on component id 18 (the same
    // slot AddonShopExchangeItemDialog.ExchangeButton uses), so try that first; otherwise walk the
    // buttons and press the one labelled 兑换/交换/Exchange. Null-safe on every hop because the
    // component tree is still settling while the window animates in.
    private unsafe bool ClickExchangeButton(AtkUnitBase* addon, long now)
    {
        var byId = addon->GetComponentButtonById(18);
        if (byId != null && byId->AtkComponentBase.OwnerNode != null && byId->IsEnabled && byId->AtkResNode->IsVisible())
        {
            byId->ClickAddonButton(addon);
            return true;
        }

        var uld = &addon->UldManager;
        if (uld->NodeList == null)
            return false;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || (int)node->Type < 1000)
                continue;
            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.Button)
                continue;
            var button = (AtkComponentButton*)component;
            if (button->AtkComponentBase.OwnerNode == null || !button->IsEnabled)
                continue;
            var label = button->ButtonTextNode != null ? button->ButtonTextNode->NodeText.ToString() : string.Empty;
            if (string.IsNullOrEmpty(label))
                continue;
            if (!label.Contains("兑换", StringComparison.Ordinal)
                && !label.Contains("交换", StringComparison.Ordinal)
                && !label.Contains("Exchange", StringComparison.Ordinal))
                continue;
            button->ClickAddonButton(addon);
            DebugLog.Info($"Zenith trade: pressed ShopExchangeItem button '{label}'.");
            return true;
        }
        return false;
    }

    // The shop window on the CN client is not a plain AtkComponentList (FFXIVClientStructs has no
    // AddonShopExchangeItem), so when no list is found dump the whole node tree once: node ids and
    // each component's ComponentType. That is enough to tell which component drives the list.
    private unsafe void DumpFurnaceNodes(AtkUnitBase* addon, long now)
    {
        if (now - _lastDiag < DiagMs)
            return;
        _lastDiag = now;
        var uld = &addon->UldManager;
        if (uld->NodeList == null)
        {
            DebugLog.Warn("Zenith trade: ShopExchangeItem has no node list at all.");
            return;
        }

        var parts = new List<string>();
        for (var i = 0; i < uld->NodeListCount && i < 400; i++)
        {
            var node = uld->NodeList[i];
            if (node == null)
                continue;
            var typeValue = (int)node->Type;
            // Component nodes carry 1000 + ComponentType in AtkResNode.Type on the CN client, not
            // the NodeType.Component sentinel (10000), so anything >= 1000 is a component node.
            if (typeValue >= 1000)
            {
                var comp = ((AtkComponentNode*)node)->Component;
                var ct = comp == null ? -1 : (int)comp->GetComponentType();
                var extra = string.Empty;
                if (comp != null && comp->GetComponentType() == ComponentType.ListItemRenderer)
                {
                    var row = (AtkComponentListItemRenderer*)comp;
                    var rowButton = (AtkComponentButton*)row;
                    var rowText = rowButton->ButtonTextNode != null ? rowButton->ButtonTextNode->NodeText.ToString() : string.Empty;
                    extra = $" rowIdx={row->ListItemIndex} text='{rowText}'";
                }
                parts.Add($"{node->NodeId}:C{ct}(t{typeValue}){extra}");
            }
            else
            {
                parts.Add($"{node->NodeId}:{typeValue}");
            }
        }

        DebugLog.Warn($"Zenith trade: ShopExchangeItem nodes ({uld->NodeListCount}): {string.Join(", ", parts)}");

        // The row data behind a shop window lives in AtkValues, not in the widget tree. Dump the
        // populated entries so the layout (count / item ids / indices) can be read straight off
        // the log instead of guessing offsets.
        var vals = new List<string>();
        for (var i = 0; i < addon->AtkValuesCount && i < 600; i++)
        {
            var v = &addon->AtkValues[i];
            switch (v->Type)
            {
                case AtkValueType.Int when v->Int != 0:
                    vals.Add($"{i}=i{v->Int}");
                    break;
                case AtkValueType.UInt when v->UInt != 0:
                    vals.Add($"{i}=u{v->UInt}");
                    break;
                case AtkValueType.Bool when v->Bool:
                    vals.Add($"{i}=b");
                    break;
                case AtkValueType.Float when v->Float != 0:
                    vals.Add($"{i}=f{v->Float}");
                    break;
            }
        }
        DebugLog.Warn($"Zenith trade: ShopExchangeItem AtkValues({addon->AtkValuesCount}): {string.Join(" ", vals)}");

        var agent = AgentShop.Instance();
        var receiveIds = new List<string>();
        var costIds = new List<string>();
        if (agent != null)
        {
            if (agent->ItemReceive != null)
                for (var i = 0; i < agent->ItemReceiveCount && i < 40; i++)
                    receiveIds.Add($"{i}:{agent->ItemReceive[i].ItemId}");
            if (agent->ItemCost != null)
                for (var i = 0; i < agent->ItemCostCount && i < 60; i++)
                    costIds.Add($"{i}:{agent->ItemCost[i].ItemId}");
        }
        var agentInfo = agent == null
            ? "no AgentShop"
            : $"AgentShop: selected={agent->SelectedItemIndex} receiveCount={agent->ItemReceiveCount} " +
              $"costCount={agent->ItemCostCount} receive=[{string.Join(", ", receiveIds)}] cost=[{string.Join(", ", costIds)}]";
        DebugLog.Warn($"Zenith trade: {agentInfo}");

        // Also surface a compact copy in chat, and write the full dump beside the plugin config so
        // the exact widget tree can be read back without opening dalamud.log.
        var dumpPath = System.IO.Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "shop_dump.txt");
        try
        {
            System.IO.File.WriteAllText(dumpPath, string.Join(Environment.NewLine, new[]
            {
                $"addon=ShopExchangeItem nodes={uld->NodeListCount} atkValues={addon->AtkValuesCount}",
                $"nodes: {string.Join(", ", parts)}",
                $"atkValues: {string.Join(" ", vals)}",
                agentInfo,
            }));
        }
        catch (Exception ex)
        {
            DebugLog.Warn($"Zenith trade: could not write {dumpPath}: {ex.Message}");
        }
        Plugin.ChatGui.PrintError($"[Relicable] ShopExchangeItem nodes({uld->NodeListCount}): {string.Join(", ", parts.Take(80))}");
        Plugin.ChatGui.PrintError($"[Relicable] {agentInfo}");
        Plugin.ChatGui.PrintError($"[Relicable] full dump: {dumpPath}");
    }

    // Equip a Zenith-form relic that is held but not in the hands. True when it did an equip.
    private static bool EquipHeldZenith()
    {
        if (RelicWeaponStages.IsZenithWeapon(GameState.EquippedRelicItemId()))
            return false;
        if (GameState.TryFindHeldRelic(RelicWeaponStages.IsZenithWeapon, includeEquipped: false,
                out var c, out var s, out _))
        {
            GameState.TryEquipFromBag(c, s);
            return true;
        }
        return false;
    }

    private void CloseFurnaceUi()
    {
        DialogueMenu.FireClose("ShopExchangeItem");
        DialogueMenu.FireClose("ShopExchangeItemDialog");
        DialogueMenu.FireClose("ShopExchangeCurrency");
        DialogueMenu.FireClose("SelectString");
        DialogueMenu.FireClose("SelectIconString");
    }

    // Any of the furnace's modal windows still open. Equipment changes are refused while one is
    // up, so the Zenith equip has to wait for all of them to go away.
    private static bool FurnaceUiOpen()
        => DialogueMenu.IsOpen("ShopExchangeItem")
           || DialogueMenu.IsOpen("ShopExchangeItemDialog")
           || DialogueMenu.IsOpen("ShopExchangeCurrency")
           || DialogueMenu.IsOpen("ShopExchangeCurrencyDialog");

    public void Stop(ExecutionContext ctx)
    {
        _teleport.Stop(ctx);
        ctx.Navmesh.Stop();
        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Disable();
        // Aborted after unequipping and before the trade: the character is left bare-handed, which
        // would make the next Start read the wrong stage. Put a relic back in the hands.
        if (_unequipped && GameState.EquippedRelicItemId() == 0
            && GameState.TryFindRelicInBags(out var c, out var s))
            GameState.TryEquipFromBag(c, s);
    }
}
