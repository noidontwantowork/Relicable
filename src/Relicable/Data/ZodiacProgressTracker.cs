using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using Relicable.BaseRelic;
using Relicable.Model;
using Relicable.Steps;

namespace Relicable.Data;

// The 8 canonical ARR Relic / Zodiac weapon tiers (matching Phantom's ZodiacProgressStages).
public enum ZodiacWeaponTier
{
    None = 0,
    Relic = 1,   // 上古武器 (il80)
    Zenith = 2,  // 天极 (il90)
    Atma = 3,    // 魂晶 (il100)
    Animus = 4,  // 魂灵 (il100)
    Novus = 5,   // 新星 (il110)
    Nexus = 6,   // 镇魂 (il115)
    Braves = 7,  // 黄道 (il125)
    Zeta = 8,    // 本我 (il135)
}

public sealed record StageQuestStatus(
    uint QuestId,
    string Name,
    string StageLabel,
    string NpcHint,
    bool IsComplete,
    int LiveSequence,
    bool FirstWeaponOnly);

public sealed record JobStageCell(
    ZodiacWeaponTier Tier,
    IReadOnlyList<uint> RealItemIds,
    IReadOnlyList<uint> ReplicaItemIds,
    bool HasReal,
    bool HasReplica,
    bool ProvedByAchievementOrQuest,
    string RealLocations,
    string ReplicaLocations);

public sealed record JobZodiacOverview(
    RelicJob Job,
    string JobName,
    uint BaseQuestId,
    bool BaseQuestComplete,
    int BaseQuestSeq,
    bool BaseAchievementComplete,
    ZodiacWeaponTier HighestRealTier,
    ZodiacWeaponTier HighestAnyTier,
    string ActiveWeaponName,
    string ActiveWeaponLocations,
    bool ActiveWeaponIsOffPerson,
    IReadOnlyList<JobStageCell> Cells);

public sealed record TrackedStorageEntry(
    string Category,
    uint ItemId,
    string Name,
    ItemStorageSummary Storage,
    bool IsReplica = false);

public sealed class ZodiacProgressSnapshot
{
    public DateTime ScannedAtLocal { get; init; }
    public StorageCoverage Coverage { get; init; }
    public IReadOnlyList<JobZodiacOverview> Jobs { get; init; } = Array.Empty<JobZodiacOverview>();
    public IReadOnlyList<StageQuestStatus> StageQuests { get; init; } = Array.Empty<StageQuestStatus>();
    public IReadOnlyList<TrackedStorageEntry> TrackedItems { get; init; } = Array.Empty<TrackedStorageEntry>();
    public int CompletedZetaJobs { get; init; }
    public int CompletedBaseJobs { get; init; }
    public bool MilestoneAnimus { get; init; }
    public bool MilestoneNovus { get; init; }
    public bool MilestoneNexus { get; init; }
    public bool MilestoneBraves { get; init; }
    public bool MilestoneZeta { get; init; }
}

// Comprehensive ARR Relic / Zodiac progress & item-location tracker combining:
//   - All 10 jobs x 8 tiers (both real weapons and replicas, including Paladin sword+shield pairs)
//   - Full-container storage scanning (ItemStorageScanner: hands, bags, armoury, saddlebag,
//     named retainers, glamour dresser, armoire)
//   - Live Achievement flags (per-job Base Relic + Animus/Novus/Nexus/Braves/Zeta milestones)
//   - Live Quest flags for every one-time unlock/intro/finisher quest (first weapon vs repeat weapon)
public static unsafe class ZodiacProgressTracker
{
    public static readonly (ZodiacWeaponTier Tier, string ShortName, int Ilvl)[] Tiers =
    {
        (ZodiacWeaponTier.Relic,  "古武", 80),
        (ZodiacWeaponTier.Zenith, "天极", 90),
        (ZodiacWeaponTier.Atma,   "魂晶", 100),
        (ZodiacWeaponTier.Animus, "魂灵", 100),
        (ZodiacWeaponTier.Novus,  "新星", 110),
        (ZodiacWeaponTier.Nexus,  "镇魂", 115),
        (ZodiacWeaponTier.Braves, "黄道", 125),
        (ZodiacWeaponTier.Zeta,   "本我", 135),
    };

