using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using System.IO;
using Dalamud.Interface.Windowing;
using LogogramHelper.Windows;
using Dalamud.Game.Gui;
using System.Collections.Generic;
using Newtonsoft.Json;
using Dalamud.Data;
using LogogramHelper.Classes;
using System.Linq;
using System;
using Dalamud.Plugin.Services;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace LogogramHelper
{
    public sealed class Plugin : IDalamudPlugin
    {
        public string Name => "Logogram Helper";

        [PluginService] public static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
        [PluginService] public static IGameGui GameGui { get; private set; } = null!;
        [PluginService] public static IDataManager DataManager { get; private set; } = null!;
        [PluginService] public static ITextureProvider TextureProvider { get; private set; } = null!;
        [PluginService] public static IGameInteropProvider GameInteropProvider { get; private set; } = null!;
        [PluginService] public static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
        [PluginService] public static IPluginLog Log { get; private set; } = null!;

        public WindowSystem WindowSystem = new("LogogramHelper");
        public MainWindow MainWindow { get; init; }
        public LogosWindow LogosWindow { get; init; }
        public static FireCallbackInvoker FireCallback { get; private set; } = null!;

        internal List<LogosAction> LogosActions;
        internal IDictionary<int, Logogram> Logograms;
        internal IDictionary<int, uint> LogogramIcons;
        internal IDictionary<int, int> LogogramRowIndex;
        internal IDictionary<ulong, LogogramItem> LogogramItems;
        internal ShardListReader ShardList = null!;
        internal Configuration Configuration = null!;
        internal HashSet<string> FillHistory => Configuration.FillHistory;
        internal List<Preset> Presets => Configuration.Presets;
        internal (string ActionName, int RecipeIdx)? CurrentLunarSelection { get; private set; }
        internal (string ActionName, int RecipeIdx)? CurrentStarSelection { get; private set; }

        public Plugin()
        {
            Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

            LoadData();
            ShardList = new ShardListReader(Logograms);

            FireCallback = new FireCallbackInvoker();
            MainWindow = new MainWindow(this);
            LogosWindow = new LogosWindow(this);

            WindowSystem.AddWindow(MainWindow);
            WindowSystem.AddWindow(LogosWindow);

            PluginInterface.UiBuilder.Draw += DrawUI;

            AddonLifecycle.RegisterListener(AddonEvent.PreRequestedUpdate, "ItemDetail", ItemDetailOnUpdate);

            stopAllProvider = PluginInterface.GetIpcProvider<string, object>(StopAllIpcName);
            stopAllProvider.RegisterAction(StopAll);
        }

        // 艦隊急停：Action<string>，參數是呼叫端署名；與 BOCCHI.StopAll／HoardFarm.StopAll 同形。名字與型別是對外契約。
        private const string StopAllIpcName = "LogogramHelper.StopAll";
        private readonly ICallGateProvider<string, object> stopAllProvider;

        // 任何執行緒都可能呼叫：只立旗標，佇列由繪製那一幀清掉。
        private void StopAll(string? source)
        {
            var label = string.IsNullOrWhiteSpace(source) ? "?" : source.Trim();
            stopRequested = true;
            try
            {
                Log.Information($"[LogogramHelper] 收到急停（{label}）：若正在自動放入文理碎晶，下一幀停止；設定不變。");
            }
            catch (Exception)
            {
                // 卸載期記不了 log 也不能擲回呼叫端。
            }
        }

        public void Dispose()
        {
            stopAllProvider?.UnregisterAction();
            fillQueue.Clear();
            this.WindowSystem.RemoveAllWindows();
            FireCallback?.Dispose();
        }

        private void DrawUI()
        {
            this.WindowSystem.Draw();
            var addonPtr = GameGui.GetAddonByName(SynthesisAutomation.SynthesisAddon, 1);
            if (addonPtr != IntPtr.Zero)
                MainWindow.IsOpen = true;
            else
            {
                if (MainWindow.IsOpen) MainWindow.IsOpen = false;
                if (LogosWindow.IsOpen) LogosWindow.IsOpen = false;
                FillStatus = null;
            }
            ProcessFillQueue();
        }

        private void LoadData()
        {

            using var logogramReader = new StreamReader(Path.Combine(PluginInterface.AssemblyLocation.Directory?.FullName!, "logograms.json"));
            var logogramJson = logogramReader.ReadToEnd();
            var Logos = JsonConvert.DeserializeObject<List<Logogram>>(logogramJson);
            Logograms = Logos.ToDictionary(keySelector: l => l.Id, elementSelector: l => l);
            // Row index (1-based) within the shard list's default "全部" tab ordering, matching
            // the order logograms.json entries are listed in.
            LogogramRowIndex = Logos.Select((l, i) => (l.Id, Row: i + 1)).ToDictionary(x => x.Id, x => x.Row);
            logogramReader.Close();

            using var itemReader = new StreamReader(Path.Combine(PluginInterface.AssemblyLocation.Directory?.FullName!, "itemContents.json"));
            var itemJson = itemReader.ReadToEnd();
            var items = JsonConvert.DeserializeObject<List<LogogramItem>>(itemJson);
            LogogramItems = items.ToDictionary(keySelector: i => i.Id, elementSelector: i => i);
            itemReader.Close();

            using var r = new StreamReader(Path.Combine(PluginInterface.AssemblyLocation.Directory?.FullName!, "logosActions.json"));
            var logosJson = r.ReadToEnd();
            LogosActions = JsonConvert.DeserializeObject<List<LogosAction>>(logosJson);
            r.Close();

            LogogramIcons = Logograms.Values.ToDictionary(
                keySelector: l => l.Id,
                elementSelector: l => LogosActions.First(a => a.Name == l.Name).IconID);
        }

        public void DrawLogosDetailUI(LogosAction action)
        {
            LogosWindow.SetDetails(action);
            LogosWindow.IsOpen = true;
        }

        internal static string HistoryKey(string actionName, int recipeIdx, bool starChart) => $"{actionName}#{recipeIdx}#{(starChart ? "star" : "lunar")}";

        private HashSet<string>? filledActions;

        internal bool HasFillHistory(string actionName)
        {
            filledActions ??= BuildFilledActions();
            return filledActions.Contains(actionName);
        }

        private HashSet<string> BuildFilledActions()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in FillHistory)
            {
                // 鍵是「技能名#序號#lunar|star」，技能名本身可能含 '#'，所以從尾端切兩段。
                var last = key.LastIndexOf('#');
                var mid = last > 0 ? key.LastIndexOf('#', last - 1) : -1;
                if (mid > 0) set.Add(key[..mid]);
            }
            return set;
        }

        // ---- 自動放入：送出前整筆驗證，之後每幀送一顆、每步重查視窗，不跨幀保存視窗指標。----

        private enum FillStepKind { Select, Add, Record }

        private readonly record struct FillStep(FillStepKind Kind, bool StarChart, int Row, string ActionName, int RecipeIdx);

        private const long FillTimeoutMs = 5000;
        private readonly Queue<FillStep> fillQueue = new();
        private long fillStartedAt;
        private volatile bool stopRequested;
        private bool loggedOrderMismatch;

        /// <summary>最近一次自動放入沒做或中止的原因；null＝沒有要說的。</summary>
        internal string? FillStatus { get; private set; }

        internal void FillSynthesizer(LogosAction action, int recipeIdx, bool starChart)
            => StartFill(new List<(LogosAction, int, bool)> { (action, recipeIdx, starChart) });

        internal void ApplyPreset(Preset preset)
        {
            var fills = new List<(LogosAction, int, bool)>();
            var lunarAction = LogosActions.FirstOrDefault(a => a.Name == preset.LunarActionName);
            var starAction = LogosActions.FirstOrDefault(a => a.Name == preset.StarActionName);
            if (lunarAction != null) fills.Add((lunarAction, preset.LunarRecipeIdx, false));
            if (starAction != null) fills.Add((starAction, preset.StarRecipeIdx, true));
            StartFill(fills);
        }

        private void StartFill(List<(LogosAction Action, int RecipeIdx, bool StarChart)> fills)
        {
            if (fillQueue.Count > 0)
            {
                FillStatus = Loc.T("Still filling the previous combination; please wait.");
                return;
            }
            fills.RemoveAll(f => f.RecipeIdx < 0 || f.RecipeIdx >= f.Action.Recipes.Count);
            if (fills.Count == 0) return;
            FillStatus = null;

            if (!SynthesisAutomation.IsAvailable)
            {
                FillStatus = Loc.T("Auto-fill is unavailable after a game update; place logograms manually.");
                return;
            }
            if (GameGui.GetAddonByName(SynthesisAutomation.ShardListAddon, 1) == IntPtr.Zero)
            {
                FillStatus = Loc.T("Open the logogram list first.");
                return;
            }
            if (!ShardList.Refresh())
            {
                FillStatus = Loc.T("Could not read the logogram list; place logograms manually.");
                return;
            }

            var need = new Dictionary<int, int>();
            foreach (var fill in fills)
                foreach (var item in fill.Action.Recipes[fill.RecipeIdx])
                    need[item.LogogramID] = need.GetValueOrDefault(item.LogogramID) + item.Quantity;

            var shortages = new List<string>();
            var orderMismatch = false;
            foreach (var (id, quantity) in need)
            {
                var owned = ShardList.InLastRead(id) ? ShardList.Stock.GetValueOrDefault(id) : 0;
                if (owned < quantity)
                    shortages.Add($"{LogogramName(id)} {owned}/{quantity}");
                else if (!LogogramRowIndex.TryGetValue(id, out var expected) || !ShardList.TryGetRow(id, out var actual) || actual != expected)
                    orderMismatch = true;
            }

            if (shortages.Count > 0)
            {
                FillStatus = $"{Loc.T("Not enough logograms (owned/needed):")} {string.Join(", ", shortages)}";
                return;
            }
            if (orderMismatch)
            {
                // 列號取自內建資料的固定順序；清單排法不同時送出會放錯種類，所以整筆不送。
                FillStatus = Loc.T("The logogram list is not in the expected order (not on the All tab, or some logograms are missing); place logograms manually.");
                if (!loggedOrderMismatch)
                {
                    loggedOrderMismatch = true;
                    Log.Information($"[LogogramHelper] 文理碎晶清單的列序和內建順序不同，本次不自動放入：清單 {ShardList.LastRowCount} 列，道具順序 {ShardList.DescribeLastOrder()}。");
                }
                return;
            }

            stopRequested = false;
            fillStartedAt = Environment.TickCount64;
            foreach (var fill in fills)
            {
                fillQueue.Enqueue(new FillStep(FillStepKind.Select, fill.StarChart, 0, fill.Action.Name, fill.RecipeIdx));
                foreach (var item in fill.Action.Recipes[fill.RecipeIdx])
                    for (var q = 0; q < item.Quantity; q++)
                        fillQueue.Enqueue(new FillStep(FillStepKind.Add, fill.StarChart, LogogramRowIndex[item.LogogramID], fill.Action.Name, fill.RecipeIdx));
                fillQueue.Enqueue(new FillStep(FillStepKind.Record, fill.StarChart, 0, fill.Action.Name, fill.RecipeIdx));
            }
        }

        private void ProcessFillQueue()
        {
            if (fillQueue.Count == 0)
            {
                stopRequested = false;
                return;
            }
            if (stopRequested)
            {
                AbortFill(Loc.T("emergency stop"));
                return;
            }
            if (Environment.TickCount64 - fillStartedAt > FillTimeoutMs)
            {
                AbortFill(Loc.T("timed out"));
                return;
            }
            if (GameGui.GetAddonByName(SynthesisAutomation.SynthesisAddon, 1) == IntPtr.Zero)
            {
                AbortFill(Loc.T("the synthesizer was closed"));
                return;
            }
            // 對話框中途跳出時繼續送 callback 會按到它的按鈕，所以停手交給使用者。
            if (GameGui.GetAddonByName("NumberInputDialog", 1) != IntPtr.Zero)
            {
                Log.Warning("FillSynthesizer: unexpected NumberInputDialog detected, aborting automation.");
                AbortFill(Loc.T("a quantity dialog appeared"));
                return;
            }

            var step = fillQueue.Dequeue();
            switch (step.Kind)
            {
                case FillStepKind.Select:
                    if (!SynthesisAutomation.SelectSynthesizer(step.StarChart)) AbortFill(Loc.T("the synthesizer was closed"));
                    break;
                case FillStepKind.Add:
                    if (!SynthesisAutomation.AddShard(step.Row)) AbortFill(Loc.T("the logogram list was closed"));
                    break;
                case FillStepKind.Record:
                    FillHistory.Add(HistoryKey(step.ActionName, step.RecipeIdx, step.StarChart));
                    filledActions = null;
                    if (step.StarChart)
                        CurrentStarSelection = (step.ActionName, step.RecipeIdx);
                    else
                        CurrentLunarSelection = (step.ActionName, step.RecipeIdx);
                    Configuration.Save();
                    break;
            }
        }

        private void AbortFill(string reason)
        {
            fillQueue.Clear();
            stopRequested = false;
            FillStatus = $"{Loc.T("Auto-fill stopped; the synthesizer may already contain some logograms, please check.")} ({reason})";
        }

        private string LogogramName(int id) => Logograms.TryGetValue(id, out var logogram) ? Loc.T(logogram.Name) : $"#{id}";

        internal bool SavePreset(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || (CurrentLunarSelection == null && CurrentStarSelection == null)) return false;
            Presets.RemoveAll(p => p.Name == name);
            Presets.Add(new Preset
            {
                Name = name,
                LunarActionName = CurrentLunarSelection?.ActionName ?? "",
                LunarRecipeIdx = CurrentLunarSelection?.RecipeIdx ?? 0,
                StarActionName = CurrentStarSelection?.ActionName ?? "",
                StarRecipeIdx = CurrentStarSelection?.RecipeIdx ?? 0,
            });
            Configuration.Save();
            return true;
        }

        internal void ClearCurrentSelection()
        {
            CurrentLunarSelection = null;
            CurrentStarSelection = null;
        }

        internal void DeletePreset(Preset preset)
        {
            Presets.Remove(preset);
            Configuration.Save();
        }

        private const int ItemDetailStringArray = (int)StringArrayType.ItemDetail;
        private const int ItemDetailDescriptionField = 13;

        private unsafe void ItemDetailOnUpdate(AddonEvent type, AddonArgs args)
        {
            var id = GameGui.HoveredItem;
            if (LogogramItems.ContainsKey(id))
            {
                var contentsId = LogogramItems[id].Contents;
                var contents = new List<string>();
                // The ContainsKey above guards LogogramItems (itemContents.json); the lookup below is against
                // Logograms (logograms.json), keyed by an id taken from the *value* of the first dictionary - different
                // files whose key spaces are equal only by convention. This runs on every item tooltip from an addon
                // hook, so degrade to the raw id rather than throwing while an item is hovered.
                contentsId.ForEach(content =>
                {
                    contents.Add(Logograms.TryGetValue(content, out var logogram)
                        ? Loc.T(logogram.Name)
                        : $"#{content}");
                });

                // 🔴 Framework.Instance() 是 [StaticAddress(..., isPointer: true)]，遊戲尚未建立單例時回 null；
                //    GetUIModule() / GetRaptureAtkModule() 同樣可能回 null。裸解參考 null 原生指標是 AVE，try/catch 攔不到。
                //    這支跑在道具 tooltip 的 addon hook 上（每次滑過道具都經過），取不到就放棄本次附註，
                //    走既有的 seStr == null 相同語意：tooltip 維持原樣，不崩潰。
                var framework = Framework.Instance();
                if (framework == null) return;
                var uiModule = framework->GetUIModule();
                if (uiModule == null) return;
                var raptureAtkModule = uiModule->GetRaptureAtkModule();
                if (raptureAtkModule == null) return;

                // 🔴 這裡與上面「單例還沒建立」不同類：AtkArrayDataHolder.StringArrays 是 StringArrayData**（裸指標陣列，沒有邊界檢查），
                //    陣列本身可能還沒配置、索引可能越界、取回的元素可以是 null（元素由 GetTooltipString 擋）。
                //    裸解參考／越界讀是 AVE，屬 corrupted-state exception，try/catch 攔不到。
                var arrayData = raptureAtkModule->AtkModule.AtkArrayDataHolder;
                if (arrayData.StringArrays == null || arrayData.StringArrayCount <= ItemDetailStringArray)
                {
                    // 走到這裡代表 tooltip 附註會靜默消失，所以留一筆要使用者回報的診斷（只留一次，
                    // 這支每次滑過道具都會跑，不能每幀寫 log）。
                    if (!_stringArrayUnavailableLogged)
                    {
                        _stringArrayUnavailableLogged = true;
                        Log.Information(
                            $"[LogogramHelper] 取不到道具詳情字串陣列（StringArrays={(nint)arrayData.StringArrays:X}, StringArrayCount={arrayData.StringArrayCount}），本次起略過 tooltip 附註。");
                    }

                    return;
                }

                var stringArrayData = arrayData.StringArrays[ItemDetailStringArray];
                var seStr = GetTooltipString(stringArrayData, ItemDetailDescriptionField);
                if (seStr == null) return;

                var insert = $"\n\n{Loc.T("Potential logograms contained:")} {string.Join(", ", contents.ToArray())}";
                if (seStr.TextValue.Contains(insert)) return;
                seStr.Payloads.Insert(Math.Min(1, seStr.Payloads.Count), new TextPayload(insert));

                // SetValue 照 C 字串讀到 0 為止，而 Encode() 尾端沒有 0。
                var encoded = seStr.Encode();
                var terminated = new byte[encoded.Length + 1];
                encoded.CopyTo(terminated, 0);
                stringArrayData->SetValue(ItemDetailDescriptionField, terminated, false, true, true);
            }
        }

        private static bool _stringArrayUnavailableLogged;

        private static unsafe SeString? GetTooltipString(StringArrayData* stringArrayData, int field)
        {
            // ⚠️ 這個參數的來源是 AtkArrayDataHolder.StringArrays[n]，是陣列元素，槽位可以合法是 null；
            //    呼叫端只擋陣列本身與邊界，元素是不是 null 與欄數在這裡擋。
            //    回 null 而不是空字串 —— 呼叫端的既有語意就是 seStr == null 時放棄本次附註、tooltip 維持原樣；
            //    回空字串會讓呼叫端繼續往下把 field 13 覆寫成只剩附註文字，等於把 tooltip 內容洗掉。
            if (stringArrayData == null || field >= stringArrayData->Size) return null;

            var stringAddress = new IntPtr(stringArrayData->StringArray[field]);
            return stringAddress != IntPtr.Zero ? MemoryHelper.ReadSeStringNullTerminated(stringAddress) : null;
        }
    }
}
