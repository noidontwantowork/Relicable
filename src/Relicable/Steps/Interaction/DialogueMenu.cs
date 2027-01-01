using System;
using System.Collections.Generic;
using ECommons.Automation.UIInput;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using static ECommons.GenericHelpers;

namespace Relicable.Steps.Interaction;

// Helper for selecting an entry in the list-style dialogue addons that gate
// quest/leve/relic flows: SelectString (text list) and SelectIconString (icon +
// text list, used by levemetes and some relic NPCs). TextAdvance handles plain
// Talk and most Yes/No prompts; these list menus require an explicit choice,
// which is what this provides.
//
// Verified shape against current FFXIVClientStructs: addons are AtkUnitBase, and
// a list selection is a FireCallback with a single Int value equal to the entry
// index.
internal static unsafe class DialogueMenu
{
    public static bool IsOpen(string addonName) => GetVisible(addonName) != null;

    // Click "Yes" on a SelectYesno confirmation (e.g. "Open this treasure coffer?").
    // TextAdvance does not auto-confirm every Yes/No prompt, so callers that need a
    // specific confirmation use this. Returns false if no SelectYesno is open.
    //
    // SelectYesNo requires the callback fired with updateState = true; the plain
    // list-style FireCallback used for SelectString does NOT register the Yes click
    // (the box just stays open). 0 = Yes.
    public static bool ConfirmYes()
    {
        // Prefer ECommons' AddonMaster: it clicks the real Yes button (and can force-enable a
        // button the game left disabled), which is what Questionable/AutoDiscard use. The old raw
        // callback works for most prompts but left Jalzahn's turn-in confirmation sitting open.
        if (TryGetAddonMaster<AddonMaster.SelectYesno>("SelectYesno", out var master) && master.IsAddonReady)
        {
            master.Yes();
            return true;
        }

        var addon = GetVisible("SelectYesno");
        if (addon == null)
            return false;
        var values = stackalloc AtkValue[1];
        values[0].Type = AtkValueType.Int;
        values[0].Int = 0; // Yes
        addon->FireCallback(1, values, true);
        return true;
    }

    // The prompt text of the visible SelectYesno, for diagnostics (the list addons' text is
    // already logged, but a bare "SelectYesno open" tells us nothing about what was confirmed).
    public static string YesNoText()
    {
        if (TryGetAddonMaster<AddonMaster.SelectYesno>("SelectYesno", out var master) && master.IsAddonReady)
            return master.Text ?? string.Empty;
        return string.Empty;
    }

    // Click "OK" on a SelectOk notice dialog if visible. Returns true when clicked.
    public static bool ConfirmOk()
    {
        if (TryGetAddonMaster<AddonMaster.SelectOk>("SelectOk", out var master) && master.IsAddonReady)
        {
            master.Ok();
            return true;
        }
        var addon = GetVisible("SelectOk");
        if (addon == null)
            return false;
        var values = stackalloc AtkValue[1];
        values[0].Type = AtkValueType.Int;
        values[0].Int = 0;
        addon->FireCallback(1, values, true);
        return true;
    }

    // Click "Accept" on a JournalAccept quest offer window if visible & ready.
    public static bool AcceptQuest()
    {
        if (TryGetAddonMaster<AddonMaster.JournalAccept>("JournalAccept", out var accept) && accept.IsAddonReady)
        {
            accept.Accept();
            return true;
        }
        return false;
    }

    // Click "Decline" on an unsolicited JournalAccept quest offer window if visible & ready.
    public static bool DeclineQuest()
    {
        if (TryGetAddonMaster<AddonMaster.JournalAccept>("JournalAccept", out var accept) && accept.IsAddonReady)
        {
            accept.Decline();
            return true;
        }
        return false;
    }

