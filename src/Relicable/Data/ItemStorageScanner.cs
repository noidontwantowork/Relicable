using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;

namespace Relicable.Data;

public enum StorageBucket
{
    Equipped,
    Bags,
    Armoury,
    SaddleBag,
    Retainer,
    GlamourDresser,
    Armoire,
}

public sealed record StorageHit(
    StorageBucket Bucket,
    string Label,
    int Quantity,
    bool IsCached,
    ulong RetainerId = 0);

public sealed class ItemStorageSummary
{
    public uint ItemId { get; }
    public IReadOnlyList<StorageHit> Hits { get; }
    public int TotalQuantity { get; }

    public ItemStorageSummary(uint itemId, IReadOnlyList<StorageHit> hits)
    {
        ItemId = itemId;
        Hits = hits;
        var sum = 0;
        foreach (var h in hits)
            sum += h.Quantity;
        TotalQuantity = sum;
    }

    public int CountIn(StorageBucket bucket)
    {
        var sum = 0;
        foreach (var h in Hits)
            if (h.Bucket == bucket)
                sum += h.Quantity;
        return sum;
    }

    public bool HasAny => Hits.Count > 0;

    public bool HasOnPerson => Hits.Any(h => h.Bucket is StorageBucket.Equipped or StorageBucket.Bags or StorageBucket.Armoury);

    public bool HasOffPerson => Hits.Any(h => h.Bucket is StorageBucket.SaddleBag or StorageBucket.Retainer or StorageBucket.GlamourDresser or StorageBucket.Armoire);

    public string FormatLocations(bool includeQuantity = true)
    {
        if (Hits.Count == 0)
            return string.Empty;
        return string.Join("、", Hits.Select(h => FormatHit(h, includeQuantity)));
    }

    public string FormatOffPersonLocations(bool includeQuantity = true)
    {
        var off = Hits.Where(h => h.Bucket is StorageBucket.SaddleBag or StorageBucket.Retainer or StorageBucket.GlamourDresser or StorageBucket.Armoire).ToList();
        if (off.Count == 0)
            return string.Empty;
        return string.Join("、", off.Select(h => FormatHit(h, includeQuantity)));
    }

    public string FormatRetainerColumn()
    {
        var retainers = Hits.Where(h => h.Bucket == StorageBucket.Retainer).ToList();
        if (retainers.Count == 0)
            return string.Empty;
        return string.Join("、", retainers.Select(h => h.Quantity > 1 ? $"{h.Label}×{h.Quantity}" : h.Label));
    }

    private static string FormatHit(StorageHit h, bool includeQuantity)
    {
        var suffix = h.IsCached ? "（缓存）" : string.Empty;
        if (!includeQuantity || h.Quantity <= 1)
            return $"{h.Label}{suffix}";
        return $"{h.Label}×{h.Quantity}{suffix}";
    }
}

public readonly record struct StorageCoverage(
    int CurrentRetainers,
    int CachedRetainers,
    int TotalRetainers,
    bool SaddleBagCached,
    bool DresserCached,
    bool CabinetLoaded);

// Full-container item storage scanner modeled on Phantom's ItemFinderModule + MirageManager +
// Cabinet + InventoryManager scan:
//   - Live: EquippedItems, Bags (Inventory1..4), Armoury (all slots), live SaddleBag (when open),
//           live summoned Retainer (RetainerPage1..7), live Glamour Dresser (MirageManager),
//           live Armoire (UIState.Cabinet).
//   - Zero-popup Game Cache (ItemFinderModule): SaddleBag & PremiumSaddleBag (with exact counts),
//           all Retainers (with exact counts + names from RetainerManager), Glamour Dresser
//           (including MirageStoreSetItem outfit sets), and Armoire unlock bitmap.
//   - Double-counting guard: when a retainer or saddlebag is live-loaded, its cache entry is
//           skipped so items are never counted twice.
public static unsafe class ItemStorageScanner
{
    private static readonly InventoryType[] BagContainers =
    {
        InventoryType.Inventory1, InventoryType.Inventory2,
        InventoryType.Inventory3, InventoryType.Inventory4,
    };

