using System.Collections.Generic;
using Relicable.Model;

namespace Relicable.Data;

// The role a quest plays inside a Zodiac stage.
public enum ZodiacQuestRole
{
    LineUnlock,     // one-time unlock for the whole line (introduces Gerolt)
    StageMain,      // the one-time quest that opens a stage
    StageSecondary, // an additional intro quest for the same stage
    Subquest,       // a required sub-quest branching off a stage's main quest
    Finisher,       // a first-weapon-only finisher for a stage
}

// One Zodiac-line quest with its verified Quest-sheet row id. QuestId is the FULL row id
// (it includes the 0x10000 "quest" base): pass it straight to GameState.QuestSequence /
// IsQuestComplete / QuestWorkVariables, which mask it to the ushort the game uses.
public sealed record ZodiacQuest(
    RelicStage Stage,
    string Name,
    uint QuestId,
    ZodiacQuestRole Role,
    string Note = "")
{
    public ushort MaskedId => (ushort)(QuestId & 0xFFFF);
}

// The complete set of one-time quests that make up the ARR Zodiac relic line, so the plugin
// can read the player's live position at ANY stage -- not only the base "A Relic Reborn"
// quest. Two stages have no single row id here and are handled from other sources:
//   * Relic (base): the weapon quest is PER JOB ("A Relic Reborn (<weapon>)"), so it is
//     resolved for the equipped job by BaseRelicState (RelicQuestIdFor / RelicQuestSequenceFor).
//   * Zenith: a pure item gate (base weapon + 3x Thavnairian Mist at the Furnace) with no quest.
//
// All ids are verified against Quest.csv (ffxiv-kb game-data/relics/zodiac.json, all ids
// independently re-verified by exact-id read-back + name match, 2026-07-09).
public static class ZodiacQuestRegistry
{
    // Line unlock (introduces Gerolt); one-time, gates accepting any relic weapon quest.
    public const uint WeaponsmithOfLegendId = 66241; // masked 705

    public static readonly IReadOnlyList<ZodiacQuest> Quests = new[]
    {
        new ZodiacQuest(RelicStage.Relic, "传说中的武器工匠", WeaponsmithOfLegendId, ZodiacQuestRole.LineUnlock,
            "Line unlock (introduces 盖罗尔特); the per-job 'A Relic Reborn (<weapon>)' quest then forges the base weapon."),

        new ZodiacQuest(RelicStage.Atma, "寻找英雄的武器", 66971, ZodiacQuestRole.StageMain,
            "Introduces 加尔赞; then farm 12 Atma from FATEs with the Zenith weapon equipped."),

        new ZodiacQuest(RelicStage.Animus, "黄道文书", 66972, ZodiacQuestRole.StageMain,
            "Introduces G'Jusana; then complete 9 'Trials of the Braves' books."),

        new ZodiacQuest(RelicStage.Novus, "天球的光芒", 66998, ZodiacQuestRole.StageMain,
            "Introduces Hubairtin; then infuse 75 materia into a Sphere Scroll."),
        new ZodiacQuest(RelicStage.Novus, "新星璀璨", 67000, ZodiacQuestRole.StageSecondary,
            "Second Novus intro quest (also Hubairtin)."),

        new ZodiacQuest(RelicStage.Nexus, "注入武器的灵魂", 65742, ZodiacQuestRole.StageMain,
            "加尔赞 soulglazes the Novus weapon; then farm Light until full."),

        new ZodiacQuest(RelicStage.Braves, "踏上黄道的征途", 65892, ZodiacQuestRole.StageMain,
            "il125 Zodiac Braves umbrella; then 4 sub-quests plus material gathering."),
        new ZodiacQuest(RelicStage.Braves, "滴水之恩", 65893, ZodiacQuestRole.Subquest),
        new ZodiacQuest(RelicStage.Braves, "挑战未知的工匠", 65894, ZodiacQuestRole.Subquest),
        new ZodiacQuest(RelicStage.Braves, "激情与梦想", 65895, ZodiacQuestRole.Subquest),
        new ZodiacQuest(RelicStage.Braves, "慈母手中物", 65896, ZodiacQuestRole.Subquest),
        new ZodiacQuest(RelicStage.Braves, "大器晚成", 65897, ZodiacQuestRole.Finisher,
            "First-weapon-only finisher at 盖罗尔特; later weapons use 加尔赞 'Zodiac Weapon Recreation'."),

        new ZodiacQuest(RelicStage.Zeta, "力量觉醒", 66096, ZodiacQuestRole.StageMain,
            "Introduces 雷蒙 in 雨燕塔殖民地; then awaken 12 Mahatma via duties."),
    };

    // The stage-opening (main) quest for a stage, or null when the stage has none in the
    // registry (Relic's base is per-job; Zenith is an item gate).
    public static ZodiacQuest? MainFor(RelicStage stage)
    {
        foreach (var q in Quests)
            if (q.Stage == stage && q.Role == ZodiacQuestRole.StageMain)
                return q;
        return null;
    }
}
