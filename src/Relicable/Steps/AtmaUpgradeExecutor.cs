using FFXIVClientStructs.FFXIV.Client.Game;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Model;

namespace Relicable.Steps;

// Atma stage upgrade: once all 12 atmas are held, perform the Zenith -> Atma enhancement at
// Jalzahn ("Relic Weapon Zenith Enhancement": the UNEQUIPPED Zenith weapon + the 12 atmas forge
// the il100 Atma/Zodiac weapon). The travel/interact/menu machinery lives in
// JalzahnUpgradeExecutorBase; this class supplies the Atma-specific behaviour that differs from
// the Nexus upgrade:
//   * the weapon must be UNEQUIPPED to appear in Jalzahn's turn-in list, so it is unequipped
//     before the trip and picked in the menu by the HELD Zenith weapon's name (not the equipped
//     one), and the result (an Atma weapon delivered unequipped) is re-equipped afterwards;
//   * completion is the equipped weapon reaching the Atma tier -- but since the atmas are consumed
//     by the trade, the item count is never the signal;
//   * the trade is gated on the "Up in Arms" quest (which unlocks Jalzahn's enhancement services)
//     and on holding all 12 atmas and a Zenith weapon.
//
// SEAM: the "Relic Weapon Zenith Enhancement" main-menu wording is confirmed against game data
// (CustomTalk 721061), but the turn-in submenu structure is not, so the weapon pick + confirm are
// best-effort with logging and safe-fail (see the base class).
public sealed class AtmaUpgradeExecutor : JalzahnUpgradeExecutorBase
{
    // "Up in Arms" (Quest.csv 66971, once-ever): Gerolt -> Jalzahn; it introduces Jalzahn and
    // unlocks his relic enhancement services. Without it complete, the Zenith enhancement is not
    // offered, so a first-relic player who never accepted it would farm 12/12 then stall at Jalzahn.
    private const uint UpInArmsQuestId = 66971;

    public override StepType Handles => StepType.AtmaUpgrade;

    protected override RelicStage TargetStage => RelicStage.Atma;

    // Deliberately EMPTY: an "atma" needle would match Jalzahn's sibling main-menu line "Relic
    // Weapon Atma Enhancement" (CustomTalk 721062) before "zenith enhancement" is tried. The
    // weapon-pick (by the held Zenith name) covers the turn-in submenu, so no sub needle is needed.
    protected override string[] SubMenuNeedles => System.Array.Empty<string>();

    // Jalzahn's main menu -> the Zenith enhancement branch (CustomTalk 721061). Full phrase so it
    // cannot match the "Atma/Novus/Animus Enhancement" siblings or "Zodiac Weapon Awakening".
    protected override string[] MainMenuNeedles => new[] { "强化“上古武器·天极”", "zenith enhancement" };

    protected override string FlowLabel => "天极强化（加尔赞）";

    protected override string RegisterFailGuidance =>
        "加尔赞的对话已结束，但没有出现天极武器。请确认已卸下天极武器、持有全部 12 块魂晶、" +
        "且已完成「寻找英雄的武器」，然后在加尔赞（秋瓜浮村, 黑衣森林北部林区）处选择" +
        "「强化“上古武器·天极”」并选择要交还的武器。若仍失败，请手动完成（见上方记录的菜单项）。";

    protected override string WeaponMenuName(ExecutionContext ctx) => _menuWeaponName;

    // 交付的是天极（Zenith）形态的武器；它的 StageOf 是 Relic，所以用 IsZenithWeapon 精确匹配。
    protected override RelicStage? TurnInStage => RelicStage.Relic;
    protected override bool IsTurnInPiece(uint itemId) => IsActiveJobZenith(itemId);

    private static bool IsPaladin => BaseRelicState.ActiveRelicJob() == RelicJob.Paladin;

    // Completion: the ACTIVE JOB's Atma-tier weapon is EQUIPPED. Checking only the tier would
    // accept another job's Atma weapon parked in the main hand (the reported "Warrior run upgraded
    // the Paladin swords"), so the item's job must match the class the player is on.
    // Paladin: both Curtana and Holy Shield must be Atma-tier held (they land in the bags).
    protected override bool IsUpgraded(ExecutionContext ctx)
        => IsPaladin ? GameState.HeldRelicPieceCount(RelicStage.Atma) >= 2 : IsActiveJobAtmaEquipped();

