using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel.Sheets;
using Relicable.BaseRelic;
using Relicable.Model;

namespace Relicable.Data;

// Specification of one Sphere Scroll's melding rules. Encodes the verified wiki
// mechanics: a total point target, the per-grade "tier" sizes a stat fills in
// ascending grade order, optional per-type tier overrides (Piety stops a grade
// early on most weapons; healer Direct Hit starts with a +9 base), and the meld
// success curve used to estimate wasted materia.
public sealed class ScrollSpec
{
    public string Name { get; init; } = string.Empty;
    public int TotalPoints { get; init; }

    // Needles that identify this scroll's ITEM in the bags (name contains any of them). Paladin
    // has two scrolls with different item names (圣剑天球书卷 / 圣盾天球书卷), so the meld window
    // must open the one matching the spec currently being filled, not just the first scroll found.
    public string[] ItemNameNeedles { get; init; } = new[] { "天球书卷" };

    // Materia per grade a stat consumes, in ascending grade order. Index 0 = Grade I.
    public int[] DefaultTiers { get; init; } = Array.Empty<int>();

    // Per-type overrides of DefaultTiers (e.g. Piety, healer Direct Hit).
    public Dictionary<MateriaType, int[]> TierOverrides { get; init; } = new();

    // Probability that the k-th successful meld within a single (type, grade) tier
    // lands. Index 0 = first meld. Failed melds destroy the materia (never the
    // Alexandrite), so expected materia exceeds successes once a tier passes its
    // guaranteed positions.
    public double[] SuccessRates { get; init; } = Array.Empty<double>();

    public int[] Tiers(MateriaType type)
        => TierOverrides.TryGetValue(type, out var t) ? t : DefaultTiers;

    public int Cap(MateriaType type) => Tiers(type).Sum();

    // Split 'points' allocated to a stat into successful melds per grade, honouring
    // the ascending tier fill order. Returns an array indexed by grade-1.
    public int[] GradeMelds(MateriaType type, int points)
    {
        var tiers = Tiers(type);
        var result = new int[tiers.Length];
        var remaining = Math.Min(points, Cap(type));
        for (var g = 0; g < tiers.Length && remaining > 0; g++)
        {
            var take = Math.Min(remaining, tiers[g]);
            result[g] = take;
            remaining -= take;
        }
        return result;
    }

    // Expected materia to consume to land 'melds' successes inside one tier, summing
    // 1/p over the first 'melds' positions of the success curve.
    public double ExpectedMateriaForTier(int melds)
    {
        if (melds <= 0)
            return 0.0;
        var total = 0.0;
        for (var i = 0; i < melds; i++)
        {
            var rate = i < SuccessRates.Length ? SuccessRates[i] : SuccessRates[^1];
            if (rate <= 0.0)
                rate = 1.0; // defensive; never divide by zero
            total += 1.0 / rate;
        }
        return total;
    }
}

// Static catalog of the seven Novus materia types: their stat names, item names per
// grade, item-id resolution via Lumina, and the per-weapon scroll specifications.
// Item ids are resolved by English name (like NovusData) so nothing is hardcoded.
public static class MateriaCatalog
{
    public const int MaxGrade = 4;

    public static readonly IReadOnlyList<MateriaType> AllTypes = new[]
    {
        MateriaType.HeavensEye, MateriaType.Quickarm, MateriaType.SavageAim,
        MateriaType.Piety, MateriaType.SavageMight, MateriaType.Quicktongue,
        MateriaType.Battledance,
    };

    // Standard meld success curve (every weapon except Paladin): first six guaranteed,
    // then 96/90/82/72/60 percent for melds 7..11.
    private static readonly double[] StandardSuccess =
        { 1, 1, 1, 1, 1, 1, 0.96, 0.90, 0.82, 0.72, 0.60 };

    // Paladin Curtana curve: first four guaranteed, then 96/86/74/60 for melds 5..8.
    private static readonly double[] CurtanaSuccess =
        { 1, 1, 1, 1, 0.96, 0.86, 0.74, 0.60 };

    // Paladin Holy Shield curve: first two guaranteed, then 80/60 for melds 3..4.
    private static readonly double[] HolyShieldSuccess =
        { 1, 1, 0.80, 0.60 };