    // Verified CN Achievement RowIds for each job's "复苏的上古武器" completion.
    private static readonly Dictionary<RelicJob, int> BaseRelicAchievements = new()
    {
        [RelicJob.Paladin]   = 129,  // 无锋之骑士
        [RelicJob.Monk]      = 130,  // 释法之武僧
        [RelicJob.Warrior]   = 131,  // 勇悍之战士
        [RelicJob.Dragoon]   = 132,  // 穿心之龙骑士
        [RelicJob.Bard]      = 133,  // 月神之吟游诗人
        [RelicJob.WhiteMage] = 134,  // 酒神之白魔法师
        [RelicJob.BlackMage] = 135,  // 星尘之黑魔法师
        [RelicJob.Summoner]  = 597,  // 绿瞳之召唤师
        [RelicJob.Scholar]   = 598,  // 万辞之学者
        [RelicJob.Ninja]     = 1053, // 吉光之忍者
    };

    // Verified one-time ARR Zodiac stage quests (CN Quest sheet).
    private static readonly (uint Id, string Name, string Stage, string Npc, bool FirstOnly)[] OneTimeQuests =
    {
        (66241u, "传说中的武器工匠", "解锁", "奈德里克·艾恩哈特（黄昏湾）→ 盖罗尔特", true),
        (66971u, "寻找英雄的武器",   "魂晶", "盖罗尔特 → 加尔赞（林场水车）", true),
        (66972u, "黄道文书",         "魂灵", "加尔赞 → 罗薇娜 → 古·茱萨娜（丧灵钟）", true),
        (66998u, "天球的光芒",       "新星", "加尔赞 → 罗薇娜 → 于贝尔坦（黑尘驿站）", true),
        (67000u, "新星璀璨",         "新星", "于贝尔坦 → 加尔赞（林场水车）", true),
        (65742u, "注入武器的灵魂",   "镇魂", "加尔赞（林场水车）", true),
        (65892u, "踏上黄道的征途",   "黄道", "加尔赞 → 盖罗尔特 → 加尔赞", true),
        (65897u, "大器晚成",         "黄道终章", "盖罗尔特（首把专用；重复武器找加尔赞再铸）", true),
        (66096u, "力量觉醒",         "本我", "加尔赞 → 雷蒙（雨燕塔殖民地）", true),
    };

    private static readonly Dictionary<RelicJob, uint[]> BravesRealIds = new()
    {
        [RelicJob.Paladin]   = new[] { 9491u, 9500u },
        [RelicJob.Monk]      = new[] { 9492u },
        [RelicJob.Warrior]   = new[] { 9493u },
        [RelicJob.Dragoon]   = new[] { 9494u },
        [RelicJob.Bard]      = new[] { 9495u },
        [RelicJob.WhiteMage] = new[] { 9496u },
        [RelicJob.BlackMage] = new[] { 9497u },
        [RelicJob.Summoner]  = new[] { 9498u },
        [RelicJob.Scholar]   = new[] { 9499u },
        [RelicJob.Ninja]     = new[] { 9501u },
    };

    private static readonly Dictionary<RelicJob, uint[]> ZetaRealIds = new()
    {
        [RelicJob.Paladin]   = new[] { 10054u, 10063u },
        [RelicJob.Monk]      = new[] { 10055u },
        [RelicJob.Warrior]   = new[] { 10056u },
        [RelicJob.Dragoon]   = new[] { 10057u },
        [RelicJob.Bard]      = new[] { 10058u },
        [RelicJob.WhiteMage] = new[] { 10059u },
        [RelicJob.BlackMage] = new[] { 10060u },
        [RelicJob.Summoner]  = new[] { 10061u },
        [RelicJob.Scholar]   = new[] { 10062u },
        [RelicJob.Ninja]     = new[] { 10064u },
    };

