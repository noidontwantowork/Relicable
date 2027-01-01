using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Relicable.Model;

namespace Relicable.BaseRelic;

// Static content for the "复苏的上古武器" (base 2-star) stage, transcribed from the
// FFXIV Console Games Wiki (Zodiac_Weapons/Quest), then adapted to the CN client.
// All item, object and quest names are the CN sheet values (国服 EXD), resolved to
// ids at runtime by BaseRelicCatalog / QuestManager lookups in the catalog.
//
// TerritoryType ids feed the deferred in-zone routing pass (teleport-to-zone then
// vnavmesh to the map coordinate); they are stable ARR overworld ids. The map
// coordinates are the values the wiki lists.
public static class BaseRelicData
{
    // The one-time quest that unlocks the relic line (Nedrick Ironheart, Vesper Bay).
    public const string UnlockQuestName = "传说中的武器工匠";

    // The base title of the relic quest. The LIVE quest is per job -- its journal title
    // is "复苏的上古武器 (<weapon>)" (e.g. "复苏的上古武器（无锋剑柯塔纳）") -- so detection
    // builds the per-job name from this prefix plus the job's relic weapon name. The
    // bare prefix never resolves on its own, which is why a generic lookup failed.
    public const string RelicQuestName = "复苏的上古武器";

    // Gerolt (Hyrstmill, North Shroud) is the relic NPC for every job: the line is accepted
    // from him and every part is reported back to him to advance the quest. These constants
    // let the hunt/trial generator append the report-to-Gerolt turn-in after combat and each
    // trial, so the quest progresses hands-off. DataId and world position match the values
    // the Bard quest-path file (1125) uses.
    public const uint GeroltDataId = 1003075;
    public const uint GeroltTerritory = 154; // North Shroud (Hyrstmill)
    public static readonly Vector3 GeroltPosition = new(440.726f, -0.937455f, -62.1923f);

    // Rowena (Revenant's Toll, Mor Dhona) owns two journal steps in the middle of the line: the quest
    // sends you to her at sequence 6 ("for literature surrounding the hero associated with the relic"),
    // and the Amdapor Glyph is delivered to HER, not to Gerolt, at sequence 8. Neither was authored
    // before 1.5.2.1, which is what shifted the whole head of the sequence table.
    //
    // ENpcResident 1001304 is the Revenant's Toll Rowena specifically: six rows share the name
    // "罗薇娜" (one per hub she was added to), and the Level sheet places only this one in
    // TerritoryType 156 / Map 25 "摩杜纳" -- the others are Idyllshire (478) and later.
    //
    // The approach anchor is her own map coordinate, converted by MapCoords at generation time --
    // NOT Auriana's verified stall spot, which is ~90 yalms away (Auriana map (22.7, 6.7) -> world
    // (63.1, -737.8); Rowena (21.9, 5.1) -> world (~21, -819)). They are both "at 罗薇娜的 House of
    // Splendors" but not within streaming reach of each other, so the nearer-sounding reuse would
    // have parked the run at the wrong stall. The height is deliberately left unset so the navmesh
    // snaps it (MapCoords leaves world Y at 0), the same as every other authored stop.
    //
    // The coordinate matches the one part 4 already carries for the Revenant's Toll stop, and the
    // wiki's listing for her; the interactor homes on her live object by data id from there.
    public const uint RowenaDataId = 1001304;
    public const uint RowenaTerritory = 156; // Mor Dhona (Revenant's Toll)
    public const float RowenaMapX = 21.9f;
    public const float RowenaMapY = 5.1f;
    // Exact in-game position (read from the live object table 2026-10-23): she stands at
    // (25.59, 29.0, -825.38). The authored map coord resolves ~8y away and its XZ snaps the
    // approach onto the awning, so the generator/turn-in uses this instead.
    public static readonly System.Numerics.Vector3 RowenaPosition = new(25.59f, 29.0f, -825.38f);

    // The per-job relic quest title, e.g. "复苏的上古武器（无锋剑柯塔纳）". Empty for None.
    // CN Quest sheet uses full-width Chinese parentheses `（` `）`.
    public static string RelicQuestNameFor(RelicJob job)
    {
        var data = For(job);
        return data == null ? string.Empty : $"{RelicQuestName}（{data.RelicWeaponName}）";
    }

