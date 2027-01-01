using System;
using ECommons.Automation;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Relicable.Diagnostics;
using static ECommons.GenericHelpers;

namespace Relicable.Steps.Interaction;

// Universal, TextAdvance-independent driver for quest item delivery (Request), item pickers
// (ContextIconMenu / ContextMenu), confirmations (SelectYesno / SelectOk), and quest accept /
// complete windows (JournalAccept / JournalResult).
//
// Why this exists: FFXIV only auto-fills KEY ITEMS into the Request addon. Normal items -- Stage 1
// class weapons, Alumina Salts, Quenching Oil, unequipped unfinished relics, and ALL Zodiac Braves
// vendor/seals/poetics/HQ-crafted items -- open Request with empty slots and the Hand Over button
// disabled. Clicking each unfilled slot via Callback.Fire(request, true, 2, slot, 0, 0) either
// fills the single matching stack directly or pops ContextIconMenu / ContextMenu to choose the
// item; selecting the entry fills the slot and enables Hand Over.
internal sealed unsafe class RequestHandOverDriver
{
    private const long ActionThrottleMs = 260;

    private bool _requestWasOpen;
    private int _nextSlot;
    private int _lastFilledCount;
    private int _fillPassesWithoutProgress;
    private bool _sawRequestThisConversation;
    private long _lastActionAt;

    public bool SawRequest => _sawRequestThisConversation;

    // True when Request is open, Hand Over is disabled, and we have cycled all slots multiple times
    // without Hand Over enabling or new slots filling (i.e. at least one requested item is missing).
    public bool AppearsMissingItems => _fillPassesWithoutProgress >= 4;

    public void Reset()
    {
        _requestWasOpen = false;
        _nextSlot = 0;
        _lastFilledCount = 0;
        _fillPassesWithoutProgress = 0;
        _sawRequestThisConversation = false;
        _lastActionAt = 0;
    }

    // JournalAccept is intentionally excluded by default: a turn-in step (allowAccept == false)
    // can be followed immediately by the NPC offering the next quest in the chain, and treating
    // JournalAccept as an active turn-in window would reset NpcInteractor's timeout forever.
    public static bool IsTurnInWindowOpen(bool includeAccept = false)
        => DialogueMenu.IsOpen("Request")
           || DialogueMenu.IsOpen("ContextIconMenu")
           || DialogueMenu.IsOpen("ContextMenu")
           || DialogueMenu.IsOpen("JournalResult")
           || (includeAccept && DialogueMenu.IsOpen("JournalAccept"));