    private static Dictionary<(RelicJob, ZodiacWeaponTier), (uint[] Real, uint[] Replica)>? _weaponCatalog;
    private static ZodiacProgressSnapshot? _cachedSnapshot;
    private static long _cachedAtTicks;
    private const long SnapshotTtlMs = 1500;

    public static bool IsAchievementComplete(int achievementId)
    {
        if (achievementId <= 0)
            return false;
        try
        {
            var ach = FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement.Instance();
            return ach != null && ach->IsLoaded() && ach->IsComplete(achievementId);
        }
        catch
        {
            return false;
        }
    }

    public static ZodiacProgressSnapshot GetSnapshot(bool forceRefresh = false)
    {
        var now = Environment.TickCount64;
        if (!forceRefresh && _cachedSnapshot != null && now - _cachedAtTicks < SnapshotTtlMs)
            return _cachedSnapshot;
        _cachedSnapshot = BuildSnapshot();
        _cachedAtTicks = now;
        return _cachedSnapshot;
    }

    // Check if the active job has a REAL (non-replica) relic weapon stored OFF-PERSON
    // (SaddleBag / Retainer / Glamour Dresser / Armoire) while holding nothing on-person.
    // Used by RelicController and MainWindow so the user is told the EXACT storage location
    // instead of misreading the job as having no relic.
    public static (string WeaponName, ZodiacWeaponTier Tier, string Locations)? FindParkedRelicForJob(RelicJob job)
    {
        if (job == RelicJob.None)
            return null;
        var catalog = EnsureCatalog();
        var ids = new HashSet<uint>();
        foreach (var (tier, _, _) in Tiers)
            if (catalog.TryGetValue((job, tier), out var pair))
                foreach (var id in pair.Real)
                    ids.Add(id);

        if (ids.Count == 0)
            return null;

        var scanned = ItemStorageScanner.ScanItems(ids);
        // Check from highest tier down to lowest.
        for (var i = Tiers.Length - 1; i >= 0; i--)
        {
            var tier = Tiers[i].Tier;
            if (!catalog.TryGetValue((job, tier), out var pair))
                continue;
            foreach (var id in pair.Real)
            {
                if (!scanned.TryGetValue(id, out var sum) || !sum.HasOffPerson || sum.HasOnPerson)
                    continue;
                var name = GameState.ItemName(id);
                if (string.IsNullOrEmpty(name))
                    name = $"物品 {id}";
                return (name, tier, sum.FormatOffPersonLocations(includeQuantity: false));
            }
        }
        return null;
    }

    public static string TierDisplayName(ZodiacWeaponTier tier) => tier switch
    {
        ZodiacWeaponTier.Relic  => "上古武器 (il80)",
        ZodiacWeaponTier.Zenith => "天极 (il90)",
        ZodiacWeaponTier.Atma   => "魂晶 (il100)",
        ZodiacWeaponTier.Animus => "魂灵 (il100)",
        ZodiacWeaponTier.Novus  => "新星 (il110)",
        ZodiacWeaponTier.Nexus  => "镇魂 (il115)",
        ZodiacWeaponTier.Braves => "黄道 (il125)",
        ZodiacWeaponTier.Zeta   => "本我 (il135)",
        _ => "未开始",
    };