    // Already have the Atma weapon (the trade happened, or a re-select mid-flow): equip it if it is
    // sitting unequipped and finish, WITHOUT travelling. Runs before BlockedReason because the
    // consumed atmas make the count 0, which would otherwise trip the <12 block.
    protected override bool TryFinishEarly(ExecutionContext ctx)
        => IsPaladin ? false : EquipHeldAtmaWeapon();

    protected override string? BlockedReason(ExecutionContext ctx)
    {
        if (BaseRelicState.ActiveRelicJob() == RelicJob.None)
            return "无法确定当前职业的古武任务。请切换到要制作古武的职业（并装备灵魂水晶）后重试。";
        if (!GameState.IsQuestComplete(UpInArmsQuestId))
            return "尚未完成「寻找英雄的武器」，因此加尔赞不会提供天极强化。请先在盖罗尔特" +
                   "（林场水车, 黑衣森林北部林区）接取并完成该任务——它会把你引向加尔赞——然后 /relic start。";
        var held = GameState.AtmaCollectedCount();
        if (held < 12)
            return $"当前只持有 {held}/12 块魂晶——天极强化需要全部 12 块。请先完成魂晶 FATE 刷取。";
        if (!GameState.TryFindHeldRelic(IsActiveJobZenith, includeEquipped: true, out _, out _, out _))
            return "背包、兵装库和雇员背包中都没有当前职业的天极武器。请先在冶炼炉（盖罗尔特, 林场水车）" +
                   "用上古武器 + 萨维奈灵药换取天极形态。";
        return null;
    }

    // Each Interact tick: if the trade produced an Atma weapon sitting unequipped, equip it so the
    // completion (Atma tier equipped) fires. Returns true when it did the equip.
    // Paladin must NOT equip after the first piece: the second piece is still Zenith, so completion
    // has to wait and TryAdvanceToNextTurnIn drives the second turn-in.
    protected override bool OnInteractTick(ExecutionContext ctx)
        => IsPaladin ? false : EquipHeldAtmaWeapon();

    protected override void OnStop(ExecutionContext ctx)
    {
        // If we unequipped the Zenith and the trade did not happen (aborted mid-flow), the character
        // is left bare-handed; re-equip EVERY held Atma piece (Paladin: sword + shield), not just the
        // first one found.
        if (_unequipped)
            MultiPieceRelic.EquipAll(IsActiveJobAtma);
    }

    // Equip an Atma-tier relic weapon for the ACTIVE JOB that is held but not currently in the
    // main hand. True when it did an equip; false otherwise. Filtering by job prevents a Warrior
    // run from equipping the Paladin Atma weapons the buggy trade left in the bags.
    private static bool EquipHeldAtmaWeapon()
    {
        if (IsActiveJobAtmaEquipped())
            return false;
        if (GameState.TryFindHeldRelic(IsActiveJobAtma,
                includeEquipped: false, out var c, out var s, out _))
        {
            GameState.TryEquipFromBag(c, s);
            return true;
        }
        return false;
    }

    // The player's current relic job, or None when the class is not a relic job.
    private static RelicJob ActiveJob => BaseRelicState.ActiveRelicJob();

    // The item is a Zenith weapon belonging to the active job (any job when the job is unknown).
    private static bool IsActiveJobZenith(uint itemId)
    {
        if (!RelicWeaponStages.IsZenithWeapon(itemId))
            return false;
        var job = ActiveJob;
        return job == RelicJob.None || RelicWeaponStages.JobOf(itemId) == job;
    }

    // The item is an Atma-tier relic belonging to the active job (any job when unknown).
    private static bool IsActiveJobAtma(uint itemId)
    {
        if (RelicWeaponStages.StageOf(itemId) != RelicStage.Atma)
            return false;
        var job = ActiveJob;
        return job == RelicJob.None || RelicWeaponStages.JobOf(itemId) == job;
    }

    // True when the main hand holds an Atma-tier relic for the active job.
    private static bool IsActiveJobAtmaEquipped()
        => IsActiveJobAtma(GameState.EquippedRelicItemId());
}
