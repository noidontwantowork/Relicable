using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;

namespace Relicable.Steps;

// Nexus stage, final step: with the Novus relic's Light at 2000, have Jalzahn enhance it into the
// il115 Nexus. The soulglaze ("将“上古武器·新星”绝灵化") is a separate, earlier action done once by
// hand -- it is what lets the weapon hold Light at all, so the Light farm before this step is
// meaningless until it has been done (see the light farm's guidance).
//
// Jalzahn requires the weapon UNEQUIPPED and in the armoury/bags ("强化…时，需要卸下待强化的上古
// 武器"), so this is a turn-in exactly like the Atma/Novus enhancements: unequip -> pick
// "强化“上古武器·新星”" -> hand it over -> the Nexus lands unequipped -> put it back on.
// Paladin: sword + shield, two turn-ins.
public sealed class NexusUpgradeExecutor : JalzahnUpgradeExecutorBase
{
    public override StepType Handles => StepType.NexusUpgrade;

    protected override RelicStage TargetStage => RelicStage.Nexus;

    // Stage-2: the enhancement action itself. "镇魂" / "nexus" match nothing on the sibling
    // branches (Zenith/Atma/Animus enhancement, the soulglaze, or the stat adjustments).
    protected override string[] SubMenuNeedles => new[] { "镇魂", "nexus" };

    // Stage-1: the FULL phrase, including 新星. A bare "强化“上古武器" (or the old "绝灵化") would
    // either match the Zenith/Atma/Animus branches listed above it or the SOULGLAZE entry, which is
    // exactly the misfire that made Jalzahn ask "想对哪个武器进行绝灵化？" instead of enhancing.
    protected override string[] MainMenuNeedles => new[] { "强化“上古武器·新星”", "enhance novus" };

    protected override string FlowLabel => "镇魂强化（加尔赞）";

    protected override string RegisterFailGuidance =>
        "加尔赞的对话已结束，但武器没有强化为镇魂。请确认：新星武器已绝灵化" +
        "（「将“上古武器·新星”绝灵化」，成功会提示“散发出了…光辉”）、光之力已到 " +
        $"{GameState.NexusLightMax}/{GameState.NexusLightMax}，并且待强化的新星武器是**卸下**状态" +
        "（在兵装库或背包里）。若仍失败，请在加尔赞处手动选择「强化“上古武器·新星”」。";

    // Turned in UNEQUIPPED, exactly like the Animus -> Novus trade. The base preparation then waits
    // for a legal gear-change state, unequips the piece(s) and moves armoury pieces into the bags.
    protected override RelicStage? TurnInStage => RelicStage.Novus;

    // The picker lists the held Novus weapons by name. With the weapon unequipped the equipped
    // main-hand name is empty, so use the piece chosen in OnBeforeTrip.
    protected override string WeaponMenuName(ExecutionContext ctx) => _menuWeaponName;

    private static bool IsPaladin => BaseRelicState.ActiveRelicJob() == RelicJob.Paladin;

    // The trade hands the Nexus back UNEQUIPPED, so completion is "held", not "equipped".
    // Paladin: both Curtana and Holy Shield must reach Nexus (two turn-ins).
    protected override bool IsUpgraded(ExecutionContext ctx)
        => IsPaladin ? GameState.HeldRelicPieceCount(RelicStage.Nexus) >= 2
                     : GameState.HeldRelicPieceCount(RelicStage.Nexus) >= 1;

    // Re-equip every held Nexus piece when the step ends (the trade consumed the Novus forms and
    // left the Nexus pieces in the bags). OnStop also covers an abort, where the base unequipped
    // pieces must not be left behind.
    protected override void OnStop(ExecutionContext ctx)
    {
        var job = BaseRelicState.ActiveRelicJob();
        if (GameState.HeldRelicPieceCount(RelicStage.Nexus) > 0)
            NexusSoulglazeGate.Forget(job);
        var equipped = 0;
        for (ushort s = 0; s < 2; s++)
        {
            var id = GameState.EquippedWeaponItemId(s);
            if (id != 0 && RelicWeaponStages.StageOf(id) == RelicStage.Nexus)
                equipped++;
        }
        var moved = MultiPieceRelic.EquipAll(id => RelicWeaponStages.StageOf(id) == RelicStage.Nexus
                                                   && (job == RelicJob.None
                                                       || RelicWeaponStages.JobOf(id) == job));
        if (moved > 0)
            DebugLog.Info($"{FlowLabel}: 将 {moved} 件镇魂武器装回。" +
                          $"{(equipped == 0 ? string.Empty : $"（已在手上 {equipped} 件）")}");
    }
}