    private static ZodiacProgressSnapshot BuildSnapshot()
    {
        var catalog = EnsureCatalog();
        var wantedIds = new HashSet<uint>();

        foreach (var pair in catalog.Values)
        {
            foreach (var id in pair.Real) wantedIds.Add(id);
            foreach (var id in pair.Replica) wantedIds.Add(id);
        }

        // Also include key progression consumables, 12 Atmas, Alexandrite, Braves rewards & materials,
        // and the active job's Stage 1 class weapon + Grade III materia.
        var keyConsumables = BuildKeyItemList();
        foreach (var entry in keyConsumables)
            if (entry.ItemId != 0)
                wantedIds.Add(entry.ItemId);

        var storage = ItemStorageScanner.ScanItems(wantedIds);
        var coverage = ItemStorageScanner.GetCoverage();

        var jobs = new List<JobZodiacOverview>();
        var completedZeta = 0;
        var completedBase = 0;

        foreach (var job in RelicJobs.All)
        {
            var baseQuestId = BaseRelicState.RelicQuestIdFor(job);
            var baseQuestDone = baseQuestId != 0 && GameState.IsQuestComplete(baseQuestId);
            var baseQuestSeq = baseQuestId != 0 ? GameState.QuestSequence(baseQuestId) : 0;
            var baseAch = BaseRelicAchievements.TryGetValue(job, out var achId) && IsAchievementComplete(achId);
            if (baseQuestDone || baseAch)
                completedBase++;

            var cells = new List<JobStageCell>();
            var highestReal = ZodiacWeaponTier.None;
            var highestAny = ZodiacWeaponTier.None;
            var activeWeaponName = string.Empty;
            var activeWeaponLocs = string.Empty;
            var activeOffPerson = false;

            foreach (var (tier, _, _) in Tiers)
            {
                catalog.TryGetValue((job, tier), out var pair);
                var realIds = pair.Real ?? Array.Empty<uint>();
                var repIds = pair.Replica ?? Array.Empty<uint>();

                var realLocParts = new List<string>();
                var repLocParts = new List<string>();
                var hasReal = false;
                var hasReplica = false;
                var anyRealOnPerson = false;
                uint firstRealId = 0;

                foreach (var rid in realIds)
                {
                    if (storage.TryGetValue(rid, out var s) && s.HasAny)
                    {
                        hasReal = true;
                        if (firstRealId == 0) firstRealId = rid;
                        if (s.HasOnPerson) anyRealOnPerson = true;
                        realLocParts.Add(s.FormatLocations(includeQuantity: false));
                    }
                }
                foreach (var repId in repIds)
                {
                    if (storage.TryGetValue(repId, out var s) && s.HasAny)
                    {
                        hasReplica = true;
                        repLocParts.Add(s.FormatLocations(includeQuantity: false));
                    }
                }

                var proved = tier == ZodiacWeaponTier.Relic && (baseQuestDone || baseAch);
                var realLocText = string.Join(" / ", realLocParts.Distinct());
                var repLocText = string.Join(" / ", repLocParts.Distinct());

                cells.Add(new JobStageCell(tier, realIds, repIds, hasReal, hasReplica, proved, realLocText, repLocText));

                if (hasReal)
                {
                    highestReal = tier;
                    highestAny = tier;
                    activeWeaponName = GameState.ItemName(firstRealId);
                    activeWeaponLocs = realLocText;
                    activeOffPerson = !anyRealOnPerson;
                }
                else if (hasReplica && tier > highestAny)
                {
                    highestAny = tier;
                }
                else if (proved && tier > highestAny)
                {
                    highestAny = tier;
                }
            }

            if (highestAny >= ZodiacWeaponTier.Zeta)
                completedZeta++;

            jobs.Add(new JobZodiacOverview(
                job,
                RelicJobs.DisplayName(job),
                baseQuestId,
                baseQuestDone,
                baseQuestSeq,
                baseAch,
                highestReal,
                highestAny,
                activeWeaponName,
                activeWeaponLocs,
                activeOffPerson,
                cells));
        }

        // Stage one-time quests
        var stageQuests = OneTimeQuests.Select(q => new StageQuestStatus(
            q.Id,
            q.Name,
            q.Stage,
            q.Npc,
            GameState.IsQuestComplete(q.Id),
            GameState.QuestSequence(q.Id),
            q.FirstOnly)).ToList();

        // Build tracked items table (held weapons first, then key consumables & Braves items)
        var tracked = new List<TrackedStorageEntry>();
        var seenTracked = new HashSet<uint>();
        foreach (var job in RelicJobs.All)
        {
            foreach (var (tier, shortName, _) in Tiers)
            {
                if (!catalog.TryGetValue((job, tier), out var pair))
                    continue;
                foreach (var rid in pair.Real)
                {
                    if (storage.TryGetValue(rid, out var s) && s.HasAny && seenTracked.Add(rid))
                        tracked.Add(new TrackedStorageEntry($"古武武器（{RelicJobs.DisplayName(job)}·{shortName}）", rid, GameState.ItemName(rid), s, IsReplica: false));
                }
                foreach (var repId in pair.Replica)
                {
                    if (storage.TryGetValue(repId, out var s) && s.HasAny && seenTracked.Add(repId))
                        tracked.Add(new TrackedStorageEntry($"古武复制品（{RelicJobs.DisplayName(job)}·{shortName}）", repId, GameState.ItemName(repId), s, IsReplica: true));
                }
            }
        }
        foreach (var (category, itemId, label) in keyConsumables)
        {
            if (itemId == 0 || !seenTracked.Add(itemId))
                continue;
            var s = storage.TryGetValue(itemId, out var found)
                ? found
                : new ItemStorageSummary(itemId, Array.Empty<StorageHit>());
            tracked.Add(new TrackedStorageEntry(category, itemId, label, s));
        }

        return new ZodiacProgressSnapshot
        {
            ScannedAtLocal = DateTime.Now,
            Coverage = coverage,
            Jobs = jobs,
            StageQuests = stageQuests,
            TrackedItems = tracked,
            CompletedZetaJobs = completedZeta,
            CompletedBaseJobs = completedBase,
            MilestoneAnimus = IsAchievementComplete(925),
            MilestoneNovus  = IsAchievementComplete(926),
            MilestoneNexus  = IsAchievementComplete(1028),
            MilestoneBraves = IsAchievementComplete(1054) || IsAchievementComplete(1058),
            MilestoneZeta   = IsAchievementComplete(1081),
        };
    }