    private static readonly InventoryType[] ArmouryContainers =
    {
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand,
        InventoryType.ArmoryHead, InventoryType.ArmoryBody,
        InventoryType.ArmoryHands, InventoryType.ArmoryLegs,
        InventoryType.ArmoryFeets, InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck, InventoryType.ArmoryWrist,
        InventoryType.ArmoryRings, InventoryType.ArmorySoulCrystal,
    };

    private static readonly InventoryType[] SaddleBagContainers =
    {
        InventoryType.SaddleBag1, InventoryType.SaddleBag2,
        InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2,
    };

    private static readonly InventoryType[] RetainerPageContainers =
    {
        InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
        InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    };

    private static Dictionary<uint, uint>? _cabinetRowByItemId;

    // Strip the 1,000,000 HQ offset (and 500,000 collectible offset if ever encountered).
    public static uint NormalizeItemId(uint itemId)
        => itemId >= 1_000_000 ? itemId % 1_000_000 : itemId;

    public static StorageCoverage GetCoverage()
    {
        var totalRetainers = 0;
        var currentRetainers = 0;
        var cachedRetainers = 0;
        var saddleCached = false;
        var dresserCached = false;
        var cabinetLoaded = false;

        try
        {
            var finder = ItemFinderModule.Instance();
            var uiState = UIState.Instance();
            var mirage = MirageManager.Instance();

            if (finder != null)
            {
                saddleCached = finder->IsSaddleBagCached;
                dresserCached = finder->IsGlamourDresserCached || (mirage != null && mirage->PrismBoxLoaded);
                cabinetLoaded = finder->CabinetState == (byte)FFXIVClientStructs.FFXIV.Client.Game.UI.Cabinet.CabinetState.Loaded
                                || (uiState != null && uiState->Cabinet.IsCabinetLoaded());
            }
            else
            {
                dresserCached = mirage != null && mirage->PrismBoxLoaded;
                cabinetLoaded = uiState != null && uiState->Cabinet.IsCabinetLoaded();
            }

            var rm = RetainerManager.Instance();
            if (rm != null)
            {
                var count = rm->GetRetainerCount();
                for (var i = 0; i < count; i++)
                {
                    var r = rm->Retainers[i];
                    if (r.RetainerId == 0)
                        continue;
                    totalRetainers++;
                    if (finder != null)
                    {
                        if (finder->IsRetainerCurrent(r.RetainerId))
                            currentRetainers++;
                        foreach (var entry in finder->RetainerInventories)
                        {
                            if (entry.Item1 == r.RetainerId && entry.Item2.Value != null)
                            {
                                cachedRetainers++;
                                break;
                            }
                        }
                    }
                }
            }
        }
        catch { /* fail safe */ }

        return new StorageCoverage(currentRetainers, cachedRetainers, totalRetainers, saddleCached, dresserCached, cabinetLoaded);
    }

    // Trigger the game's native item search ("持有情况" / ItemFinderModule) for an item id.
    public static void RunInGameSearch(uint itemId, string? fallbackName = null)
    {
        try
        {
            var normalized = NormalizeItemId(itemId);
            var finder = ItemFinderModule.Instance();
            if (normalized != 0 && finder != null)
            {
                finder->SearchForItem(normalized, true);
                return;
            }
            if (!string.IsNullOrWhiteSpace(fallbackName))
                Plugin.Commands.ProcessCommand($"/isearch {fallbackName}");
        }
        catch (Exception ex)
        {
            Diagnostics.DebugLog.Warn($"ItemStorageScanner: SearchForItem({itemId}) failed: {ex.Message}");
        }
    }

    // Convenience lookup for a single item id.
    public static ItemStorageSummary ScanItem(uint itemId)
    {
        var id = NormalizeItemId(itemId);
        if (id == 0)
            return new ItemStorageSummary(0, Array.Empty<StorageHit>());
        var map = ScanItems(new[] { id });
        return map.TryGetValue(id, out var summary)
            ? summary
            : new ItemStorageSummary(id, Array.Empty<StorageHit>());
    }

