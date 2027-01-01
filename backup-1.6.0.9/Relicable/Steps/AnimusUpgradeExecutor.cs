using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;

namespace Relicable.Steps;

// Animus stage, final step (after all 9 Trials of the Braves books are complete): perform the
// Atma -> Animus enhancement at Jalzahn (Fallgourd Float, North Shroud) -- his "Relic Weapon Atma
// Enhancement" branch (CustomTalk 721062) turns in the UNEQUIPPED Atma weapon (with the completed
// books) for the il110 Animus weapon. The travel/interact/menu machinery lives in
// JalzahnUpgradeExecutorBase; this class supplies the Animus-specific behaviour, which is the exact
// analogue of the sibling Zenith -> Atma trade (AtmaUpgradeExecutor):
//   * the weapon must be UNEQUIPPED to appear in Jalzahn's turn-in list, so it is unequipped before
//     the trip (staying on the same job -- unequipping the main hand does not change your class,
//     the soul crystal does) and picked in the menu by the HELD Atma weapon's name, and the result
//     (an Animus weapon delivered unequipped) is re-equipped afterwards;
//   * completion is the equipped weapon reaching the Animus tier -- the books are consumed, so no
//     item count can be the signal;
//   * the trade is gated on the "Trials of the Braves" quest (66972, which unlocks the Animus stage
//     and introduces G'Jusana) and on holding an Atma weapon to turn in.
//
// SEAM: the "Relic Weapon Atma Enhancement" main-menu wording is confirmed against game data
// (CustomTalk 721062, cross-referenced by the sibling Atma flow), but the turn-in submenu structure
// is not, so the weapon pick + confirm are best-effort with logging and safe-fail (see the base
// class's menu-stuck detector).
public sealed class AnimusUpgradeExecutor : JalzahnUpgradeExecutorBase
{
    // "Trials of the Braves" (Quest.csv 66972, once-ever): introduces G'Jusana and opens the Animus
    // stage. It is complete long before book 9 (it wraps up after the first book), so a run that has
    // finished all 9 books has it done; the check only guards a malformed state where the engine
    // somehow reached the enhancement without the stage ever being unlocked.
    private const uint TrialsOfTheBravesQuestId = 66972;

    public override StepType Handles => StepType.AnimusUpgrade;

    protected override RelicStage TargetStage => RelicStage.Animus;

    // Deliberately EMPTY, mirroring the Atma flow: a broad "animus" sub needle would match Jalzahn's
    // sibling main-menu line "Relic Weapon Animus Enhancement" (the Animus -> Novus branch) before
    // the turn-in weapon pick is tried. The weapon pick (by the held Atma name) covers the turn-in
    // submenu, so no sub needle is needed.
    protected override string[] SubMenuNeedles => System.Array.Empty<string>();

    // Jalzahn's main menu -> the Atma enhancement branch (CustomTalk 721062). Full phrase so it
    // cannot substring-match the "Zenith/Animus/Novus Enhancement" siblings (none of them contain
    // "atma enhancement").
    protected override string[] MainMenuNeedles => new[] { "强化“上古武器·魂晶”", "atma enhancement" };

    protected override string FlowLabel => "魂灵强化（加尔赞）";

    protected override string RegisterFailGuidance =>
        "加尔赞的对话已结束，但没有出现魂灵武器。请确认已卸下魂晶武器、已完成全部 9 本" +
        "黄道文书，然后在加尔赞（秋瓜浮村, 黑衣森林北部林区）处选择" +
        "「强化“上古武器·魂晶”」并选择要交还的武器。若仍失败，请手动完成（见上方记录的菜单项）。";

    protected override string WeaponMenuName(ExecutionContext ctx) => _menuWeaponName;

    // 交付的是魂晶（Atma）形态的武器；优先控制器记录的那把（带完成文书）。
    protected override RelicStage? TurnInStage => RelicStage.Atma;
    protected override uint PreferredTurnInId(ExecutionContext ctx) => ctx.Config.AnimusBooksDrivenWeaponId;

    // 骑士的古武是剑 + 盾两件，需要连续强化两次；其它职业仍是一把。
    private static bool IsPaladin => BaseRelicState.ActiveRelicJob() == RelicJob.Paladin;

    // Completion: an Animus-tier weapon is EQUIPPED, so the engine's stage read advances to Animus
    // and the run proceeds to Novus. OnInteractTick / TryFinishEarly equip the freshly-traded weapon.
    //
    // Paladin is the exception: Curtana and Holy Shield are two separate turn-ins, so the step is
    // only complete when BOTH Animus pieces are held (equipped or in the bags). Treating one as
    // "done" is what left the other piece behind and made the controller retry forever.
    protected override bool IsUpgraded(ExecutionContext ctx)
        => IsPaladin ? GameState.HeldRelicPieceCount(RelicStage.Animus) >= 2
                     : GameState.EquippedRelicStage() >= RelicStage.Animus;

    // Already have the Animus weapon (the trade happened, or a re-select mid-flow): equip it if it is
    // sitting unequipped and finish, WITHOUT travelling. Runs before BlockedReason.
    protected override bool TryFinishEarly(ExecutionContext ctx)
        => IsPaladin ? false : EquipHeldAnimusWeapon();

    protected override string? BlockedReason(ExecutionContext ctx)
    {
        if (!GameState.IsQuestComplete(TrialsOfTheBravesQuestId))
            return "尚未完成「黄道文书」，因此魂灵阶段未解锁，加尔赞不会提供魂晶强化。请先完成该任务" +
                   "（它会在摩杜纳引荐相关 NPC），然后 /relic start。";
        if (!GameState.TryFindHeldRelic(id => RelicWeaponStages.StageOf(id) == RelicStage.Atma,
                includeEquipped: true, out _, out _, out _))
            return "背包、兵装库和雇员背包中都没有魂晶武器。魂晶 → 魂灵的强化会交还魂晶武器，" +
                   "请先取得它（在加尔赞处用 12 块魂晶完成天极强化）。";
        return null;
    }

    // Each Interact tick: if the trade produced an Animus weapon sitting unequipped, equip it so the
    // completion (Animus tier equipped) fires. Returns true when it did the equip.
    // Paladin must NOT equip after the first piece: the second piece is still Atma, so completion
    // has to wait, and TryAdvanceToNextTurnIn drives the second turn-in instead.
    protected override bool OnInteractTick(ExecutionContext ctx)
        => IsPaladin ? false : EquipHeldAnimusWeapon();

    protected override void OnStop(ExecutionContext ctx)
    {
        // Re-equip EVERY held Animus piece (Paladin: sword + shield) after an abort; the old code
        // put only the first one back.
        if (_unequipped)
            MultiPieceRelic.EquipAll(RelicStage.Animus);
    }

    // Equip an Animus-tier relic weapon that is held but not currently in the main hand. True when it
    // did an equip (there was an unequipped Animus weapon to move in); false otherwise.
    private static bool EquipHeldAnimusWeapon()
    {
        if (GameState.EquippedRelicStage() >= RelicStage.Animus)
            return false;
        if (GameState.TryFindHeldRelic(id => RelicWeaponStages.StageOf(id) == RelicStage.Animus,
                includeEquipped: false, out var c, out var s, out _))
        {
            GameState.TryEquipFromBag(c, s);
            return true;
        }
        return false;
    }
}