    private static List<(string Category, uint ItemId, string Name)> BuildKeyItemList()
    {
        var list = new List<(string, uint, string)>();
        void Add(string cat, uint id, string? fallback = null)
        {
            if (id == 0)
                return;
            var name = GameState.ItemName(id);
            if (string.IsNullOrEmpty(name))
                name = fallback ?? $"物品 {id}";
            list.Add((cat, id, name));
        }

        // Stage 1 active job class weapon + materia
        var activeJob = BaseRelicState.ActiveRelicJob();
        if (activeJob != RelicJob.None && ClassWeaponSteps.For(activeJob) is { } cw)
        {
            Add("一阶段·职业武器", cw.WeaponItemId, cw.WeaponName);
            Add("一阶段·魔晶石", cw.MateriaItemId, cw.MateriaName);
        }

        // Shared ARR relic consumables
        Add("基础/天极消耗品", NovusData.RadzOilItemId, "拉札罕淬火油");
        Add("基础/天极消耗品", ZenithData.MistItemId, "萨维奈灵药");

        // 12 Atmas
        foreach (var atmaId in GameState.AtmaItemIds)
            Add("魂晶 (12种)", atmaId);

        // Novus
        Add("新星材料", NovusData.AlexandriteItemId, "星光变石");

        // Braves 4 quest rewards
        foreach (var q in BravesData.MaterialQuests)
            Add("黄道任务奖励", BravesData.RewardItemId(q), BravesData.RewardItemName(q));

        // Braves shop / seals / poetics / HQ craftables
        foreach (var m in BravesData.Materials)
        {
            if (m.Source is BravesSource.DungeonDrop or BravesSource.DesynthSource)
                continue;
            var id = BravesData.ItemId(m.ItemName);
            var cat = m.Source switch
            {
                BravesSource.Craft => "黄道制作物 (HQ)",
                BravesSource.VendorGil => "黄道金币商店",
                BravesSource.VendorSeals => "黄道军票物品",
                BravesSource.VendorPoetics => "黄道诗学物品",
                _ => "黄道材料",
            };
            Add(cat, id, m.ItemName);
        }

        return list;
    }

