using System;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;

namespace Relicable.Steps;

// Final Zodiac Braves (il125) -> Zeta (il135) awakening at Jalzahn ("让“黄道武器”觉醒").
// Once all 12 Mahatma are fully charged, Jalzahn awakens the unequipped Braves weapon into Zeta
// for both the first weapon and repeat weapons.
public sealed class ZetaUpgradeExecutor : JalzahnUpgradeExecutorBase
{
    public override StepType Handles => StepType.ZetaUpgrade;

    protected override RelicStage TargetStage => RelicStage.Zeta;

    protected override string[] MainMenuNeedles => new[] { "让“黄道武器”觉醒", "zodiac weapon awakening" };

    protected override string[] SubMenuNeedles => Array.Empty<string>();

    protected override string FlowLabel => "黄道武器觉醒（加尔赞）";

    protected override string RegisterFailGuidance =>
        "加尔赞的对话已结束，但黄道武器尚未觉醒为本我（Zeta）。请确认：12 个圣魂均已充能完毕，" +
        "且待觉醒的黄道武器已卸下（骑士需同时卸下王者之剑与圣盾埃癸斯）。";

    protected override RelicStage? TurnInStage => RelicStage.Braves;

    protected override string WeaponMenuName(ExecutionContext ctx) => _menuWeaponName;

    private static bool IsPaladin => BaseRelicState.ActiveRelicJob() == RelicJob.Paladin;

    protected override bool IsUpgraded(ExecutionContext ctx)
        => IsPaladin ? GameState.HeldRelicPieceCount(RelicStage.Zeta) >= 2
                     : GameState.HeldRelicPieceCount(RelicStage.Zeta) >= 1;

    protected override string? BlockedReason(ExecutionContext ctx)
    {
        if (GameState.HasBravesRelicEquipped() && !GameState.IsZetaFarmComplete())
            return "12 个圣魂尚未全部充能完毕，无法在加尔赞处进行本我觉醒。";
        return null;
    }

    protected override void OnStop(ExecutionContext ctx)
    {
        var job = BaseRelicState.ActiveRelicJob();
        if (GameState.HeldRelicPieceCount(RelicStage.Zeta) > 0)
        {
            var moved = MultiPieceRelic.EquipAll(id =>
                GameState.StageOfItem(id) == RelicStage.Zeta
                && (job == RelicJob.None || RelicWeaponStages.JobOf(id) == job));
            if (moved > 0)
                DebugLog.Info($"{FlowLabel}: 已自动装备 {moved} 件黄道武器·本我（Zeta）。");
            RelicStageMemo.Clear();
            return;
        }

        if (_unequipped)
        {
            MultiPieceRelic.EquipAll(IsTurnInPiece);
            RelicStageMemo.Clear();
        }
    }
}