    // Verified static Quest-sheet row ids for each job's "复苏的上古武器" quest (fallback when
    // sheet name lookup is not yet ready or punctuation varies).
    public static uint QuestIdFor(RelicJob job) => job switch
    {
        RelicJob.Warrior   => 66655u,
        RelicJob.Paladin   => 66656u,
        RelicJob.Monk      => 66657u,
        RelicJob.Dragoon   => 66658u,
        RelicJob.BlackMage => 66659u,
        RelicJob.WhiteMage => 66660u,
        RelicJob.Bard      => 66661u,
        RelicJob.Summoner  => 66662u,
        RelicJob.Scholar   => 66663u,
        RelicJob.Ninja     => 67115u,
        _ => 0u,
    };

    // Every job's relic quest title, for the catalog to resolve up front.
    public static IEnumerable<string> AllRelicQuestNames()
        => RelicJobs.All.Select(RelicQuestNameFor).Where(s => s.Length > 0);

    // Upstream quest-path files are named with the English relic weapon (e.g.
    // "1119_复苏的上古武器 (Bravura).json"). The runtime data is localized, so the
    // filename's weapon is mapped back to its job through this alias table instead of
    // renaming the data files.
    private static readonly IReadOnlyDictionary<string, RelicJob> EnglishWeaponJobs =
        new Dictionary<string, RelicJob>(System.StringComparer.OrdinalIgnoreCase)
        {
            ["Curtana"] = RelicJob.Paladin,
            ["Holy Shield"] = RelicJob.Paladin,
            ["Bravura"] = RelicJob.Warrior,
            ["Gae Bolg"] = RelicJob.Dragoon,
            ["Sphairai"] = RelicJob.Monk,
            ["Yoshimitsu"] = RelicJob.Ninja,
            ["The Veil of Wiyu"] = RelicJob.Summoner,
            ["Veil of Wiyu"] = RelicJob.Summoner,
            ["Artemis Bow"] = RelicJob.Bard,
            ["Thyrus"] = RelicJob.WhiteMage,
            ["Stardust Rod"] = RelicJob.BlackMage,
            ["Omnilex"] = RelicJob.Scholar,
        };

    // The relic job whose reward weapon matches a name (e.g. "月神之弓" -> Bard,
    // "神圣盾" -> Paladin). None if no match. Used to resolve a quest-path file's
    // job from its filename.
    public static RelicJob JobForRelicWeapon(string weaponName)
    {
        if (string.IsNullOrWhiteSpace(weaponName))
            return RelicJob.None;
        foreach (var job in RelicJobs.All)
        {
            var d = For(job);
            if (d == null)
                continue;
            if (string.Equals(d.RelicWeaponName, weaponName, System.StringComparison.OrdinalIgnoreCase)
                || string.Equals(d.SecondaryRewardName, weaponName, System.StringComparison.OrdinalIgnoreCase))
                return job;
        }
        return EnglishWeaponJobs.TryGetValue(weaponName.Trim(), out var alias) ? alias : RelicJob.None;
    }

    // ---- TerritoryType ids (stable ARR overworld; confirm during the routing pass) ----
    private const uint WesternThanalan = 140;
    private const uint SouthernThanalan = 146;
    private const uint EasternThanalan = 145;
    private const uint OuterLaNoscea = 180;
    private const uint WesternLaNoscea = 138;
    private const uint EastShroud = 152;
    private const uint NorthShroud = 154;
    private const uint CoerthasCentralHighlands = 155;
    private const uint MorDhona = 156;

    // The ARR main-scenario finale. It gates accepting the relic line IN-GAME, but by design
    // it is NOT one of Relicable's checked/gating prerequisites: it is a general story gate,
    // not a one-time quest directly attached to the Zodiac line. The checker surfaces it as
    // informational context only (a first-timer sees why the line may not yet be acceptable),
    // and it never affects PrerequisitesMet.
    public const string MsqGateQuestName = "超越幻想，究极神兵";

    // ---- Checked prerequisites: one-time quests DIRECTLY attached to the Zodiac line ----
    // (read via QuestManager.IsQuestComplete). The line unlock itself is UnlockQuestName; the
    // MSQ finale is intentionally excluded (see MsqGateQuestName). These three are the
    // content-unlock quests the parts genuinely require, so they are checked and they gate.
    public static readonly IReadOnlyList<PrereqQuest> GlobalPrerequisites = new[]
    {
        new PrereqQuest("古堡恶灵", "解锁邪教驻地无限城古堡（无限城的石板，第 4 部分）"),
        new PrereqQuest("古神殿的阴影", "解锁神灵圣域放浪神古神殿（武器部件，第 2 部分）"),
        new PrereqQuest("情感传递之力", "解锁魔晶石镶嵌（用于第 2 部分）"),
    };

