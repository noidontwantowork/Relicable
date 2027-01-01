using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Lumina.Excel.Sheets;

namespace Relicable.Data;

// How a Braves (il125 Zodiac) material is obtained. The planner prices everything it
// can on the market board regardless, but the source drives the shopping-list grouping
// and the "what it costs in a non-gil currency / must be farmed" notes.
public enum BravesSource
{
    Craft,          // HQ level-50 3-star craft (or buy the HQ on the market board)
    DesynthSource,  // 3,000 gil item bought only to desynthesize for a craft ingredient
    VendorGil,      // 100,000 gil zone-vendor item
    VendorSeals,    // Grand Company seal item (Bombard Core)
    VendorPoetics,  // Allagan Tomestone of Poetics item (Sacred Spring Water)
    DungeonDrop,    // quest reward dropped in a dungeon (untradable; must be farmed)
}

// One material required somewhere in the Braves stage. Names are the English Item-sheet
// names, resolved to ids at runtime by BravesData (so nothing is hardcoded to a numeric
// id). FixedCost is the per-unit cost in the source's native currency (gil for VendorGil
// and DesynthSource, Company Seals for VendorSeals, Poetics for VendorPoetics); 0 for
// Craft and DungeonDrop.
public sealed class BravesMaterial
{
    public string ItemName { get; init; } = string.Empty;
    public int Quantity { get; init; } = 1;
    public BravesSource Source { get; init; }
    public long FixedCost { get; init; }
    public string Quest { get; init; } = string.Empty;   // which material quest needs it
    public string Where { get; init; } = string.Empty;   // vendor location or dungeon name
    public string CraftJob { get; init; } = string.Empty;     // Craft only
    public string DesynthFrom { get; init; } = string.Empty;  // Craft only: the Aged item to desynth

    // Optional vendor location for the map pin + teleport (0 territory = no clickable location).
    public uint Territory { get; init; }
    public float MapX { get; init; }
    public float MapY { get; init; }

    // DungeonDrop only: the live quest sequence(s) (GameState.QuestSequence(this quest)) at which the
    // quest actually REQUESTS this drop. The material quests batch their dungeon items across steps,
    // so the drop only drops while the quest is at its step. Empty = uncalibrated (run whenever the
    // quest is accepted). Calibrate in-game with /relic bravesseq, then fill these in.
    public IReadOnlyList<int> RequestedAtSequences { get; init; } = new int[0];
}

// Static content + id resolution for the Zodiac Braves (il125) stage shopping list,
// transcribed from the FFXIV Console Games Wiki (Zodiac_Braves_Weapons/Quest). The stage
// is: "踏上黄道的征途" -> four repeatable material quests (A Ponze of Flesh,
// Labor of Love, Method in His Malice, A Treasured Mother) -> "大器晚成" ->
// Jalzahn's (guaranteed) Zodiac Weapon Recreation. Each material quest consumes:
//   1 Bombard Core (20,000 GC seals), 1 Sacred Spring Water (200 Poetics), 1 zone-vendor
//   item (100,000 gil), 2 HQ level-50 3-star crafted items, and 4 dungeon drops.
// Crafting and desynthesis are out of scope for this combat/duty plugin, so the planner
// prices the craftables (and anything else) on the market board for a buy-it-all total
// and otherwise reports the native-currency / dungeon-farm requirement.
public static class BravesData
{
    // The umbrella quest that OPENS the Braves stage. Taken from Jalzahn (Quest.csv 65892, ACTOR0
    // 1008948), and until it is taken none of the four material quests are offered at all -- which is
    // why a Nexus weapon with nothing accepted has no work and the run used to stop dead.
    public const string QuestZodiac = "踏上黄道的征途";

    public const string QuestPonze = "滴水之恩";
    public const string QuestLabor = "挑战未知的工匠";
    public const string QuestMethod = "激情与梦想";
    public const string QuestMother = "慈母手中物";

    public const long GilVendorCost = 100_000;
    public const long SealsPerCore = 20_000;
    public const long PoeticsPerWater = 200;
    public const long DesynthSourceGil = 3_000;

    // ARR overworld TerritoryType ids for the vendor locations (map pin / teleport).
    private const uint UpperLaNoscea = 139;
    private const uint SouthernThanalan = 146;
    private const uint CoerthasCentralHighlands = 155;
    private const uint NorthShroud = 154;
    private const uint MorDhona = 156;
    private const uint WesternThanalan = 140;

