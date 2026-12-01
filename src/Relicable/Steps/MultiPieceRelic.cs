using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using Relicable.BaseRelic;
using Relicable.Data;
using Relicable.Diagnostics;
using Relicable.Model;

namespace Relicable.Steps;

// 骑士（Paladin）的古武是剑 + 盾两件套，加尔赞的每一次强化菜单都会列出两件，需要连续交付
// 两次。这里放三个升级流程（天极/魂灵/新星）共用的"多件套"辅助函数；其它职业完全不受影响
// （调用点都会先判断 IsPaladin）。
internal static class MultiPieceRelic
{
    public static bool IsPaladin => BaseRelicState.ActiveRelicJob() == RelicJob.Paladin;

    // 下一件要交付的武器：优先控制器记录的 id，其次主手，最后任意一件。
    public static (uint ItemId, InventoryType Container, ushort Slot)? FindNextPiece(
        ExecutionContext ctx, Func<uint, bool> isPiece, uint preferredId)
    {
        var pieces = GameState.FindHeldRelics(isPiece, includeEquipped: true);
        if (pieces.Count == 0)
            return null;

        var pick = pieces.FirstOrDefault(p => p.ItemId == preferredId);
        if (pick.ItemId == 0)
            pick = pieces.FirstOrDefault(p => p.Container == InventoryType.EquippedItems && p.Slot == 0);
        if (pick.ItemId == 0)
            pick = pieces[0];
        return pick;
    }

    // 把两件都从手上卸下，并把兵装库里的挪进背包（加尔赞的交付只认背包）。返回是否至少
    // 动过一件。
    public static bool UnequipAll(ExecutionContext ctx, Func<uint, bool> isPiece, out bool unequipped)
    {
        unequipped = false;
        for (ushort slot = 0; slot < 2; slot++)
        {
            var id = GameState.EquippedWeaponItemId(slot);
            if (id == 0 || !isPiece(id))
                continue;
            var result = GameState.TryUnequipWeapon(slot, out var why);
            if (result is GameState.UnequipResult.Applied or GameState.UnequipResult.Requested)
            {
                unequipped = true;
                DebugLog.Info($"Relic turn-in: 卸下槽位 {slot} 的 '{GameState.ItemName(id)}'。");
            }
            else
            {
                DebugLog.Info($"Relic turn-in: 槽位 {slot} 的 '{GameState.ItemName(id)}' 暂时无法卸下（{result} {why}）。");
            }
        }

        var moved = GameState.MoveRelicsToBags(isPiece);
        if (moved > 0)
            DebugLog.Info($"Relic turn-in: 将 {moved} 件武器从兵装库移到背包。");
        return unequipped;
    }

    // 上一件是否确实已经交出（同一 item id 已不在任何容器里）。注意不能用 StageOf 判断，
    // 它对已被消耗的 id 仍然返回原阶段。
    public static bool AllTurnedIn(Func<uint, bool> isPiece, uint lastPieceId)
        => lastPieceId == 0
           || GameState.FindHeldRelics(id => id == lastPieceId, includeEquipped: true).Count == 0;

    // Equip EVERY held piece matching isPiece (main hand and off hand). The Paladin's second
    // piece was never put back before: EnsureRelicEquipped / OnStop only equipped the first relic
    // they found, so the shield stayed in the bags after every upgrade/abort.
    public static int EquipAll(Func<uint, bool> isPiece)
    {
        var moved = 0;
        for (var pass = 0; pass < 3; pass++)
        {
            var equipped = new HashSet<uint>();
            for (ushort s = 0; s < 2; s++)
            {
                var id = GameState.EquippedWeaponItemId(s);
                if (id != 0)
                    equipped.Add(id);
            }

            var any = false;
            foreach (var p in GameState.FindHeldRelics(isPiece, includeEquipped: true))
            {
                if (equipped.Contains(p.ItemId))
                    continue;
                GameState.TryEquipFromBag(p.Container, p.Slot);
                any = true;
                moved++;
            }
            if (!any)
                break;
        }
        return moved;
    }

    // Equip every held piece of a given stage for the active job (Paladin: sword + shield).
    public static int EquipAll(RelicStage stage)
        => EquipAll(id => RelicWeaponStages.StageOf(id) == stage
                          && RelicWeaponStages.JobOf(id) == BaseRelicState.ActiveRelicJob());

    // 两只手都不再持有需要交付的武器。
    public static bool HandsFree(Func<uint, bool> isPiece)
    {
        for (ushort slot = 0; slot < 2; slot++)
        {
            var id = GameState.EquippedWeaponItemId(slot);
            if (id != 0 && isPiece(id))
                return false;
        }
        return true;
    }

    // 某个阶段已经装上的件数（本职业）。骑士两件套用它判断"剑上了、盾还在包里"。
    public static int EquippedPieceCount(RelicStage stage)
        => GameState.EquippedRelicPieceCount(stage);
}
