using Dalamud.Configuration;
using System;
using System.Collections.Generic;

namespace LogogramHelper
{
    [Serializable]
    public class Preset
    {
        public string Name { get; set; } = "";
        public string LunarActionName { get; set; } = "";
        public int LunarRecipeIdx { get; set; }
        public string StarActionName { get; set; } = "";
        public int StarRecipeIdx { get; set; }
    }

    [Serializable]
    public class Configuration : IPluginConfiguration
    {
        public int Version { get; set; } = 1;
        public HashSet<string> FillHistory { get; set; } = new();
        public List<Preset> Presets { get; set; } = new();

        /// <summary>設定檔把集合、集合元素或名稱寫成 null 時補成空的；載入後呼叫一次，之後的程式不再判空。</summary>
        public void RestoreNullFields()
        {
            FillHistory ??= new();
            FillHistory.RemoveWhere(key => key == null);
            Presets ??= new();
            Presets.RemoveAll(preset => preset == null);
            foreach (var preset in Presets)
            {
                preset.Name ??= "";
                preset.LunarActionName ??= "";
                preset.StarActionName ??= "";
            }
        }

        public void Save()
        {
            Plugin.PluginInterface.SavePluginConfig(this);
        }
    }
}
