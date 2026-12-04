// ConfigManager.cs
using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FF14TreasureHunterACT
{
    /// <summary>
    /// 配置管理，对应 Python 的 config_manager.py
    /// 使用 JSON 结构，支持深度路径读取与写回
    /// </summary>
    public static class ConfigManager
    {
        public static string UserDataDir { get; private set; }
        public static string DataDir { get; private set; }
        public static string ConfigDir { get; private set; }
        public static string LogDir { get; private set; }
        public static string DatabasePath { get; private set; }
        public static string SettingsPath { get; private set; }
        public static string DefaultsPath { get; private set; }

        private static JObject _config = new JObject();

        /// <summary>
        /// 配置读写锁。设置页（HTTP 线程）和主面板（UI 线程）会同时改配置，
        /// 没有锁的话两次 File.WriteAllText 会互相截断，写出半截 JSON，
        /// 下次启动解析失败 → 整份配置（含"已同意贡献"与昵称）被默认值覆盖。
        /// </summary>
        private static readonly object _ioLock = new object();

        /// <summary>
        /// 本次 Load 的说明（正常为空）。用于在插件日志里说明"配置从哪来的"，
        /// 例如"配置文件损坏，已从备份恢复"。
        /// </summary>
        public static string LastLoadNote { get; private set; } = "";

        /// <summary>贡献同意书镜像文件名：settings.json 万一丢了，还能从它恢复</summary>
        private const string ConsentMirrorFileName = "vault_consent.json";

        private static void InitPaths(string userDataDir)
        {
            UserDataDir = userDataDir;
            DataDir = Path.Combine(UserDataDir, "data");
            ConfigDir = Path.Combine(UserDataDir, "config");
            LogDir = Path.Combine(UserDataDir, "log");
            DatabasePath = Path.Combine(DataDir, "events.db");
            SettingsPath = Path.Combine(ConfigDir, "settings.json");
            DefaultsPath = Path.Combine(ConfigDir, "defaults.json");

            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(ConfigDir);
            Directory.CreateDirectory(LogDir);
        }

        /// <summary>测试用：数据根目录被外部指定后，Load 不再把它改回 %APPDATA%</summary>
        private static bool _rootOverridden = false;

        /// <summary>仅供测试：把数据根目录指到临时路径，避免污染真实用户配置</summary>
        internal static void OverrideRootForTest(string root)
        {
            lock (_ioLock)
            {
                InitPaths(root);
                _rootOverridden = true;
            }
        }

        public static void Load()
        {
            lock (_ioLock)
            {
                LoadCore();
            }
        }

        private static void LoadCore()
        {
            // 配置根目录：默认 %APPDATA%\FF14TreasureHunter，
            // 支持用环境变量 FF14TH_DATA_DIR 指定（ACT 以别的账户/便携方式运行时用得上）。
            if (!_rootOverridden)
            {
                string envRoot = Environment.GetEnvironmentVariable("FF14TH_DATA_DIR");
                if (!string.IsNullOrWhiteSpace(envRoot))
                {
                    InitPaths(envRoot.Trim().Trim('"'));
                }
                else
                {
                    InitPaths(Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "FF14TreasureHunter"));
                }
            }

            string note = "";

            // 1. 内置默认（代码里，永远存在）
            //    ★ 关键：不再依赖 defaults.json 存在。新装用户没有该文件时，
            //      以前会得到空默认值，导致 detection.map_complete_keyword 为空，
            //      地图完成事件永远匹配不上（"能打宝但统计不到地图数"）。
            JObject defaults = ConfigDefaults.Create();

            // 2. 外部 defaults.json 作为可选覆盖层（兼容旧版程序写的文件）
            JObject fileDefaults;
            if (TryReadJson(DefaultsPath, out fileDefaults))
            {
                DeepMerge(defaults, fileDefaults);
            }

            // 3. 加载用户配置：主文件坏了就退回 .bak / .tmp，绝不直接覆盖
            JObject userData = new JObject();
            bool userFileReadable = TryReadJson(SettingsPath, out userData);

            if (!userFileReadable && File.Exists(SettingsPath))
            {
                if (TryReadJson(SettingsPath + ".bak", out userData))
                {
                    note = "配置文件损坏，已从备份（settings.json.bak）恢复";
                }
                else if (TryReadJson(SettingsPath + ".tmp", out userData))
                {
                    note = "配置文件不完整，已从未完成的写入（settings.json.tmp）恢复";
                }
                else
                {
                    // 全都读不出来：把坏文件留档，别静默丢掉线索
                    try
                    {
                        string keep = SettingsPath + ".corrupt." +
                                      DateTime.Now.ToString("yyyyMMdd_HHmmss");
                        File.Copy(SettingsPath, keep, true);
                    }
                    catch { }
                    userData = new JObject();
                    note = "配置文件无法解析，已重置为默认值（原文件已另存为 .corrupt.*）";
                }
            }

            if (userData == null) userData = new JObject();

            // 4. 贡献同意书的镜像兜底：主配置里没有 vault.consent_given 时，
            //    说明这份配置是全新的/刚被重置的 → 用镜像把"用户的决定"还回来。
            //    只在缺失时恢复，所以主动取消授权（写入 false）不会被复活。
            bool consentInMain = (userData.SelectToken("vault.consent_given") != null);
            if (!consentInMain)
            {
                JObject mirror;
                if (TryReadJson(Path.Combine(ConfigDir, ConsentMirrorFileName), out mirror))
                {
                    var vault = userData["vault"] as JObject;
                    if (vault == null) { vault = new JObject(); userData["vault"] = vault; }
                    foreach (var key in new[] { "consent_given", "consent_prompted", "collect_enabled",
                                                "upload_enabled", "suggest_enabled", "nickname" })
                    {
                        var token = mirror[key];
                        if (token != null && token.Type != JTokenType.Null)
                            vault[key] = token.DeepClone();
                    }
                    note = string.IsNullOrEmpty(note)
                        ? "已按同意记录（vault_consent.json）恢复贡献状态"
                        : note + "；并按同意记录恢复了贡献状态";
                }
            }

            // 5. 深度合并（用户值覆盖默认值）
            _config = defaults;
            DeepMerge(_config, userData);

            // 6. 修复必需字段缺失/为空（老配置或手改坏了的配置）
            int repaired = RepairCriticalFields();

            // 7. 回写（含新补齐的字段），保证文件结构与当前版本一致
            _config["_config_version"] = ConfigDefaults.CurrentVersion;
            Save();
            SaveConsentMirror();

            LastLoadNote = note;

            if (repaired > 0)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[Config] 已自动补齐 {repaired} 个缺失的识别配置项");
            }
            if (!string.IsNullOrEmpty(note))
            {
                System.Diagnostics.Debug.WriteLine("[Config] " + note);
            }
        }

        /// <summary>读取 JSON；文件不存在、读失败或解析失败都返回 false</summary>
        private static bool TryReadJson(string path, out JObject result)
        {
            result = null;
            try
            {
                if (!File.Exists(path)) return false;
                string raw = File.ReadAllText(path, System.Text.Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw)) return false;
                var parsed = JObject.Parse(raw);
                result = parsed;
                return true;
            }
            catch
            {
                result = null;
                return false;
            }
        }

        /// <summary>
        /// 补齐缺失或为空的必需字段。返回修复数量。
        /// 这些字段为空会导致功能**静默失效**，所以必须自动兜底。
        /// </summary>
        private static int RepairCriticalFields()
        {
            int n = 0;
            try
            {
                var builtin = ConfigDefaults.Create();

                foreach (var path in ConfigDefaults.CriticalStringPaths)
                {
                    var cur = GetToken(path);
                    bool bad = (cur == null || cur.Type == JTokenType.Null ||
                                string.IsNullOrWhiteSpace(cur.ToString()));
                    if (!bad) continue;

                    var def = builtin.SelectToken(path);
                    if (def == null) continue;

                    SetInMemory(path, def.ToString());
                    n++;
                }
            }
            catch { }
            return n;
        }

        /// <summary>
        /// 只改内存中的配置，不写文件（供 Load 内部使用，避免反复 IO）。
        /// </summary>
        private static void SetInMemory(string keyPath, object value)
        {
            string[] keys = keyPath.Split('.');
            JToken current = _config;
            for (int i = 0; i < keys.Length - 1; i++)
            {
                if (current[keys[i]] is JObject next)
                {
                    current = next;
                }
                else
                {
                    JObject newObj = new JObject();
                    current[keys[i]] = newObj;
                    current = newObj;
                }
            }
            string lastKey = keys[keys.Length - 1];
            if (value is string s) current[lastKey] = s;
            else if (value is bool b) current[lastKey] = b;
            else if (value is int i2) current[lastKey] = i2;
            else if (value is double d) current[lastKey] = d;
            else current[lastKey] = value?.ToString() ?? "";
        }

        public static void Save()
        {
            lock (_ioLock)
            {
                try
                {
                    WriteJsonAtomic(SettingsPath, _config.ToString(Formatting.Indented));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[Config] 保存失败: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// 原子写：先写 .tmp，再用 File.Replace 顶上去（旧内容自动留成 .bak）。
        /// 这样任何时刻磁盘上都有一份完整可解析的文件——断电/杀进程/云同步回滚都不会
        /// 留下半截 JSON，也就不会出现"下次启动读不出来 → 全变默认值"。
        /// </summary>
        private static void WriteJsonAtomic(string path, string content)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, new System.Text.UTF8Encoding(false));

            if (File.Exists(path))
            {
                try
                {
                    File.Replace(tmp, path, path + ".bak", true);
                    return;
                }
                catch
                {
                    // 某些网络盘/只读属性下 File.Replace 会失败，退回覆盖
                }
            }

            File.Copy(tmp, path, true);
            try { File.Delete(tmp); } catch { }
        }

        /// <summary>
        /// 把"贡献数据的授权状态 + 昵称"单独镜像一份到 vault_consent.json。
        /// 主配置被重置（损坏、被清理、换了配置目录）时，靠它把用户的决定还回来。
        /// </summary>
        private static void SaveConsentMirror()
        {
            try
            {
                if (string.IsNullOrEmpty(ConfigDir)) return;

                var obj = new JObject
                {
                    ["schema"] = 1,
                    ["saved_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["consent_given"] = GetBool("vault.consent_given", false),
                    ["consent_prompted"] = GetBool("vault.consent_prompted", false),
                    ["collect_enabled"] = GetBool("vault.collect_enabled", true),
                    ["upload_enabled"] = GetBool("vault.upload_enabled", true),
                    ["suggest_enabled"] = GetBool("vault.suggest_enabled", false),
                    ["nickname"] = GetString("vault.nickname", "")
                };

                WriteJsonAtomic(
                    Path.Combine(ConfigDir, ConsentMirrorFileName),
                    obj.ToString(Formatting.Indented));
            }
            catch { }
        }

        private static void DeepMerge(JObject baseObj, JObject update)
        {
            foreach (var prop in update.Properties())
            {
                if (baseObj[prop.Name] is JObject baseChild && prop.Value is JObject updateChild)
                {
                    DeepMerge(baseChild, updateChild);
                }
                else
                {
                    baseObj[prop.Name] = prop.Value.DeepClone();
                }
            }
        }

        // ---------- 读取方法 ----------
        public static string GetString(string keyPath, string defaultValue = "")
        {
            var token = GetToken(keyPath);
            return token != null && token.Type != JTokenType.Null ? token.ToString() : defaultValue;
        }

        public static double GetDouble(string keyPath, double defaultValue = 0.0)
        {
            var token = GetToken(keyPath);
            if (token != null && token.Type != JTokenType.Null)
            {
                if (token.Type == JTokenType.Float || token.Type == JTokenType.Integer)
                    return token.Value<double>();
                if (double.TryParse(token.ToString(), out double v)) return v;
            }
            return defaultValue;
        }

        public static int GetInt(string keyPath, int defaultValue = 0)
        {
            var token = GetToken(keyPath);
            if (token != null && token.Type != JTokenType.Null)
            {
                if (token.Type == JTokenType.Integer) return token.Value<int>();
                if (int.TryParse(token.ToString(), out int v)) return v;
            }
            return defaultValue;
        }

        public static bool GetBool(string keyPath, bool defaultValue = false)
        {
            var token = GetToken(keyPath);
            if (token != null && token.Type == JTokenType.Boolean)
                return token.Value<bool>();
            return defaultValue;
        }

        public static List<string> GetStringList(string keyPath)
        {
            var list = new List<string>();
            var token = GetToken(keyPath);
            if (token is JArray arr)
            {
                foreach (var item in arr)
                    list.Add(item.ToString());
            }
            return list;
        }

        // ---------- 写入方法 ----------
        public static void Set(string keyPath, object value)
        {
            lock (_ioLock)
            {
                SetCore(keyPath, value);
                Save();
                // 贡献相关字段额外镜像一份，主配置丢了也能恢复
                if (keyPath != null && keyPath.StartsWith("vault.", StringComparison.Ordinal))
                    SaveConsentMirror();
            }
        }

        private static void SetCore(string keyPath, object value)
        {
            string[] keys = keyPath.Split('.');
            JToken current = _config;
            for (int i = 0; i < keys.Length - 1; i++)
            {
                if (current[keys[i]] is JObject next)
                {
                    current = next;
                }
                else
                {
                    JObject newObj = new JObject();
                    current[keys[i]] = newObj;
                    current = newObj;
                }
            }
            string lastKey = keys[keys.Length - 1];

            if (value is string s) current[lastKey] = s;
            else if (value is bool b) current[lastKey] = b;
            else if (value is int i2) current[lastKey] = i2;
            else if (value is double d) current[lastKey] = d;
            else if (value is List<string> list)
            {
                JArray arr = new JArray();
                foreach (var item in list) arr.Add(item);
                current[lastKey] = arr;
            }
            else if (value is JToken jt) current[lastKey] = jt;
            else current[lastKey] = value?.ToString() ?? "";
        }

        private static JToken GetToken(string keyPath)
        {
            string[] keys = keyPath.Split('.');
            JToken current = _config;
            foreach (var k in keys)
            {
                if (current == null) return null;
                current = current[k];
            }
            return current;
        }

        // ========== 供设置页使用的接口 ==========

        /// <summary>返回全部配置（脱敏：不返回任何 API Key 之类，因为本机访问）</summary>
        public static JObject GetAllAsJObject()
        {
            return (JObject)_config.DeepClone();
        }

        /// <summary>批量设置：items 是 [{path, value}, ...]</summary>
        public static void BatchSet(JArray items)
        {
            if (items == null) return;
            foreach (var item in items)
            {
                try
                {
                    string path = item["path"]?.ToString() ?? "";
                    if (string.IsNullOrEmpty(path)) continue;

                    JToken val = item["value"];
                    if (val == null) continue;

                    // 按类型转换
                    object value;
                    if (val.Type == JTokenType.Integer) value = val.Value<long>();
                    else if (val.Type == JTokenType.Float) value = val.Value<double>();
                    else if (val.Type == JTokenType.Boolean) value = val.Value<bool>();
                    else if (val.Type == JTokenType.Array)
                    {
                        var list = new List<string>();
                        foreach (var x in val) list.Add(x.ToString());
                        value = list;
                    }
                    else value = val.ToString();

                    Set(path, value);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Config] BatchSet 失败: {ex.Message}");
                }
            }
        }

        // ---------- 便捷属性 ----------
        public static string LogDirectory => GetString("act.log_directory", "");

        /// <summary>宝物库地图注册表（可选，存在则覆盖内置表）</summary>
        public static string TreasureMapsPath => Path.Combine(ConfigDir, "treasure_maps.json");

        /// <summary>宝物库待上传队列</summary>
        public static string VaultPendingPath => Path.Combine(DataDir, "vault_pending.json");
        public static double SalaryPerMap => GetDouble("salary.per_map", 0);
        public static double MapCost => GetDouble("salary.map_cost", 0);
        public static double ExtraCost => GetDouble("salary.extra_cost", 0);
        public static int WorkerAdjust => GetInt("salary.worker_adjust", 0);
        public static bool MoneyUnitWan => GetBool("money_unit_wan", true);
    }
}
