using System;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;

namespace Relicable.Steps;

// Repeat-weapon Nexus -> Zodiac Braves (il125) recreation at Jalzahn ("再铸“黄道武器”").
// The first weapon ever must finish Gerolt's one-time quest 65897 ("大器晚成") via StageQuestExecutor;
// every subsequent weapon uses Jalzahn's recreation menu here with the Nexus weapon(s) unequipped
// plus the four delivered Braves quest rewards in bags.
public sealed class BravesUpgradeExecutor : JalzahnUpgradeExecutorBase
{
    public override StepType Handles => StepType.BravesUpgrade;

    protected override RelicStage TargetStage => RelicStage.Braves;

    protected override string[] MainMenuNeedles => new[] { "再铸“黄道武器”", "zodiac weapon recreation" };

    protected override string[] SubMenuNeedles => Array.Empty<string>();

    protected override string FlowLabel => "黄道再铸（加尔赞）";

    protected override string RegisterFailGuidance =>
        "加尔赞的对话已结束，但镇魂武器尚未再铸为黄道武器。请确认：4 个材料任务奖励（«星天文书»、黄道物质、" +
        "黄道书卷、无瑕的星光变石）均在背包中，且待强化的镇魂武器已卸下（骑士需同时卸下剑和盾）。";

    protected override RelicStage? TurnInStage => RelicStage.Nexus;

    protected override string WeaponMenuName(ExecutionContext ctx) => _menuWeaponName;

    private static bool IsPaladin => BaseRelicState.ActiveRelicJob() == RelicJob.Paladin;

    protected override bool IsUpgraded(ExecutionContext ctx)
        => IsPaladin ? GameState.HeldRelicPieceCount(RelicStage.Braves) >= 2
                     : GameState.HeldRelicPieceCount(RelicStage.Braves) >= 1;

    protected override string? BlockedReason(ExecutionContext ctx)
    {
        if (!GameState.IsQuestComplete(65897u))
            return "尚未完成首次黄道任务「大器晚成」（盖罗尔特），第一把黄道武器请先完成该任务。";

        foreach (var quest in BravesData.MaterialQuests)
            if (!BravesData.QuestDelivered(quest))
                return $"缺少材料任务「{quest}」的奖励（{BravesData.RewardItemName(quest)}），无法在加尔赞处再铸黄道武器。";

        return null;
    }

    protected override void OnStop(ExecutionContext ctx)
    {
        var job = BaseRelicState.ActiveRelicJob();
        if (GameState.HeldRelicPieceCount(RelicStage.Braves) > 0)
        {
            var moved = MultiPieceRelic.EquipAll(id =>
                GameState.StageOfItem(id) == RelicStage.Braves
                && (job == RelicJob.None || RelicWeaponStages.JobOf(id) == job));
            if (moved > 0)
                DebugLog.Info($"{FlowLabel}: 已自动装备 {moved} 件黄道武器。");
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