    // Press "Complete" on the JournalResult window (the quest-completion prompt with 完成 / 取消).
    //
    // In the CN client a normal-item turn-in (the quenching oil, the unfinished relic, a material)
    // does NOT open the Request window: the conversation itself consumes the items and then raises
    // JournalResult. Nothing in Relicable pressed Complete, and TextAdvance's own quest-complete
    // auto-press was disabled (it fired too early and faked the quest out with the items still held),
    // so the run parked here forever. Returns true only when the click fired.
    public static bool ConfirmJournalResult()
    {
        var addon = GetVisible("JournalResult");
        if (addon == null)
            return false;

        // Press 完成. The typed AddonJournalResult field is preferred, but on the CN client it can
        // still be a component whose OwnerNode/IsEnabled is not ready on the first frame, and leaving
        // the prompt unclicked is the one thing we must never do -- the window is authoritative, so a
        // disabled/unready field falls through to the callback instead of bailing out.
        var state = "unread";
        try
        {
            var journal = (AddonJournalResult*)addon;
            var complete = journal->CompleteButton;
            var hasOwner = complete != null && complete->AtkComponentBase.OwnerNode != null;
            var enabled = hasOwner && complete->IsEnabled;
            var visible = complete != null && complete->AtkResNode != null && complete->AtkResNode->IsVisible();
            state = $"btn={(nint)complete} hasOwner={hasOwner} enabled={enabled} visible={visible}";
            if (complete != null && hasOwner && enabled && visible)
            {
                complete->ClickAddonButton(addon);
                Diagnostics.DebugLog.Info($"[rel diag] JournalResult Complete clicked ({state}).");
                return true;
            }
        }
        catch (Exception ex)
        {
            state = $"threw {ex.GetType().Name}";
        }

        var values = stackalloc AtkValue[1];
        values[0].Type = AtkValueType.Int;
        values[0].Int = 0;
        addon->FireCallback(1, values, true);
        Diagnostics.DebugLog.Info($"[rel diag] JournalResult Complete fired via callback ({state}).");
        return true;
    }

    // Click "Complete" on a JournalResult quest completion window if visible & ready.
    public static bool CompleteQuest()
    {
        if (TryGetAddonMaster<AddonMaster.JournalResult>("JournalResult", out var jr) && jr.IsAddonReady)
        {
            jr.Complete();
            return true;
        }
        return false;
    }

    // Fold full-width / half-width CN punctuation so quest titles and menu options match
    // regardless of whether the source used （） or (), “” or "", ： or :.
    public static string NormalizeText(string? s)
        => (s ?? string.Empty).Trim()
            .Replace('\u2019', '\'').Replace('\u2018', '\'')
            .Replace('\u201C', '"').Replace('\u201D', '"')
            .Replace('（', '(').Replace('）', ')')
            .Replace('：', ':')
            .Replace(" (", "(").Replace("( ", "(")
            .Replace(") ", ")");

    public static bool ContainsNormalized(string? haystack, string? needle)
    {
        var n = NormalizeText(needle);
        if (string.IsNullOrEmpty(n))
            return false;
        return NormalizeText(haystack).Contains(n, StringComparison.OrdinalIgnoreCase);
    }

