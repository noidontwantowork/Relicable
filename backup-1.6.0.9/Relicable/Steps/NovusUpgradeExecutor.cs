using FFXIVClientStructs.FFXIV.Client.Game;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Model;
using Relicable.Novus;

namespace Relicable.Steps;

// Novus stage, final step (once the Sphere Scroll reads 75/75): perform the Animus -> Novus
// enhancement at Jalzahn (Hyrstmill, North Shroud, reached from Fallgourd Float) -- his "Relic Weapon
// Animus Enhancement" branch, verified in game data as CustomTalk 721069 on ENpcBase 1008948
// (Jalzahn), gated by the Novus quest "Star Light, Star Bright" (67000). It turns in the UNEQUIPPED
// Animus weapon together with the filled Sphere Scroll for the il115 Novus weapon.
//
// The travel/interact/menu machinery lives in JalzahnUpgradeExecutorBase; this class is the exact
// analogue of the sibling Atma -> Animus trade (AnimusUpgradeExecutor):
//   * the weapon must be UNEQUIPPED to appear in Jalzahn's turn-in list, so it is unequipped before
//     the trip (staying on the same job -- the soul crystal, not the weapon, sets your class) and
//     picked in the menu by the HELD Animus weapon's name, and the result (a Novus weapon delivered
//     unequipped) is re-equipped afterwards;
//   * completion is the equipped weapon reaching the Novus tier -- the scroll is consumed, so no item
//     count can be the signal;
//   * the trade is gated on the scroll actually being full and on holding an Animus weapon.
//
// SEAM: the "Relic Weapon Animus Enhancement" main-menu wording is confirmed against game data
// (CustomTalk 721069), but the turn-in submenu structure is not, so the weapon pick + confirm are
// best-effort with logging and safe-fail (see the base class's menu-stuck detector).
public sealed class NovusUpgradeExecutor : JalzahnUpgradeExecutorBase
{
    // "Star Light, Star Bright" (Quest.csv 67000): the quest CustomTalk 721069 hangs off, i.e. what
    // makes Jalzahn offer the Animus enhancement at all. Zodiac stage quests park at sequence 0xFF
    // for the whole grind instead of completing, so "complete" alone is the wrong test -- accepted
    // (a live sequence) counts too, and only "never picked up" blocks.
    private const uint StarLightStarBrightQuestId = 67000;

    public override StepType Handles => StepType.NovusUpgrade;

    protected override RelicStage TargetStage => RelicStage.Novus;

    // Stage-2: after the weapon pick, Jalzahn asks which Sphere Scroll to hand over. That submenu
    // is not the weapon list, so a scroll needle is needed; without it the conversation ended with
    // "没有出现新星武器" even though both scrolls were full. Kept away from the sibling "novus
    // enhancement" main-menu wording.
    protected override string[] SubMenuNeedles => new[] { "天球书卷", "sphere scroll" };

    // Jalzahn's main menu -> the Animus enhancement branch (CustomTalk 721069). Full phrase so it
    // cannot substring-match the "Zenith/Atma/Novus Enhancement" siblings (none of them contain
    // "animus enhancement").
    protected override string[] MainMenuNeedles => new[] { "强化“上古武器·魂灵”", "animus enhancement" };

    protected override string FlowLabel => "新星强化（加尔赞）";

    protected override string RegisterFailGuidance =>
        "加尔赞的对话已结束，但没有出现新星武器。请确认已卸下魂灵武器、天球书卷已注满，" +
        "然后在加尔赞（林场水车, 黑衣森林北部林区——传送到秋瓜浮村）处选择" +
        "「强化“上古武器·魂灵”」并选择要交还的武器。若仍失败，请手动完成（见上方记录的菜单项）。";

    protected override string WeaponMenuName(ExecutionContext ctx) => _menuWeaponName;

    // 交付的是魂灵（Animus）形态的武器。
    protected override RelicStage? TurnInStage => RelicStage.Animus;

    private static bool IsPaladin => BaseRelicState.ActiveRelicJob() == RelicJob.Paladin;

    // Completion: a Novus-tier weapon is EQUIPPED, so the engine's stage read advances to Novus and
    // the run proceeds to the Nexus Light farm. OnInteractTick / TryFinishEarly equip the freshly
    // traded weapon (it lands unequipped).
    // Paladin: both Curtana and Holy Shield must be Novus-tier held (they land in the bags).
    protected override bool IsUpgraded(ExecutionContext ctx)
        => IsPaladin ? GameState.HeldRelicPieceCount(RelicStage.Novus) >= 2
                     : GameState.EquippedRelicStage() >= RelicStage.Novus;