    public static readonly IReadOnlyList<BravesMaterial> Materials = new[]
    {
        // ---- Grand Company seals: 4x Bombard Core (one per material quest) ----
        new BravesMaterial
        {
            ItemName = "大炎兽核心", Quantity = 4, Source = BravesSource.VendorSeals,
            FixedCost = SealsPerCore, Quest = "四个材料任务",
            Where = "大国防联军军需官（少尉及以上）",
        },

        // ---- Poetics: 4x Sacred Spring Water (one per material quest) ----
        new BravesMaterial
        {
            ItemName = "灵峰泉水", Quantity = 4, Source = BravesSource.VendorPoetics,
            FixedCost = PoeticsPerWater, Quest = "四个材料任务",
            Where = "任意 罗薇娜的代表，或 丧灵钟, 摩杜纳 的 希丝梅娜 / 奥里亚娜（诗学）",
            Territory = MorDhona, MapX = 22.7f, MapY = 6.7f,
        },

        // ---- Gil vendor items: 100,000 gil each, one per material quest ----
        new BravesMaterial
        {
            ItemName = "石绿湖水晶", Quantity = 1, Source = BravesSource.VendorGil,
            FixedCost = GilVendorCost, Quest = QuestPonze,
            Where = "杂货商，吉吉卢恩交易站, 拉诺西亚高地（X:26.1 Y:26.4）",
            Territory = UpperLaNoscea, MapX = 26.1f, MapY = 26.4f,
        },
        new BravesMaterial
        {
            ItemName = "亚拉戈树脂", Quantity = 1, Source = BravesSource.VendorGil,
            FixedCost = GilVendorCost, Quest = QuestLabor,
            Where = "商人兼修理工，遗忘绿洲, 南萨纳兰（X:15.9 Y:29.0）",
            Territory = SouthernThanalan, MapX = 15.9f, MapY = 29.0f,
        },
        new BravesMaterial
        {
            ItemName = "战神沙", Quantity = 1, Source = BravesSource.VendorGil,
            FixedCost = GilVendorCost, Quest = QuestMethod,
            Where = "商人兼修理工，白云崖前哨, 库尔札斯中央高地（X:12.0 Y:16.5）",
            Territory = CoerthasCentralHighlands, MapX = 12.0f, MapY = 16.5f,
        },
        new BravesMaterial
        {
            ItemName = "黄铜壶", Quantity = 1, Source = BravesSource.VendorGil,
            FixedCost = GilVendorCost, Quest = QuestMother,
            Where = "工具商兼修理工，林场水车, 黑衣森林北部林区（X:30.4 Y:19.7）",
            Territory = NorthShroud, MapX = 30.4f, MapY = 19.7f,
        },

        // ---- Crafted (HQ level-50 3-star) -- 8 items, 2 per material quest ----
        new BravesMaterial { ItemName = "高质的木柴", Source = BravesSource.Craft, Quest = QuestPonze,  CraftJob = "木工",     DesynthFrom = "年代久远的长枪" },
        new BravesMaterial { ItemName = "熔火指环",     Source = BravesSource.Craft, Quest = QuestPonze,  CraftJob = "雕金匠",     DesynthFrom = "年代久远的指环" },
        new BravesMaterial { ItemName = "高质的钵杵",   Source = BravesSource.Craft, Quest = QuestLabor,  CraftJob = "锻铁匠",    DesynthFrom = "年代久远的钵杵" },
        new BravesMaterial { ItemName = "高质的研钵",   Source = BravesSource.Craft, Quest = QuestLabor,  CraftJob = "铸甲匠",       DesynthFrom = "年代久远的研钵" },
        new BravesMaterial { ItemName = "高质的羊皮纸",   Source = BravesSource.Craft, Quest = QuestMethod, CraftJob = "制革匠", DesynthFrom = "年代久远的魔导书" },
        new BravesMaterial { ItemName = "高质的安定粉",   Source = BravesSource.Craft, Quest = QuestMethod, CraftJob = "炼金术士",     DesynthFrom = "年代久远的药瓶" },
        new BravesMaterial { ItemName = "高质的古布料",    Source = BravesSource.Craft, Quest = QuestMother, CraftJob = "裁衣匠",        DesynthFrom = "年代久远的法袍" },
        new BravesMaterial { ItemName = "秘制鳗鱼派", Source = BravesSource.Craft, Quest = QuestMother, CraftJob = "烹调师", DesynthFrom = "年代久远的酒瓶" },

        // ---- Desynth source items: 3,000 gil each, only needed if crafting ----
        new BravesMaterial { ItemName = "年代久远的长枪",    Source = BravesSource.DesynthSource, FixedCost = DesynthSourceGil, Quest = QuestPonze,  Where = "商人兼修理工，白银集市, 西萨纳兰（分解 古枪杆 获得）", Territory = WesternThanalan, MapX = 25.0f, MapY = 24.6f },
        new BravesMaterial { ItemName = "年代久远的指环",     Source = BravesSource.DesynthSource, FixedCost = DesynthSourceGil, Quest = QuestPonze,  Where = "商人兼修理工，白银集市, 西萨纳兰（分解 古火眼石 获得）", Territory = WesternThanalan, MapX = 25.0f, MapY = 24.6f },
        new BravesMaterial { ItemName = "年代久远的钵杵",   Source = BravesSource.DesynthSource, FixedCost = DesynthSourceGil, Quest = QuestLabor,  Where = "商人兼修理工，白银集市, 西萨纳兰（分解 古钵杵头 获得）", Territory = WesternThanalan, MapX = 25.0f, MapY = 24.6f },
        new BravesMaterial { ItemName = "年代久远的研钵",   Source = BravesSource.DesynthSource, FixedCost = DesynthSourceGil, Quest = QuestLabor,  Where = "商人兼修理工，白银集市, 西萨纳兰（分解 古研钵碎片 获得）", Territory = WesternThanalan, MapX = 25.0f, MapY = 24.6f },
        new BravesMaterial { ItemName = "年代久远的魔导书", Source = BravesSource.DesynthSource, FixedCost = DesynthSourceGil, Quest = QuestMethod, Where = "商人兼修理工，白银集市, 西萨纳兰（分解 古羊皮纸 获得）", Territory = WesternThanalan, MapX = 25.0f, MapY = 24.6f },
        new BravesMaterial { ItemName = "年代久远的药瓶",    Source = BravesSource.DesynthSource, FixedCost = DesynthSourceGil, Quest = QuestMethod, Where = "商人兼修理工，白银集市, 西萨纳兰（分解 干燥以太药 获得）", Territory = WesternThanalan, MapX = 25.0f, MapY = 24.6f },
        new BravesMaterial { ItemName = "年代久远的法袍",     Source = BravesSource.DesynthSource, FixedCost = DesynthSourceGil, Quest = QuestMother, Where = "商人兼修理工，白银集市, 西萨纳兰（分解 肮脏的古布料 获得）", Territory = WesternThanalan, MapX = 25.0f, MapY = 24.6f },
        new BravesMaterial { ItemName = "年代久远的酒瓶", Source = BravesSource.DesynthSource, FixedCost = DesynthSourceGil, Quest = QuestMother, Where = "商人兼修理工，白银集市, 西萨纳兰（分解 珍藏料酒 获得）", Territory = WesternThanalan, MapX = 25.0f, MapY = 24.6f },

        // ---- Dungeon drops: 16 total, 4 per material quest (untradable; must be farmed) ----
        // RequestedAtSequences = the live BravesQuest sequence(s) at which the quest actually asks for
        // the drop (calibrated in-game via /relic bravesseq -- see 08:14/08:37 (Ponze), 08:38-08:44
        // (Mother), 11:09 (Method) logs). Ponze bundles obtain+deliver per wiki step, so its dungeon
        // steps land on even sequences (2, 4); Method/Mother count each obtain/deliver, so odd (1,3,5,7 /
        // 3,5).
        //
        // ALL FOUR are now confirmed against the game's own Quest.TodoParams, whose ToDoCompleteSeq is
        // this same live sequence value and whose ToDoLocation names the duty: Ponze 2,2,4,4 / Labor
        // 2,2,4,4 / Method 1,3,5,7 / Mother 3,3,3,5. Every number below matches, including the Labor
        // pair that had only been derived by analogy.
        new BravesMaterial { ItemName = "巴特拉尔的尖角",   Source = BravesSource.DungeonDrop, Quest = QuestPonze, Where = "山中战线泽梅尔要塞",           RequestedAtSequences = new[] { 2 } },
        new BravesMaterial { ItemName = "6号哥布林钢板", Source = BravesSource.DungeonDrop, Quest = QuestPonze, Where = "纷争要地布雷福洛克斯野营地", RequestedAtSequences = new[] { 2 } },
        new BravesMaterial { ItemName = "那罗希摩的皮膜",      Source = BravesSource.DungeonDrop, Quest = QuestPonze, Where = "剑斗领域日影地修炼所",            RequestedAtSequences = new[] { 4 } },
        new BravesMaterial { ItemName = "芬里尔的尖牙",         Source = BravesSource.DungeonDrop, Quest = QuestPonze, Where = "凛冽洞天披雪大冰壁",                  RequestedAtSequences = new[] { 4 } },

        // Labor of Love: CORRECTED from a live /relic bravesseq (2026-07-18). The quest was stuck at
        // sequence 2 with Vale Bubo (seq 2) obtained but Voidweave NOT held, so seq 2 requests BOTH -- the
        // same 2-per-batch shape A Ponze of Flesh was OBSERVED to use (seq 2 pair, seq 4 pair). These quests
        // auto-advance on OBTAINING a batch (Ponze holds its seq-2 pair at seq 3, un-delivered), so a single
        // held item leaving the quest parked proves the batch needs the other one too. The earlier 2/3/5/6
        // "one per sequence" was a bad guess. The seq-4 pair (derived by analogy at the time) is now
        // confirmed by Quest.TodoParams: seq 4 points at The Lost City of Amdapor and Sastasha (Hard).
        new BravesMaterial { ItemName = "黄辉石",      Source = BravesSource.DungeonDrop, Quest = QuestLabor, Where = "毒雾洞窟黄金谷",          RequestedAtSequences = new[] { 2 } },
        new BravesMaterial { ItemName = "虚无魔布",      Source = BravesSource.DungeonDrop, Quest = QuestLabor, Where = "恶灵府邸静语庄园",     RequestedAtSequences = new[] { 2 } },
        new BravesMaterial { ItemName = "无限城纸片", Source = BravesSource.DungeonDrop, Quest = QuestLabor, Where = "腐坏遗迹无限城市街古迹", RequestedAtSequences = new[] { 4 } },
        new BravesMaterial { ItemName = "苍茫玉",   Source = BravesSource.DungeonDrop, Quest = QuestLabor, Where = "逆转要害沙斯塔夏溶洞",         RequestedAtSequences = new[] { 4 } },

        new BravesMaterial { ItemName = "冬贝利王的血液", Source = BravesSource.DungeonDrop, Quest = QuestMethod, Where = "神灵圣域放浪神古神殿",         RequestedAtSequences = new[] { 1 } },
        new BravesMaterial { ItemName = "岩窟王的血液",  Source = BravesSource.DungeonDrop, Quest = QuestMethod, Where = "骚乱坑道铜铃铜山",        RequestedAtSequences = new[] { 3 } },
        new BravesMaterial { ItemName = "克拉肯的血液",        Source = BravesSource.DungeonDrop, Quest = QuestMethod, Where = "财宝传说破舰岛",              RequestedAtSequences = new[] { 5 } },
        new BravesMaterial { ItemName = "代言者的血液",    Source = BravesSource.DungeonDrop, Quest = QuestMethod, Where = "苏醒遗迹喀恩埋没圣堂", RequestedAtSequences = new[] { 7 } },

        new BravesMaterial { ItemName = "古城的秘宝",                Source = BravesSource.DungeonDrop, Quest = QuestMother, Where = "邪教驻地无限城古堡",                RequestedAtSequences = new[] { 3 } },
        new BravesMaterial { ItemName = "灯塔的秘宝",          Source = BravesSource.DungeonDrop, Quest = QuestMother, Where = "领航明灯天狼星灯塔",               RequestedAtSequences = new[] { 3 } },
        new BravesMaterial { ItemName = "墓园的秘宝", Source = BravesSource.DungeonDrop, Quest = QuestMother, Where = "惨剧灵殿塔姆·塔拉墓园", RequestedAtSequences = new[] { 3 } },
        new BravesMaterial { ItemName = "城塞的秘宝",        Source = BravesSource.DungeonDrop, Quest = QuestMother, Where = "激战城塞石卫塔",       RequestedAtSequences = new[] { 5 } },
    };

