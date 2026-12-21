// VaultDoorHistory.cs
using System;
using System.Collections.Generic;
using System.Text;

namespace FF14TreasureHunterACT
{
    /// <summary>
    /// 选门图的临时「每趟到达区号」历史（纯内存，不写盘、不上传、不进分段快照）。
    /// 每趟记录一个字符：1-9 表示到达第 N 区，X 表示到达最终区。
    /// 分段（手动或自动）时清空。
    /// </summary>
    public static class VaultDoorHistory
    {
        private static readonly object _lock = new object();
        private static readonly Dictionary<string, StringBuilder> _byMap =
            new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        private static readonly List<string> _extraOrder = new List<string>();

        // 固定显示顺序（与触发器输出顺序接近）
        private static readonly string[] Order = { "G10", "G12", "G14", "G17", "G8", "G10_DEEP" };

        public static void Append(string mapId, string marker)
        {
            if (string.IsNullOrEmpty(mapId) || string.IsNullOrEmpty(marker)) return;
            lock (_lock)
            {
                StringBuilder sb;
                if (!_byMap.TryGetValue(mapId, out sb))
                {
                    sb = new StringBuilder();
                    _byMap[mapId] = sb;
                }
                sb.Append(marker);
                if (Array.IndexOf(Order, mapId) < 0 && !_extraOrder.Contains(mapId))
                    _extraOrder.Add(mapId);
            }
        }

        public static void Clear()
        {
            lock (_lock)
            {
                _byMap.Clear();
                _extraOrder.Clear();
            }
        }

        /// <summary>形如 "G10选门：1124255 | G8选门：4221"；没有记录时返回空字符串。</summary>
        public static string FormatLine()
        {
            lock (_lock)
            {
                var parts = new List<string>();
                foreach (var mapId in Order)
                    AddPartLocked(mapId, parts);
                foreach (var mapId in _extraOrder)
                    AddPartLocked(mapId, parts);
                return parts.Count == 0 ? "" : string.Join(" | ", parts);
            }
        }

        private static void AddPartLocked(string mapId, List<string> parts)
        {
            StringBuilder sb;
            if (!_byMap.TryGetValue(mapId, out sb) || sb.Length == 0) return;
            parts.Add(mapId + "选门：" + sb.ToString());
        }
    }
}