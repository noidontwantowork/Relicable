using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text.SeStringHandling;
using ECommons.DalamudServices;
using Relicable.Data;
using Relicable.External;
using Relicable.Model;
using Relicable.Steps;

namespace Relicable.Windows;

// The "复苏的上古武器" Part 2 step, drawn as an annotated, actionable line:
//
//   Paladin: Aeolian Scimitar (Battledance Materia III x2)
//
// The weapon and the materia are click targets -- clicking searches an OPEN market board for
// that exact name (GameState.TrySearchMarketBoard, the NovusWindow pattern) and falls back to
// copying the name when no board is open. Beneath them: travel to the market board nearest the
// Limsa Lominsa aetheryte, and hand the weapon (plus every pre-craft) to Artisan as a crafting
// list.
//
// Shared by the main window (shown while the quest actually sits on this step) and the
// questmap (shown as reference for whichever job is being previewed).
internal static class ClassWeaponPanel
{
    private static readonly Vector4 Yellow = new(0.95f, 0.80f, 0.35f, 1f);
    private static readonly Vector4 Grey = new(0.70f, 0.70f, 0.70f, 1f);
    private static readonly Vector4 Green = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Link = new(0.55f, 0.78f, 1.00f, 1f);

    // Last crafting-list attempt, so a failure is shown in the window instead of only the log.
    private static string _lastError = string.Empty;
    private static RelicJob _lastErrorJob = RelicJob.None;

    // Draw the step for `job`. `heading` is the line above the annotation (the main window uses
    // its "Next step" phrasing, the questmap a plain label). Does nothing for a job with no
    // base-relic data. Pass idSuffix to keep ImGui ids unique when two panels can co-exist.
    public static void Draw(RelicJob job, ArtisanCraftingList artisan, string heading, string idSuffix)
    {
        var step = ClassWeaponSteps.For(job);
        if (step == null)
            return;

        if (!string.IsNullOrEmpty(heading))
            ImGui.TextColored(Yellow, heading);

        DrawAnnotation(step, idSuffix);
        DrawHave(step);
        DrawActions(step, artisan, idSuffix);
    }

    // "<Job>: <Weapon> (<Materia> xN)", with the weapon and materia as market-board search links.
    private static void DrawAnnotation(ClassWeaponStep step, string idSuffix)
    {
        ImGui.TextUnformatted($"{step.JobName}:");
        ImGui.SameLine();
        SearchLink(step.WeaponName, $"cwWeapon{idSuffix}{step.Job}",
            $"{step.WeaponName}\n" +
            (step.CraftJob.Length > 0 ? $"50 级 {step.CraftJob} 配方，或在市场交易板购买。\n" : string.Empty) +
            "点击在已打开的市场交易板搜索；未打开时，名称会复制到剪贴板。");
        ImGui.SameLine(0f, 0f);
        ImGui.TextUnformatted(" (");
        ImGui.SameLine(0f, 0f);
        SearchLink(step.MateriaName, $"cwMateria{idSuffix}{step.Job}",
            $"{step.MateriaName}\n" +
            $"在魔晶石镶嵌师处将 {step.MateriaCount} 个镶嵌到 {step.WeaponName}（需完成「Waking the Spirit」）。\n" +
            "点击在已打开的市场交易板搜索；未打开时，名称会复制到剪贴板。");
        ImGui.SameLine(0f, 0f);
        ImGui.TextUnformatted($" x{step.MateriaCount})");
    }

    // Live have/need for the two items, so the step says whether anything is still missing.
    private static void DrawHave(ClassWeaponStep step)
    {
        var haveWeapon = step.WeaponItemId == 0 ? 0 : GameState.InventoryCount(step.WeaponItemId);
        var haveMateria = step.MateriaItemId == 0 ? 0 : GameState.InventoryCount(step.MateriaItemId);
        ImGui.TextColored(haveWeapon > 0 ? Green : Grey, $"   武器 {haveWeapon} / 1");
        ImGui.SameLine();
        ImGui.TextColored(haveMateria >= step.MateriaCount ? Green : Grey,
            $"   魔晶石 {haveMateria} / {step.MateriaCount}");
        ImGui.SameLine();
        ImGui.TextColored(Grey, "（在背包中）");
        Ui.Tooltip("仅统计你自己的背包。镶嵌后的武器交给 盖罗尔特 后这些会归零——" +
                   "这是正常的，任务已将其收走。");
    }

