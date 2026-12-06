using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Windowing;
using Dalamud.Bindings.ImGui;
using LogogramHelper.Classes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LogogramHelper.Windows
{
    public class LogosWindow : Window, IDisposable
    {
        private Plugin Plugin { get; }
        private LogosAction Action { get; set; }
        private ShardListReader ShardList { get; }
        private IDictionary<int, Logogram> Logograms { get; }
        private ISharedImmediateTexture Texture { get; set; } = null!;
        private IDictionary<uint, ISharedImmediateTexture> RoleTextures { get; set; } = null!;

        private static readonly Vector4 WarningColor = new(1.0f, 0.6f, 0.0f, 1.0f);

        public LogosWindow(Plugin plugin) : base(
        Loc.T("Logos Details"), ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.AlwaysAutoResize)
        {
            this.Plugin = plugin;
            this.Action = plugin.LogosActions[0];
            this.ShardList = plugin.ShardList;
            this.Logograms = plugin.Logograms;
        }

        public void Dispose()
        {
        }

        public void SetDetails(LogosAction action) {
            this.Action = action;
            this.Texture = Plugin.TextureProvider.GetFromGameIcon(action.IconID);
        }

        private string HistoryKey(int recipeIdx, bool starChart) => Plugin.HistoryKey(Action.Name, recipeIdx, starChart);

        public override void Draw()
        {
            var shardListOpen = Plugin.GameGui.GetAddonByName(SynthesisAutomation.ShardListAddon, 1) != IntPtr.Zero;
            if (shardListOpen)
                ShardList.Refresh();
            // 「讀不到」與「還沒讀過」各自看旗標，不看字典筆數：數量未知要在畫面上看得出來，不能畫成 0。
            var stockUnavailable = shardListOpen && !ShardList.LastReadOk;
            var stockNotYetRead = !shardListOpen && !ShardList.EverRead;
            if (Texture == null)
                return;
            var fontScaling = ImGui.GetFontSize() / 16;
            ImGui.PushTextWrapPos(540.0f * fontScaling);
            ImGui.BeginGroup();
            ImGui.Image(Texture.GetWrapOrEmpty().Handle, new Vector2(40, 40) * fontScaling, new Vector2(0.0f, 0.0f), new Vector2(1.0f, 1.0f));
            ImGui.SameLine();
            ImGui.BeginGroup();
            ImGui.Text(Loc.T(Action.Name));
            ImGui.SameLine();
            ImGui.BeginGroup();
            Action.Roles.ForEach(role => {
                var roleTexture = Plugin.TextureProvider.GetFromGameIcon(role).GetWrapOrEmpty();
                ImGui.Image(roleTexture.Handle, new Vector2(18, 18) * fontScaling, new Vector2(0.0f, 0.0f), new Vector2(1.0f, 1.0f));
                ImGui.SameLine();
            });
            ImGui.EndGroup();
            var details = Loc.T(Action.Type);
            if (Action.Duration != null)
                details += $" · {Loc.T("DURATION: ")}{Action.Duration}";
            if (Action.Cast != null)
                details += $" · {Loc.T("CAST: ")}{Action.Cast}";
            if (Action.Recast != null)
                details += $" · {Loc.T("RECAST: ")}{Action.Recast}";
            ImGui.TextColored(new Vector4(1.0f, 0.8f, 0.0f, 1.0f), details);
            ImGui.EndGroup();
            ImGui.EndGroup();
            ImGui.Spacing();
            ImGui.Text(Loc.T(Action.Description));
            ImGui.Spacing();
            ImGui.Text(Loc.T("Combinations:"));
            if (stockUnavailable)
                ImGui.TextColored(WarningColor, Loc.T("Could not read logogram stock; the counts below are not accurate."));
            else if (stockNotYetRead)
                ImGui.TextDisabled(Loc.T("Open the logogram list to read stock."));
            if (Plugin.FillStatus is { } fillStatus)
                ImGui.TextColored(WarningColor, fillStatus);
            var iconSize = ImGui.GetFontSize() * 1.4f;
            var rowHeight = iconSize + 6;
            ImGui.BeginChild($"combinations{Action.Name}", new Vector2(540.0f * fontScaling, rowHeight * Action.Recipes.Count), false, ImGuiWindowFlags.NoScrollbar);
            ImGui.Columns(3, "combinations", false);
            ImGui.SetColumnWidth(0, 90f * fontScaling);
            ImGui.SetColumnWidth(1, 40f * fontScaling);
            ImGui.SetColumnWidth(2, 410f * fontScaling);
            for (var recipeIdx = 0; recipeIdx < Action.Recipes.Count; recipeIdx++)
            {
                var recipe = Action.Recipes[recipeIdx];
                var lunarDone = Plugin.FillHistory.Contains(HistoryKey(recipeIdx, false));
                var starDone = Plugin.FillHistory.Contains(HistoryKey(recipeIdx, true));
                if (lunarDone)
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.4f, 1.0f, 0.4f, 1.0f));
                if (ImGui.SmallButton($"{Loc.T("Umbral")}##{recipeIdx}"))
                    Plugin.FillSynthesizer(Action, recipeIdx, false);
                if (lunarDone)
                    ImGui.PopStyleColor();
                ImGui.SameLine();
                if (starDone)
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.4f, 1.0f, 0.4f, 1.0f));
                if (ImGui.SmallButton($"{Loc.T("Astral")}##{recipeIdx}"))
                    Plugin.FillSynthesizer(Action, recipeIdx, true);
                if (starDone)
                    ImGui.PopStyleColor();
                ImGui.NextColumn();
                var craftable = int.MaxValue;
                var unknown = false;
                var stale = false;
                foreach (var item in recipe)
                {
                    if (!ShardList.Stock.TryGetValue(item.LogogramID, out var owned))
                    {
                        unknown = true;
                        continue;
                    }
                    if (!ShardList.InLastRead(item.LogogramID)) stale = true;
                    craftable = Math.Min(craftable, owned / item.Quantity);
                }
                if (unknown || recipe.Count == 0)
                    ImGui.TextDisabled("?");
                else if (stale)
                {
                    ImGui.TextDisabled($"{craftable}");
                    StaleTooltip();
                }
                else if (craftable > 0)
                    ImGui.Text($"{craftable}");
                else
                    ImGui.TextColored(new Vector4(1.0f, 0.0f, 0.0f, 1.0f), $"{craftable}");
                ImGui.NextColumn();
                for (var idx = 0; idx < recipe.Count; idx++)
                {
                    var item = recipe[idx];
                    if (Plugin.LogogramIcons.TryGetValue(item.LogogramID, out var logogramIcon))
                    {
                        ImGui.Image(Plugin.TextureProvider.GetFromGameIcon(logogramIcon).GetWrapOrEmpty().Handle, new Vector2(iconSize, iconSize), new Vector2(0.0f, 0.0f), new Vector2(1.0f, 1.0f));
                        ImGui.SameLine();
                    }
                    // Recipes come from logosActions.json but the names come from logograms.json - two data files whose
                    // key sets are only equal by convention. Throwing out of Draw() replaces the entire window with Dalamud's
                    // error placeholder, so degrade to the raw id instead of hiding the ingredient: a desynced data file
                    // then shows up as an odd label rather than a silently short recipe.
                    var itemName = Logograms.TryGetValue(item.LogogramID, out var logogram)
                        ? Loc.T(logogram.Name)
                        : $"#{item.LogogramID}";
                    if (!ShardList.Stock.TryGetValue(item.LogogramID, out var owned))
                        ImGui.TextDisabled($"{itemName} x{item.Quantity} ({Loc.T("Stock")} ?)");
                    else if (!ShardList.InLastRead(item.LogogramID))
                    {
                        ImGui.TextDisabled($"{itemName} x{item.Quantity} ({Loc.T("Stock")} {owned})");
                        StaleTooltip();
                    }
                    else
                        ImGui.Text($"{itemName} x{item.Quantity} ({Loc.T("Stock")} {owned})");
                    if (idx != recipe.Count - 1)
                    {
                        ImGui.SameLine();
                        ImGui.Text("+");
                        ImGui.SameLine();
                    }
                }
                ImGui.NextColumn();
            }
            ImGui.EndChild();
            ImGui.PopTextWrapPos();
        }

        private static void StaleTooltip()
        {
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Loc.T("This logogram was not in the latest list read; the count may be outdated."));
        }
    }
}
