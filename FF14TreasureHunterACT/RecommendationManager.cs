// RecommendationManager.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FF14TreasureHunterACT
{
    /// <summary>单条门建议</summary>
    public class DoorAdvice
    {
        public string Door = "";
        public double Rate;
        public int N;
        public double Wilson;

        /// <summary>是否达到可信阈值</summary>
        public bool Trusted;
    }

    /// <summary>一条推荐结果</summary>
    public class RecoAdvice
    {
        public bool HasData;
        public string Source = "";      // combo / layer / none
        public string ComboKey = "";
        public DoorAdvice Best;
        public List<DoorAdvice> Doors = new List<DoorAdvice>();
        public string Note = "";        // 置信度不足等提示
        public bool Trusted;

        // ---------- 盘子 ----------
        public bool IsPlate;
        public int PlateSampleN;
        public int PlateDescended;
    }

    /// <summary>
    /// 推荐数据管理器：
    ///   · 启动后拉取 recommend.php（带 X-Auth-Key + X-Client-Key）
    ///   · 按 data_version 增量：版本没变就不重新下载
    ///   · 缓存到本地，离线仍可查询
    ///   · 置信度不足时明确提示
    /// </summary>
    public class RecommendationManager
    {
        private const string RecommendUrl = "https://heikadi.top/FF14ds/WBKJ/deep/recommend.php";

        /// <summary>样本数下限：低于它认为样本不足</summary>
        public int MinSamples = 20;
        /// <summary>Wilson 下界下限</summary>
        public double MinWilson = 0.35;

        private readonly string _cachePath;
        private readonly string _versionPath;
        private readonly Action<string> _log;
        private readonly object _lock = new object();

        private JObject _data;
        private string _version = "";
        private DateTime _lastFetchUtc = DateTime.MinValue;   // 最近一次「尝试」拉取（不论成败）
        private DateTime _lastOkUtc = DateTime.MinValue;      // 最近一次「成功」拉取（数据新鲜度以它为准）

        public bool HasData { get { lock (_lock) { return _data != null; } } }
        public string Version { get { lock (_lock) { return _version; } } }
        public string LastError { get; private set; } = "";
        public DateTime LastFetchUtc { get { return _lastFetchUtc; } }
        public DateTime LastOkUtc { get { return _lastOkUtc; } }

        /// <summary>数据年龄（分钟）：从未成功拉取过返回 -1</summary>
        public int DataAgeMinutes
        {
            get
            {
                if (_lastOkUtc == DateTime.MinValue) return -1;
                double m = (DateTime.UtcNow - _lastOkUtc).TotalMinutes;
                if (m < 0) m = 0;
                return (int)m;
            }
        }

        /// <summary>自动拉取的节流窗口（分钟）：两次自动拉取不会比这更频繁</summary>
        public int ThrottleMinutes = 30;

        /// <summary>拉取失败后的重试窗口（分钟）：失败不该吃掉整个 30 分钟节流</summary>
        public int RetryMinutes = 2;

        /// <summary>数据是否已旧到值得后台刷新（无数据时永远 true）</summary>
        public bool NeedsRefresh(int maxAgeMinutes)
        {
            if (!HasData) return true;
            if (_lastOkUtc == DateTime.MinValue) return true;
            return (DateTime.UtcNow - _lastOkUtc).TotalMinutes >= maxAgeMinutes;
        }

        /// <summary>一次性状态描述（开关反馈 / 设置页显示用）</summary>
        public string StatusText()
        {
            if (!HasData)
            {
                if (!string.IsNullOrEmpty(LastError)) return "推荐数据未就绪（上次失败：" + LastError + "）";
                return "推荐数据尚未拉取";
            }
            var sb = new StringBuilder();
            sb.Append("推荐数据：版本 ").Append(string.IsNullOrEmpty(Version) ? "?" : Version);
            int age = DataAgeMinutes;
            if (age >= 0) sb.Append("，").Append(age).Append(" 分钟前拉取");
            else sb.Append("，拉取时间未知");
            if (!string.IsNullOrEmpty(LastError)) sb.Append("；上次刷新失败：").Append(LastError);
            return sb.ToString();
        }

        /// <summary>把数据标记为过期：下一次触发点会强制重拉（例如自己刚上传了新数据）</summary>
        public void MarkStale()
        {
            _lastFetchUtc = DateTime.MinValue;
            _lastOkUtc = DateTime.MinValue;
        }

        /// <summary>后台刷新，不阻塞调用方</summary>
        public void RefreshAsync(bool force, Action<string> after = null)
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    bool fresh = Refresh(force);
                    if (after != null)
                    {
                        after(fresh
                            ? "已更新到版本 " + Version
                            : (HasData ? "使用本地缓存（版本 " + Version + "）" : "暂无可用数据"));
                    }
                }
                catch { }
            });
        }

        public RecommendationManager(string cachePath, string versionPath, Action<string> log)
        {
            _cachePath = cachePath;
            _versionPath = versionPath;
            _log = log;
            LoadCache();
        }

        // ---------------------------------------------------------------- 缓存
        private void LoadCache()
        {
            try
            {
                if (File.Exists(_cachePath))
                {
                    var txt = File.ReadAllText(_cachePath, Encoding.UTF8);
                    _data = JObject.Parse(txt);
                }
                if (File.Exists(_versionPath))
                {
                    _version = File.ReadAllText(_versionPath, Encoding.UTF8).Trim();
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }

        private void SaveCache()
        {
            try
            {
                if (_data != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_cachePath));
                    File.WriteAllText(_cachePath, _data.ToString(Formatting.None), Encoding.UTF8);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(_versionPath));
                File.WriteAllText(_versionPath, _version ?? "", Encoding.UTF8);
            }
            catch { }
        }

        // ---------------------------------------------------------------- 拉取
        /// <summary>拉取/更新推荐数据；返回是否拿到了新数据</summary>
        public bool Refresh(bool force = false)
        {
            if (!force && HasData)
            {
                // 上一次没拉成功 → 用短退避（RetryMinutes），别把整个 30 分钟节流吃掉
                bool lastOk = _lastOkUtc != DateTime.MinValue && _lastOkUtc >= _lastFetchUtc;
                int window = lastOk ? ThrottleMinutes : RetryMinutes;
                if (_lastFetchUtc != DateTime.MinValue &&
                    (DateTime.UtcNow - _lastFetchUtc).TotalMinutes < window)
                    return false;
            }

            if (string.IsNullOrEmpty(SecretConfig.ClientKey))
            {
                LastError = "缺少客户端密钥（构建时未注入）";
                _log?.Invoke("[建议] " + LastError + "，推荐功能不可用");
                return false;
            }

            try
            {
                string url = RecommendUrl + "?version=" + Uri.EscapeDataString(_version ?? "");
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 20000;
                req.ReadWriteTimeout = 20000;
                req.UserAgent = PluginInfo.UserAgent;
                req.Headers["X-Auth-Key"] = VaultAuth.BuildKey();
                req.Headers["X-Client-Key"] = SecretConfig.ClientKey;

                string text;
                int status;
                try
                {
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        status = (int)resp.StatusCode;
                        text = reader.ReadToEnd();
                    }
                }
                catch (WebException ex)
                {
                    var err = ex.Response as HttpWebResponse;
                    if (err == null) throw;
                    using (err)
                    using (var reader = new StreamReader(err.GetResponseStream(), Encoding.UTF8))
                    {
                        status = (int)err.StatusCode;
                        text = reader.ReadToEnd();
                    }
                }

                _lastFetchUtc = DateTime.UtcNow;

                if (status != 200)
                {
                    LastError = "HTTP " + status + "：" + Shorten(text, 120);
                    _log?.Invoke("[建议] 拉取失败：" + LastError);
                    return false;
                }

                var j = JObject.Parse(text);
                if (j["unchanged"] != null && j["unchanged"].ToObject<bool>())
                {
                    LastError = "";
                    _lastOkUtc = _lastFetchUtc;     // 服务端版本没变，说明本地缓存就是最新的
                    return false;
                }

                lock (_lock)
                {
                    _data = j;
                    var v = j["data_version"]?.ToString();
                    _version = string.IsNullOrEmpty(v) ? "" : v;
                }
                SaveCache();
                LastError = "";
                _lastOkUtc = _lastFetchUtc;

                int maps = 0;
                try { maps = _data["maps"]?.ToObject<JObject>()?.Count ?? 0; } catch { }
                _log?.Invoke("[建议] 数据已更新（版本 " + _version + "，" + maps + " 张图）");
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _log?.Invoke("[建议] 拉取异常：" + LastError);
                return false;
            }
        }

        /// <summary>
        /// 按服务端同一口径拼 combo 键：
        ///   代表普通怪（本图全局出现次数最少，并列按名字）+ 特殊怪按次数展开
        /// </summary>
        public string BuildComboKey(string mapId, IList<string> monsters, IDictionary<string, int> specials)
        {
            JObject data;
            lock (_lock) { data = _data; }

            JObject freq = null;
            try { freq = data?["maps"]?[mapId]?["monster_freq"] as JObject; } catch { }

            // 与服务端同一份白名单：不在白名单里的名字不参与 combo
            var allowedMon = ReadNameSet(data, mapId, "allowed_monsters");
            var allowedSpc = ReadNameSet(data, mapId, "allowed_specials");

            string rep = null;
            int bestFreq = int.MaxValue;

            if (monsters != null && allowedMon != null)
            {
                foreach (var m in monsters)
                {
                    if (string.IsNullOrEmpty(m)) continue;
                    if (!allowedMon.Contains(m)) continue;

                    int f = int.MaxValue;
                    try { if (freq != null && freq[m] != null) f = freq[m].ToObject<int>(); } catch { }
                    if (rep == null || f < bestFreq || (f == bestFreq && string.CompareOrdinal(m, rep) < 0))
                    {
                        rep = m;
                        bestFreq = f;
                    }
                }
            }
            if (rep == null) rep = "未知";

            var tokens = new List<string> { rep };
            if (specials != null && specials.Count > 0 && allowedSpc != null)
            {
                var keys = new List<string>(specials.Keys);
                keys.Sort(StringComparer.Ordinal);
                foreach (var k in keys)
                {
                    if (!allowedSpc.Contains(k)) continue;
                    int c = specials[k];
                    if (c < 1) c = 1;
                    for (int i = 0; i < c; i++) tokens.Add(k);
                }
            }

            return string.Join("+", tokens.ToArray());
        }
        /// <summary>读服务端下发的名字数组；字段不存在返回 null（表示该图无白名单）</summary>
        private static HashSet<string> ReadNameSet(JObject data, string mapId, string field)
        {
            try
            {
                var arr = data?["maps"]?[mapId]?[field] as JArray;
                if (arr == null) return null;
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var x in arr)
                {
                    var s = x?.ToString();
                    if (!string.IsNullOrEmpty(s)) set.Add(s);
                }
                return set;
            }
            catch { return null; }
        }

        /// <summary>
        /// 该名字是否被服务端标记为「本图特殊怪」（来自 recommend 下发的 allowed_specials）。
        /// 这样后台维护特殊怪白名单后，客户端不用改代码就能认出来；数据还没拉到时不判断。
        /// </summary>
        public bool IsSpecialName(string mapId, string name)
        {
            if (string.IsNullOrEmpty(mapId) || string.IsNullOrEmpty(name)) return false;
            JObject data;
            lock (_lock) { data = _data; }
            if (data == null) return false;
            var set = ReadNameSet(data, mapId, "allowed_specials");
            return set != null && set.Contains(name);
        }

        // ---------------------------------------------------------------- 查询
        /// <summary>
        /// 查询某图某层某 combo 的建议。
        /// comboKey 为空或没命中时，回退到该层整体。
        /// </summary>
        public RecoAdvice Query(string mapId, int layer, string comboKey)
        {
            var advice = new RecoAdvice();

            JObject data;
            lock (_lock) { data = _data; }
            if (data == null) { advice.Note = "暂无推荐数据"; return advice; }

            JToken layerNode = null;
            try
            {
                layerNode = data["maps"]?[mapId]?["layers"]?[layer.ToString()];
            }
            catch { }

            if (layerNode == null)
            {
                advice.Note = "本图暂无该层数据";
                return advice;
            }

            // 1) 先试 combo
            if (!string.IsNullOrEmpty(comboKey))
            {
                JToken combo = null;
                try { combo = layerNode["combos"]?[comboKey]; } catch { }
                if (combo != null && combo["doors"] != null)
                {
                    advice.HasData = true;
                    advice.Source = "combo";
                    advice.ComboKey = comboKey;
                    advice.Doors = ReadDoors(combo["doors"] as JObject);
                    advice.Best = PickBest(advice.Doors);
                    Evaluate(advice);
                    return advice;
                }
            }

            // 2) 回退到本层整体
            var ovDoors = layerNode["overall_doors"] as JObject;
            if (ovDoors != null && ovDoors.Count > 0)
            {
                advice.HasData = true;
                advice.Source = "layer";
                advice.Doors = ReadDoors(ovDoors);
                advice.Best = PickBest(advice.Doors);
                if (!string.IsNullOrEmpty(comboKey))
                    advice.Note = "该组合样本不足，已回退到本层整体";
                Evaluate(advice);
                return advice;
            }

            advice.Note = "暂无可用数据";
            return advice;
        }

        private List<DoorAdvice> ReadDoors(JObject doors)
        {
            var list = new List<DoorAdvice>();
            if (doors == null) return list;
            foreach (var p in doors.Properties())
            {
                var v = p.Value;
                list.Add(new DoorAdvice
                {
                    Door = p.Name,
                    N = v["n"] != null ? v["n"].ToObject<int>() : 0,
                    Rate = v["rate"] != null ? v["rate"].ToObject<double>() : 0,
                    Wilson = v["wilson"] != null ? v["wilson"].ToObject<double>() : 0,
                });
            }
            list.Sort((a, b) => b.Wilson.CompareTo(a.Wilson));
            return list;
        }

        private DoorAdvice PickBest(List<DoorAdvice> doors)
        {
            DoorAdvice best = null;
            foreach (var d in doors)
            {
                if (best == null || d.Wilson > best.Wilson) best = d;
            }
            return best;
        }

        private void Evaluate(RecoAdvice advice)
        {
            if (advice.Best == null) return;

            bool okN = advice.Best.N >= MinSamples;
            bool okW = advice.Best.Wilson >= MinWilson;
            advice.Best.Trusted = okN && okW;
            advice.Trusted = advice.Best.Trusted;

            if (!okN)
            {
                advice.Note = "样本仅 " + advice.Best.N + " 次（＜" + MinSamples + "），仅供参考";
            }
            else if (!okW)
            {
                advice.Note = "置信度偏低（Wilson " + advice.Best.Wilson.ToString("0.00") + "＜" + MinWilson.ToString("0.00") + "），仅供参考";
            }

            // 全部门的 Wilson 都低 → 整体不可信
            if (advice.Doors.Count > 0)
            {
                double maxW = 0;
                foreach (var d in advice.Doors) if (d.Wilson > maxW) maxW = d.Wilson;
                if (maxW < MinWilson && okN && string.IsNullOrEmpty(advice.Note))
                    advice.Note = "所有门置信度都偏低，建议参考本层整体";
            }
        }

        /// <summary>
        /// 统一推送：主面板日志 + 悬浮窗 + 鲶鱼精私语。
        /// isPlate=true 用盘子文本，否则用门文本。
        /// </summary>
        public void PushAdvice(object overlayServer, PostNamazuClient namazu, Action<string> log,
                               string mapLabel, int layer, RecoAdvice advice, bool isPlate)
        {
            string text = isPlate
                ? BuildPlateText(mapLabel, layer, advice)
                : BuildText(mapLabel, layer, advice);

            // 数据陈旧时如实标注，避免把旧缓存当成最新规律
            try
            {
                int age = DataAgeMinutes;
                if (age >= 20) text += "（数据 " + age + " 分钟前）";
            }
            catch { }

            if (log != null) log("[建议] " + text);

            try
            {
                var m = overlayServer == null ? null
                    : overlayServer.GetType().GetMethod("PushPredictionNotification");
                if (m != null) m.Invoke(overlayServer, new object[] { "recommend", text });
            }
            catch { }

            try
            {
                if (namazu != null && ConfigManager.GetBool("postnamazu.enabled", false))
                    namazu.SendCommand("/e " + text);
            }
            catch (Exception ex)
            {
                if (log != null) log("[建议] 聊天窗口发送失败：" + ex.Message);
            }
        }
        // ---------------------------------------------------------------- 盘子
        /// <summary>盘子 combo 键：怪物组合 + "|" + 排序后的物品</summary>
        public string BuildPlateComboKey(string mapId, IList<string> monsters, IDictionary<string, int> specials, IList<string> items)
        {
            string mon = BuildComboKey(mapId, monsters, specials);
            JObject data;
            lock (_lock) { data = _data; }
            var allowedItems = ReadNameSet(data, mapId, "allowed_items");

            var it = new List<string>();
            if (items != null && allowedItems != null)
            {
                foreach (var x in items)
                {
                    if (string.IsNullOrEmpty(x)) continue;
                    if (!allowedItems.Contains(x)) continue;
                    if (!it.Contains(x)) it.Add(x);
                }
            }
            it.Sort(StringComparer.Ordinal);
            return mon + "|" + string.Join("+", it.ToArray());
        }

        /// <summary>该图服务端是否已经有盘子维度（没有就是「数据不足」而不是「组合不匹配」）</summary>
        public bool HasPlateSection(string mapId)
        {
            if (string.IsNullOrEmpty(mapId)) return false;
            JObject data;
            lock (_lock) { data = _data; }
            if (data == null) return false;
            try
            {
                var plate = data["maps"]?[mapId]?["plate"] as JObject;
                return plate != null && plate.Count > 0;
            }
            catch { return false; }
        }

        /// <summary>查询盘子建议：按 怪物+物品+层号 精确匹配</summary>
        public RecoAdvice QueryPlate(string mapId, int layer, string plateComboKey)
        {
            var advice = new RecoAdvice();
            advice.IsPlate = true;

            JObject data;
            lock (_lock) { data = _data; }
            if (data == null) { advice.Note = "暂无推荐数据"; return advice; }

            JToken layerNode = null;
            try { layerNode = data["maps"]?[mapId]?["plate"]?[layer.ToString()]; } catch { }

            JToken combo = null;
            if (layerNode != null && !string.IsNullOrEmpty(plateComboKey))
            {
                try { combo = layerNode[plateComboKey]; } catch { }
            }

            if (combo == null)
            {
                advice.Note = "暂无该组合的盘子数据";
                return advice;
            }

            advice.HasData = true;
            advice.Source = "plate";
            advice.ComboKey = plateComboKey;

            int n = combo["n"] != null ? combo["n"].ToObject<int>() : 0;
            int judged = combo["judged"] != null ? combo["judged"].ToObject<int>() : 0;
            int d = combo["descended"] != null ? combo["descended"].ToObject<int>() : 0;

            var best = new DoorAdvice
            {
                Door = "下去",
                N = judged,
                Rate = combo["rate"] != null ? combo["rate"].ToObject<double>() : 0,
                Wilson = combo["wilson"] != null ? combo["wilson"].ToObject<double>() : 0,
            };
            advice.Best = best;

            best.Trusted = judged >= MinSamples && best.Wilson >= MinWilson;
            advice.Trusted = best.Trusted;

            if (judged < MinSamples)
                advice.Note = "有效样本仅 " + judged + " 次（＜" + MinSamples + "），仅供参考";
            else if (best.Wilson < MinWilson)
                advice.Note = "置信度偏低（Wilson " + best.Wilson.ToString("0.00") + "），仅供参考";

            advice.PlateSampleN = n;
            advice.PlateDescended = d;
            return advice;
        }

        /// <summary>盘子建议文本</summary>
        public string BuildPlateText(string mapLabel, int layer, RecoAdvice advice)
        {
            if (advice == null || !advice.HasData || advice.Best == null)
            {
                string why = advice != null && !string.IsNullOrEmpty(advice.Note) ? advice.Note : "";
                return (mapLabel ?? "") + " 第" + layer + "层：数据不足，暂无法给出盘子建议"
                       + (string.IsNullOrEmpty(why) ? "" : "（" + why + "）");
            }

            var sb = new StringBuilder();
            sb.Append(mapLabel ?? "");
            sb.Append(" 第").Append(layer).Append("层 → ");
            sb.Append("下去 ").Append(advice.Best.Rate.ToString("0.#")).Append("%");
            sb.Append("（").Append(advice.PlateDescended).Append("/").Append(advice.Best.N).Append("）");

            if (!advice.Trusted && !string.IsNullOrEmpty(advice.Note))
                sb.Append(" ⚠ ").Append(advice.Note);

            return sb.ToString();
        }
        /// <summary>拼一条可读建议（用于私语推送）</summary>
        public string BuildText(string mapLabel, int layer, RecoAdvice advice)
        {
            if (advice == null || !advice.HasData || advice.Best == null)
            {
                string why = advice != null && !string.IsNullOrEmpty(advice.Note) ? advice.Note : "";
                return (mapLabel ?? "") + " 第" + layer + "层：数据不足，暂无选门建议"
                       + (string.IsNullOrEmpty(why) ? "" : "（" + why + "）");
            }

            var sb = new StringBuilder();
            sb.Append(mapLabel ?? "");
            sb.Append(" 第").Append(layer).Append("层 → ");
            sb.Append(advice.Best.Door).Append("门 ");
            sb.Append(advice.Best.Rate.ToString("0.#")).Append("%");
            sb.Append("（n=").Append(advice.Best.N).Append("）");

            if (!advice.Trusted && !string.IsNullOrEmpty(advice.Note))
            {
                sb.Append(" ⚠ ").Append(advice.Note);
            }
            else if (advice.Source == "layer" && !string.IsNullOrEmpty(advice.Note))
            {
                sb.Append("（").Append(advice.Note).Append("）");
            }

            return sb.ToString();
        }

        private static string Shorten(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }
    }
}