    private static readonly Dictionary<string, uint> IdByName = new(StringComparer.OrdinalIgnoreCase);
    // The 16 dungeon-drop materials are Key Items (EventItem sheet), which are NOT in the Item
    // sheet and live in the separate KeyItems container. Resolved here so they can be counted via
    // GameState.KeyItemCount -- ItemId()/GetInventoryItemCount always return 0 for them.
    private static readonly Dictionary<string, uint> KeyIdByName = new(StringComparer.OrdinalIgnoreCase);
    // CN EventItem enumeration can omit these old key items at plugin load; keep their row ids
    // as a fallback (language-independent, one row per dungeon drop).
    private static readonly Dictionary<string, uint> KeyItemIdFallbacks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["巴特拉尔的尖角"] = 2001528,
        ["6号哥布林钢板"] = 2001529,
        ["那罗希摩的皮膜"] = 2001530,
        ["芬里尔的尖牙"] = 2001531,
        ["黄辉石"] = 2001532,
        ["虚无魔布"] = 2001533,
        ["无限城纸片"] = 2001534,
        ["苍茫玉"] = 2001535,
        ["冬贝利王的血液"] = 2001536,
        ["岩窟王的血液"] = 2001537,
        ["克拉肯的血液"] = 2001538,
        ["代言者的血液"] = 2001539,
        ["古城的秘宝"] = 2001540,
        ["灯塔的秘宝"] = 2001541,
        ["墓园的秘宝"] = 2001542,
        ["城塞的秘宝"] = 2001543,
    };

    private static readonly List<string> Unresolved = new();
    private static bool _resolved;

    // Item-sheet id for a Braves material name, or 0 if it did not resolve (including every
    // Key Item, which is never in the Item sheet -- use KeyItemId for those).
    public static uint ItemId(string name)
    {
        Ensure();
        return IdByName.TryGetValue(name.Trim(), out var id) ? id : 0u;
    }

    // EventItem-sheet id for a Braves material that is a Key Item (the 16 dungeon drops), or 0.
    // Key items live in the KeyItems container and are counted via GameState.KeyItemCount; the
    // normal ItemId()/InventoryCount path never sees them.
    public static uint KeyItemId(string name)
    {
        Ensure();
        return KeyIdByName.TryGetValue(name.Trim(), out var id) ? id : 0u;
    }

    // The exact in-game item name (canonical casing) for an item id, or empty. Used for the
    // planner display and click-to-copy so names match the game / market board exactly.
    // Cached: the window calls this per visible row per frame, and the sheet lookup +
    // SeString decode allocates every time; item names never change within a session.
    private static readonly Dictionary<uint, string> GameNameCache = new();

    public static string GameName(uint itemId)
    {
        if (itemId == 0)
            return string.Empty;
        if (GameNameCache.TryGetValue(itemId, out var cached))
            return cached;
        string name;
        try
        {
            name = Plugin.DataManager.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.Name.ExtractText() ?? string.Empty;
        }
        catch { name = string.Empty; }
        GameNameCache[itemId] = name;
        return name;
    }

    // The four repeatable material quests, for detecting which one is active.
    public static readonly IReadOnlyList<string> MaterialQuests = new[] { QuestPonze, QuestLabor, QuestMethod, QuestMother };

    // The stage's quests in the order they must be ACCEPTED. The umbrella comes first because nothing
    // else is offered until it is taken; the four material quests follow and may all be active at once,
    // in any order.
    public static readonly IReadOnlyList<string> AcceptOrder =
        new[] { QuestZodiac, QuestPonze, QuestLabor, QuestMethod, QuestMother };

    // ---- Quest rewards: the per-quest "already delivered" witness ----
    //
    // Each material quest REWARDS one untradable item at its final turn-in (Quest.Reward[0], verified
    // against XIVAPI v2 2026-08-08: A Ponze of Flesh -> Book of Skylight, Labor of Love -> Zodium,
    // Method in His Malice -> Zodiac Scroll, A Treasured Mother -> Flawless Alexandrite), and the
    // stage finisher ('His Dark Materia' at Gerolt, or Jalzahn's repeat-weapon 'Zodiac Weapon
    // Recreation') consumes all four at the END of the stage. So holding a reward is the one
    // game-state proof that its quest is finished FOR THE WEAPON IN PROGRESS. The quests themselves
    // cannot testify -- they are repeatable, so a just-completed one reads sequence 0, exactly like
    // never accepted -- and the materials cannot either, being consumed at each hand-over. Without
    // this witness the engine re-accepted 'A Ponze of Flesh' the moment it was completed, then looped
    // on a Papana "report" the fresh quest could not advance.
    public static string RewardItemName(string questName)
        => (questName?.Trim() ?? string.Empty) switch
        {
            QuestPonze  => "«星天文书»",
            QuestLabor  => "黄道物质",
            QuestMethod => "黄道书卷",
            QuestMother => "无瑕的星光变石",
            _ => string.Empty,
        };

    // Latched only once EVERY reward name resolved: a partial scan (the Item sheet still loading,
    // or a name drifting after a game patch) must retry, because an unresolved reward silently
    // reads "not delivered" and re-enables the exact re-accept loop the witness exists to stop.
    // The retry is rate-limited (the AutoDiscard pattern): QuestDelivered is asked per frame by
    // the planner window, and an unresolvable name must not rescan the whole Item sheet each call.
    private static readonly Dictionary<string, uint> RewardItemIdFallbacks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["«星天文书»"] = 9506u,
        ["黄道物质"]   = 9507u,
        ["黄道书卷"]   = 9508u,
        ["无瑕的星光变石"] = 9509u,
    };

    private static readonly Dictionary<string, uint> QuestIdFallbacks = new(StringComparer.OrdinalIgnoreCase)
    {
        [QuestZodiac] = 65892u,
        [QuestPonze]  = 65893u,
        [QuestLabor]  = 65894u,
        [QuestMethod] = 65895u,
        [QuestMother] = 65896u,
        ["大器晚成"]  = 65897u,
    };

    private static Dictionary<string, uint>? _rewardIds;
    private static Dictionary<string, uint>? _rewardPartial;
    private static long _rewardRetryAt;
    private static int _rewardWarnedCount = -1;
    private const long RewardRetryMs = 2000;

    public static uint RewardItemId(string questName)
    {
        var name = RewardItemName(questName);
        if (name.Length == 0)
            return 0;
        var map = _rewardIds;
        if (map == null)
        {
            if (_rewardPartial != null && Environment.TickCount64 < _rewardRetryAt)
            {
                map = _rewardPartial;
            }
            else
            {
                _rewardRetryAt = Environment.TickCount64 + RewardRetryMs;
                var wanted = new List<string>();
                foreach (var quest in MaterialQuests)
                    wanted.Add(RewardItemName(quest));
                map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var item in Plugin.DataManager.GetExcelSheet<Item>())
                    {
                        var n = item.Name.ExtractText().Trim();
                        if (n.Length != 0 && wanted.Contains(n, StringComparer.OrdinalIgnoreCase) && !map.ContainsKey(n))
                            map[n] = item.RowId;
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.Warning($"Relicable: Braves reward lookup failed: {ex.Message}");
                }
                if (map.Count == MaterialQuests.Count)
                    _rewardIds = map;
                else
                {
                    _rewardPartial = map;
                    // Edge-triggered on the resolved count: the retry itself is silent (it re-runs
                    // every RewardRetryMs while callers poll), or a permanently unresolvable name
                    // (non-English client, post-patch rename) would warn every 2 seconds forever.
                    if (map.Count != _rewardWarnedCount)
                    {
                        _rewardWarnedCount = map.Count;
                        Plugin.Log.Warning($"Relicable: only {map.Count} of {MaterialQuests.Count} Braves reward " +
                                           "item names resolved; the delivered-quest witness is degraded until they do.");
                    }
                }
            }
        }
        if (map.TryGetValue(name, out var id) && id != 0)
            return id;
        return RewardItemIdFallbacks.TryGetValue(name, out var fallback) ? fallback : 0u;
    }

    // True when the quest's reward item is in the bags: the quest is DELIVERED for the weapon in
    // progress and must not be re-accepted, reported to, or farmed for until the stage finisher
    // consumes the reward. Deliberately unconditional (no RepeatCompletedStages escape): even on a
    // repeat build, a banked reward means the next finisher is already fed and re-running the quest
    // buys nothing. Reads bags + armoury (InventoryCount); a reward parked on a retainer is
    // invisible and the quest would look runnable again -- keep the four in your inventory.
    public static bool QuestDelivered(string questName)
    {
        var id = RewardItemId(questName);
        return id != 0 && Steps.GameState.InventoryCount(id) > 0;
    }

    // How many of the four material quests are delivered (reward banked). Drives the shopping
    // list's stage-wide rows, whose authored quantity is one per quest.
    public static int DeliveredQuestCount()
    {
        var n = 0;
        foreach (var quest in MaterialQuests)
            if (QuestDelivered(quest))
                n++;
        return n;
    }

    // A material quest's current destination NPC: its ENpcResident data id, the overworld
    // TerritoryType to teleport to, an approach anchor (world X/Y/Z from the Level sheet; the
    // NpcInteractor homes on the live NPC by data id once it streams in, so the anchor only needs
    // to be near it), and a human location.
    private sealed record BravesNpc(string Npc, uint DataId, uint Territory, Vector3 Pos, string Where);

    // The quest's BOOKEND NPC: who you accept from and who you hand the finished set to. This is
    // Quest.IssuerStart / Quest.TargetEnd, and for three of the four quests it is also who you report
    // each dungeon batch to -- but NOT for A Treasured Mother, so never use it for a report. See
    // Reporter below.
    private static BravesNpc? Bookend(string? questName)
        => (questName?.Trim() ?? string.Empty) switch
        {
            // The umbrella quest is Jalzahn's, at the Hyrstmill anvil -- the same NPC and approach spot
            // the four relic enhancements use (NexusData), so it is taken from there rather than
            // re-authored here.
            QuestZodiac => new("加尔赞", NexusData.JalzahnNpcId, NexusData.JalzahnTerritory,
                NexusData.JalzahnPosition, "林场水车, 黑衣森林北部林区"),
            QuestPonze  => new("帕帕娜",       1010809, 156, new Vector3(73.1265f, 33.0666f, -704.391f), "丧灵钟, 摩杜纳"),
            QuestLabor  => new("盖丁·斯塔", 1006971, 156, new Vector3(24.3083f, 29.0217f, -726.856f), "丧灵钟, 摩杜纳"),
            QuestMethod => new("阿德金",        1010810, 141, new Vector3(109.488f, 31f,      -388.829f), "黑尘驿站, 中萨纳兰"),
            QuestMother => new("布兰格维茵",    1006981, 156, new Vector3(25.7269f, 29f,      -738.206f), "丧灵钟, 摩杜纳"),
            _ => null,
        };

    // Who a quest sends you BACK to between dungeon batches. Three of the four keep you with the
    // quest giver; A Treasured Mother does not -- Brangwine hands you off to Ealdwine at Swiftperch
    // in Western La Noscea, and every intermediate report goes to him (only the final turn-in returns
    // to Brangwine). Reading the bookend NPC for a report is exactly the bug this split fixes.
    private static BravesNpc? Reporter(string? questName)
        => (questName?.Trim() ?? string.Empty) switch
        {
            QuestMother => new("艾尔德瓦因", 1010811, 138, new Vector3(645.282f, 5.632f, 551.612f), "雨燕塔殖民地, 西拉诺西亚"),
            var other => Bookend(other),
        };

    // A stage quest that is itself gated behind ANOTHER quest, beyond the umbrella every material
    // quest needs. Only A Treasured Mother has one: Quest 65896's PreviousQuest[1] is 66676 "One Man's
    // Trash", a Ealdwine sidequest at Swiftperch in Western La Noscea (its own prerequisite is the
    // Novus quest 66998, so it is available by the time you get here). Until it is COMPLETE, Brangwine
    // does not offer A Treasured Mother at all -- a trip to her can only come back empty-handed, which
    // is exactly what "it didn't pick up A Treasured Mother" was.
    //
    // Not automatable here: One Man's Trash is an ordinary sidequest with its own search/talk steps,
    // which is a quest engine's job, not this one's. So it is DETECTED and named instead of attempted.
    // (Ealdwine being its giver is also why he is where A Treasured Mother reports between batches --
    // see Reporter above.)
    public static (uint QuestId, string Name, string Npc, string Where) Prerequisite(string questName)
        => (questName?.Trim() ?? string.Empty) switch
        {
            QuestMother => (66676u, "寻宝猎人的人间惨剧", "艾尔德瓦因", "雨燕塔殖民地, 西拉诺西亚"),
            _ => (0u, string.Empty, string.Empty, string.Empty),
        };

    // Who OFFERS a quest (Quest.IssuerStart), for the trip that ACCEPTS it. Deliberately not
    // TurnInNpc: that answers "who now?" for a quest already in progress, and for A Treasured Mother
    // that is Ealdwine, who cannot give you the quest.
    public static (string Npc, uint DataId, uint Territory, Vector3 Pos, string Where) QuestGiver(string questName)
    {
        var giver = Bookend(questName);
        return giver == null
            ? (string.Empty, 0u, 0u, Vector3.Zero, string.Empty)
            : (giver.Npc, giver.DataId, giver.Territory, giver.Pos, giver.Where);
    }

    // The sequence a material quest parks at for its final turn-in (Quest.TodoParams' last entry).
    private const int FinalSequence = 255;

    // Where the quest wants you at `sequence` (GameState.QuestSequence): its ENpcResident data id,
    // territory, an approach anchor and a human location. Empty tuple when it does not resolve.
    //
    // The authored tables above are only a FALLBACK. The primary source is the quest's own
    // Quest.TodoParams, whose ToDoCompleteSeq is the live sequence value and whose ToDoLocation is
    // the Level row the game itself points its objective marker at -- so this answers "who now?"
    // from game data instead of a transcription that can be (and was) wrong. Sequences whose
    // objective is a dungeon rather than an NPC resolve to nothing and fall through.
    //
    // sequence <= 0 means "unknown": the caller gets the bookend NPC, which is the right answer for
    // accepting and for the final turn-in.
    public static (string Npc, uint DataId, uint Territory, Vector3 Pos, string Where) TurnInNpc(
        string questName, int sequence = 0)
    {
        var target = FromQuestSheet(questName, sequence)
                     ?? (sequence is > 1 and < FinalSequence ? Reporter(questName) : Bookend(questName));
        return target == null
            ? (string.Empty, 0u, 0u, Vector3.Zero, string.Empty)
            : (target.Npc, target.DataId, target.Territory, target.Pos, target.Where);
    }

    // ENpcResident row ids occupy this block. A Level row's Object can also be an EObj / battle NPC
    // (a dungeon entrance, for instance), which is not somebody we can walk up to and talk to.
    private const uint ENpcFirst = 1_000_000;
    private const uint ENpcLast = 2_000_000;

    private static readonly Dictionary<(uint Quest, int Seq), BravesNpc?> SheetTargets = new();

    // The NPC the quest's own objective marker points at for this sequence, or null when that
    // sequence has no NPC objective (it is a dungeon) or the sheet read fails.
    private static BravesNpc? FromQuestSheet(string questName, int sequence)
    {
        var questId = MaterialQuestId(questName);
        if (questId == 0 || sequence <= 0 || sequence > byte.MaxValue)
            return null;

        var key = (questId, sequence);
        if (SheetTargets.TryGetValue(key, out var cached))
            return cached; // negative results are cached too; the sheets never change in a session

        BravesNpc? found = null;
        try
        {
            if (Plugin.DataManager.GetExcelSheet<Quest>().GetRowOrDefault(questId) is { } quest)
            {
                foreach (var todo in quest.TodoParams)
                {
                    if (todo.ToDoCompleteSeq != sequence)
                        continue;
                    foreach (var loc in todo.ToDoLocation)
                    {
                        if (loc.ValueNullable is not { } level)
                            continue;
                        var npcId = level.Object.RowId;
                        if (npcId < ENpcFirst || npcId >= ENpcLast)
                            continue; // a dungeon / object objective, not a person
                        var name = Plugin.DataManager.GetExcelSheet<ENpcResident>()
                            .GetRowOrDefault(npcId)?.Singular.ExtractText() ?? string.Empty;
                        var territory = level.Territory.RowId;
                        found = new BravesNpc(name, npcId, territory,
                            new Vector3(level.X, level.Y, level.Z), WhereLabel(npcId, territory));
                        break;
                    }
                    if (found != null)
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"Relicable: Braves turn-in lookup failed for '{questName}' seq {sequence}: {ex.Message}");
        }

        SheetTargets[key] = found;
        return found;
    }

    // Human location for a sheet-derived NPC: reuse the authored wording when it is one of the NPCs
    // we already describe (those name the settlement, not just the zone), else the zone name.
    private static string WhereLabel(uint npcId, uint territory)
    {
        foreach (var quest in MaterialQuests)
        {
            if (Bookend(quest) is { } b && b.DataId == npcId)
                return b.Where;
            if (Reporter(quest) is { } r && r.DataId == npcId)
                return r.Where;
        }
        try
        {
            return Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)
                ?.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty;
        }
        catch { return string.Empty; }
    }

    private static Dictionary<string, uint>? _questIds;

    // Quest-sheet row id for a material quest name (case-insensitive), or verified static fallback.
    public static uint MaterialQuestId(string questName)
    {
        if (string.IsNullOrWhiteSpace(questName))
            return 0;
        var key = questName.Trim();
        _questIds ??= BuildQuestIds();
        if (_questIds.TryGetValue(key, out var id) && id != 0)
            return id;
        return QuestIdFallbacks.TryGetValue(key, out var fallback) ? fallback : 0u;
    }

    private static Dictionary<string, uint> BuildQuestIds()
    {
        var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var q in Plugin.DataManager.GetExcelSheet<Quest>())
            {
                var n = q.Name.ExtractText().Trim();
                if (!string.IsNullOrEmpty(n) && !map.ContainsKey(n))
                    map[n] = q.RowId;
            }
        }
        catch { /* leave empty */ }
        return map;
    }

    private static IReadOnlyList<uint>? _allIds;

    // Every resolved material item id, for a single Universalis price fetch. Cached: the
    // retainer scanner asks for this on every scan tick while a retainer is open, and the
    // resolved set is fixed game data.
    public static IReadOnlyList<uint> AllItemIds()
    {
        if (_allIds != null)
            return _allIds;
        Ensure();
        return _allIds = IdByName.Values.Where(v => v != 0).Distinct().ToList();
    }

    // Resolved ids for TRADABLE materials only. Untradable items (the dungeon drops) have no
    // market listings, so fetching them just yields Universalis errors; excluding them keeps
    // the price status clean. Cached: called every frame by the Braves window's EnsurePrices,
    // and tradability is fixed game data.
    private static IReadOnlyList<uint>? _tradableIds;

    public static IReadOnlyList<uint> TradableItemIds()
    {
        if (_tradableIds != null)
            return _tradableIds;
        Ensure();
        var ids = new List<uint>();
        try
        {
            var items = Plugin.DataManager.GetExcelSheet<Item>();
            foreach (var id in IdByName.Values.Where(v => v != 0).Distinct())
                if (items.GetRowOrDefault(id) is { IsUntradable: false })
                    ids.Add(id);
        }
        catch { return AllItemIds(); } // transient failure: do not cache the fallback
        _tradableIds = ids;
        return ids;
    }

    // Tradability check for a single resolved id (backed by the same cached list).
    public static bool IsTradable(uint itemId)
        => itemId != 0 && TradableItemIds().Contains(itemId);

    private static Dictionary<string, uint>? _dungeonCfc;

    // ContentFinderCondition row id for a dungeon name (case-insensitive), or 0. Used to open
    // the Duty Finder for a dungeon-drop material; the CFC row id is what OpenRegularDuty takes.
    public static uint DungeonCfcId(string dungeonName)
    {
        if (string.IsNullOrWhiteSpace(dungeonName))
            return 0;
        _dungeonCfc ??= BuildDungeonCfc();
        return _dungeonCfc.TryGetValue(dungeonName.Trim(), out var id) ? id : 0u;
    }

    private static Dictionary<string, uint> BuildDungeonCfc()
    {
        var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var cfc in Plugin.DataManager.GetExcelSheet<ContentFinderCondition>())
            {
                var n = cfc.Name.ExtractText().Trim();
                if (!string.IsNullOrEmpty(n) && !map.ContainsKey(n))
                    map[n] = cfc.RowId;
            }
        }
        catch { /* leave empty */ }
        return map;
    }

    // Names that did not resolve in the Item sheet (diagnostics; verify in-game).
    public static IReadOnlyList<string> UnresolvedNames()
    {
        Ensure();
        return Unresolved;
    }

    private static Dictionary<uint, ushort>? _recipeByItem;

    // Recipe-sheet row id that produces a given item id (first matching recipe), or 0.
    // Artisan's CraftItem IPC takes a recipe id (ushort), so the planner resolves the
    // craftables' recipes here. Built lazily and cached; recipes above ushort range are
    // skipped (the Braves craftables are all low-id ARR recipes).
    public static ushort RecipeId(uint itemId)
    {
        if (itemId == 0)
            return 0;
        _recipeByItem ??= BuildRecipeMap();
        return _recipeByItem.TryGetValue(itemId, out var r) ? r : (ushort)0;
    }

    private static Dictionary<uint, ushort> BuildRecipeMap()
    {
        var map = new Dictionary<uint, ushort>();
        try
        {
            foreach (var recipe in Plugin.DataManager.GetExcelSheet<Recipe>())
            {
                if (recipe.RowId == 0 || recipe.RowId > ushort.MaxValue)
                    continue;
                var result = recipe.ItemResult.RowId;
                if (result != 0 && !map.ContainsKey(result))
                    map[result] = (ushort)recipe.RowId;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"Relicable: Braves recipe map failed: {ex.Message}");
        }
        return map;
    }

    private static long _ensureRetryAt;
    private static int _ensurePartialAttempts;

    private static void Ensure()
    {
        if (_resolved)
            return;
        if (Environment.TickCount64 < _ensureRetryAt)
            return;
        _ensureRetryAt = Environment.TickCount64 + 2000;

        try
        {
            Unresolved.Clear();
            var byName = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in Plugin.DataManager.GetExcelSheet<Item>())
            {
                var n = item.Name.ExtractText().Trim();
                if (!string.IsNullOrEmpty(n) && !byName.ContainsKey(n))
                    byName[n] = item.RowId;
            }

            // The dungeon drops (Horn of the Beast, Sickle Fang, ...) are Key Items, i.e. rows of
            // the EventItem sheet -- not the Item sheet -- so they are resolved separately here.
            var keyByName = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (var ev in Plugin.DataManager.GetExcelSheet<EventItem>())
            {
                var n = ev.Name.ExtractText().Trim();
                if (!string.IsNullOrEmpty(n) && !keyByName.ContainsKey(n))
                    keyByName[n] = ev.RowId;
            }

            foreach (var m in Materials)
            {
                var key = m.ItemName.Trim();
                if (IdByName.ContainsKey(key) || KeyIdByName.ContainsKey(key))
                    continue;
                if (byName.TryGetValue(key, out var id))
                    IdByName[key] = id;
                else if (keyByName.TryGetValue(key, out var kid))
                    KeyIdByName[key] = kid; // a Key Item (dungeon drop): counted via KeyItemCount
                else if (KeyItemIdFallbacks.TryGetValue(key, out var fallback))
                    KeyIdByName[key] = fallback;
                else
                    Unresolved.Add(m.ItemName);
            }

            if (IdByName.Count > 0 && Unresolved.Count == 0)
                _resolved = true;

            if (Unresolved.Count > 0)
            {
                _ensurePartialAttempts++;
                if (_ensurePartialAttempts == 1 || _ensurePartialAttempts == 5)
                    Plugin.Log.Warning($"Relicable: Braves catalog has {Unresolved.Count} unresolved name(s): {string.Join(", ", Unresolved)}");
                if (IdByName.Count > 0 && _ensurePartialAttempts >= 5)
                    _resolved = true;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"Relicable: Braves catalog resolution failed: {ex.Message}");
        }
    }
}