    // Click "Hand Over" on the quest item-delivery window (the "Request" addon), the window a quest
    // turn-in opens to take items off you. TextAdvance carries the surrounding dialogue but does not
    // press this button, so before 1.5.8.9 the window simply sat there: the conversation ended, the
    // quest never advanced, and the run reported a turn-in that had not happened (see
    // StepData.AdvancesQuestFromSequence). Confirmed live on the sequence-14 hand-over -- the failure
    // log's captured addon chain read exactly "menus open -> Request;".
    //
    // Returns true only when the click actually fired. The enabled check is the safety property that
    // makes this callable on a timer: the game leaves Hand Over DISABLED until the requested items are
    // in the window's slots, so a turn-in we cannot satisfy (the item is not in the bags, or is still
    // equipped) clicks nothing rather than handing over the wrong thing. The button is looked up
    // through ECommons' verified AddonMaster.Request (component id 14) and null-checked first --
    // its own IsHandOverEnabled dereferences the button without one.
    public static bool HandOverRequest()
    {
        var addon = GetVisible("Request");
        if (addon == null)
            return false;

        // CN client: GetComponentButtonById(14) can resolve to a component whose OwnerNode is still
        // null (its IsEnabled then NREs), so the typed AddonRequest field is used instead -- it points
        // straight at the real Hand Over button (offset 0x290 in both the CN and global structs). Every
        // dereference is guarded and anything the addon throws is swallowed, so an uninitialised window
        // just retries next tick instead of breaking the rest of the frame's drive.
        try
        {
            var request = (AddonRequest*)addon;
            var button = request->HandOverButton;
            var hasOwner = button != null && button->AtkComponentBase.OwnerNode != null;
            var enabled = hasOwner && button->IsEnabled;
            Diagnostics.DebugLog.Info(
                $"[rel diag] HandOver: addon={(nint)addon} btn={(nint)button} hasOwner={hasOwner} enabled={enabled} entries={request->EntryCount}");
            if (button == null || button->AtkComponentBase.OwnerNode == null)
                return false;
            if (!button->IsEnabled || button->AtkResNode == null || !button->AtkResNode->IsVisible())
                return false;
            button->ClickAddonButton(addon);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Confirm the two-entry "是, 否" SelectString the CN client raises for a quest hand-over. The
    // hand-over itself is not the Request window on this client: the Request flashes up, then the
    // real confirmation is a SelectString, and leaving it unanswered is what let the window "flash
    // past" with the item still in the bags and the quest parked on the same sequence. Only fires
    // when the open list is exactly that two-entry sheet, so leve lists and job pickers are untouched.
    public static bool ConfirmSelectStringYes()
    {
        var addon = GetVisible("SelectString");
        if (addon == null || !IsYesNoConfirmOpen())
            return false;
        // Prefer AddonMaster's entry index (it resolves a label back to the real callback index);
        // fall back to firing index 0, which is "是" on that two-entry sheet.
        if (SelectByTextSafe("SelectString", "是"))
            return true;
        FireSelect(addon, 0);
        return true;
    }

    // True when the open SelectString is the CN two-entry "是, 否" confirmation sheet. Read the raw
    // string AtkValues (prompt included) rather than AddonMaster's Entries: on this client the
    // AddonMaster view can be empty while the sheet is already up, which made the old Count==2 check
    // silently bail and the prompt time out. Exact membership keeps leve lists and job pickers out.
    public static bool IsYesNoConfirmOpen()
    {
        if (GetVisible("SelectString") == null)
            return false;
        var labels = ListEntries("SelectString");
        var hasYes = false;
        var hasNo = false;
        foreach (var (_, label) in labels)
        {
            if (label == "是")
                hasYes = true;
            else if (label == "否")
                hasNo = true;
        }
        return hasYes && hasNo;
    }

    // Select the entry at zero-based index. Returns false if the addon is not
    // currently open, so callers can poll until it is.
    public static bool Select(string addonName, int index)
    {
        var addon = GetVisible(addonName);
        if (addon == null)
            return false;

        FireSelect(addon, index);
        return true;
    }

    // Select the entry whose label contains needle (case-insensitive). The entry
    // labels are read from the addon's AtkValues string entries, in order, and the
    // ordinal of the match is used as the callback index. Returns false if the
    // addon is not open or no entry matched.
    //
    // Caveat: this assumes the Nth string AtkValue corresponds to callback index N,
    // which holds for SelectString and the leve SelectIconString lists. If a future
    // addon interleaves non-entry strings, prefer Select(index) with a known index.
    // Raw-ordinal fallback: fire the callback with the STRING ordinal (including a leading prompt
    // line) rather than the AddonMaster entry index. Some CN list addons (Jalzahn's weapon picker)
    // ignore the entry-index callback; this is tried only after the normal pick fails to advance.
    public static bool SelectByTextRaw(string addonName, string needle)
        => SelectByText(addonName, needle);

    public static bool SelectByText(string addonName, string needle)
    {
        var addon = GetVisible(addonName);
        if (addon == null || string.IsNullOrEmpty(needle))
            return false;

        var ordinal = 0;
        for (var i = 0; i < addon->AtkValuesCount; i++)
        {
            ref var value = ref addon->AtkValues[i];
            if (!IsString(value.Type))
                continue;

            var label = value.String.ToString();
            if (!string.IsNullOrEmpty(label))
            {
                if (ContainsNormalized(label, needle))
                {
                    FireSelect(addon, ordinal);
                    return true;
                }
                ordinal++;
            }
        }
        return false;
    }

    // Select the entry whose label contains needle (case-insensitive) using ECommons' AddonMaster,
    // which reads the real list entries and fires the correct callback ENTRY INDEX. This avoids the
    // raw string-ordinal hazard of SelectByText: a leading prompt line (or any non-entry string
    // AtkValue) shifts the ordinal, and a SelectIconString's callback index does not map to the
    // string ordinal at all -- both documented misfires that BuyRelicBookExecutor was migrated off.
    // As a bonus AddonMaster.Entries excludes the prompt, so a needle can never match a header/prompt
    // line. Falls back to the ordinal SelectByText for any addon AddonMaster does not model or when it
    // is not ready. Returns true when an entry was selected.
    public static bool SelectByTextSafe(string addonName, string needle)
    {
        if (string.IsNullOrEmpty(needle))
            return false;

        if (addonName == "SelectString"
            && TryGetAddonMaster<AddonMaster.SelectString>("SelectString", out var s) && s.IsAddonReady)
        {
            foreach (var e in s.Entries)
                if (ContainsNormalized(e.Text, needle))
                {
                    e.Select();
                    return true;
                }
            return false;
        }

        if (addonName == "SelectIconString"
            && TryGetAddonMaster<AddonMaster.SelectIconString>("SelectIconString", out var ic) && ic.IsAddonReady)
        {
            foreach (var e in ic.Entries)
                if (ContainsNormalized(e.Text, needle))
                {
                    e.Select();
                    return true;
                }
            return false;
        }

        // The AddonMaster path did not match, so a SelectString/SelectIconString is open but not
        // ready yet. Report failure so the caller retries next tick: the ordinal SelectByText
        // fallback is exactly the misfire this method exists to avoid (a SelectIconString's
        // callback index does not map to the string ordinal at all).
        if (addonName is "SelectString" or "SelectIconString")
            return false;

        return SelectByText(addonName, needle);
    }

    // The addon's real SELECTABLE entry labels, in menu order. Read via AddonMaster, whose Entries
    // exclude the prompt/header line -- unlike the raw AtkValue string scan in ListEntries, where the
    // prompt is just another string and shifts every ordinal after it. Use this whenever the caller
    // needs to reason about the choices themselves (rank them, walk them in turn) rather than match a
    // single known word; pair it with SelectByTextSafe, which resolves a label back to the right
    // callback index. Empty when the addon is not open or not ready yet.
    public static List<string> EntryTexts(string addonName)
    {
        var result = new List<string>();
        if (addonName == "SelectString"
            && TryGetAddonMaster<AddonMaster.SelectString>("SelectString", out var s) && s.IsAddonReady)
        {
            foreach (var e in s.Entries)
                if (!string.IsNullOrWhiteSpace(e.Text))
                    result.Add(e.Text);
            return result;
        }
        if (addonName == "SelectIconString"
            && TryGetAddonMaster<AddonMaster.SelectIconString>("SelectIconString", out var ic) && ic.IsAddonReady)
        {
            foreach (var e in ic.Entries)
                if (!string.IsNullOrWhiteSpace(e.Text))
                    result.Add(e.Text);
            return result;
        }
        return result;
    }

    // Click "开始强化" on Jalzahn's RelicSphereUpgrade preview window -- the last step of an
    // Animus -> Novus enhancement, opened right after the weapon is picked on SelectString. It is
    // NOT a list addon: there is no callback index to fire, just two real buttons. Read from the
    // addon's ULD, whose node ids are language-neutral: 6 = 开始强化, 7 = 取消, 8 = 关闭.
    // Clicking the confirm node's own event is what a mouse does; the window closes itself once
    // the server accepts, and the Novus weapon is delivered into the bags.
    public static bool ConfirmSphereUpgrade()
    {
        var addon = GetVisible("RelicSphereUpgrade");
        if (addon == null)
            return false;
        var node = addon->GetComponentNodeById(6);
        var button = node == null ? null : node->GetAsAtkComponentButton();
        if (button == null || !button->IsEnabled || !button->AtkResNode->IsVisible())
            return false;
        button->ClickAddonButton(addon);
        return true;
    }

    // Select the first SelectString / SelectIconString entry whose REAL entry text matches, firing
    // that entry's own callback index. Prefer this over ListEntries()+ordinal arithmetic: the raw
    // string list starts with the prompt/header ("请选择武器"), which is NOT a selectable option; a
    // caller that counts it lands one entry too low and selects "取消" (Remon's mahatma attach did
    // exactly that and closed the menu). AddonMaster's Entries are the actual entries, prompt-free.
    public static bool SelectListEntry(Func<string, bool> predicate)
    {
        if (TryGetAddonMaster<AddonMaster.SelectString>("SelectString", out var s) && s.IsAddonReady)
        {
            foreach (var e in s.Entries)
                if (predicate(e.Text ?? string.Empty))
                {
                    e.Select();
                    return true;
                }
        }
        if (TryGetAddonMaster<AddonMaster.SelectIconString>("SelectIconString", out var ic) && ic.IsAddonReady)
        {
            foreach (var e in ic.Entries)
                if (predicate(e.Text ?? string.Empty))
                {
                    e.Select();
                    return true;
                }
        }
        return false;
    }

    // True when any REAL entry (prompt excluded) matches. Used to recognise a picker we must not
    // fall through blindly (e.g. Remon's zodiac-sign list, where only the "exchangeable" row is valid
    // and every row carries the word 圣魂).
    public static bool AnyListEntry(Func<string, bool> predicate)
    {
        if (TryGetAddonMaster<AddonMaster.SelectString>("SelectString", out var s) && s.IsAddonReady)
        {
            foreach (var e in s.Entries)
                if (predicate(e.Text ?? string.Empty))
                    return true;
        }
        if (TryGetAddonMaster<AddonMaster.SelectIconString>("SelectIconString", out var ic) && ic.IsAddonReady)
        {
            foreach (var e in ic.Entries)
                if (predicate(e.Text ?? string.Empty))
                    return true;
        }
        return false;
    }

    // Click through a plain Talk/subtitle box. Only while no selectable addon is on screen: a list
    // or confirm owns its own callback, and clicking Talk underneath one would dismiss the
    // conversation. Needed because a multi-page NPC speech (Jalzahn's after an enhancement) can
    // outlive a fixed stuck timer while TextAdvance is off, slow, or busy.
    public static bool ClickTalkIfIdle()
    {
        if (IsOpen("SelectString") || IsOpen("SelectIconString") || IsOpen("SelectYesno")
            || IsOpen("SelectOk") || IsOpen("Request") || IsOpen("RelicSphereUpgrade")
            || IsOpen("ContextIconMenu") || IsOpen("ContextMenu")
            || IsOpen("JournalAccept") || IsOpen("JournalResult"))
            return false;
        var addon = GetVisible("Talk");
        if (addon == null)
            return false;
        new AddonMaster.Talk(addon).Click();
        return true;
    }

    private static void FireSelect(AtkUnitBase* addon, int index)
    {
        var values = stackalloc AtkValue[1];
        values[0].Type = AtkValueType.Int;
        values[0].Int = index;
        // updateState = true: some list addons (e.g. Remon's "select a weapon" SelectString) ignore
        // a selection fired without the UI-state update and just stay open. Firing with true matches
        // a real mouse click and registers across all list addons, the same as SelectYesno's Yes.
        addon->FireCallback(1, values, true);
    }

    // Fire the "close" callback on a list addon (e.g. GuildLeve), matching
    // Battlevest's Callback.Fire(addon, close: true, -1).
    public static void FireClose(string addonName)
    {
        var addon = GetVisible(addonName);
        if (addon == null)
            return;
        var values = stackalloc AtkValue[1];
        values[0].Type = AtkValueType.Int;
        values[0].Int = -1;
        addon->FireCallback(1, values, true);
    }

    private static bool IsString(AtkValueType type)
        => type is AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString;

    // List the menu's string entries with their selection ordinals, so a caller
    // can see what is offered (e.g. which leves a levemete is currently showing).
    public static List<(int Index, string Label)> ListEntries(string addonName)
    {
        var result = new List<(int, string)>();
        var addon = GetVisible(addonName);
        if (addon == null)
            return result;

        var ordinal = 0;
        for (var i = 0; i < addon->AtkValuesCount; i++)
        {
            ref var value = ref addon->AtkValues[i];
            if (!IsString(value.Type))
                continue;
            var label = value.String.ToString();
            if (!string.IsNullOrEmpty(label))
            {
                result.Add((ordinal, label));
                ordinal++;
            }
        }
        return result;
    }

    // Candidate list/shop/dialog addons an NPC interaction can open. Used to report which
    // menu is actually up when a selection is not being picked up, and to avoid
    // re-interacting (which would toggle an open menu shut).
    private static readonly string[] MenuAddons =
    {
        "SelectString", "SelectIconString", "SelectYesno", "SelectOk",
        "ShopExchangeCurrency", "ShopExchangeItem", "Shop", "InclusionShop",
        "ShopCardDialog", "FreeShop", "Talk", "JournalAccept", "JournalResult",
        "Request", "ContextIconMenu", "ContextMenu",
        // Jalzahn's enhancement preview (Animus -> Novus): a real button window, not a list. It
        // opens after the weapon is picked on SelectString and nothing else advances it.
        "RelicSphereUpgrade",
    };

    // True if any known menu/dialog/shop addon is currently visible.
    public static bool AnyOpen()
    {
        foreach (var n in MenuAddons)
            if (IsOpen(n))
                return true;
        return false;
    }

    // A compact signature of the currently-open menus (addon names + list-entry labels),
    // so a caller can log each DISTINCT menu once as an NPC flow advances through submenus,
    // instead of only logging the first menu. Empty when nothing is open.
    public static string OpenSignature()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var n in MenuAddons)
        {
            if (!IsOpen(n))
                continue;
            sb.Append(n).Append(';');
            if (n is "SelectString" or "SelectIconString")
                foreach (var e in ListEntries(n))
                    sb.Append(e.Label).Append('|');
            else if (n == "SelectYesno")
                sb.Append(YesNoText()).Append('|');
        }
        return sb.ToString();
    }