    // ---- The ten ordered quest parts (shared structure; per-job specifics in JobRelicData) ----
    //
    // THE QUEST-SEQUENCE MAP. Every gate below is a value from this table, which is the quest's
    // own journal, one entry per sequence, with the accept at 0. It is identical for all ten jobs
    // (only the weapon / stronghold / tome names differ):
    //
    //    0  accept "复苏的上古武器 (<weapon>)" from Gerolt (Hyrstmill, North Shroud)
    //    1  retrieve the timeworn <weapon> from the coffer in your job's beastman stronghold
    //    2  deliver the timeworn <weapon> to Gerolt
    //    3  deliver the class weapon melded with two Grade III materia to Gerolt
    //    4  the Weeping Saint -> "复苏的上古武器: The Chimera" -> obtain Alumina Salts
    //    5  deliver the Alumina Salts to Gerolt
    //    6  SPEAK WITH ROWENA at Revenant's Toll (Mor Dhona)
    //    7  obtain an Amdapor Glyph by clearing Amdapor Keep
    //    8  deliver the Amdapor Glyph to ROWENA
    //    9  deliver the copy of the hero's tome to Gerolt
    //   10  slay 24 beastmen (8 each of three types) with the unfinished relic equipped
    //   11  report the hunt to Gerolt
    //   12  Halatali -> "复苏的上古武器: The Hydra" with the unfinished relic equipped
    //   13  report the Hydra to Gerolt
    //   14  hand the unfinished <weapon> over to Gerolt
    //   15  Ifrit, The Bowl of Embers (Hard)   -> White-Hot Ember
    //   16  Garuda, The Howling Eye (Hard)     -> Howling Gale
    //   17  Titan, The Navel (Hard)            -> Hyperfused Ore
    //   18  deliver the three drops to Gerolt
    //   19  buy a Radz-at-Han Quenching Oil and deliver it to Gerolt (the final turn-in)
    //
    // CORRECTED in 1.5.2.1. The previous table had no entries for the two ROWENA steps (6 and 8),
    // so everything from the class weapon through the Amdapor Glyph was authored two sequences too
    // late: the Chimera sat at 6 (which is actually "speak with 罗薇娜"), the Alumina Salts
    // hand-over at 7, Amdapor Keep at 8. Reported live: parked on "Speak with 罗薇娜" at sequence 6
    // with the run trying to queue the Chimera. The tail (10 hunt, 12 Hydra, 14 hand-over, 15-17
    // primals, 18 delivery) was already right and is unchanged -- which is exactly why the error
    // was invisible: only the head was shifted, and it re-converged at 9.
    //
    // The two "calibrated live" notes that produced the old head (the Chimera reading 7, Amdapor
    // Keep reading 8) are wrong and have been removed; they cannot both hold with a hunt verified
    // at 10, because 4..10 has room for exactly the six journal entries listed above.
    public static readonly IReadOnlyList<QuestPart> GlobalParts = new[]
    {
        new QuestPart
        {
            Part = 1, Name = "破损的武器",
            Summary = "从本职业的蛮族据点取回破损的任务武器，然后向 盖罗尔特 报告。",
            // The generated start block recovers the weapon at sequence 1 and reports it at 2, so the
            // part is done once the quest advances past the report (seq >= 3, where it starts asking
            // for the melded class weapon).
            CompletedAtSequence = 3,
        },
        new QuestPart
        {
            Part = 2, Name = "职业武器",
            Summary = "获得职业武器并镶嵌两颗叁型魔晶石（需要完成「情感传递之力」），然后交给 盖罗尔特。" +
                      "购买与镶嵌无法自动完成，因此该步骤以 '<职业>: <武器> (<魔晶石> x2)' 形式呈现，" +
                      "并附市场布告板搜索与 Artisan 制作清单。",
            // ONE journal step, not three: "Deliver a materia-enhanced <weapon> to 盖罗尔特" is sequence 3.
            // Obtaining the weapon and melding the materia are player preparation the journal never
            // tracks -- the quest sits at 3 until Gerolt has the finished item -- so this is a [3, 4)
            // window, not the [3, 6) the old table used. See Data/ClassWeaponStep.
            ActiveFromSequence = 3,
            CompletedAtSequence = 4,
        },
        new QuestPart
        {
            Part = 3, Name = "完成「死化奇美拉讨伐战」",
            Summary = "在副本「死化奇美拉讨伐战」中击败死化奇美拉并获得矾土晶粒。",
            HaveItemName = "矾土晶粒",
            // The CFC name carries the ": The Chimera" suffix (the bare "复苏的上古武器" did not
            // resolve). Run via AutoDuty.
            DutyName = "死化奇美拉讨伐战",
            // The trial is journal step 4, the entry right after the melded class weapon is handed
            // over: it runs AT sequence 4 and the quest advances to 5 (deliver the Alumina Salts to
            // Gerolt) on the clear. The lower bound is what keeps it from being queued while the
            // quest is still asking for the class weapon -- with no bound its window was [0, N) and
            // the engine queued it the moment the quest was accepted.
            ActiveFromSequence = 4,
            CompletedAtSequence = 5,
            Location = new MapStop("死化奇美拉讨伐战入口（悲叹圣堂）", CoerthasCentralHighlands, 32.1f, 7.2f, 2.1f),
            Items = new[] { new MaterialReq("矾土晶粒", 1, MaterialSource.Trial, "死化奇美拉讨伐战（8 人副本）") },
        },
        new QuestPart
        {
            Part = 4, Name = "完成「邪教驻地无限城古堡」",
            Summary = "通关邪教驻地无限城古堡（普通）取得无限城的石板，交给 丧灵钟 的 罗薇娜，并购买 摩杜纳 的消耗品。随后照常推进任务线。",
            HaveItemName = "无限城的石板", ItemIsKeyItem = true,
            // The dungeon is journal step 7, and it is Rowena who asks for the glyph: the quest reaches
            // 7 only after speaking to her at Revenant's Toll (6). So the run window is [7, 8) -- the
            // clear advances the quest to 8, "deliver the Amdapor Glyph to 罗薇娜". The in-session
            // _relicRan flag prevents a re-clear at seq 7 while the glyph is already held.
            //
            // Amdapor Keep must NOT run before the Alumina Salts hand-over (5) or the Rowena visit (6)
            // -- reported live: "after the Chimera it tried to bring me into Amdapor Keep, but you have
            // to hand over the Alumina Salts to 盖罗尔特 first". Both intervening steps are now driven
            // (BaseRelicHuntGenerator), so the lower bound holds the dungeon until they are done.
            //
            // Post-clear tail, all automated: deliver the glyph to Rowena (8 -> 9), then deliver the
            // tome copy she gives you to Gerolt (9 -> 10, where the beastman hunt begins). The Auriana
            // vendor buys remain a manual seam except the final oil (BuyRadzOilExecutor).
            DutyName = "邪教驻地无限城古堡",
            ActiveFromSequence = 7,
            CompletedAtSequence = 8,
            Location = new MapStop("罗薇娜 / 奥里亚娜，丧灵钟", MorDhona, 21.9f, 5.0f, 0.5f),
            Items = new[]
            {
                new MaterialReq("无限城的石板", 1, MaterialSource.Dungeon, "邪教驻地无限城古堡（普通；非 Hard / Lost City）"),
                new MaterialReq("拉札罕淬火油", 1, MaterialSource.Vendor, "奥里亚娜，摩杜纳（15 诗学）"),
                new MaterialReq("萨维奈灵药", 3, MaterialSource.Vendor, "奥里亚娜，摩杜纳（每个 20 诗学；用于之后的天极步骤）"),
            },
        },
        new QuestPart
        {
            Part = 5, Name = "蛮族讨伐",
            Summary = "装备半成品古武，在据点讨伐 24 只蛮族（3 种各 8 只），然后向 盖罗尔特 报告。",
            // VERIFIED (quest text JobXxx001 + live /relic questwork): active at sequence 10, the
            // 24 kills are done at sequence 11, so the part is complete at seq >= 11. The Gerolt
            // report after the hunt then advances the quest to sequence 12 (where the Hydra begins).
            ActiveFromSequence = 10,
            CompletedAtSequence = 11,
        },
        new QuestPart
        {
            Part = 6, Name = "海德拉",
            Summary = "装备半成品古武，在副本「海德拉讨伐战」中击败海德拉。",
            DutyName = "海德拉讨伐战",
            // VERIFIED (quest text JobXxx001 + user live report): the Hydra becomes active at
            // sequence 12 -- AFTER the beastman-hunt report to Gerolt (seq 11 -> 12) -- and the duty
            // clears at sequence 13. So it must NOT run at seq 11 (the prior value 14 also left it
            // wrongly "incomplete" at seq 13 after the clear). Active from 12, complete at seq >= 13.
            ActiveFromSequence = 12,
            CompletedAtSequence = 13,
            Location = new MapStop("海德拉讨伐战入口（日影地修炼所旁）", EasternThanalan, 14.7f, 30.2f, 0.4f),
        },
        new QuestPart
        {
            Part = 7, Name = "伊弗利特之火",
            Summary = "在「伊弗利特歼灭战」中击败伊弗利特并获得伊弗利特之火。",
            HaveItemName = "伊弗利特之火", ItemIsKeyItem = true,
            // VERIFIED: the three primals run consecutively from seq 15 with NO Gerolt report between
            // them (a single delivery of all three items follows Titan) -- Ifrit active 15/done 16,
            // Garuda active 16/done 17, Titan active 17/done 18. The give-weapon-to-Gerolt step (seq
            // 14) precedes Ifrit, so Ifrit must not run before seq 15.
            ActiveFromSequence = 15,
            CompletedAtSequence = 16,
            Items = new[] { new MaterialReq("伊弗利特之火", 1, MaterialSource.Trial, "伊弗利特歼灭战") },
        },
        new QuestPart
        {
            Part = 8, Name = "迦楼罗之风",
            Summary = "在「迦楼罗歼灭战」中击败迦楼罗并获得迦楼罗之风。",
            HaveItemName = "迦楼罗之风", ItemIsKeyItem = true,
            ActiveFromSequence = 16,
            CompletedAtSequence = 17,
            Items = new[] { new MaterialReq("迦楼罗之风", 1, MaterialSource.Trial, "迦楼罗歼灭战") },
        },
        new QuestPart
        {
            Part = 9, Name = "泰坦之土",
            Summary = "在「泰坦歼灭战」中击败泰坦并获得泰坦之土，然后向 盖罗尔特 报告。",
            HaveItemName = "泰坦之土", ItemIsKeyItem = true,
            // Titan is the last combat (active 17, done 18); after the Navel (Hard) the quest goes to
            // the item-delivery turn-ins (seq 18 deliver the 3 drops, seq 19 deliver the oil).
            ActiveFromSequence = 17,
            CompletedAtSequence = 18,
            Items = new[] { new MaterialReq("泰坦之土", 1, MaterialSource.Trial, "泰坦歼灭战") },
        },
        new QuestPart
        {
            Part = 10, Name = "拉札罕淬火油",
            Summary = "从 奥里亚娜 再买一份淬火油，交给 盖罗尔特 换取成品古武。",
            // The final journal step (19). No CompletedAtSequence: the quest does not advance past this
            // one, it COMPLETES, so the oil objective keys on the quest being done (see AddOilTurnIn).
            ActiveFromSequence = 19,
            Location = new MapStop("奥里亚娜，丧灵钟（之后 盖罗尔特，林场水车）", MorDhona, 21.9f, 5.0f, 0.5f),
            Items = new[] { new MaterialReq("拉札罕淬火油", 1, MaterialSource.Vendor, "奥里亚娜，摩杜纳（15 诗学）") },
        },
    };

