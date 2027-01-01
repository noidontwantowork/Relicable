using System.Collections.Generic;
using System.Numerics;
using Relicable.BaseRelic;

namespace Relicable.Data;

// The static NPCs the engine walks up to and talks to, across every relic stage. Debug-only
// (rendered in ConfigWindow > 调试) so a report like "the NPC was not reachable" can be checked
// against the exact authored approach point instead of guessing.
//
// Positions are the SAME values the executors use:
//   * Gerolt / Jalzahn -- BaseRelicData / NexusData (Hyrstmill anvil).
//   * Rowena -- BaseRelicData.RowenaPosition (exact live position; the map coord lands on the awning).
//   * Auriana -- her front-of-stall approach (NovusData.AurianaApproachPosition).
//   * Remon -- ZetaData's exact live world position (the map coord lands on the wall top).
//   * The Zodiac Braves quest givers / reporter -- BravesData's authored world positions.
//   * 千里眼 米安娜 -- the FATE 610 spawner's staging coord (BraveBookPositions.Fates[610]).
//
// The leve accept/turn-in NPC is NOT here: it depends on which leve the book slot selected and is
// resolved from the Leve sheet at run time (RelicNoteDataGenerator.LevemeteDataId).
public readonly record struct NpcDirectoryEntry(
    string Stage, string Name, uint DataId, uint Territory, Vector3 Position, string Place);

public static class NpcDirectory
{
    private static List<NpcDirectoryEntry>? _all;

    public static IReadOnlyList<NpcDirectoryEntry> All => _all ??= Build();

    private static List<NpcDirectoryEntry> Build()
    {
        var gJusana = MapCoords.MapToWorld(156, 22.4f, 6.7f);
        var rowena = BaseRelicData.RowenaPosition;
        // Remon: use the executor's exact live position. The map coord (34.3, 31.7) converts to the
        // WALL TOP above him, which is what the debug 寻路 used to fly to.
        var remon = ZetaData.RemonPosition ?? MapCoords.MapToWorld(138, 34.3f, 31.7f);
        var miana = MapCoords.MapToWorld(152, 27.0f, 21.0f);
        var auriana = NovusData.AurianaApproachPosition ?? new Vector3(62.895714f, 31.153196f, -736.670471f);

        return new List<NpcDirectoryEntry>
        {
            new("基础古武", "盖罗尔特", BaseRelicData.GeroltDataId, BaseRelicData.GeroltTerritory, BaseRelicData.GeroltPosition,
                "林场水车 · 黑衣森林北部林区"),
            new("基础古武", "罗薇娜", BaseRelicData.RowenaDataId, BaseRelicData.RowenaTerritory, rowena,
                "丧灵钟 · 摩杜纳"),
            new("基础古武", "奥莉安娜", NovusData.AurianaDataId, 156, auriana,
                "丧灵钟 · 摩杜纳"),

            new("魂晶 / 新星 / 镇魂", "加尔赞", NexusData.JalzahnNpcId, NexusData.JalzahnTerritory, NexusData.JalzahnPosition,
                "林场水车 · 黑衣森林北部林区"),
            new("魂灵", "古·茱萨娜", AnimusBookData.GJusanaNpcId, 156, gJusana,
                "丧灵钟 · 摩杜纳"),

            new("黄道 · 勇武", "帕帕娜", 1010809, 156, new Vector3(73.1265f, 33.0666f, -704.391f),
                "丧灵钟 · 摩杜纳"),
            new("黄道 · 劳动", "盖丁·斯塔", 1006971, 156, new Vector3(24.3083f, 29.0217f, -726.856f),
                "丧灵钟 · 摩杜纳"),
            new("黄道 · 方法", "阿德金", 1010810, 141, new Vector3(109.488f, 31f, -388.829f),
                "黑尘驿站 · 中萨纳兰"),
            new("黄道 · 慈母", "布兰格维茵", 1006981, 156, new Vector3(25.7269f, 29f, -738.206f),
                "丧灵钟 · 摩杜纳"),
            new("黄道 · 慈母（中途报告）", "艾尔德瓦因", 1010811, 138, new Vector3(645.282f, 5.632f, 551.612f),
                "雨燕塔殖民地 · 西拉诺西亚"),

            new("天极", "雷蒙", ZetaData.RemonNpcId, 138, remon,
                "雨燕塔殖民地 · 西拉诺西亚"),

            new("FATE 610 前置", "千里眼 米安娜", 1188, 152, miana,
                "黑衣森林东部林区"),
        };
    }
}