    // Single-pass scan over all live containers and ItemFinderModule caches for a set of item ids.
    public static Dictionary<uint, ItemStorageSummary> ScanItems(IReadOnlyCollection<uint> wantedItemIds)
    {
        var wanted = new HashSet<uint>();
        foreach (var raw in wantedItemIds)
        {
            var n = NormalizeItemId(raw);
            if (n != 0)
                wanted.Add(n);
        }

        var result = new Dictionary<uint, ItemStorageSummary>();
        if (wanted.Count == 0)
            return result;

        // Per-item accumulators keyed by (Bucket, Label, IsCached, RetainerId)
        var acc = new Dictionary<uint, Dictionary<(StorageBucket Bucket, string Label, bool IsCached, ulong RetainerId), int>>();

        void AddHit(uint rawId, StorageBucket bucket, string label, int qty, bool isCached, ulong retainerId = 0)
        {
            if (qty <= 0)
                return;
            var id = NormalizeItemId(rawId);
            if (id == 0 || !wanted.Contains(id))
                return;
            if (!acc.TryGetValue(id, out var perItem))
                acc[id] = perItem = new Dictionary<(StorageBucket, string, bool, ulong), int>();
            var key = (bucket, label, isCached, retainerId);
            perItem[key] = perItem.GetValueOrDefault(key) + qty;
        }

        try
        {
            var im = InventoryManager.Instance();
            var liveSaddleLoaded = false;
            ulong liveRetainerId = 0;

            if (im != null)
            {
                // 1. Equipped
                ScanContainer(im, InventoryType.EquippedItems, requireLoaded: false, (id, qty) =>
                    AddHit(id, StorageBucket.Equipped, "装备中", qty, isCached: false));

                // 2. Bags (Inventory1..4)
                foreach (var bag in BagContainers)
                    ScanContainer(im, bag, requireLoaded: true, (id, qty) =>
                        AddHit(id, StorageBucket.Bags, "背包", qty, isCached: false));

                // 3. Armoury chest
                foreach (var arm in ArmouryContainers)
                    ScanContainer(im, arm, requireLoaded: true, (id, qty) =>
                        AddHit(id, StorageBucket.Armoury, "兵装库", qty, isCached: false));

                // 4. Live SaddleBag (if currently open/loaded)
                var sb1 = im->GetInventoryContainer(InventoryType.SaddleBag1);
                if (sb1 != null && sb1->IsLoaded)
                {
                    liveSaddleLoaded = true;
                    foreach (var sb in SaddleBagContainers)
                        ScanContainer(im, sb, requireLoaded: true, (id, qty) =>
                            AddHit(id, StorageBucket.SaddleBag, "陆行鸟鞍囊", qty, isCached: false));
                }

                // 5. Live summoned Retainer (if bell open on a retainer)
                var rp1 = im->GetInventoryContainer(InventoryType.RetainerPage1);
                var rmLive = RetainerManager.Instance();
                if (rp1 != null && rp1->IsLoaded && rmLive != null)
                {
                    var activeRet = rmLive->GetActiveRetainer();
                    if (activeRet != null && activeRet->RetainerId != 0)
                    {
                        liveRetainerId = activeRet->RetainerId;
                        var retName = string.IsNullOrWhiteSpace(activeRet->NameString) ? "当前雇员" : activeRet->NameString;
                        foreach (var rp in RetainerPageContainers)
                            ScanContainer(im, rp, requireLoaded: true, (id, qty) =>
                                AddHit(id, StorageBucket.Retainer, $"雇员:{retName}", qty, isCached: false, liveRetainerId));
                        ScanContainer(im, InventoryType.RetainerEquippedItems, requireLoaded: true, (id, qty) =>
                            AddHit(id, StorageBucket.Retainer, $"雇员:{retName}(装备)", qty, isCached: false, liveRetainerId));
                    }
                }
            }

            var finder = ItemFinderModule.Instance();

            // 6. Cached SaddleBag (only if live saddlebag wasn't loaded, to avoid double counting)
            if (!liveSaddleLoaded && finder != null)
            {
                ScanSpanWithCount(finder->SaddleBagItemIds, finder->SaddleBagItemCount, (id, qty) =>
                    AddHit(id, StorageBucket.SaddleBag, "陆行鸟鞍囊", qty, isCached: true));
                ScanSpanWithCount(finder->PremiumSaddleBagItemIds, finder->PremiumSaddleBagItemCount, (id, qty) =>
                    AddHit(id, StorageBucket.SaddleBag, "陆行鸟鞍囊", qty, isCached: true));
            }

            // 7. Cached Retainers (ItemFinderModule->RetainerInventories mapped to RetainerManager names)
            if (finder != null)
            {
                var retainerNames = BuildRetainerNameMap();
                foreach (var entry in finder->RetainerInventories)
                {
                    var rid = entry.Item1;
                    var inv = entry.Item2.Value;
                    if (rid == 0 || inv == null || rid == liveRetainerId)
                        continue; // skip active retainer already scanned live above
                    var name = retainerNames.TryGetValue(rid, out var rn) ? rn : $"雇员#{rid & 0xFFFF:X}";
                    var isCurrent = finder->IsRetainerCurrent(rid);
                    ScanSpanWithCount(inv->ItemIds, inv->ItemCount, (id, qty) =>
                        AddHit(id, StorageBucket.Retainer, $"雇员:{name}", qty, isCached: !isCurrent, rid));
                    foreach (var eqId in inv->EquippedItemIds)
                        if (eqId != 0)
                            AddHit(eqId, StorageBucket.Retainer, $"雇员:{name}(装备)", 1, isCached: !isCurrent, rid);
                }
            }

            // 8. Glamour Dresser (live MirageManager preferred, else ItemFinderModule cache)
            var dresserIds = CollectGlamourDresserIds(finder, out var dresserIsCached);
            foreach (var did in dresserIds)
                if (wanted.Contains(did))
                    AddHit(did, StorageBucket.GlamourDresser, "投影台", 1, isCached: dresserIsCached);

            // 9. Armoire / Cabinet (live UIState.Cabinet preferred, else ItemFinderModule bitmap)
            var cabinetMap = GetCabinetRowByItemId();
            var uiState = UIState.Instance();
            var liveCabinet = uiState != null && uiState->Cabinet.IsCabinetLoaded();
            var cachedCabinet = finder != null && finder->CabinetState == (byte)FFXIVClientStructs.FFXIV.Client.Game.UI.Cabinet.CabinetState.Loaded;
            if (liveCabinet || cachedCabinet)
            {
                foreach (var id in wanted)
                {
                    if (!cabinetMap.TryGetValue(id, out var cabRow))
                        continue;
                    if (liveCabinet && uiState->Cabinet.IsItemInCabinet(cabRow))
                        AddHit(id, StorageBucket.Armoire, "收藏柜", 1, isCached: false);
                    else if (cachedCabinet && IsCabinetBitSet(finder!, cabRow))
                        AddHit(id, StorageBucket.Armoire, "收藏柜", 1, isCached: true);
                }
            }
        }
        catch (Exception ex)
        {
            Diagnostics.DebugLog.Warn($"ItemStorageScanner: scan failed: {ex.Message}");
        }

        foreach (var id in wanted)
        {
            if (!acc.TryGetValue(id, out var perItem) || perItem.Count == 0)
            {
                result[id] = new ItemStorageSummary(id, Array.Empty<StorageHit>());
                continue;
            }
            var hits = perItem
                .OrderBy(kv => (int)kv.Key.Bucket)
                .ThenBy(kv => kv.Key.Label, StringComparer.Ordinal)
                .Select(kv => new StorageHit(kv.Key.Bucket, kv.Key.Label, kv.Value, kv.Key.IsCached, kv.Key.RetainerId))
                .ToList();
            result[id] = new ItemStorageSummary(id, hits);
        }

        return result;
    }

