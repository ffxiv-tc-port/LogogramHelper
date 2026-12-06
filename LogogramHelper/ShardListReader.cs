using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Component.GUI;
using LogogramHelper.Classes;

namespace LogogramHelper
{
    /// <summary>
    /// Reads the shard list's number array into stock counts and list positions.
    /// Contract: a candidate array is accepted only when every row decodes to a known logogram id.
    /// <see cref="Stock"/> keeps the last count ever read per kind; <see cref="InLastRead"/> says whether
    /// the most recent successful read still listed that kind (a kind that dropped out is stale, not zero,
    /// because the list may be showing a single tab).
    /// </summary>
    internal sealed unsafe class ShardListReader
    {
        // The index has moved on nearly every expansion and CS can lag, so probe nearby indexes too.
        private static readonly int[] ShardArrayCandidates = { (int)NumberArrayType.EurekaLogosShardList, 136, 138, 135 };

        private readonly IDictionary<int, Logogram> logograms;
        private readonly Dictionary<int, int> rowOf = new();
        private readonly HashSet<int> inLastRead = new();
        private int shardArrayIndex = -1;
        private bool loggedShardArrayFailure;

        internal ShardListReader(IDictionary<int, Logogram> logograms) => this.logograms = logograms;

        internal Dictionary<int, int> Stock { get; } = new();

        /// <summary>At least one read succeeded since the plugin loaded.</summary>
        internal bool EverRead { get; private set; }

        /// <summary>Result of the most recent <see cref="Refresh"/> call.</summary>
        internal bool LastReadOk { get; private set; }

        internal int LastRowCount { get; private set; }

        internal bool InLastRead(int logogramId) => inLastRead.Contains(logogramId);

        /// <summary>1-based row of the kind in the most recent successful read.</summary>
        internal bool TryGetRow(int logogramId, out int row) => rowOf.TryGetValue(logogramId, out row);

        internal string DescribeLastOrder() => string.Join(",", rowOf.OrderBy(kv => kv.Value).Select(kv => kv.Key));

        /// <summary>
        /// Every dereference is guarded: a layout change in a future client must degrade to
        /// "no fresh stock" rather than throwing out of Draw().
        /// </summary>
        internal bool Refresh()
        {
            LastReadOk = TryRefresh();
            if (LastReadOk) EverRead = true;
            return LastReadOk;
        }

        private bool TryRefresh()
        {
            var framework = Framework.Instance();
            if (framework == null) return false;
            var uiModule = framework->GetUIModule();
            if (uiModule == null) return false;
            var raptureAtkModule = uiModule->GetRaptureAtkModule();
            if (raptureAtkModule == null) return false;

            var arrayData = raptureAtkModule->AtkModule.AtkArrayDataHolder;
            var numberArrays = arrayData.NumberArrays;
            if (numberArrays == null) return false;
            int arrayCount = arrayData.NumberArrayCount;

            if (shardArrayIndex >= 0 && TryReadShardArray(numberArrays, arrayCount, shardArrayIndex))
                return true;

            foreach (var candidate in ShardArrayCandidates)
            {
                if (candidate == shardArrayIndex) continue;
                if (!TryReadShardArray(numberArrays, arrayCount, candidate)) continue;

                Plugin.Log.Information(
                    $"Resolved the Eureka shard list number array to index {candidate} (was {shardArrayIndex}).");
                shardArrayIndex = candidate;
                loggedShardArrayFailure = false;
                return true;
            }

            if (!loggedShardArrayFailure)
            {
                loggedShardArrayFailure = true;
                Plugin.Log.Warning(
                    "Could not locate the Eureka shard list number array (tried indexes " +
                    $"{string.Join(", ", ShardArrayCandidates)} of {arrayCount}). " +
                    "Logogram stock counts will not be updated.");
            }
            return false;
        }

        /// <summary>
        /// Validates then reads one candidate number array. Nothing is written unless every decoded
        /// row is a known logogram, so a wrong index can never poison the displayed counts.
        /// </summary>
        private bool TryReadShardArray(NumberArrayData** numberArrays, int arrayCount, int index)
        {
            if (index < 0 || index >= arrayCount) return false;

            var array = numberArrays[index];
            if (array == null) return false;

            var intArray = array->IntArray;
            if (intArray == null) return false;

            // AtkArrayData.Size is the element count of IntArray.
            var size = array->Size;
            if (size < 2) return false;

            var rows = intArray[0];
            // Eureka has exactly 28 logograms; the cap is deliberately loose, the ID check below is the real filter.
            if (rows <= 0 || rows > 64) return false;
            // Row i occupies IntArray[4 * i] (stock) and IntArray[4 * i + 1] (item id).
            if ((4L * rows) + 1 >= size) return false;

            for (var i = 1; i <= rows; i++)
            {
                if (!logograms.ContainsKey(intArray[(4 * i) + 1])) return false;
                var stock = intArray[4 * i];
                if (stock < 0 || stock > 99999) return false;
            }

            rowOf.Clear();
            inLastRead.Clear();
            for (var i = 1; i <= rows; i++)
            {
                var id = intArray[(4 * i) + 1];
                Stock[id] = intArray[4 * i];
                inLastRead.Add(id);
                rowOf.TryAdd(id, i);
            }
            LastRowCount = rows;

            return true;
        }
    }
}
