// VaultMapRegistry.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace FF14TreasureHunterACT
{
    /// <summary>某个区域的玩法参数</summary>
    public class VaultZone
    {
        public string Zone { get; set; } = "";
        public string MapId { get; set; } = "";
        public string Label { get; set; } = "";
        /// <summary>door / plate</summary>
        public string Mode { get; set; } = "door";
        public int DoorCount { get; set; }

        // ---------- 判定规则（内置写死，用户不可改，避免脏数据） ----------
        public string RuleId { get; set; } = "";
        public string RuleName { get; set; } = "";
        /// <summary>
        /// 前置聊天消息频道码，可写多个（逗号分隔）。留空或写 * 表示不校验频道。
        /// 注意：游戏里同一句提示在不同资料站/不同版本可能走 0039 / 0839 等不同频道，
        /// 所以这里的频道只是「参考」，真正的判定以 PrepKeywords 为准（见 IsPrepMatch）。
        /// </summary>
        public string PrepType { get; set; } = "";
        /// <summary>前置聊天关键词</summary>
        public string PrepKeywords { get; set; } = "";
        /// <summary>判定日志类型对应的交互类别：019D（开门）/ 0197（盘子）</summary>
        public string JudgeType { get; set; } = "019D";
        /// <summary>失败码，逗号或 | 分隔</summary>
        public string FailCodes { get; set; } = "";
        /// <summary>成功码；为空表示「非失败即成功」</summary>
        public string SuccessCodes { get; set; } = "";

        // ---------- 同名区域消歧（例如「乌兹奈藏宝运河」普通/深层同名） ----------
        /// <summary>true = 该区域名有歧义，需要在日志里看到 HintKeywords 才能确定是本图</summary>
        public bool RequiresHint { get; set; }

        /// <summary>暂停收录（玩法改版 / 维护中）：采集器直接跳过、不上传</summary>
        public bool Paused { get; set; }
        /// <summary>消歧关键词（任一命中即认为是本图）</summary>
        public string HintKeywords { get; set; } = "";

        /// <summary>码表是否命中失败</summary>
        public bool IsFailCode(string code)
        {
            return ContainsCode(FailCodes, code);
        }

        /// <summary>码表是否命中成功（SuccessCodes 为空 = 通配）</summary>
        public bool IsSuccessCode(string code)
        {
            if (string.IsNullOrEmpty(SuccessCodes)) return true;   // 空 = 非失败即成功
            return ContainsCode(SuccessCodes, code);
        }

        /// <summary>
        /// 前置消息是否命中。
        /// 关键词是硬条件；频道码只是「加分项」—— 频道的写法各版本不同（0039/0839/0939），
        /// 严格按频道比对会让整套预测静默失效，所以只记录不拦截。
        /// </summary>
        public bool IsPrepMatch(string typeCode, string content, out bool typeMismatch)
        {
            typeMismatch = false;
            if (string.IsNullOrEmpty(PrepKeywords)) return false;
            if (content == null || content.IndexOf(PrepKeywords, StringComparison.Ordinal) < 0) return false;

            if (!TypeListMatches(PrepType, typeCode))
            {
                typeMismatch = true;   // 关键词命中但频道不同：仍然算命中
            }
            return true;
        }

        /// <summary>频道码列表匹配；空列表 / * 表示不校验</summary>
        internal static bool TypeListMatches(string list, string typeCode)
        {
            if (string.IsNullOrEmpty(list)) return true;
            string t = (typeCode ?? "").Trim();
            foreach (var part in list.Split(new[] { ',', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var p = part.Trim();
                if (p == "*") return true;
                if (p.Length > 0 && p.Equals(t, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        internal static bool ContainsCode(string list, string code)
        {
            if (string.IsNullOrEmpty(list) || string.IsNullOrEmpty(code)) return false;
            string c = code.Trim().ToLowerInvariant();
            foreach (var part in list.Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.Trim().ToLowerInvariant() == c) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 宝物库地图注册表：区域名 → map_id / 玩法 / 门数。
    ///
    /// 数据来源优先级：
    ///   1. 内置默认表（永远存在，保证新装可用）
    ///   2. %APPDATA%\FF14TreasureHunter\config\treasure_maps.json（同区域名覆盖，未知区域追加）
    ///
    /// 区域名与游戏 ChangeMap 完全一致，**不做模糊匹配**。
    /// 唯一的例外是「乌兹奈藏宝运河」：普通与深层共用同一个区域名，
    /// 必须再看日志里有没有「深层」字样来区分（老版 Python 就是这么做的）。
    /// </summary>
    public static class VaultMapRegistry
    {
        /// <summary>同名区域消歧的默认关键词</summary>
        public const string DeepHintKeyword = "深层";

        /// <summary>内置默认表，结构和服务端 data/maps_v2.json 一致</summary>
        private const string BuiltinJson = @"
{
  ""schema"": 2,
  ""maps"": [
    { ""map_id"": ""G8"",  ""label"": ""水城宝物库"",
      ""zones"": [ { ""zone"": ""水城宝物库"", ""mode"": ""door"", ""door_count"": 2, ""layer_count"": 7,
        ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" } ] },
    { ""map_id"": ""G10"", ""label"": ""运河宝物库"",
      ""zones"": [
        { ""zone"": ""乌兹奈藏宝运河"", ""mode"": ""door"", ""door_count"": 2, ""layer_count"": 7,
          ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" },
        { ""zone"": ""运河宝物库"", ""mode"": ""door"", ""door_count"": 2, ""layer_count"": 7,
          ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """", ""legacy"": true }
      ] },
    { ""map_id"": ""G10_DEEP"", ""label"": ""运河宝物库深层"",
      ""zones"": [
        { ""zone"": ""乌兹奈藏宝运河"", ""mode"": ""door"", ""door_count"": 3, ""layer_count"": 7,
          ""requires_hint"": true, ""hint_keywords"": ""深层"",
          ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" },
        { ""zone"": ""运河宝物库深层"", ""mode"": ""door"", ""door_count"": 3, ""layer_count"": 7,
          ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """", ""legacy"": true }
      ] },
    { ""map_id"": ""G10_PLATE"", ""label"": ""运河宝物库神殿"",
      ""zones"": [
        { ""zone"": ""乌兹奈藏宝运河神殿"", ""mode"": ""plate"", ""door_count"": 0,
          ""rule_id"": ""sys_panzi_ty"", ""rule_name"": ""盘子通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""启动了召唤魔法阵"", ""judge_type"": ""0197"", ""fail_codes"": ""1a79,1a73,1a76"", ""success_codes"": ""1a74,1a75,1996,1997,1a77,1a78"" },
        { ""zone"": ""运河宝物库神殿"", ""mode"": ""plate"", ""door_count"": 0,
          ""rule_id"": ""sys_panzi_ty"", ""rule_name"": ""盘子通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""启动了召唤魔法阵"", ""judge_type"": ""0197"", ""fail_codes"": ""1a79,1a73,1a76"", ""success_codes"": ""1a74,1a75,1996,1997,1a77,1a78"", ""legacy"": true }
      ] },
    { ""map_id"": ""G12"", ""label"": ""梦羽宝境"",
      ""zones"": [ { ""zone"": ""梦羽宝境"", ""mode"": ""door"", ""door_count"": 2, ""layer_count"": 5,
        ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" } ] },
    { ""map_id"": ""G12_PLATE"", ""label"": ""梦羽宝殿"",
      ""zones"": [ { ""zone"": ""梦羽宝殿"", ""mode"": ""plate"", ""door_count"": 0,
        ""rule_id"": ""sys_panzi_ty"", ""rule_name"": ""盘子通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""启动了召唤魔法阵"", ""judge_type"": ""0197"", ""fail_codes"": ""1a79,1a73,1a76"", ""success_codes"": ""1a74,1a75,1996,1997,1a77,1a78"" } ] },
    { ""map_id"": ""G14"", ""label"": ""惊奇百宝城"",
      ""zones"": [ { ""zone"": ""惊奇百宝城"", ""mode"": ""door"", ""door_count"": 2, ""layer_count"": 5,
        ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" } ] },
    { ""map_id"": ""G15"", ""label"": ""厄尔庇斯育体宝殿"",
      ""zones"": [ { ""zone"": ""厄尔庇斯育体宝殿"", ""mode"": ""plate"", ""door_count"": 0,
        ""rule_id"": ""sys_panzi_ty"", ""rule_name"": ""盘子通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""启动了召唤魔法阵"", ""judge_type"": ""0197"", ""fail_codes"": ""1a79,1a73,1a76"", ""success_codes"": ""1a74,1a75,1996,1997,1a77,1a78"" } ] },
    { ""map_id"": ""G17"", ""label"": ""加加财富天坑"",
      // 门坐标（同房间按 X 排序判左右）：第1区 ±24.6 / 第2区 -24.6,+24.1 /
      // 第3区 135.4,184.6 / 第4区 -221.6,-172.4 —— 固定 ±15 阈值对 3、4 区无效
      ""zones"": [ { ""zone"": ""加加财富天坑"", ""mode"": ""door"", ""door_count"": 2, ""layer_count"": 5,
        ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0039,0839"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" } ] },
    { ""map_id"": ""G18"", ""label"": ""巡梦金库"",
      ""zones"": [ { ""zone"": ""巡梦金库"", ""mode"": ""plate"", ""door_count"": 0,
        ""rule_id"": ""sys_g18_xunmeng"", ""rule_name"": ""G18 巡梦金库"", ""prep_type"": ""0839"", ""prep_keywords"": ""潜网巡梦"", ""judge_type"": ""0197"", ""fail_codes"": ""39A0"", ""success_codes"": ""399c,399d,39a1,399f"" } ] }
  ]
}
";

        private static readonly object _lock = new object();
        /// <summary>无歧义区域（或歧义区域的默认归属）</summary>
        private static Dictionary<string, VaultZone> _byZone;
        /// <summary>同名但需要提示词才能确定的区域：zone → 候选（带 RequiresHint）</summary>
        private static Dictionary<string, List<VaultZone>> _hinted;
        private static string _sourceNote = "";

        /// <summary>注册表来源说明（用于日志）</summary>
        public static string SourceNote => _sourceNote;

        public static void Reload()
        {
            lock (_lock)
            {
                _byZone = new Dictionary<string, VaultZone>(StringComparer.Ordinal);
                _hinted = new Dictionary<string, List<VaultZone>>(StringComparer.Ordinal);
                _sourceNote = "内置";

                LoadFrom(BuiltinJson, false);

                // 配置文件：同区域名覆盖 / 未知区域追加（不再整体替换，避免旧配置把新区域抹掉）
                try
                {
                    string p = ConfigManager.TreasureMapsPath;
                    if (!string.IsNullOrEmpty(p) && File.Exists(p))
                    {
                        string txt = File.ReadAllText(p, Encoding.UTF8);
                        int before = _byZone.Count;
                        if (LoadFrom(txt, true))
                        {
                            _sourceNote = _byZone.Count != before ? "内置+配置文件" : "配置文件";
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[Vault] 读取 treasure_maps.json 失败: " + ex.Message);
                }
            }
        }

        private static bool LoadFrom(string json, bool overlay)
        {
            var zones = new Dictionary<string, VaultZone>(StringComparer.Ordinal);
            var hinted = new Dictionary<string, List<VaultZone>>(StringComparer.Ordinal);
            if (!TryParse(json, zones, hinted)) return false;

            foreach (var kv in zones)
            {
                if (overlay || !_byZone.ContainsKey(kv.Key)) _byZone[kv.Key] = kv.Value;
            }
            foreach (var kv in hinted)
            {
                List<VaultZone> list;
                if (!_hinted.TryGetValue(kv.Key, out list))
                {
                    list = new List<VaultZone>();
                    _hinted[kv.Key] = list;
                }
                foreach (var z in kv.Value)
                {
                    // 同 map_id 去重（配置覆盖内置）
                    list.RemoveAll(x => x.MapId == z.MapId);
                    list.Add(z);
                }
            }
            return zones.Count + hinted.Count > 0;
        }

        private static bool TryParse(string json, Dictionary<string, VaultZone> into,
                                     Dictionary<string, List<VaultZone>> hinted)
        {
            try
            {
                var root = JObject.Parse(json);
                var maps = root["maps"] as JArray;
                if (maps == null) return false;

                foreach (var m in maps)
                {
                    string mapId = m["map_id"]?.ToString() ?? "";
                    string label = m["label"]?.ToString() ?? mapId;
                    if (string.IsNullOrEmpty(mapId)) continue;

                    var zones = m["zones"] as JArray;
                    if (zones == null) continue;

                    foreach (var z in zones)
                    {
                        string zone = z["zone"]?.ToString() ?? "";
                        if (string.IsNullOrEmpty(zone)) continue;

                        var vz = new VaultZone
                        {
                            Zone = zone,
                            MapId = mapId,
                            Label = label,
                            Mode = z["mode"]?.ToString() ?? "door",
                            DoorCount = z["door_count"]?.ToObject<int>() ?? 0,
                            RuleId = z["rule_id"]?.ToString() ?? "",
                            RuleName = z["rule_name"]?.ToString() ?? "",
                            PrepType = z["prep_type"]?.ToString() ?? "",
                            PrepKeywords = z["prep_keywords"]?.ToString() ?? "",
                            JudgeType = z["judge_type"]?.ToString() ?? "019D",
                            FailCodes = z["fail_codes"]?.ToString() ?? "",
                            SuccessCodes = z["success_codes"]?.ToString() ?? "",
                            RequiresHint = z["requires_hint"] != null && z["requires_hint"].ToObject<bool>(),
                            HintKeywords = z["hint_keywords"]?.ToString() ?? "",
                            Paused = (m["paused"] != null && m["paused"].ToObject<bool>())
                                     || (z["paused"] != null && z["paused"].ToObject<bool>())
                        };
                        if (vz.RequiresHint && string.IsNullOrEmpty(vz.HintKeywords)) vz.HintKeywords = DeepHintKeyword;

                        if (vz.RequiresHint)
                        {
                            List<VaultZone> list;
                            if (!hinted.TryGetValue(zone, out list)) { list = new List<VaultZone>(); hinted[zone] = list; }
                            list.RemoveAll(x => x.MapId == mapId);
                            list.Add(vz);
                            // 歧义区域同时保留一份默认归属（第一个无 requires_hint 的优先）
                            if (!into.ContainsKey(zone)) into[zone] = vz;
                        }
                        else
                        {
                            into[zone] = vz;
                        }
                    }
                }
                return into.Count + hinted.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>按区域名查（歧义区域返回默认归属）；未收录返回 null</summary>
        public static VaultZone Find(string zone)
        {
            return Find(zone, null);
        }

        /// <summary>
        /// 按区域名查，带消歧提示词。
        /// hintText 通常是「最近一段日志里出现过的关键内容」，例如「『运河宝物库深层』任务开始。」
        /// </summary>
        public static VaultZone Find(string zone, string hintText)
        {
            if (string.IsNullOrEmpty(zone)) return null;
            Dictionary<string, VaultZone> map;
            Dictionary<string, List<VaultZone>> hintedMap;
            lock (_lock)
            {
                if (_byZone == null) Reload();
                map = _byZone;
                hintedMap = _hinted;
            }

            VaultZone z;
            map.TryGetValue(zone, out z);

            List<VaultZone> hinted;
            if (hintedMap != null && hintedMap.TryGetValue(zone, out hinted) && hinted != null)
            {
                foreach (var hz in hinted)
                {
                    if (string.IsNullOrEmpty(hz.HintKeywords)) continue;
                    if (!string.IsNullOrEmpty(hintText) &&
                        hintText.IndexOf(hz.HintKeywords, StringComparison.Ordinal) >= 0)
                        return hz;
                }
            }
            return z;
        }

        /// <summary>该区域是否有歧义（同名多图）</summary>
        public static bool IsAmbiguous(string zone)
        {
            if (string.IsNullOrEmpty(zone)) return false;
            lock (_lock)
            {
                if (_byZone == null) Reload();
                List<VaultZone> list;
                return _hinted != null && _hinted.TryGetValue(zone, out list) && list != null && list.Count > 0;
            }
        }

        /// <summary>歧义区域的消歧关键词（用于日志提示），无歧义返回空</summary>
        public static string HintKeywordsOf(string zone)
        {
            if (string.IsNullOrEmpty(zone)) return "";
            lock (_lock)
            {
                if (_byZone == null) Reload();
                List<VaultZone> list;
                if (_hinted == null || !_hinted.TryGetValue(zone, out list) || list == null) return "";
                var parts = new List<string>();
                foreach (var z in list)
                    if (!string.IsNullOrEmpty(z.HintKeywords)) parts.Add(z.HintKeywords);
                return string.Join("/", parts.ToArray());
            }
        }

        /// <summary>门列表</summary>
        public static string[] DoorsOf(int doorCount)
        {
            if (doorCount == 3) return new[] { "左", "中", "右" };
            if (doorCount == 2) return new[] { "左", "右" };
            return new string[0];
        }
    }
}

