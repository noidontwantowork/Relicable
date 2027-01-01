using Relicable.Data;
using Relicable.Model;

namespace Relicable.Steps.Interaction;

// Shared, level-triggered gate for Jalzahn conversations. It is evaluated by NpcInteractor at
// the last safe point before InteractWithObject, so teleport/approach/landing are preserved and
// only the dialogue is held back.
internal static class JalzahnInteractionGate
{
    public static string? PauseBeforeInteract(uint npcDataId, ExecutionContext ctx)
    {
        if (!ctx.Config.PauseBeforeJalzahnInteraction)
            return null;
        if (npcDataId != NexusData.JalzahnNpcId)
            return null;

        return "已按设置在加尔赞交互前暂停。请手动完成缴纳后点击继续；" +
               "选项保持开启时，未完成的加尔赞交互会再次停在这里。";
    }
}