    private static string StatName(MateriaType t) => t switch
    {
        MateriaType.HeavensEye => "直击",
        MateriaType.Quickarm => "技速",
        MateriaType.SavageAim => "暴击",
        MateriaType.Piety => "信仰",
        MateriaType.SavageMight => "信念",
        MateriaType.Quicktongue => "咏速",
        MateriaType.Battledance => "坚韧",
        _ => t.ToString(),
    };

    public static string Stat(MateriaType t) => StatName(t);

    private static string BaseName(MateriaType t) => t switch
    {
        MateriaType.HeavensEye => "神眼",
        MateriaType.Quickarm => "战技",
        MateriaType.SavageAim => "武略",
        MateriaType.Piety => "信力",
        MateriaType.SavageMight => "雄略",
        MateriaType.Quicktongue => "咏唱",
        MateriaType.Battledance => "刚柔",
        _ => t.ToString(),
    };

    // 国服魔晶石名用「壹型/贰型/叁型/肆型/伍型」，不是罗马数字。
    private static readonly string[] GradeWords = { "壹", "贰", "叁", "肆", "伍" };

    private static string GradeWord(int grade)
        => GradeWords[Math.Clamp(grade, 1, GradeWords.Length) - 1];

    // The item name as it appears in the Item sheet, e.g. "武略魔晶石叁型".
    public static string MateriaName(MateriaType t, int grade)
        => $"{BaseName(t)}魔晶石{GradeWord(grade)}型";

    // The gradeless materia name, e.g. "武略魔晶石" (the grade is shown in a
    // separate column in the route view).
    public static string MateriaBaseName(MateriaType t) => $"{BaseName(t)}魔晶石";

    // ---- Item id resolution (Lumina, by name, cached) ----

    private static readonly Dictionary<(MateriaType, int), uint> IdByTypeGrade = new();
    private static readonly Dictionary<uint, (MateriaType type, int grade)> TypeGradeById = new();
    private static bool _resolved;
    private static long _lastResolveAttemptTicks;
    // Retry cadence while ids are still unresolved. Ensure() no longer latches on failure (so a
    // scan that runs before the Item sheet is ready can succeed on a later call), but Ensure() is
    // hit every framework tick, so without a throttle a PERMANENT mismatch (e.g. a non-English
    // client, where the hardcoded English names never match) would rescan the ~40k-row Item sheet
    // every frame forever. Throttle re-attempts; a normal (English) client resolves on the first try.
    private const long ResolveRetryThrottleMs = 2000;

    public static uint ItemId(MateriaType type, int grade)
    {
        Ensure();
        return IdByTypeGrade.TryGetValue((type, grade), out var id) ? id : 0u;
    }

    public static bool TryResolve(uint itemId, out MateriaType type, out int grade)
    {
        Ensure();
        if (TypeGradeById.TryGetValue(itemId, out var tg))
        {
            type = tg.type;
            grade = tg.grade;
            return true;
        }
        type = default;
        grade = 0;
        return false;
    }

    // Every materia item id the catalog knows (for inventory and retainer scans).
    public static IEnumerable<uint> AllMateriaItemIds()
    {
        Ensure();
        return TypeGradeById.Keys;
    }