    private static Dictionary<(RelicJob, ZodiacWeaponTier), (uint[] Real, uint[] Replica)> EnsureCatalog()
    {
        if (_weaponCatalog != null && _weaponCatalog.Count > 0)
            return _weaponCatalog;

        var map = new Dictionary<(RelicJob, ZodiacWeaponTier), (uint[] Real, uint[] Replica)>();
        try
        {
            var byName = new Dictionary<string, uint>(StringComparer.Ordinal);
            var sheet = Plugin.DataManager.GetExcelSheet<Item>();
            if (sheet != null)
            {
                foreach (var item in sheet)
                {
                    var n = item.Name.ExtractText().Trim();
                    if (n.Length > 0 && !byName.ContainsKey(n))
                        byName[n] = item.RowId;
                }
            }

            uint Lookup(string name) => byName.TryGetValue(name, out var id) ? id : 0u;
            uint LookupReplica(string baseWeaponName)
            {
                var a = Lookup($"{baseWeaponName}（复制品）");
                if (a != 0) return a;
                return Lookup($"{baseWeaponName}(复制品)");
            }

            foreach (var job in RelicJobs.All)
            {
                var data = BaseRelicData.For(job);
                if (data == null)
                    continue;
                var bases = new List<string> { data.RelicWeaponName };
                if (!string.IsNullOrEmpty(data.SecondaryRewardName))
                    bases.Add(data.SecondaryRewardName);

                void RegisterBySuffix(ZodiacWeaponTier tier, string suffix)
                {
                    var reals = new List<uint>();
                    var reps = new List<uint>();
                    foreach (var b in bases)
                    {
                        var full = $"{b}{suffix}";
                        var r = Lookup(full);
                        if (r != 0) reals.Add(r);
                        var rep = LookupReplica(full);
                        if (rep != 0) reps.Add(rep);
                    }
                    map[(job, tier)] = (reals.ToArray(), reps.ToArray());
                }

                RegisterBySuffix(ZodiacWeaponTier.Relic,  string.Empty);
                RegisterBySuffix(ZodiacWeaponTier.Zenith, "·天极");
                RegisterBySuffix(ZodiacWeaponTier.Atma,   "·魂晶");
                RegisterBySuffix(ZodiacWeaponTier.Animus, "·魂灵");
                RegisterBySuffix(ZodiacWeaponTier.Novus,  "·新星");
                RegisterBySuffix(ZodiacWeaponTier.Nexus,  "·镇魂");

                void RegisterByIds(ZodiacWeaponTier tier, uint[] realIds)
                {
                    var reps = new List<uint>();
                    foreach (var rid in realIds)
                    {
                        var name = GameState.ItemName(rid);
                        if (!string.IsNullOrEmpty(name))
                        {
                            var rep = LookupReplica(name);
                            if (rep != 0) reps.Add(rep);
                        }
                    }
                    map[(job, tier)] = (realIds, reps.ToArray());
                }

                if (BravesRealIds.TryGetValue(job, out var bIds))
                    RegisterByIds(ZodiacWeaponTier.Braves, bIds);
                if (ZetaRealIds.TryGetValue(job, out var zIds))
                    RegisterByIds(ZodiacWeaponTier.Zeta, zIds);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"Relicable: ZodiacProgressTracker catalog build failed: {ex.Message}");
        }

        if (map.Count > 0)
            _weaponCatalog = map;
        return map;
    }
}