    // Drive one tick of the turn-in / accept / confirm windows.
    // Returns true whenever any handled window is currently visible (so the caller knows the
    // interaction is still in progress even if throttled this frame).
    public bool Tick(
        string logLabel,
        bool allowAccept = false,
        bool allowComplete = true,
        bool allowYesNo = true,
        bool preferHq = false,
        uint handInItemId = 0)
    {
        var requestOpen = TryGetAddonMaster<AddonMaster.Request>("Request", out var reqMaster) && reqMaster.IsAddonReady;
        if (!requestOpen)
        {
            _requestWasOpen = false;
            _nextSlot = 0;
            _lastFilledCount = 0;
            _fillPassesWithoutProgress = 0;
        }
        else if (!_requestWasOpen)
        {
            _requestWasOpen = true;
            _sawRequestThisConversation = true;
            _nextSlot = 0;
            _lastFilledCount = 0;
            _fillPassesWithoutProgress = 0;
        }

        var now = Environment.TickCount64;
        var throttled = now - _lastActionAt < ActionThrottleMs;

        // 0. ContextIconMenu: item icon picker popped by Request when a slot has candidate item(s).
        if (requestOpen
            && TryGetAddonByName<AddonContextIconMenu>("ContextIconMenu", out var ctxIcon)
            && IsAddonReady(&ctxIcon->AtkUnitBase) && ctxIcon->AtkUnitBase.IsVisible)
        {
            if (!throttled)
            {
                _lastActionAt = now;
                _fillPassesWithoutProgress = 0;
                var chosenIdx = PickContextIconMenuIndex(ctxIcon, preferHq, out var matchedPreference);
                Callback.Fire(&ctxIcon->AtkUnitBase, true, 0, chosenIdx, 1021003u, 0u, 0);
                DebugLog.Verbose($"{logLabel}: selected ContextIconMenu entry {chosenIdx} " +
                                 $"(preferHq={preferHq}, matched={matchedPreference}).");
            }
            return true;
        }

        // 1. ContextMenu: text picker popped when multiple stacks (e.g. NQ + HQ) match a Request slot.
        if (requestOpen
            && TryGetAddonMaster<AddonMaster.ContextMenu>("ContextMenu", out var cm)
            && cm.IsAddonReady)
        {
            if (!throttled)
            {
                AddonMaster.ContextMenu.Entry? chosen = null;
                foreach (var e in cm.Entries)
                {
                    if (!e.IsNativeEntry || !e.Enabled)
                        continue;
                    var isHq = (e.Text ?? string.Empty).Contains('\uE03C')
                               || (e.Text ?? string.Empty).Contains("HQ", StringComparison.OrdinalIgnoreCase);
                    if (preferHq && isHq) { chosen = e; break; }
                    if (!preferHq && !isHq) { chosen = e; break; }
                    chosen ??= e;
                }
                if (chosen.HasValue && chosen.Value.Select())
                {
                    _lastActionAt = now;
                    _fillPassesWithoutProgress = 0;
                    DebugLog.Verbose($"{logLabel}: selected '{chosen.Value.Text}' from ContextMenu.");
                }
            }
            return true;
        }

        // 2. SelectYesno: HQ handover confirmation ("是否确定交纳高品质道具") or turn-in confirm.
        if (allowYesNo && DialogueMenu.IsOpen("SelectYesno"))
        {
            if (!throttled && DialogueMenu.ConfirmYes())
            {
                _lastActionAt = now;
                _fillPassesWithoutProgress = 0;
                DebugLog.Info($"{logLabel}: confirmed SelectYesno ('{DialogueMenu.YesNoText()}').");
            }
            return true;
        }

        // 2b. CN client: after the Request window the game raises a two-entry "是 / 否" SelectString
        // confirmation. Leaving it unanswered made the Request flash past with the item still held
        // and the quest parked on the same sequence. Only recognised when that exact sheet is up.
        if (allowYesNo && _sawRequestThisConversation && DialogueMenu.IsYesNoConfirmOpen())
        {
            if (!throttled && DialogueMenu.ConfirmSelectStringYes())
            {
                _lastActionAt = now;
                _fillPassesWithoutProgress = 0;
                DebugLog.Info($"{logLabel}: confirmed CN SelectString '是' hand-over confirmation.");
            }
            return true;
        }

        // 3. SelectOk: informational confirm dialog.
        if (DialogueMenu.IsOpen("SelectOk"))
        {
            if (!throttled && DialogueMenu.ConfirmOk())
            {
                _lastActionAt = now;
                DebugLog.Verbose($"{logLabel}: confirmed SelectOk.");
            }
            return true;
        }

        // 4. Request: auto-fill unfilled slots, then press Hand Over once enabled.
        if (requestOpen)
        {
            if (!throttled)
            {
                _lastActionAt = now;
                // CN client: normal-item hand-overs are not auto-filled into InventoryType.HandIn,
                // so push the demanded stack in from the bags before testing the button.
                if (handInItemId != 0 && !(reqMaster!.HandOverButton != null && reqMaster.IsHandOverEnabled))
                {
                    if (GameState.FillHandInFromBags(handInItemId))
                        DebugLog.Info($"{logLabel}: moved demanded item {handInItemId} into HandIn.");
                    requestOpen = TryGetAddonMaster<AddonMaster.Request>("Request", out reqMaster) && reqMaster.IsAddonReady;
                }
                if (requestOpen && reqMaster!.HandOverButton != null && reqMaster.IsHandOverEnabled
                    && DialogueMenu.HandOverRequest())
                {
                    _fillPassesWithoutProgress = 0;
                    DebugLog.Info($"{logLabel}: clicked 递交 (Hand Over) on Request.");
                }
                else if (TryGetAddonByName<AddonRequest>("Request", out var reqTyped)
                         && IsAddonReady(&reqTyped->AtkUnitBase))
                {
                    var slotCount = Math.Clamp(reqTyped->EntryCount, 1, 5);
                    var filledCount = CountFilledSlots(reqTyped, slotCount);
                    if (filledCount > _lastFilledCount)
                    {
                        _lastFilledCount = filledCount;
                        _fillPassesWithoutProgress = 0;
                    }

                    var slot = FindNextUnfilledSlot(reqTyped, slotCount);
                    if (slot < 0)
                    {
                        // All slots read as filled; wait for Hand Over to enable rather than
                        // re-clicking a filled slot (which can clear or reopen the picker).
                        _fillPassesWithoutProgress++;
                    }
                    else
                    {
                        Callback.Fire(&reqTyped->AtkUnitBase, true, 2, slot, 0, 0);
                        DebugLog.Verbose($"{logLabel}: requesting item fill for Request slot {slot + 1}/{slotCount} (filled={filledCount}).");
                        _nextSlot = (slot + 1) % slotCount;
                        if (_nextSlot == 0)
                            _fillPassesWithoutProgress++;
                    }
                }
            }
            return true;
        }

        // 5. JournalResult: quest completion reward confirmation. ConfirmJournalResult prefers the
        // typed Complete button but always falls back to firing the callback, so the CN prompt never
        // sits unconfirmed on a frame where the button field is not ready yet.
        if (allowComplete && DialogueMenu.IsOpen("JournalResult"))
        {
            if (!throttled && DialogueMenu.ConfirmJournalResult())
            {
                _lastActionAt = now;
                DebugLog.Info($"{logLabel}: clicked 完成 on JournalResult.");
            }
            return true;
        }

        // 6. JournalAccept: quest accept offer window.
        if (DialogueMenu.IsOpen("JournalAccept"))
        {
            if (allowAccept)
            {
                if (!throttled && DialogueMenu.AcceptQuest())
                {
                    _lastActionAt = now;
                    DebugLog.Info($"{logLabel}: clicked 接受 on JournalAccept.");
                }
                return true;
            }

            // Unsolicited quest offer popped during a turn-in step: decline it so the
            // conversation closes cleanly instead of deadlocking.
            if (!throttled && DialogueMenu.DeclineQuest())
            {
                _lastActionAt = now;
                DebugLog.Info($"{logLabel}: declined unsolicited JournalAccept during turn-in.");
            }
            return false;
        }

        return false;
    }