    private static void Ensure()
    {
        if (_resolved)
            return;

        // Cap the rescan frequency while unresolved (see _lastResolveAttemptTicks). First call runs
        // immediately (TickCount64 is large from boot); after that, at most once per throttle window.
        var now = Environment.TickCount64;
        if (now - _lastResolveAttemptTicks < ResolveRetryThrottleMs)
            return;
        _lastResolveAttemptTicks = now;

        try
        {
            // Build a name -> rowId map once, then resolve each type/grade by its
            // expected localized name. Falls back to the gradeless name for Grade I in
            // case the sheet omits the grade suffix.
            var byName = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in Plugin.DataManager.GetExcelSheet<Item>())
            {
                var n = item.Name.ExtractText();
                if (!string.IsNullOrEmpty(n) && !byName.ContainsKey(n))
                    byName[n] = item.RowId;
            }

            foreach (var type in AllTypes)
            {
                for (var grade = 1; grade <= MaxGrade; grade++)
                {
                    var name = MateriaName(type, grade);
                    uint id = 0;
                    if (byName.TryGetValue(name, out var hit))
                        id = hit;
                    else if (grade == 1 && byName.TryGetValue(MateriaBaseName(type), out var bare))
                        id = bare;

                    if (id != 0)
                    {
                        IdByTypeGrade[(type, grade)] = id;
                        TypeGradeById[id] = (type, grade);
                    }
                }
            }

            // Latch success ONLY once ids actually resolved. Previously _resolved was set true
            // BEFORE this work, so if the first call ran before the Item sheet was ready (the
            // RetainerScanner ticks this from plugin load, well before you open the Novus window)
            // and resolved nothing, the catalog stayed permanently EMPTY: every materia id 0, so
            // Universalis was queried for no items and every route line read "no listing" -- the
            // reported "Universalis lookup not working". Leaving it unlatched retries next call.
            if (IdByTypeGrade.Count > 0)
                _resolved = true;
            else
                Plugin.Log.Warning("Relicable: Novus materia item ids not resolved yet (Item sheet not ready?); will retry.");
        }
        catch (Exception ex)
        {
            // Do NOT latch on failure; retry on the next call once the sheet is available.
            Plugin.Log.Warning($"Relicable: materia catalog resolution failed (will retry): {ex.Message}");
        }
    }

    // ---- Scroll specifications per weapon profile ----

    // Resolve the effective profile: 标准 is the config default, but a Paladin run needs the
    // two-scroll profile even when the Novus window dropdown was left at 标准. Without this the
    // planner only knows the single 75-point scroll and keeps re-opening whichever scroll item is
    // first in the bags (observed: it kept opening 圣剑天球书卷 and never 圣盾天球书卷).
    public static NovusWeaponProfile ResolveProfile(Configuration config)
    {
        if (config.NovusWeapon != NovusWeaponProfile.Standard)
            return config.NovusWeapon;
        return BaseRelicState.ActiveRelicJob() == RelicJob.Paladin
            ? NovusWeaponProfile.Paladin
            : config.NovusWeapon;
    }

    public static IReadOnlyList<ScrollSpec> GetScrolls(NovusWeaponProfile profile) => profile switch
    {
        NovusWeaponProfile.Healer => new[] { HealerScroll() },
        NovusWeaponProfile.Paladin => new[] { CurtanaScroll(), HolyShieldScroll() },
        _ => new[] { StandardScroll() },
    };

    private static ScrollSpec StandardScroll() => new()
    {
        Name = "新星",
        TotalPoints = 75,
        DefaultTiers = new[] { 11, 11, 11, 11 },           // cap 44
        TierOverrides = new() { [MateriaType.Piety] = new[] { 11, 11, 9 } }, // cap 31, no Grade IV
        SuccessRates = StandardSuccess,
    };

    private static ScrollSpec HealerScroll() => new()
    {
        Name = "新星（治疗）",
        TotalPoints = 75,
        DefaultTiers = new[] { 11, 11, 11, 11 },
        TierOverrides = new()
        {
            [MateriaType.Piety] = new[] { 11, 11, 11, 11 },  // healers reach Grade IV Piety, cap 44
            [MateriaType.HeavensEye] = new[] { 2, 11, 11, 11 }, // +9 base Direct Hit, cap 35
        },
        SuccessRates = StandardSuccess,
    };

    private static ScrollSpec CurtanaScroll() => new()
    {
        Name = "无锋剑柯塔纳·新星",
        TotalPoints = 53,
        ItemNameNeedles = new[] { "圣剑", "Curtana" },
        DefaultTiers = new[] { 7, 8, 8, 8 },                // cap 31
        // Cap 22: grade III truncated and no grade IV, matching the shape of the other
        // profiles' Piety overrides (standard 44->31, Holy Shield 13->9). The previous
        // {7,8,8} summed to 23, contradicting the cap and letting the optimizer plan a
        // 23rd Piety point the scroll would reject.
        TierOverrides = new() { [MateriaType.Piety] = new[] { 7, 8, 7 } }, // cap 22
        SuccessRates = CurtanaSuccess,
    };

    private static ScrollSpec HolyShieldScroll() => new()
    {
        Name = "神圣盾·新星",
        TotalPoints = 22,
        ItemNameNeedles = new[] { "圣盾", "Holy Shield" },
        DefaultTiers = new[] { 4, 3, 3, 3 },                // cap 13
        TierOverrides = new() { [MateriaType.Piety] = new[] { 4, 3, 2 } }, // cap 9
        SuccessRates = HolyShieldSuccess,
    };
}