    // Log which menu addons are currently visible, with list entries for the selection
    // lists, to identify the addon and labels an NPC uses when a pick is not registering.
    public static void LogOpenMenus(string context)
    {
        var any = false;
        foreach (var n in MenuAddons)
        {
            if (!IsOpen(n))
                continue;
            any = true;
            if (n is "SelectString" or "SelectIconString")
            {
                var entries = ListEntries(n);
                var joined = entries.Count > 0
                    ? string.Join(" | ", entries.ConvertAll(e => e.Index + ":" + e.Label))
                    : "(no string entries)";
                Plugin.Log.Information($"Relicable: [{context}] '{n}' -> {joined}");
            }
            else if (n == "SelectYesno")
            {
                Plugin.Log.Information($"Relicable: [{context}] 'SelectYesno' -> '{YesNoText()}'");
            }
            else if (n == "Request")
            {
                var addon = GetVisible("Request");
                var parts = new List<string>();
                if (addon != null)
                {
                    for (var i = 0; i < addon->AtkValuesCount; i++)
                    {
                        ref var v = ref addon->AtkValues[i];
                        if (IsString(v.Type))
                        {
                            var s = v.String.ToString();
                            if (!string.IsNullOrEmpty(s))
                                parts.Add(s);
                        }
                    }
                }
                Plugin.Log.Information($"Relicable: [{context}] 'Request' -> " +
                                       (parts.Count == 0 ? "(no string values)" : string.Join(" | ", parts)));
            }
            else
            {
                Plugin.Log.Information($"Relicable: [{context}] '{n}' open");
            }
        }
        if (!any)
            Plugin.Log.Information($"Relicable: [{context}] no known menu addon visible");
    }

    internal static AtkUnitBase* GetVisible(string addonName)
    {
        // GetAddonByName returns a readonly AtkUnitBasePtr wrapper; take its raw
        // Address to reach the FFXIVClientStructs AtkUnitBase.
        var ptr = Plugin.GameGui.GetAddonByName(addonName, 1);
        if (ptr.IsNull)
            return null;
        var addon = (AtkUnitBase*)ptr.Address;
        return addon->IsVisible ? addon : null;
    }
}