    // Inspect ContextIconMenu's list entries for HQ indicators (IconSubFolder.HighQuality on an
    // icon component, or '\uE03C' / "HQ" in entry text) and select the first entry matching preferHq.
    // Falls back to index 0 when the list cannot be inspected or no entry matches the preference.
    private static int PickContextIconMenuIndex(AddonContextIconMenu* ctxIcon, bool preferHq, out bool matchedPreference)
    {
        matchedPreference = false;
        var list = ctxIcon->AtkComponentList240;
        if (list == null || list->ListLength <= 0 || list->ItemRendererList == null)
            return 0;

        var count = Math.Min(list->ListLength, 32);
        var fallback = -1;
        for (var i = 0; i < count; i++)
        {
            var renderer = list->ItemRendererList[i].AtkComponentListItemRenderer;
            if (renderer == null || !renderer->AtkComponentButton.IsEnabled)
                continue;
            if (fallback < 0)
                fallback = i;

            var isHq = IsRendererHq(renderer);
            if (isHq == preferHq)
            {
                matchedPreference = true;
                return i;
            }
        }
        return fallback >= 0 ? fallback : 0;
    }

    private static bool IsRendererHq(AtkComponentListItemRenderer* renderer)
    {
        var btnText = renderer->AtkComponentButton.ButtonTextNode;
        if (btnText != null)
        {
            var t = btnText->NodeText.ToString();
            if (t.Contains('\uE03C') || t.Contains("HQ", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        ref var uld = ref renderer->AtkComponentButton.AtkComponentBase.UldManager;
        if (uld.NodeList == null)
            return false;

        for (var i = 0; i < uld.NodeListCount; i++)
        {
            var node = uld.NodeList[i];
            if (node == null || !node->IsVisible())
                continue;

            if (node->Type == NodeType.Text)
            {
                var t = ((AtkTextNode*)node)->NodeText.ToString();
                if (t.Contains('\uE03C') || t.Contains("HQ", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if ((int)node->Type >= 1000)
            {
                var compNode = node->GetAsAtkComponentNode();
                var icon = compNode != null ? compNode->GetAsAtkComponentIcon() : null;
                if (icon != null && icon->IconSubFolder == IconSubFolder.HighQuality)
                    return true;
            }
        }
        return false;
    }

    // Pick the next slot in [0..slotCount-1] that does not yet have a submitted item icon.
    // Returns -1 when every slot already reads as filled.
    private int FindNextUnfilledSlot(AddonRequest* req, int slotCount)
    {
        for (var offset = 0; offset < slotCount; offset++)
        {
            var idx = (_nextSlot + offset) % slotCount;
            if (!IsSlotFilled(req, idx))
                return idx;
        }
        return -1;
    }

    private static int CountFilledSlots(AddonRequest* req, int slotCount)
    {
        var count = 0;
        for (var i = 0; i < slotCount; i++)
            if (IsSlotFilled(req, i))
                count++;
        return count;
    }

    // In AddonRequest, AtkComponentDragDrop250..270 are the primary 5 hand-over slots (and
    // 2B0..2D0 are the secondary row/group). A filled slot has a DragDrop with a loaded icon.
    private static bool IsSlotFilled(AddonRequest* req, int slot)
        => IsDragDropFilled(GetDragDrop(req, slot, secondary: false))
           || IsDragDropFilled(GetDragDrop(req, slot, secondary: true));

    private static AtkComponentDragDrop* GetDragDrop(AddonRequest* req, int slot, bool secondary)
        => (secondary, slot) switch
        {
            (false, 0) => req->AtkComponentDragDrop250,
            (false, 1) => req->AtkComponentDragDrop258,
            (false, 2) => req->AtkComponentDragDrop260,
            (false, 3) => req->AtkComponentDragDrop268,
            (false, 4) => req->AtkComponentDragDrop270,
            (true, 0) => req->AtkComponentDragDrop2B0,
            (true, 1) => req->AtkComponentDragDrop2B8,
            (true, 2) => req->AtkComponentDragDrop2C0,
            (true, 3) => req->AtkComponentDragDrop2C8,
            (true, 4) => req->AtkComponentDragDrop2D0,
            _ => null,
        };

    private static bool IsDragDropFilled(AtkComponentDragDrop* dd)
    {
        if (dd == null || dd->AtkComponentIcon == null)
            return false;
        var icon = dd->AtkComponentIcon;
        return icon->IconId != 0
               || (icon->IconImage != null && icon->IconImage->AtkResNode.IsVisible() && icon->IsIconLoaded());
    }
}