    private static void DrawActions(ClassWeaponStep step, ArtisanCraftingList artisan, string idSuffix)
    {
        if (ImGui.Button($"市场交易板（Limsa）##cwMb{idSuffix}"))
            LocationNavigator.GoWorld(ClassWeaponSteps.MarketBoardTerritory, ClassWeaponSteps.MarketBoardWorld);
        Ui.Tooltip($"标记距 {ClassWeaponSteps.MarketBoardLabel} 以太之光最近的市场交易板，传送 " +
                   "过去后走向标记。它离传送点最近，落地即在旁边；然后点击上方武器或魔晶石进行搜索。");

        ImGui.SameLine();
        DrawCraftingListButton(step, artisan, idSuffix);

        if (_lastErrorJob == step.Job && _lastError.Length > 0)
            Ui.Wrapped(Grey, _lastError);
    }

    private static void DrawCraftingListButton(ClassWeaponStep step, ArtisanCraftingList artisan, string idSuffix)
    {
        if (step.RecipeId == 0)
        {
            ImGui.TextDisabled("无配方");
            Ui.Tooltip($"{step.WeaponName} 在游戏数据中没有制作配方，只能购买。");
            return;
        }
        if (!artisan.Available)
        {
            ImGui.TextDisabled("Artisan：不可用");
            Ui.Tooltip("安装并启用 Artisan，以为该武器及其半成品生成制作清单。");
            return;
        }

        if (ImGui.Button($"加入制作清单##cwList{idSuffix}"))
        {
            var listName = $"Relicable - {step.WeaponName}";
            if (artisan.TryCreate(listName, step.RecipeId, 1, out var error))
            {
                _lastError = string.Empty;
                _lastErrorJob = RelicJob.None;
                AnnounceListCreated(step);
            }
            else
            {
                _lastError = $"未能创建制作清单：{error}";
                _lastErrorJob = step.Job;
            }
        }
        Ui.Tooltip($"创建一个名为 \"Relicable - {step.WeaponName}\" 的 Artisan 制作清单，包含 " +
                   $"{step.WeaponName}{(step.CraftJob.Length > 0 ? $"（{step.CraftJob}）" : string.Empty)} 及其所需的" +
                   "全部半成品。打开 Artisan 的制作清单即可运行。");
    }

    // "[Artisan] <weapon> Crafting List created." in the game chat log, with the weapon as a real
    // clickable item link (the same payload the game uses, so hovering/linking works normally).
    private static void AnnounceListCreated(ClassWeaponStep step)
    {
        try
        {
            var builder = new SeStringBuilder().AddText("[Artisan] ");
            if (step.WeaponItemId != 0)
                builder.AddItemLink(step.WeaponItemId, false, step.WeaponName);
            else
                builder.AddText(step.WeaponName);
            Svc.Chat.Print(builder.AddText(" 制作清单已创建。").Build());
        }
        catch (Exception ex)
        {
            // The list was still created; only the chat notice failed.
            Diagnostics.DebugLog.Warn($"Artisan crafting-list chat notice failed: {ex.Message}");
        }
    }

    // A clickable, coloured item name: click searches an open market board for it, otherwise the
    // name goes to the clipboard. Sized to the text so it composes inline with SameLine.
    private static void SearchLink(string name, string id, string tooltip)
    {
        if (string.IsNullOrEmpty(name))
        {
            ImGui.TextDisabled("（未解析）");
            return;
        }
        var size = ImGui.CalcTextSize(name);
        ImGui.PushStyleColor(ImGuiCol.Text, Link);
        var clicked = ImGui.Selectable($"{name}##{id}", false, ImGuiSelectableFlags.None, size);
        ImGui.PopStyleColor();
        Ui.Tooltip(tooltip);
        if (!clicked)
            return;
        if (!GameState.TrySearchMarketBoard(name))
            ImGui.SetClipboardText(name);
    }
}