    // Consumables shared by every job (the Mor Dhona purchases). Radz-at-Han Quenching
    // Oil is bought twice (Part 4 and Part 10). Thavnairian Mist is for the subsequent
    // Zenith upgrade but is bought on the same trip per the wiki.
    private static readonly IReadOnlyList<MaterialReq> SharedConsumables = new[]
    {
        new MaterialReq("拉札罕淬火油", 2, MaterialSource.Vendor, "奥里亚娜，摩杜纳（每份 15 诗学；第 4 与第 10 部分）"),
        new MaterialReq("萨维奈灵药", 3, MaterialSource.Vendor, "奥里亚娜，摩杜纳（每份 20 诗学；用于天极强化）"),
    };

    // ---- Per-job content ----
    public static readonly IReadOnlyDictionary<RelicJob, JobRelicData> ByJob = BuildJobs();

    public static JobRelicData? For(RelicJob job)
        => job != RelicJob.None && ByJob.TryGetValue(job, out var d) ? d : null;

    // The QuestPart.CompletedAtSequence for a part number (0 = uncalibrated / not gated).
    public static int CompletedAtSequenceFor(int part)
    {
        foreach (var p in GlobalParts)
            if (p.Part == part)
                return p.CompletedAtSequence;
        return 0;
    }

    // The QuestPart.ActiveFromSequence for a part number (0 = no lower bound). Carried onto the
    // generated RelicObjective so the controller does not run a trial before the quest has
    // reached its step (e.g. the Hydra at seq 12, not while the seq-11 Gerolt report is pending).
    public static int ActiveFromSequenceFor(int part)
    {
        foreach (var p in GlobalParts)
            if (p.Part == part)
                return p.ActiveFromSequence;
        return 0;
    }

