namespace Relicable.Model;

// 阶段名的中文显示。枚举值本身用于逻辑与持久化，不能翻译；界面上统一走这里。
public static class RelicStageNames
{
    public static string Display(RelicStage stage) => stage switch
    {
        RelicStage.None => "无",
        RelicStage.Relic => "上古武器",
        RelicStage.Atma => "魂晶",
        RelicStage.Animus => "魂灵",
        RelicStage.Novus => "新星",
        RelicStage.Nexus => "镇魂",
        RelicStage.Braves => "黄道",
        RelicStage.Zeta => "究极",
        RelicStage.Complete => "完成",
        _ => stage.ToString(),
    };

    // ImGui.Combo 的条目串，索引与 RelicStage 从 None=0 到 Complete=8 一一对应。
    public const string ComboItems = "无\0上古武器\0魂晶\0魂灵\0新星\0镇魂\0黄道\0究极\0完成\0";
}