    private static void ScanContainer(
        InventoryManager* im,
        InventoryType type,
        bool requireLoaded,
        Action<uint, int> onItem)
    {
        var c = im->GetInventoryContainer(type);
        if (c == null || (requireLoaded && !c->IsLoaded))
            return;
        for (var i = 0; i < c->Size; i++)
        {
            var s = c->GetInventorySlot(i);
            if (s != null && s->ItemId != 0 && s->Quantity > 0)
                onItem(s->ItemId, (int)s->Quantity);
        }
    }

    private static void ScanSpanWithCount(Span<uint> ids, Span<ushort> counts, Action<uint, int> onItem)
    {
        var len = Math.Min(ids.Length, counts.Length);
        for (var i = 0; i < len; i++)
        {
            var id = ids[i];
            if (id == 0)
                continue;
            var qty = counts[i] == 0 ? 1 : counts[i];
            onItem(id, qty);
        }
    }

    private static Dictionary<ulong, string> BuildRetainerNameMap()
    {
        var map = new Dictionary<ulong, string>();
        var rm = RetainerManager.Instance();
        if (rm == null)
            return map;
        var count = rm->GetRetainerCount();
        for (var i = 0; i < count; i++)
        {
            var r = rm->Retainers[i];
            if (r.RetainerId == 0)
                continue;
            map[r.RetainerId] = string.IsNullOrWhiteSpace(r.NameString) ? $"雇员{i + 1}" : r.NameString;
        }
        return map;
    }

