// VaultMapRegistry.cs
using System;
using System.Collections.Generic;
using System.IO;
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
        /// <summary>前置聊天类型：0939 / 0839</summary>
        public string PrepType { get; set; } = "0939";
        /// <summary>前置聊天关键词</summary>
        public string PrepKeywords { get; set; } = "";
        /// <summary>判定日志类型对应的交互类别：019D（开门）/ 0197（盘子）</summary>
        public string JudgeType { get; set; } = "019D";
        /// <summary>失败码，逗号或 | 分隔</summary>
        public string FailCodes { get; set; } = "";
        /// <summary>成功码；为空表示「非失败即成功」</summary>
        public string SuccessCodes { get; set; } = "";

        /// <summary>码表是否命中失败</summary>
        public bool IsFailCode(string code)
        {
            return ContainsCode(FailCodes, code);
        }

        /// <summary>码表是否命中成功</summary>
        public bool IsSuccessCode(string code)
        {
            if (string.IsNullOrEmpty(SuccessCodes)) return true;   // 空 = 非失败即成功
            return ContainsCode(SuccessCodes, code);
        }

        private static bool ContainsCode(string list, string code)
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
    ///   1. %APPDATA%\FF14TreasureHunter\config\treasure_maps.json（可远程下发覆盖）
    ///   2. 内置默认表（永远存在）
    ///
    /// 区域名与游戏 ChangeMap 完全一致，一一对应，不做推断。
    /// </summary>
    public static class VaultMapRegistry
    {
        /// <summary>内置默认表，结构和服务端 data/maps_v2.json 一致</summary>
        private const string BuiltinJson = @"
{
  ""schema"": 2,
  ""maps"": [
    { ""map_id"": ""G8"",  ""label"": ""水城宝物库"",
      ""zones"": [ { ""zone"": ""水城宝物库"", ""mode"": ""door"", ""door_count"": 2, ""layer_count"": 7,
        ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0939"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" } ] },
    { ""map_id"": ""G10"", ""label"": ""运河宝物库"",
      ""zones"": [ { ""zone"": ""运河宝物库"", ""mode"": ""door"", ""door_count"": 2, ""layer_count"": 7,
        ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0939"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" } ] },
    { ""map_id"": ""G10_DEEP"", ""label"": ""运河宝物库深层"",
      ""zones"": [ { ""zone"": ""运河宝物库深层"", ""mode"": ""door"", ""door_count"": 3, ""layer_count"": 7,
        ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0939"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" } ] },
    { ""map_id"": ""G10_PLATE"", ""label"": ""运河宝物库神殿"",
      ""zones"": [ { ""zone"": ""运河宝物库神殿"", ""mode"": ""plate"", ""door_count"": 0,
        ""rule_id"": ""sys_panzi_ty"", ""rule_name"": ""盘子通用"", ""prep_type"": ""0939"", ""prep_keywords"": ""启动了召唤魔法阵"", ""judge_type"": ""0197"", ""fail_codes"": ""1a79,1a73,1a76"", ""success_codes"": ""1a74,1a75,1996,1997,1a77,1a78"" } ] },
    { ""map_id"": ""G12"", ""label"": ""梦羽宝境"",
      ""zones"": [ { ""zone"": ""梦羽宝境"", ""mode"": ""door"", ""door_count"": 2, ""layer_count"": 5,
        ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0939"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" } ] },
    { ""map_id"": ""G12_PLATE"", ""label"": ""梦羽宝殿"",
      ""zones"": [ { ""zone"": ""梦羽宝殿"", ""mode"": ""plate"", ""door_count"": 0,
        ""rule_id"": ""sys_panzi_ty"", ""rule_name"": ""盘子通用"", ""prep_type"": ""0939"", ""prep_keywords"": ""启动了召唤魔法阵"", ""judge_type"": ""0197"", ""fail_codes"": ""1a79,1a73,1a76"", ""success_codes"": ""1a74,1a75,1996,1997,1a77,1a78"" } ] },
    { ""map_id"": ""G14"", ""label"": ""惊奇百宝城"",
      ""zones"": [ { ""zone"": ""惊奇百宝城"", ""mode"": ""door"", ""door_count"": 2, ""layer_count"": 5,
        ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0939"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" } ] },
    { ""map_id"": ""G15"", ""label"": ""厄尔庇斯育体宝殿"",
      ""zones"": [ { ""zone"": ""厄尔庇斯育体宝殿"", ""mode"": ""plate"", ""door_count"": 0,
        ""rule_id"": ""sys_panzi_ty"", ""rule_name"": ""盘子通用"", ""prep_type"": ""0939"", ""prep_keywords"": ""启动了召唤魔法阵"", ""judge_type"": ""0197"", ""fail_codes"": ""1a79,1a73,1a76"", ""success_codes"": ""1a74,1a75,1996,1997,1a77,1a78"" } ] },
    { ""map_id"": ""G17"", ""label"": ""加加财富天坑"",
      ""zones"": [ { ""zone"": ""加加财富天坑"", ""mode"": ""door"", ""door_count"": 2, ""layer_count"": 5,
        ""rule_id"": ""sys_kaimen_ty"", ""rule_name"": ""运河开门通用"", ""prep_type"": ""0939"", ""prep_keywords"": ""获得了宝物库的钥匙"", ""judge_type"": ""019D"", ""fail_codes"": ""10|20"", ""success_codes"": """" } ] },
    { ""map_id"": ""G18"", ""label"": ""巡梦金库"",
      ""zones"": [ { ""zone"": ""巡梦金库"", ""mode"": ""plate"", ""door_count"": 0,
        ""rule_id"": ""sys_g18_xunmeng"", ""rule_name"": ""G18 巡梦金库"", ""prep_type"": ""0839"", ""prep_keywords"": ""潜网巡梦"", ""judge_type"": ""0197"", ""fail_codes"": ""39A0"", ""success_codes"": ""399c,399d,39a1,399f"" } ] }
  ]
}
";

        private static readonly object _lock = new object();
        private static Dictionary<string, VaultZone> _byZone;
        private static string _sourceNote = "";

        /// <summary>注册表来源说明（用于日志）</summary>
        public static string SourceNote => _sourceNote;

        public static void Reload()
        {
            lock (_lock)
            {
                _byZone = new Dictionary<string, VaultZone>(StringComparer.Ordinal);
                _sourceNote = "内置";

                // 先载入内置
                LoadFrom(BuiltinJson);

                // 再用配置文件覆盖（若存在且解析成功）
                try
                {
                    string p = ConfigManager.TreasureMapsPath;
                    if (!string.IsNullOrEmpty(p) && File.Exists(p))
                    {
                        string txt = File.ReadAllText(p, System.Text.Encoding.UTF8);
                        var parsed = new Dictionary<string, VaultZone>(StringComparer.Ordinal);
                        if (TryParse(txt, parsed) && parsed.Count > 0)
                        {
                            _byZone = parsed;
                            _sourceNote = "配置文件";
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[Vault] 读取 treasure_maps.json 失败: " + ex.Message);
                }
            }
        }

        private static void LoadFrom(string json)
        {
            var tmp = new Dictionary<string, VaultZone>(StringComparer.Ordinal);
            if (TryParse(json, tmp))
                _byZone = tmp;
        }

        private static bool TryParse(string json, Dictionary<string, VaultZone> into)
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

                        into[zone] = new VaultZone
                        {
                            Zone = zone,
                            MapId = mapId,
                            Label = label,
                            Mode = z["mode"]?.ToString() ?? "door",
                            DoorCount = z["door_count"]?.ToObject<int>() ?? 0,
                            RuleId = z["rule_id"]?.ToString() ?? "",
                            RuleName = z["rule_name"]?.ToString() ?? "",
                            PrepType = z["prep_type"]?.ToString() ?? "0939",
                            PrepKeywords = z["prep_keywords"]?.ToString() ?? "",
                            JudgeType = z["judge_type"]?.ToString() ?? "019D",
                            FailCodes = z["fail_codes"]?.ToString() ?? "",
                            SuccessCodes = z["success_codes"]?.ToString() ?? ""
                        };
                    }
                }
                return into.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>按区域名查；未收录返回 null</summary>
        public static VaultZone Find(string zone)
        {
            if (string.IsNullOrEmpty(zone)) return null;
            Dictionary<string, VaultZone> map;
            lock (_lock)
            {
                if (_byZone == null) Reload();
                map = _byZone;
            }
            VaultZone z;
            return map.TryGetValue(zone, out z) ? z : null;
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
