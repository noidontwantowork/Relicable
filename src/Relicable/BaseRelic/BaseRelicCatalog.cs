using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel.Sheets;
using Relicable.Model;

namespace Relicable.BaseRelic;

// Resolves the base-relic content's CN names to game ids via Lumina, once,
// cached. Mirrors MateriaCatalog: build a name -> row-id map from the relevant sheet
// and look each referenced name up, so nothing is hardcoded to a numeric id.
//
// Two sheets are used:
//   Item       -> normal inventory items (materia, weapons, crafting mats, vendor
//                 consumables, trial drops, the relic rewards).
//   EventItem  -> key items (the Amdapor Glyph lives in the Key Items container).
//
// Name matching is case-insensitive and apostrophe-insensitive (the sheets and the
// wiki can disagree on U+0027 vs U+2019), so "Wildling's Cesti" matches regardless of
// which apostrophe glyph each side uses. Names that resolve in neither sheet are
// recorded in UnresolvedNames and surface as Unknown in the report rather than
// throwing -- the same fail-safe posture the rest of the data layer takes.
public static class BaseRelicCatalog
{
    private static readonly Dictionary<string, uint> ItemIdByName = new();
    private static readonly Dictionary<string, uint> KeyItemIdByName = new();
    // 国服 EventItem 里同一个关键物品名可能对应多行（不同任务实例），保留全部候选，
    // 让「是否持有」检查不会因为选错行而漏判。
    private static readonly Dictionary<string, List<uint>> KeyItemIdsByName = new();
    private static readonly Dictionary<string, uint> QuestIdByName = new();
    // Case-insensitive: the ContentFinderCondition Name field stores duty titles with a
    // lowercase leading article ("the Bowl of Embers (Hard)"), but the objective tables use
    // the displayed "The ...". A case-sensitive map silently failed to resolve the trials, so
    // they were never generated and the run halted mid-quest with "no objective remains".
    private static readonly Dictionary<string, uint> DutyIdByName = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, uint> DutyTerritoryByName = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, uint> DutyContentByName = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<uint> RelicQuestRowIds = new();
    // CN EventItem enumeration can omit these old quest key items at plugin load (only a small
    // subset is visible), so keep their row ids as a fallback. Row ids are language-independent
    // and shared by every job; the first row is canonical, all rows count for possession.
    private static readonly Dictionary<string, uint[]> KeyItemIdFallbacks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["无限城的石板"] = new uint[] { 2001006, 2001007, 2001008, 2001009, 2001010, 2001011, 2001012, 2001013, 2001014, 2001453 },
        ["伊弗利特之火"] = new uint[] { 2001024, 2001025, 2001026, 2001027, 2001028, 2001029, 2001030, 2001031, 2001032, 2001455 },
        ["迦楼罗之风"] = new uint[] { 2001033, 2001034, 2001035, 2001036, 2001037, 2001038, 2001039, 2001040, 2001041, 2001456 },
        ["泰坦之土"] = new uint[] { 2001042, 2001043, 2001044, 2001045, 2001046, 2001047, 2001048, 2001049, 2001050, 2001457 },
    };

    private static readonly List<string> Unresolved = new();
    private static IReadOnlyList<uint> _materialIds = Array.Empty<uint>();
    private static bool _resolved;
    private static long _lastResolveAttemptTicks;

    // Item-sheet id for a referenced name, or 0 if unresolved.
    public static uint ItemId(string name)
    {
        Ensure();
        return ItemIdByName.TryGetValue(Key(name), out var id) ? id : 0u;
    }

    // EventItem-sheet (key item) ids for a referenced name. The first match is the
    // canonical id; all matches are returned so a multi-row CN key item still counts.
    public static IReadOnlyList<uint> KeyItemIds(string name)
    {
        Ensure();
        return KeyItemIdsByName.TryGetValue(Key(name), out var ids) ? ids : Array.Empty<uint>();
    }

    // EventItem-sheet (key item) id for a referenced name, or 0 if unresolved.
    public static uint KeyItemId(string name)
    {
        Ensure();
        return KeyItemIdByName.TryGetValue(Key(name), out var id) ? id : 0u;
    }

    // Quest-sheet row id for a quest title, or 0 if unresolved. Pass the full row id to
    // QuestManager.IsQuestComplete / GetQuestSequence; they mask it to a ushort.
    public static uint QuestId(string questName)
    {
        Ensure();
        return QuestIdByName.TryGetValue(Key(questName), out var id) ? id : 0u;
    }

    // InstanceContent row id for a duty (ContentFinderCondition) name, or 0 if
    // unresolved. Pass it to GameState.IsDutyUnlocked / IsDutyCompleted.
    public static uint DutyInstanceContentId(string dutyName)
    {
        Ensure();
        return DutyIdByName.TryGetValue(Key(dutyName), out var id) ? id : 0u;
    }

    // TerritoryType row id for a duty (ContentFinderCondition) name, or 0 if unresolved.
    // Used as the EnterDuty step's TerritoryType so AutoDuty can queue the trial.
    public static uint DutyTerritoryId(string dutyName)
    {
        Ensure();
        return DutyTerritoryByName.TryGetValue(Key(dutyName), out var t) ? t : 0u;
    }

    // InstanceContent row id for ANY duty (ContentFinderCondition) name (built for all rows,
    // not only quest-referenced ones), or 0. Used for the one-time-duty completion guard on
    // the Hydra battle, whose name is not among the quest-referenced duty names.
    public static uint DutyContentIdAny(string dutyName)
    {
        Ensure();
        return DutyContentByName.TryGetValue(Key(dutyName), out var id) ? id : 0u;
    }

    // Every base-relic quest row id (all "复苏的上古武器 ..." rows). Used to detect an
    // active relic quest without depending on an exact per-job title match.
    public static IReadOnlyList<uint> RelicQuestRowIdList()
    {
        Ensure();
        return RelicQuestRowIds;
    }

    // Every resolved material item id (the meld materia, crafting ingredients, and
    // shared consumables across all jobs). Used to scan retainers and bags.
    public static IReadOnlyCollection<uint> AllMaterialItemIds()
    {
        Ensure();
        return _materialIds;
    }

    // Names that could not be resolved in either sheet (diagnostics; verify in-game).
    public static IReadOnlyList<string> UnresolvedNames()
    {
        Ensure();
        return Unresolved;
    }

    // Canonicalize a name for matching: trim, and fold the two typographic single
    // quotes (U+2019, U+2018) to the ASCII apostrophe so the wiki and the sheet agree.
    private static string Key(string s)
        => (s ?? string.Empty).Trim()
            .Replace('\u2019', '\'').Replace('\u2018', '\'')
            .Replace('（', '(').Replace('）', ')')
            .Replace('：', ':')
            .Replace(" (", "(").Replace("( ", "(")
            .Replace(") ", ")");

    private static void Ensure()
    {
        if (_resolved)
            return;

        // Do NOT latch before the work. This catalog is built on plugin load, and the Quest /
        // EventItem sheets can still be empty at that moment; latching made those names stay
        // "unresolved" for the entire session (observed on CN as 4 key items + all 10 relic
        // quest titles). Retry with a throttle, like RelicWeaponStages/MateriaCatalog.
        var now = Environment.TickCount64;
        if (now - _lastResolveAttemptTicks < 3000)
            return;
        _lastResolveAttemptTicks = now;
        Unresolved.Clear();
        RelicQuestRowIds.Clear();
        KeyItemIdsByName.Clear();

        try
        {
            // ---- Build sheet name -> id maps once ----
            var items = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in Plugin.DataManager.GetExcelSheet<Item>())
            {
                var n = Key(item.Name.ExtractText());
                if (!string.IsNullOrEmpty(n) && !items.ContainsKey(n))
                    items[n] = item.RowId;
            }

            var keyItems = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (var ev in Plugin.DataManager.GetExcelSheet<EventItem>())
            {
                var n = Key(ev.Name.ExtractText());
                if (string.IsNullOrEmpty(n))
                    continue;
                if (!keyItems.ContainsKey(n))
                    keyItems[n] = ev.RowId;
                if (!KeyItemIdsByName.TryGetValue(n, out var list))
                    KeyItemIdsByName[n] = list = new List<uint>();
                list.Add(ev.RowId);
            }

            var quests = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (var q in Plugin.DataManager.GetExcelSheet<Quest>())
            {
                var n = Key(q.Name.ExtractText());
                if (string.IsNullOrEmpty(n))
                    continue;
                if (!quests.ContainsKey(n))
                    quests[n] = q.RowId;
                // Collect every base-relic quest row ("复苏的上古武器 ..."). There is one
                // per job; gathering them by prefix makes active-quest detection robust
                // whether or not the sheet name carries the per-job weapon suffix.
                if (q.RowId != 0 && n.StartsWith("复苏的上古武器", StringComparison.OrdinalIgnoreCase))
                    RelicQuestRowIds.Add(q.RowId);
            }

            // ---- Resolve every referenced item name ----
            foreach (var name in ReferencedItemNames())
            {
                var k = Key(name);
                if (ItemIdByName.ContainsKey(k) || KeyItemIdByName.ContainsKey(k))
                    continue;
                if (items.TryGetValue(k, out var iid))
                    ItemIdByName[k] = iid;
                else if (keyItems.TryGetValue(k, out var kid))
                    KeyItemIdByName[k] = kid;
                else if (KeyItemIdFallbacks.TryGetValue(k, out var fallbackIds))
                {
                    KeyItemIdByName[k] = fallbackIds[0];
                    KeyItemIdsByName[k] = fallbackIds.ToList();
                }
                else
                    Unresolved.Add(name);
            }

            // ---- Resolve every referenced quest name ----
            foreach (var name in ReferencedQuestNames())
            {
                var k = Key(name);
                if (QuestIdByName.ContainsKey(k))
                    continue;
                if (quests.TryGetValue(k, out var qid))
                    QuestIdByName[k] = qid;
                else
                    Unresolved.Add($"(quest) {name}");
            }

            // ---- Resolve referenced duty names -> InstanceContent id ----
            // ContentFinderCondition.Content references the InstanceContent for a duty
            // (the same RowRef shape DutyInfo.cs reads for ContentType/TerritoryType).
            var duties = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (var cfc in Plugin.DataManager.GetExcelSheet<ContentFinderCondition>())
            {
                var n = Key(cfc.Name.ExtractText());
                if (string.IsNullOrEmpty(n))
                    continue;
                var content = cfc.Content.RowId;
                if (content != 0 && !duties.ContainsKey(n))
                    duties[n] = content;
                // TerritoryType for any duty name, so the trial objectives can be queued
                // by AutoDuty (the EnterDuty step uses TerritoryType). Built for all rows.
                if (!DutyTerritoryByName.ContainsKey(n))
                    DutyTerritoryByName[n] = cfc.TerritoryType.RowId;
                // InstanceContent id for any duty name, so a one-time quest duty (the Hydra)
                // can be checked for completion even though it is not a quest-referenced name.
                if (content != 0 && !DutyContentByName.ContainsKey(n))
                    DutyContentByName[n] = content;
            }
            foreach (var name in ReferencedDutyNames())
            {
                var k = Key(name);
                if (DutyIdByName.ContainsKey(k))
                    continue;
                if (duties.TryGetValue(k, out var did))
                    DutyIdByName[k] = did;
                else
                    Unresolved.Add($"(duty) {name}");
            }

            // ---- Cache the material id set for retainer/bag scans ----
            var matIds = new HashSet<uint>();
            foreach (var job in RelicJobs.All)
                foreach (var m in BaseRelicData.MaterialsFor(job))
                {
                    var id = ItemId(m.ItemName);
                    if (id != 0)
                        matIds.Add(id);
                }
            _materialIds = matIds.ToList();

            if (Unresolved.Count > 0)
                Plugin.Log.Warning($"Relicable: base-relic catalog has {Unresolved.Count} unresolved name(s): {string.Join(", ", Unresolved)} (itemMap={items.Count}, keyMap={keyItems.Count}, questMap={quests.Count})");

            // Latch only once the sheets that can lag at plugin load have produced entries.
            if (QuestIdByName.Count > 0 && KeyItemIdByName.Count > 0 && ItemIdByName.Count > 0)
                _resolved = true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"Relicable: base-relic catalog resolution failed: {ex.Message}");
        }
    }

    // Distinct item names referenced anywhere in the base-relic content.
    private static IEnumerable<string> ReferencedItemNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var job in RelicJobs.All)
        {
            var data = BaseRelicData.For(job);
            if (data == null)
                continue;
            Add(names, data.ClassWeaponName);
            Add(names, data.RelicWeaponName);
            Add(names, data.SecondaryRewardName);
            foreach (var m in BaseRelicData.MaterialsFor(job))
                Add(names, m.ItemName);
        }

        foreach (var part in BaseRelicData.GlobalParts)
        {
            Add(names, part.HaveItemName);
            foreach (var it in part.Items)
                Add(names, it.ItemName);
        }

        return names;
    }

    private static IEnumerable<string> ReferencedQuestNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            BaseRelicData.UnlockQuestName,
            // Resolved for the informational (non-gating) MSQ context line in the report.
            BaseRelicData.MsqGateQuestName,
        };
        // The relic quest is per job ("复苏的上古武器 (<weapon>)"); resolve all ten.
        foreach (var n in BaseRelicData.AllRelicQuestNames())
            names.Add(n);
        foreach (var p in BaseRelicData.GlobalPrerequisites)
            names.Add(p.QuestName);
        return names;
    }

    // Distinct duty (ContentFinderCondition) names referenced by the quest parts.
    private static IEnumerable<string> ReferencedDutyNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in BaseRelicData.GlobalParts)
            Add(names, part.DutyName);
        return names;
    }

    private static void Add(HashSet<string> set, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            set.Add(value);
    }
}