    private static HashSet<uint> CollectGlamourDresserIds(ItemFinderModule* finder, out bool isCached)
    {
        var ids = new HashSet<uint>();
        var setSheet = Plugin.DataManager.GetExcelSheet<MirageStoreSetItem>();

        void AddWithOutfitExpansion(uint rawId)
        {
            var n = NormalizeItemId(rawId);
            if (n == 0)
                return;
            if (setSheet != null && setSheet.TryGetRow(n, out var setRow))
            {
                AddIfNonZero(setRow.MainHand.RowId);
                AddIfNonZero(setRow.OffHand.RowId);
                AddIfNonZero(setRow.Head.RowId);
                AddIfNonZero(setRow.Body.RowId);
                AddIfNonZero(setRow.Hands.RowId);
                AddIfNonZero(setRow.Legs.RowId);
                AddIfNonZero(setRow.Feet.RowId);
                AddIfNonZero(setRow.Earrings.RowId);
                AddIfNonZero(setRow.Necklace.RowId);
                AddIfNonZero(setRow.Bracelets.RowId);
                AddIfNonZero(setRow.Ring.RowId);
                return;
            }
            ids.Add(n);
        }

        void AddIfNonZero(uint raw)
        {
            var n = NormalizeItemId(raw);
            if (n != 0)
                ids.Add(n);
        }

        var mirage = MirageManager.Instance();
        if (mirage != null && mirage->PrismBoxLoaded)
        {
            isCached = false;
            foreach (var raw in mirage->PrismBoxItemIds)
                if (raw != 0)
                    AddWithOutfitExpansion(raw);
            return ids;
        }

        isCached = true;
        if (finder != null)
        {
            foreach (var raw in finder->GlamourDresserItemIds)
                if (raw != 0)
                    AddWithOutfitExpansion(raw);
        }
        return ids;
    }

    private static bool IsCabinetBitSet(ItemFinderModule* finder, uint cabinetRowId)
    {
        var bits = finder->CabinetItemUnlockBits;
        var word = (int)(cabinetRowId >> 5);
        var bit = (int)(cabinetRowId & 31);
        return (uint)word < (uint)bits.Length && (bits[word] & (1u << bit)) != 0;
    }

    private static Dictionary<uint, uint> GetCabinetRowByItemId()
    {
        if (_cabinetRowByItemId != null)
            return _cabinetRowByItemId;
        var map = new Dictionary<uint, uint>();
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Cabinet>();
            if (sheet != null)
            {
                foreach (var row in sheet)
                    if (row.RowId != 0 && row.Item.RowId != 0 && !map.ContainsKey(row.Item.RowId))
                        map[row.Item.RowId] = row.RowId;
            }
        }
        catch { /* empty */ }
        _cabinetRowByItemId = map;
        return map;
    }
}