    // Already have the Novus weapon (the trade happened, or a re-select mid-flow): equip it if it is
    // sitting unequipped and finish, WITHOUT travelling. Runs before BlockedReason.
    protected override bool TryFinishEarly(ExecutionContext ctx)
        => IsPaladin ? false : EquipHeldNovusWeapon();

    protected override string? BlockedReason(ExecutionContext ctx)
    {
        if (!GameState.IsQuestComplete(StarLightStarBrightQuestId) &&
            GameState.QuestSequence(StarLightStarBrightQuestId) == 0)
            return "尚未接取「新星璀璨」，因此加尔赞还不会提供魂灵强化。请先在他那里接取" +
                   "（林场水车, 黑衣森林北部林区）——该任务会发放天球书卷——然后 /relic start。";

        if (!NovusScrollState.IsScrollFull(ctx.Config))
        {
            var (cur, max) = NovusScrollState.Progress(ctx.Config);
            return $"天球书卷尚未注满（上次读取为 {cur}/{max}）。请先完成魔晶石镶嵌路线——" +
                   "打开 /relic novus，或在别处镶嵌后打开一次书卷窗口以便读取进度。";
        }

        if (!GameState.TryFindHeldRelic(id => RelicWeaponStages.StageOf(id) == RelicStage.Animus,
                includeEquipped: true, out _, out _, out _))
            return "背包、兵装库和雇员背包中都没有魂灵武器。魂灵 → 新星的强化会交还魂灵武器，" +
                   "请先取得它（在加尔赞处用九本黄道文书完成魂晶强化）。";

        return null;
    }

    // Each Interact tick: if the trade produced a Novus weapon sitting unequipped, equip it so the
    // completion (Novus tier equipped) fires. Returns true when it did the equip.
    // Paladin must NOT equip after the first piece: the second piece is still Animus, so completion
    // has to wait and TryAdvanceToNextTurnIn drives the second turn-in.
    protected override bool OnInteractTick(ExecutionContext ctx)
        => IsPaladin ? false : EquipHeldNovusWeapon();

    protected override void OnStop(ExecutionContext ctx)
    {
        // The scrolls are consumed by the trade, so their recorded counters describe a scroll that no
        // longer exists. Drop them once the Novus weapon is in hand: a repeat relic then re-arms the
        // melding work from an unknown state instead of inheriting a stale "full".
        if (GameState.EquippedRelicStage() >= RelicStage.Novus)
        {
            if (GameState.HeldRelicPieceCount(RelicStage.Novus) > 0)
                NexusSoulglazeGate.Forget(BaseRelicState.ActiveRelicJob());
            NovusScrollState.Clear(ctx.Config, () => Plugin.PluginInterface.SavePluginConfig(ctx.Config));

            // Paladin carries TWO relic pieces (Curtana + Holy Shield) with a scroll each, so the
            // enhancement is two turn-ins. Completion is the equipped MAIN HAND reaching Novus -- that
            // is deliberately not tightened to "both held", so a line that hands over both at once can
            // never false-fail here. Say so instead when only one arrived.
            if (ctx.Config.NovusWeapon == NovusWeaponProfile.Paladin && !HoldsHolyShieldNovus())
                Diagnostics.DebugLog.Warn("Curtana Novus is done, but no Holy Shield Novus is held. " +
                    "Paladin's shield is a second turn-in: fill its Sphere Scroll (22 points) and run " +
                    "'Relic Weapon Animus Enhancement' at 加尔赞 again for it.");
        }

        // Re-equip EVERY held Novus piece (Paladin: sword + shield) after an abort; the old code put
        // only the first one back.
        if (_unequipped)
            MultiPieceRelic.EquipAll(IsNovusWeapon);
    }

    // Holy Shield Novus (7872) anywhere -- hands, armoury, or bags.
    private static bool HoldsHolyShieldNovus()
        => GameState.TryFindHeldRelic(id => id == 7872, includeEquipped: true, out _, out _, out _);

    // Is this item id a Novus relic? Both tests, to match GameState's own stage read: the eleven
    // Novus ids are an explicit set there, and the names are also "<base> Novus" so the suffix table
    // resolves them too. Either alone would be enough; together they cannot disagree with the engine.
    private static bool IsNovusWeapon(uint id)
        => GameState.NovusRelicItemIds.Contains(id) || RelicWeaponStages.StageOf(id) == RelicStage.Novus;

    // Equip a Novus-tier relic weapon that is held but not currently in the main hand. True when it
    // did an equip (there was an unequipped Novus weapon to move in); false otherwise.
    private static bool EquipHeldNovusWeapon()
    {
        if (GameState.EquippedRelicStage() >= RelicStage.Novus)
            return false;
        if (GameState.TryFindHeldRelic(IsNovusWeapon, includeEquipped: false, out var c, out var s, out _))
        {
            GameState.TryEquipFromBag(c, s);
            return true;
        }
        return false;
    }
}
