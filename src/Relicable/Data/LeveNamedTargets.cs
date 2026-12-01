using System;
using System.Collections.Generic;

namespace Relicable.Data;

// Authored "assassination" battle-leve targets: leves whose completion is killing ONE specific named
// enemy, which is guarded by adds ("help close by"). LeveRunner's default fight loop clears the
// NEAREST leve objective, so with adjacent or respawning adds it can tunnel the adds and never reach
// the target -- yet only the target's death completes the leve. For these leves the runner prefers the
// named target whenever it is loaded and ignores the (optional) adds.
//
// Keyed by the leve's CN name (resolved at runtime via Sheets.LeveName) so no numeric Leve row id
// is hardcoded, matching EscortLevePaths. The value is the target's BNpcName exactly as it appears in
// the object table (matched case-insensitively by Targeting.FindNearestEnemy).
public static class LeveNamedTargets
{
    public static readonly IReadOnlyDictionary<string, string> Targets =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Leve 848: seek out and slay the giant Mimas; the "help close by" (adds) need not die.
            ["歼敌指令：怒号的米玛斯"] = "怒号的米玛斯",

            // Leve 860 (Coerthas / Whitebrim; the game's CompanyLeveSummon rule; Leve[1] of Trials-of-
            // the-Braves book 3): the "冰霜龙鸟" SUMMONS adds (dragonfly chaser / red aevis /
            // blizzard biast) as it fights, but only slaying the aevis itself (1/1) completes the leve,
            // so prefer it and ignore the summoned adds rather than risk tunnelling the respawning adds.
            ["歼敌指令：冰霜龙鸟"] = "冰霜龙鸟",

            // Leve 873 (Mor Dhona; the third CompanyLeveSummon book leve). The summoner is the first /
            // highest-level struct enemy "红发的俄刻阿诺斯" (summons gigas mastiff / beggar sozu /
            // beggar bonze); slaying it completes the leve. Same derivation as the two above.
            ["歼敌指令：红发的俄刻阿诺斯"] = "红发的俄刻阿诺斯",
        };

    // The priority kill-target for an accepted leve name, or null when the leve is not an authored
    // assassination leve (LeveRunner then uses its default nearest-objective fight loop).
    public static string? ForLeveName(string? leveName)
        => !string.IsNullOrEmpty(leveName) && Targets.TryGetValue(leveName!, out var target)
            ? target
            : null;
}