    // The QuestPart.CompletionQuestVariablesFlags for a part number (empty when none are
    // authored). Carried onto the generated RelicObjective so BaseRelicState can verify the
    // part the Questionable way (work-byte nibble match) in addition to the sequence gate.
    public static IReadOnlyList<QuestWorkValue?> CompletionFlagsFor(int part)
    {
        foreach (var p in GlobalParts)
            if (p.Part == part)
                return p.CompletionQuestVariablesFlags;
        return System.Array.Empty<QuestWorkValue?>();
    }

    // The full material list to stock for a job: the two meld materia, the class-weapon
    // crafting ingredients, and the shared Mor Dhona consumables. This is the basis of
    // the shopping list and the retainer-availability check.
    public static IReadOnlyList<MaterialReq> MaterialsFor(RelicJob job)
    {
        var data = For(job);
        if (data == null)
            return System.Array.Empty<MaterialReq>();
        return data.Materia
            .Concat(data.CraftMaterials)
            .Concat(SharedConsumables)
            .ToList();
    }

    private static Dictionary<RelicJob, JobRelicData> BuildJobs()
    {
        var jobs = new List<JobRelicData>
        {
            new()
            {
                Job = RelicJob.Paladin,
                RelicWeaponName = "无锋剑柯塔纳", SecondaryRewardName = "神圣盾",
                ClassWeaponName = "神风弯刀",
                BrokenWeapon = new MapStop("不悔战阵", SouthernThanalan, 31.2f, 18.2f),
                BrokenWeaponCoffer = new QuestCoffer(2002492, "宝箱", SouthernThanalan,
                    483.864f, 9.280f, -162.980f),
                Materia = Meld("刚柔魔晶石叁型"),
                CraftMaterials = new[]
                {
                    Node("玄铁矿", 3),
                    Wp("钝化神风弯刀", 1),
                    Craft("石蜥蜴的蛋", 1),
                },
                BeastmenHunt = new MapStop("不悔战阵", SouthernThanalan, 30f, 19f),
                Beastmen = new[]
                {
                    new BeastmanTarget("不悔枪兵", 27f, 20f),
                    new BeastmanTarget("不悔拳手", 23f, 21f),
                    new BeastmanTarget("不悔咒术法师", 29.7f, 19.1f),
                },
            },
            new()
            {
                Job = RelicJob.Warrior,
                RelicWeaponName = "勇悍斧",
                ClassWeaponName = "野蛮巨斧",
                BrokenWeapon = new MapStop("武伽玛罗武装矿山", OuterLaNoscea, 24.7f, 7.6f),
                BrokenWeaponCoffer = new QuestCoffer(2002491, "宝箱", OuterLaNoscea,
                    160.072f, 22.767f, -694.006f),
                Materia = Meld("刚柔魔晶石叁型"),
                CraftMaterials = new[]
                {
                    Node("玄铁矿", 3),
                    Wp("染血巨斧头", 1),
                    Craft("石蜥蜴的蛋", 1),
                },
                BeastmenHunt = new MapStop("武伽玛罗武装矿山", OuterLaNoscea, 23f, 10f),
                Beastmen = new[]
                {
                    new BeastmanTarget("武伽玛罗采石员", 21f, 5f),
                    new BeastmanTarget("武伽玛罗受施者", 22.6f, 7.0f),
                    new BeastmanTarget("武伽玛罗巡逻员", 23f, 9f),
                },
            },
            new()
            {
                Job = RelicJob.Dragoon,
                RelicWeaponName = "穿心枪盖博尔格",
                ClassWeaponName = "冠军骑枪",
                BrokenWeapon = new MapStop("风扬殖民地", CoerthasCentralHighlands, 34.2f, 24.3f),
                BrokenWeaponCoffer = new QuestCoffer(2002494, "宝箱", CoerthasCentralHighlands,
                    638.219f, 286.442f, 140.518f),
                Materia = Meld("武略魔晶石叁型"),
                CraftMaterials = new[]
                {
                    Node("云杉原木", 3),
                    Wp("染血骑枪尖", 1),
                },
                BeastmenHunt = new MapStop("风扬殖民地", CoerthasCentralHighlands, 34f, 21f),
                Beastmen = new[]
                {
                    new BeastmanTarget("风扬豪放猛士", 32f, 18f),
                    new BeastmanTarget("风扬迷雾术士", 31.2f, 17.2f),
                    // Gae Bolg's third mob is the SWIFTBEAK (verified in the quest text
                    // JobDrg001_01122); the Windtalon is the BARD relic's mob. Killing
                    // Windtalons never credits the Dragoon quest.
                    new BeastmanTarget("风扬敏捷战士", 34.7f, 22.2f),
                },
            },
            new()
            {
                Job = RelicJob.Monk,
                RelicWeaponName = "释法来",
                ClassWeaponName = "野性钢拳",
                BrokenWeapon = new MapStop("不悔战阵", SouthernThanalan, 32.6f, 18f),
                BrokenWeaponCoffer = new QuestCoffer(2002493, "宝箱", SouthernThanalan,
                    553.699f, 7.600f, -172.166f),
                Materia = Meld("武略魔晶石叁型"),
                CraftMaterials = new[]
                {
                    Node("玄铁矿", 3),
                    Wp("染血钢拳皮套", 1),
                },
                BeastmenHunt = new MapStop("不悔战阵", SouthernThanalan, 32f, 18f),
                Beastmen = new[]
                {
                    new BeastmanTarget("不悔枪兵", 27f, 20f),
                    new BeastmanTarget("不悔拳手", 23f, 21f),
                    new BeastmanTarget("不悔弓手", 23f, 21f),
                },
            },
            new()
            {
                Job = RelicJob.Ninja,
                RelicWeaponName = "吉光",
                ClassWeaponName = "吸血匕首",
                // Every CN EObjName for these quest coffers is "宝箱" (including Ninja's 2003951),
                // so DataId is the reliable discriminator where two coffers share a stronghold.
                BrokenWeapon = new MapStop("萨普沙产卵地", WesternLaNoscea, 12.8f, 15.3f),
                BrokenWeaponCoffer = new QuestCoffer(2003951, "宝箱", WesternLaNoscea,
                    -433.556f, -31.493f, -307.161f),
                Materia = Meld("神眼魔晶石叁型"),
                CraftMaterials = new[]
                {
                    Wp("染血刀刃", 1),
                    Craft("辰砂", 2),
                    Craft("大口花的卷须", 1),
                    Craft("沙漠番红花", 1),
                    Craft("紫檀原木", 3),
                },
                BeastmenHunt = new MapStop("萨普沙产卵地", WesternLaNoscea, 16f, 17f),
                Beastmen = new[]
                {
                    new BeastmanTarget("萨普沙礁棘鱼人", 15.6f, 14.8f),
                    new BeastmanTarget("萨普沙礁爪鱼人", 15f, 14f),
                    new BeastmanTarget("萨普沙礁齿鱼人", 13f, 14f),
                },
            },
            new()
            {
                Job = RelicJob.Bard,
                RelicWeaponName = "月神之弓",
                ClassWeaponName = "长臂复合弓",
                BrokenWeapon = new MapStop("风扬殖民地", CoerthasCentralHighlands, 35.4f, 22.2f),
                // The reference row: identical to the hand-authored, live-run Bard quest path
                // (Data/questpaths/1125, sequence 1), which is what validates the derivation for
                // the other nine jobs.
                BrokenWeaponCoffer = new QuestCoffer(2002497, "宝箱", CoerthasCentralHighlands,
                    697.691f, 287.493f, 38.492f),
                Materia = Meld("神眼魔晶石叁型"),
                CraftMaterials = new[]
                {
                    Node("云杉原木", 3),
                    Wp("染血弓背", 1),
                },
                BeastmenHunt = new MapStop("风扬殖民地", CoerthasCentralHighlands, 34.2f, 23.6f, 1.5f),
                Beastmen = new[]
                {
                    // Single central anchor for all three (per request); the engine
                    // engages each by name in a large radius around this point rather
                    // than visiting three separate table coordinates.
                    new BeastmanTarget("风扬豪放猛士", 34.2f, 23.6f, 1.5f),
                    new BeastmanTarget("风扬迷雾术士", 34.2f, 23.6f, 1.5f),
                    new BeastmanTarget("风扬风爪剑士", 34.2f, 23.6f, 1.5f),
                },
            },
            new()
            {
                Job = RelicJob.BlackMage,
                RelicWeaponName = "星尘杖",
                ClassWeaponName = "染血咒杖",
                BrokenWeapon = new MapStop("武伽玛罗武装矿山", OuterLaNoscea, 26f, 8.5f),
                BrokenWeaponCoffer = new QuestCoffer(2002495, "宝箱", OuterLaNoscea,
                    224.967f, 24.131f, -651.320f),
                Materia = Meld("雄略魔晶石叁型"),
                CraftMaterials = new[]
                {
                    Node("玄铁矿", 3),
                    Wp("血卵石", 1),
                },
                BeastmenHunt = new MapStop("武伽玛罗武装矿山", OuterLaNoscea, 23f, 10f),
                Beastmen = new[]
                {
                    new BeastmanTarget("武伽玛罗采石员", 21f, 5f),
                    new BeastmanTarget("武伽玛罗受施者", 22.6f, 7.0f),
                    new BeastmanTarget("武伽玛罗祭司", 22f, 6f),
                },
            },
            new()
            {
                Job = RelicJob.Summoner,
                RelicWeaponName = "绿瞳列传",
                ClassWeaponName = "博学咏咒巫书",
                // CORRECTED. The transcribed (25.0, 19.0) was 181 yalms from the real coffer -- the
                // single worst anchor in the table, and well outside InteractObjectExecutor's 100y
                // SearchRadius, so the run flew to open ground in the Sylphlands, never streamed the
                // coffer in, and timed out without opening anything. Reported live on Summoner.
                BrokenWeapon = new MapStop("妖精领", EastShroud, 23.8f, 15.6f),
                BrokenWeaponCoffer = new QuestCoffer(2002498, "宝箱", EastShroud,
                    116.073f, -21.432f, -294.892f),
                Materia = Meld("雄略魔晶石叁型"),
                CraftMaterials = new[]
                {
                    Node("金沙", 3),
                    Wp("染血魔导书封面", 1),
                    Craft("六识之血", 1),
                },
                BeastmenHunt = new MapStop("妖精领", EastShroud, 25f, 19f),
                // The Veil of Wiyu hunt culls SYLPHEED snarls/sighs/screeches (verified in the
                // quest text JobSmn001_01126), not the "violet" sylphs -- killing violet mobs
                // never credits the Summoner quest. Coords are the prior anchors (verify in-game).
                Beastmen = new[]
                {
                    new BeastmanTarget("叹息之森精", 24f, 16f),
                    new BeastmanTarget("嚎叫之森精", 24.8f, 10.5f),
                    new BeastmanTarget("咆哮之森精", 24f, 16f),
                },
            },
            new()
            {
                Job = RelicJob.WhiteMage,
                RelicWeaponName = "酒神杖",
                ClassWeaponName = "狂人低语",
                BrokenWeapon = new MapStop("武伽玛罗武装矿山", OuterLaNoscea, 24.5f, 6.4f),
                BrokenWeaponCoffer = new QuestCoffer(2002496, "宝箱", OuterLaNoscea,
                    149.995f, 25.342f, -755.587f),
                Materia = Meld("咏唱魔晶石叁型"),
                CraftMaterials = new[]
                {
                    Node("延龄草的球根", 1),
                    Node("萨维奈槲寄生", 1),
                    Node("吸血枝", 1),
                    Craft("辰砂", 2),
                    Craft("岩盐", 1),
                },
                BeastmenHunt = new MapStop("武伽玛罗武装矿山", OuterLaNoscea, 24.3f, 6.4f),
                Beastmen = new[]
                {
                    new BeastmanTarget("武伽玛罗采石员", 21f, 5f),
                    new BeastmanTarget("武伽玛罗受施者", 22.6f, 7.0f),
                    new BeastmanTarget("武伽玛罗祭司", 22f, 6f),
                },
            },
            new()
            {
                Job = RelicJob.Scholar,
                RelicWeaponName = "万辞全书",
                ClassWeaponName = "博学治愈巫书",
                BrokenWeapon = new MapStop("萨普沙产卵地", WesternLaNoscea, 15.1f, 15.9f),
                BrokenWeaponCoffer = new QuestCoffer(2002499, "宝箱", WesternLaNoscea,
                    -319.167f, -36.627f, -278.727f),
                Materia = Meld("咏唱魔晶石叁型"),
                CraftMaterials = new[]
                {
                    Node("金沙", 3),
                    Wp("染血魔导书封面", 1),
                    Craft("六识之血", 1),
                },
                BeastmenHunt = new MapStop("萨普沙产卵地", WesternLaNoscea, 16f, 17f),
                Beastmen = new[]
                {
                    new BeastmanTarget("萨普沙礁棘鱼人", 15.6f, 14.8f),
                    new BeastmanTarget("萨普沙礁爪鱼人", 15f, 14f),
                    new BeastmanTarget("萨普沙礁齿鱼人", 13f, 14f),
                },
            },
        };

        return jobs.ToDictionary(j => j.Job);
    }

    // ---- Small builders to keep the per-job blocks readable ----

    private static MaterialReq[] Meld(string materiaName) => new[]
    {
        new MaterialReq(materiaName, 2, MaterialSource.Materia,
            "镶嵌到职业武器上（需 '情感传递之力'）；在魔晶石镶嵌师处每次约 1,000 金币"),
    };

    private static MaterialReq Node(string name, int qty)
        => new(name, qty, MaterialSource.UnspoiledNode, "从限时的未采集点采集");

    private static MaterialReq Wp(string name, int qty)
        => new(name, qty, MaterialSource.WanderersPalace, "神灵圣域放浪神古神殿的宝箱（古神殿的阴影）");

    private static MaterialReq Craft(string name, int qty)
        => new(name, qty, MaterialSource.OtherCraft, "职业武器制作材料");
}

