// Plugin.cs
using Advanced_Combat_Tracker;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Label = System.Windows.Forms.Label;

namespace FF14TreasureHunterACT
{
    public class Plugin : IActPluginV1
    {
        private Label _statusLabel;
        private MainPanel _mainPanel;
        private EventProcessor _processor;
        private Database _db;
        private StateTracker _state;
        private VaultCollector _vaultCollector;
        private VaultUploader _vaultUploader;
        private RecommendationManager _recoMgr;
        private MapConfigManager _mapConfig;
        private RulesManager _rulesManager;
        private PredictionManager _predictionManager;
        private PostNamazuClient _postnamazu;
        private SegmentManager _segmentManager;
        private CostCalculator _costCalc;
        private FinancialManager _financialMgr;
        private Timer _tickTimer;   // System.Windows.Forms.Timer
        private OverlayServer _overlayServer;
        private HtmlUpdateManager _htmlUpdater;
        private DataUpdateManager _dataUpdater;
        private PluginUpdateManager _pluginUpdater;
        private System.Threading.Timer _autoUpdateTimer;

        static Plugin()
        {
            try
            {
                AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
            }
            catch { }
        }

        /// <summary>定位本插件 DLL 的完整路径（多策略）</summary>
        /// <summary>日志里截断过长文本，避免把整段游戏原文刷屏</summary>
        private static string Shorten(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        private static string FindOwnDllPath()
        {
            // 策略 1：从 ACT 进程反查（最可靠）
            try
            {
                string[] procNames = { "Advanced Combat Tracker", "CafeACT", "ACT.DieMoe.Launcher" };
                foreach (var pn in procNames)
                {
                    foreach (var p in Process.GetProcessesByName(pn))
                    {
                        try
                        {
                            string exe = p.MainModule.FileName;
                            string root = Path.GetDirectoryName(exe);
                            if (string.IsNullOrEmpty(root)) continue;

                            string candidate = Path.Combine(root, "Plugins", "FF14TreasureHunterACT.dll");
                            if (File.Exists(candidate))
                                return candidate;

                            // 呆萌：主进程可能是 Launcher，ACT 在子目录
                            candidate = Path.Combine(root, "ACT.DieMoe", "Plugins", "FF14TreasureHunterACT.dll");
                            if (File.Exists(candidate))
                                return candidate;
                        }
                        catch { }
                    }
                }
            }
            catch { }

            // 策略 2：读安装器写入的 install.json
            try
            {
                string cfg = Path.Combine(ConfigManager.UserDataDir, "install.json");
                if (File.Exists(cfg))
                {
                    var obj = Newtonsoft.Json.Linq.JObject.Parse(
                        File.ReadAllText(cfg, System.Text.Encoding.UTF8));
                    string p = obj["plugin_dll"]?.ToString();
                    if (!string.IsNullOrEmpty(p) && File.Exists(p))
                        return p;
                }
            }
            catch { }

            // 策略 3：从当前进程的 ACT 目录反查（兜底）
            try
            {
                string curProc = Process.GetCurrentProcess().MainModule.FileName;
                string curRoot = Path.GetDirectoryName(curProc);
                if (!string.IsNullOrEmpty(curRoot))
                {
                    string candidate = Path.Combine(curRoot, "Plugins", "FF14TreasureHunterACT.dll");
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
            catch { }

            return "";
        }


        /// <summary>获取插件 DLL 所在目录（多策略，取第一个有效的）</summary>
        private static string GetPluginDirectory()
        {
            var candidates = GetAllPluginDirCandidates();
            foreach (var dir in candidates)
            {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    return dir;
            }
            return Environment.CurrentDirectory;
        }

        /// <summary>返回所有可能的 DLL 所在目录（按优先级）</summary>
        private static List<string> GetAllPluginDirCandidates()
        {
            var list = new List<string>();

            // 策略 0：从 FindOwnDllPath 得到（最可靠）
            try
            {
                string ownDll = FindOwnDllPath();
                if (!string.IsNullOrEmpty(ownDll))
                {
                    string dir = Path.GetDirectoryName(ownDll);
                    if (!string.IsNullOrEmpty(dir)) list.Add(dir);
                }
            }
            catch { }

            // 策略 1：CodeBase（保留作为兜底）
            try
            {
                var asm = typeof(Plugin).Assembly;
                if (!string.IsNullOrEmpty(asm.CodeBase))
                {
                    var uri = new Uri(asm.CodeBase);
                    if (uri.IsFile)
                    {
                        string dir = Path.GetDirectoryName(uri.LocalPath);
                        if (!string.IsNullOrEmpty(dir)) list.Add(dir);
                    }
                }
            }
            catch { }

            // 策略 2：Location（★ 明确用插件程序集）
            try
            {
                string loc = typeof(Plugin).Assembly.Location;
                if (!string.IsNullOrEmpty(loc))
                {
                    string dir = Path.GetDirectoryName(loc);
                    if (!string.IsNullOrEmpty(dir)) list.Add(dir);
                }
            }
            catch { }

            // 策略 3：BaseDirectory
            try
            {
                list.Add(AppDomain.CurrentDomain.BaseDirectory);
            }
            catch { }

            // 策略 4：CurrentDirectory
            try
            {
                list.Add(Environment.CurrentDirectory);
            }
            catch { }

            // 去重
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in list)
            {
                if (string.IsNullOrEmpty(d)) continue;
                if (seen.Contains(d)) continue;
                seen.Add(d);
                result.Add(d);
            }
            return result;
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                string assemblyName = new AssemblyName(args.Name).Name;
                string pluginDir = GetPluginDirectory();
                string dllPath = Path.Combine(pluginDir, assemblyName + ".dll");
                if (File.Exists(dllPath))
                    return Assembly.LoadFrom(dllPath);
            }
            catch { }
            return null;
        }

        public void InitPlugin(TabPage pluginScreenSpace, Label pluginStatusText)
        {
            _statusLabel = pluginStatusText;
            pluginScreenSpace.Text = "挖宝会计";

            try
            {
                // ---------- 基础 ----------
                ConfigManager.Load();
                _db = new Database(ConfigManager.DatabasePath);
                RawLogWriter.Initialize();

                _mainPanel = new MainPanel();
                pluginScreenSpace.Controls.Add(_mainPanel);
                _mainPanel.Dock = DockStyle.Fill;


                // ---------- 模块初始化 ----------
                _state = new StateTracker(_db);

                string mapsPath = Path.Combine(ConfigManager.ConfigDir, "maps.json");
                _mapConfig = new MapConfigManager(mapsPath);
                _mapConfig.EnsureIds();   // 补齐缺失的 id（幂等）

                string rulesPath = Path.Combine(ConfigManager.ConfigDir, "rules.json");
                _rulesManager = new RulesManager(rulesPath);

                string predsPath = Path.Combine(ConfigManager.ConfigDir, "predictions.json");
                _predictionManager = new PredictionManager(predsPath);
                _predictionManager.LoadExampleRules();

                int pnPort = ConfigManager.GetInt("postnamazu.port", 2019);
                bool pnEnabled = ConfigManager.GetBool("postnamazu.enabled", true);
                _postnamazu = new PostNamazuClient(pnPort, pnEnabled);

                if (pnEnabled)
                {
                    // 后台线程测试，避免阻塞 UI（冷启动时鲶鱼精响应可能慢）
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        bool pnOk = _postnamazu.TestConnection();
                        _mainPanel.AppendLog(pnOk
                            ? "鲶鱼精连接成功"
                            : $"鲶鱼精未连接（端口 {pnPort}），可稍后点发送重试");
                    });
                }

                _segmentManager = new SegmentManager(
                    Path.Combine(ConfigManager.DataDir, "segment_snapshots.json"));

                // 与 Python 版一致：每次插件启动清空历史分段（避免跨 run_label 数据错乱）
                try
                {
                    _segmentManager.Snapshots.Clear();
                    _segmentManager.SaveSnapshots();
                }
                catch { }

                // 选门临时历史也是纯内存：启动时重置，避免同进程重载残留
                VaultDoorHistory.Clear();

                _costCalc = new CostCalculator();
                _financialMgr = new FinancialManager(_costCalc);

                // ---------- EventProcessor ----------
                _processor = new EventProcessor(
                    _db, _state, _mapConfig, _rulesManager, _predictionManager,
                    _postnamazu,
                    _mainPanel.AppendLog,
                    msg => _mainPanel.AppendLog("[通知] " + msg)
                );

                // 延迟动作调度：用 UI 线程的 Timer 保证回调在 UI 线程
                _processor.Scheduler = (delayMs, cb) =>
                {
                    var t = new Timer { Interval = Math.Max(50, delayMs) };
                    t.Tick += (s, e) =>
                    {
                        t.Stop();
                        t.Dispose();
                        try { cb(); } catch (Exception ex) { _mainPanel?.AppendLog("[Scheduler] " + ex.Message); }
                    };
                    t.Start();
                };

                // 延期失败确认在后台定时器到期后，切回 UI 线程执行播报
                _processor.PostToUi = cb =>
                {
                    try
                    {
                        if (_mainPanel != null && _mainPanel.IsHandleCreated)
                            _mainPanel.BeginInvoke(cb);
                        else
                            cb();
                    }
                    catch
                    {
                        try { cb(); } catch { }
                    }
                };

                _mainPanel.SetMapConfig(_mapConfig);
                _mainPanel.Bind(_db, _processor, _state, _segmentManager, _postnamazu, _costCalc, _financialMgr,_predictionManager);
                // 推荐数据状态（打开建议开关时给用户一个明确的「有没有数据」反馈）
                _mainPanel.RecoStatusProvider = () =>
                {
                    try { return _recoMgr != null ? _recoMgr.StatusText() : "推荐模块未初始化"; }
                    catch { return ""; }
                };

                // ---------- 宝物库采集与上传（schema 2） ----------
                // 无论是否已授权，都先创建好；实际是否采集由「用户同意 + 开关」决定，
                // 这样用户在界面上勾选/取消时无需重启插件。
                try
                {
                    VaultMapRegistry.Reload();
                    _vaultUploader = new VaultUploader(ConfigManager.VaultPendingPath);
                    _vaultCollector = new VaultCollector(_vaultUploader, _mainPanel.AppendLog);

                    bool consent = ConfigManager.GetBool("vault.consent_given", false);
                    bool collectOn = ConfigManager.GetBool("vault.collect_enabled", true);
                    _vaultCollector.Enabled = consent && collectOn;

                    if (!consent)
                    {
                        _mainPanel.AppendLog("[采集] 尚未同意贡献数据 —— 勾选「贡献挖宝数据并上传」后才会开始采集");
                    }
                    else if (!collectOn)
                    {
                        _mainPanel.AppendLog("[采集] 已在设置中关闭");
                    }
                    else
                    {
                        _mainPanel.AppendLog($"[采集] 已启用（地图表：{VaultMapRegistry.SourceNote}）");
                    }

                    // 界面开关 → 立即生效
                    _mainPanel.ContributeChanged += enabled =>
                    {
                        try
                        {
                            if (_vaultCollector != null)
                            {
                                _vaultCollector.Enabled = enabled;
                            }
                            if (!enabled)
                            {
                                // 停止采集后，正在进行的任务按 interrupted 收尾
                                try { _vaultCollector?.Shutdown(); } catch { }
                            }
                        }
                        catch (Exception ex)
                        {
                            _mainPanel?.AppendLog("[采集] 切换失败：" + ex.Message);
                        }
                    };

                    if (_vaultUploader.PendingCount > 0 && consent)
                    {
                        int n = _vaultUploader.PendingCount;
                        _mainPanel.AppendLog($"[上传] 有待上传 {n} 条，后台重试中");
                        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                        {
                            try { _vaultUploader.RetryPending(_mainPanel.AppendLog); } catch { }
                        });
                    }
                }
                catch (Exception ex)
                {
                    _mainPanel.AppendLog("[采集] 初始化失败：" + ex.Message);
                }

                // ---------- 推荐模块 ----------
                try
                {
                    _recoMgr = new RecommendationManager(
                        Path.Combine(ConfigManager.DataDir, "recommend_cache.json"),
                        Path.Combine(ConfigManager.DataDir, "recommend_version.txt"),
                        _mainPanel.AppendLog);

                    if (!string.IsNullOrEmpty(SecretConfig.ClientKey))
                    {
                        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                        {
                            try
                            {
                                bool fresh = _recoMgr.Refresh(force: false);
                                if (!fresh && _recoMgr.HasData)
                                    _mainPanel.AppendLog("[建议] 使用本地缓存（版本 " + _recoMgr.Version + "）");
                            }
                            catch { }
                        });
                    }
                    else
                    {
                        _mainPanel.AppendLog("[建议] 构建时未注入客户端密钥，推荐功能不可用");
                    }

                    if (_vaultCollector != null)
                    {
                        _vaultCollector.OnLayerReady += (layer, mapId, mapLabel) =>
                        {
                            try
                            {
                                if (!SuggestDoors()) return;
                                if (_recoMgr == null || !_recoMgr.HasData) return;
                                if (layer == null) return;

                                string combo = _recoMgr.BuildComboKey(mapId, layer.Monsters, layer.Specials);
                                var advice = _recoMgr.Query(mapId, layer.LayerNum, combo);
                                _recoMgr.PushAdvice(_overlayServer, _postnamazu, _mainPanel.AppendLog,
                                                    mapLabel, layer.LayerNum, advice, false);
                            }
                            catch (Exception ex)
                            {
                                _mainPanel.AppendLog("[建议] 生成失败：" + ex.Message);
                            }
                        };
                    }
                    // ---------- 盘子建议 ----------
                    if (_vaultCollector != null)
                    {
                        // 提前判断：开宝箱（系统金币）/ 拿到物品后合并 0.8s 触发，
                        // 时机在「启动魔法阵 / 操纵潜网巡梦」之前 —— 这样建议才有用。
                        // 服务端还没有该组合样本时会明确说「数据不足」，而不是静默。
                        _vaultCollector.OnPlatePreCheck += (layer, mapId, mapLabel) =>
                        {
                            try
                            {
                                if (!SuggestPlates()) return;
                                if (_recoMgr == null || !_recoMgr.HasData) return;
                                if (layer == null) return;

                                string combo = _recoMgr.BuildPlateComboKey(mapId, layer.Monsters, layer.Specials, layer.Items);
                                var advice = _recoMgr.QueryPlate(mapId, layer.LayerNum, combo);
                                _recoMgr.PushAdvice(_overlayServer, _postnamazu, _mainPanel.AppendLog,
                                                    mapLabel, layer.LayerNum, advice, true);
                            }
                            catch (Exception ex)
                            {
                                _mainPanel.AppendLog("[建议] 盘子提前判断失败：" + ex.Message);
                            }
                        };

                        // 兜底：漏采（没抓到金币也没抓到物品）时，判定后再补一条
                        _vaultCollector.OnPlateLayerReady += (layer, mapId, mapLabel) =>
                        {
                            try
                            {
                                if (layer != null && layer.PlatePreCheckFired) return;   // 判定前已推过
                                if (!SuggestPlates()) return;
                                if (_recoMgr == null || !_recoMgr.HasData) return;
                                if (layer == null) return;

                                string combo = _recoMgr.BuildPlateComboKey(mapId, layer.Monsters, layer.Specials, layer.Items);
                                var advice = _recoMgr.QueryPlate(mapId, layer.LayerNum, combo);
                                _recoMgr.PushAdvice(_overlayServer, _postnamazu, _mainPanel.AppendLog,
                                                    mapLabel, layer.LayerNum, advice, true);
                            }
                            catch (Exception ex)
                            {
                                _mainPanel.AppendLog("[建议] 盘子生成失败：" + ex.Message);
                            }
                        };
                    }

                    // ---------- 推荐数据的刷新时机 ----------
                    // 1) 开始新一趟挖宝时：数据超过 10 分钟就后台重拉（不阻塞采集）
                    // 2) 自己上传成功后：标记过期，下一趟开始时必定重拉（看得到自己的贡献）
                    if (_vaultCollector != null)
                    {
                        _vaultCollector.OnTaskStarted += (mapId, mapLabel) =>
                        {
                            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                            {
                                try
                                {
                                    if (_recoMgr == null) return;
                                    // 推荐数据同时用于「特殊怪白名单识别」，所以即使建议开关关着也要保持新鲜
                                    if (string.IsNullOrEmpty(SecretConfig.ClientKey)) return;
                                    if (!_recoMgr.NeedsRefresh(10)) return;
                                    _recoMgr.RefreshAsync(true);
                                }
                                catch { }
                            });
                        };

                        _vaultCollector.OnUploadCompleted += ok =>
                        {
                            try
                            {
                                if (ok && _recoMgr != null) _recoMgr.MarkStale();
                            }
                            catch { }
                        };

                        // 特殊怪识别：优先用服务端下发的白名单（后台维护，客户端不用改代码）
                        _vaultCollector.SpecialNameCheck = (mapId, name) =>
                        {
                            try
                            {
                                if (_recoMgr == null) return false;
                                return _recoMgr.IsSpecialName(mapId, name);
                            }
                            catch { return false; }
                        };
                    }
                }
                catch (Exception ex)
                {
                    _mainPanel.AppendLog("[建议] 初始化失败：" + ex.Message);
                }

                // 每秒检查超时
                _tickTimer = new Timer { Interval = 1000 };
                _tickTimer.Tick += (s, e) => { try { _processor?.CheckPendingTimeouts(); } catch { } };
                _tickTimer.Start();

                // ---------- HTML 更新管理器 ----------
                string webDir = Path.Combine(ConfigManager.UserDataDir, "web");
                _htmlUpdater = new HtmlUpdateManager(webDir);
                _htmlUpdater.OnLog += msg => _mainPanel?.AppendLog(msg);
                _htmlUpdater.OnStateChanged += () =>
                {
                    try { _mainPanel?.RefreshHtmlVersion(); } catch { }
                    TryAutoUpdateHtml();
                };
                _mainPanel.SetHtmlUpdateManager(_htmlUpdater);

                // 启动后延迟检查（避免和初始化抢资源）
                System.Threading.Tasks.Task.Delay(3000).ContinueWith(_ =>
                {
                    try { _htmlUpdater.CheckRemoteAsync(); } catch { }
                });

                // ---------- 数据更新管理器 ----------
                _dataUpdater = new DataUpdateManager(ConfigManager.DataDir);
                _dataUpdater.OnLog += msg => _mainPanel?.AppendLog(msg);
                _dataUpdater.OnStateChanged += () =>
                {
                    try { _mainPanel?.RefreshDataVersion(); } catch { }
                    TryAutoUpdateData();
                };
                _mainPanel.SetDataUpdateManager(_dataUpdater);

                // 延迟检查（与 HTML 检查错开，避免同时请求）
                System.Threading.Tasks.Task.Delay(5000).ContinueWith(_ =>
                {
                    try { _dataUpdater.CheckRemoteAsync(); } catch { }
                });

                // ---------- 插件自更新管理器 ----------
                string localDllPath = FindOwnDllPath();

                if (string.IsNullOrEmpty(localDllPath))
                {
                    _mainPanel?.AppendLog("[插件] ⚠ 无法定位本插件 DLL 路径，更新功能将不可用");
                    _mainPanel?.AppendLog("[插件]    请手动确认 DLL 位于 ACT 的 Plugins 目录下");
                }
                else
                {
                    _mainPanel?.AppendLog($"[插件] 本机 DLL 路径：{localDllPath}");
                }

                string backupDir = Path.Combine(ConfigManager.UserDataDir, "backup");
                _pluginUpdater = new PluginUpdateManager(localDllPath, backupDir);
                _pluginUpdater.OnLog += msg => _mainPanel?.AppendLog(msg);
                _pluginUpdater.OnStateChanged += () =>
                {
                    try { _mainPanel?.RefreshPluginVersion(); } catch { }
                    TryAutoUpdatePlugin();
                };
                // 更新失败必须弹窗：只写日志用户根本注意不到
                _pluginUpdater.OnFailed += msg =>
                {
                    try
                    {
                        if (_mainPanel == null) return;
                        _mainPanel.BeginInvoke(new Action(() =>
                        {
                            try
                            {
                                MessageBox.Show(
                                    "插件自动更新失败。\n\n" + msg +
                                    "\n\n还可以手动下载替换：\n" +
                                    "https://heikadi.top/ff14ds/wbkj/ACThtml/FF14TreasureHunterACT.dll",
                                    "挖宝会计 · 更新失败",
                                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                            }
                            catch { }
                        }));
                    }
                    catch { }
                };
                _mainPanel.SetPluginUpdateManager(_pluginUpdater);

                System.Threading.Tasks.Task.Delay(7000).ContinueWith(_ =>
                {
                    try { _pluginUpdater.CheckRemoteAsync(); } catch { }
                });

                // ---------- 自动更新定时器（默认 4 小时查一次）----------
                try
                {
                    int hours = ConfigManager.GetInt("update.interval_hours", 4);
                    if (hours < 1) hours = 1;
                    _autoUpdateTimer = new System.Threading.Timer(__ =>
                    {
                        if (!AutoUpdateEnabled()) return;
                        CheckUpdatesNow();
                    }, null, TimeSpan.FromHours(hours), TimeSpan.FromHours(hours));

                    _mainPanel?.AppendLog(AutoUpdateEnabled()
                        ? "[更新] 自动更新已开启（每 " + hours + " 小时检查一次；插件本体更新后需重载生效）"
                        : "[更新] 自动更新已关闭（只能手动检查）");
                }
                catch { }

                // ---------- 悬浮窗服务器 ----------
                bool overlayEnabled = ConfigManager.GetBool("ui.overlay_enabled", true);
                if (overlayEnabled)
                {
                    int overlayPort = ConfigManager.GetInt("ui.overlay_port", 8765);

                    // 多目录候选：DLL 目录 + ACT 主程序目录
                    var htmlDirs = GetAllPluginDirCandidates();
                    string extraDir = ConfigManager.GetString("ui.resource_dir", "");
                    if (!string.IsNullOrEmpty(extraDir) && Directory.Exists(extraDir))
                        htmlDirs.Insert(0, extraDir);

                    _overlayServer = new OverlayServer(overlayPort);
                    _overlayServer.Bind(_db, _processor, _state, _segmentManager, _mapConfig,
                                        _predictionManager, _rulesManager, htmlDirs, webDir);
                    // 设置页的「宝物库采集」状态与重试按钮依赖这两个引用
                    _overlayServer.BindVault(_vaultCollector, _vaultUploader);
                    // 设置页日志出口 + 推荐数据状态（改开关能立刻生效、并看到真实状态）
                    _overlayServer.LogSink = msg => _mainPanel?.AppendLog(msg);
                    _overlayServer.RecoStatusProvider = () =>
                    {
                        var o = new Newtonsoft.Json.Linq.JObject();
                        try
                        {
                            o["has_data"] = (_recoMgr != null && _recoMgr.HasData);
                            o["version"] = _recoMgr != null ? (_recoMgr.Version ?? "") : "";
                            o["age_minutes"] = _recoMgr != null ? _recoMgr.DataAgeMinutes : -1;
                            o["last_error"] = _recoMgr != null ? (_recoMgr.LastError ?? "") : "";
                            o["status_text"] = _recoMgr != null ? _recoMgr.StatusText() : "";
                        }
                        catch { }
                        return o;
                    };
                    _overlayServer.Start();
                    // 把预测通知转发到 OverlayServer
                    if (_processor != null)
                    {
                        _processor.OnPredictionResult = (type, text) =>
                        {
                            try { _overlayServer?.PushPredictionNotification(type, text); } catch { }
                        };
                    }

                    if (_overlayServer.Running)
                        _mainPanel.AppendLog($"悬浮窗：http://127.0.0.1:{overlayPort}/");
                    else
                        _mainPanel.AppendLog("悬浮窗启动失败（端口可能被占用，或需要管理员权限）");
                }
                _mainPanel.SetOverlayServer(_overlayServer);

                // ---------- 订阅 ACT 日志 ----------
                ActGlobals.oFormActMain.OnLogLineRead += OnLogLineRead;

                _statusLabel.Text = "挖宝会计插件已启动";
                _mainPanel.AppendLog("插件初始化成功");
                _mainPanel.AppendLog($"数据库：{ConfigManager.DatabasePath}");
                _mainPanel.AppendLog($"配置目录：{ConfigManager.ConfigDir}");
                _mainPanel.AppendLog($"本次运行标签：{_processor.CurrentRunLabel}");

                // 打印当前生效的识别关键词：
                // 用户反馈"地图统计不到"时，这一行能立刻看出配置是否为空/是否正确
                try
                {
                    string mk = ConfigManager.GetString("detection.map_complete_keyword", "");
                    string sk = ConfigManager.GetString("detection.magic_seal_keyword", "");
                    if (string.IsNullOrWhiteSpace(mk) || string.IsNullOrWhiteSpace(sk))
                    {
                        _mainPanel.AppendLog(
                            "[识别] ⚠ 关键词为空，地图/魔纹将无法统计！请在设置页「识别规则」中填写");
                    }
                    else
                    {
                        _mainPanel.AppendLog($"[识别] 地图完成关键词：{Shorten(mk, 40)}");
                        _mainPanel.AppendLog($"[识别] 魔纹出现关键词：{Shorten(sk, 40)}");
                    }
                }
                catch { }
            }
            catch (Exception ex)
            {
                _statusLabel.Text = "挖宝会计插件初始化失败";

                Exception inner = ex;
                while (inner.InnerException != null) inner = inner.InnerException;

                MessageBox.Show(
                    $"插件初始化失败:\n\n【顶层异常】{ex.GetType().Name}: {ex.Message}\n\n" +
                    $"【根本原因】{inner.GetType().Name}: {inner.Message}",
                    "挖宝会计", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        public void DeInitPlugin()
        {
            try { ActGlobals.oFormActMain.OnLogLineRead -= OnLogLineRead; } catch { }

            // 采集器收尾：有未完成的任务会按 plugin_unload 结束并上传
            try { _vaultCollector?.Shutdown(); } catch { }
            _vaultCollector = null;
            _vaultUploader = null;

            try { if (_autoUpdateTimer != null) { _autoUpdateTimer.Dispose(); _autoUpdateTimer = null; } } catch { }
            try { if (_tickTimer != null) { _tickTimer.Stop(); _tickTimer.Dispose(); _tickTimer = null; } } catch { }

            try { _mainPanel?.StopTimers(); } catch { }

            try { _overlayServer?.Stop(); } catch { }

            NotificationService.Dispose();

            try { _db?.Close(); } catch { }

            _statusLabel.Text = "挖宝会计插件已停止";
        }

        // ============================================================
        // 自动更新（默认开）
        // ============================================================

        /// <summary>自动更新开关：插件 / 网页 / 数据有新版本时自动应用，默认开</summary>
        private static bool AutoUpdateEnabled()
        {
            try { return ConfigManager.GetBool("update.auto", true); }
            catch { return true; }
        }

        private void TryAutoUpdateHtml()
        {
            try
            {
                if (!AutoUpdateEnabled() || _htmlUpdater == null) return;
                if (!_htmlUpdater.UpdateAvailable || _htmlUpdater.IsUpdating) return;
                _mainPanel?.AppendLog("[更新] 检测到网页新版本，自动下载…");
                _htmlUpdater.DownloadAllAsync();
            }
            catch { }
        }

        private void TryAutoUpdateData()
        {
            try
            {
                if (!AutoUpdateEnabled() || _dataUpdater == null) return;
                if (!_dataUpdater.UpdateAvailable || _dataUpdater.IsUpdating) return;
                _mainPanel?.AppendLog("[更新] 检测到地图/规则有更新，自动合并…");
                _dataUpdater.MergeAsync(_mapConfig, _predictionManager);
            }
            catch { }
        }

        private void TryAutoUpdatePlugin()
        {
            try
            {
                if (!AutoUpdateEnabled() || _pluginUpdater == null) return;
                if (!_pluginUpdater.UpdateAvailable || _pluginUpdater.IsUpdating
                    || _pluginUpdater.UpdateCompleted) return;
                _mainPanel?.AppendLog("[更新] 检测到插件新版本，自动下载并覆盖 DLL…");
                _pluginUpdater.DownloadAndReplaceAsync();
            }
            catch { }
        }

        /// <summary>三个渠道一起查一遍（定时器用）</summary>
        private void CheckUpdatesNow()
        {
            try { _htmlUpdater?.CheckRemoteAsync(); } catch { }
            try { _dataUpdater?.CheckRemoteAsync(); } catch { }
            try { _pluginUpdater?.CheckRemoteAsync(); } catch { }
        }

        /// <summary>选门建议：主开关 + 选门子开关</summary>
        private static bool SuggestDoors()        {
            return ConfigManager.GetBool("vault.suggest_enabled", false)
                && ConfigManager.GetBool("vault.suggest_door_enabled", true);
        }

        /// <summary>盘子建议：主开关 + 盘子子开关（默认关）</summary>
        private static bool SuggestPlates()
        {
            return ConfigManager.GetBool("vault.suggest_enabled", false)
                && ConfigManager.GetBool("vault.suggest_plate_enabled", false);
        }

        // ACT 有时会把同一条日志连发好几份（实测同一条系统消息出现 5~6 次），
        // 不去重会出现“预测报两遍 / 分段建两条 / 消息重复”。
        private string _lastLineKey = "";
        private long _lastLineTicks;
        private readonly object _lineDedupLock = new object();

        private bool IsDuplicateLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return false;
            // 只比对内容：把开头的 [HH:MM:SS.mmm] 去掉
            string key = line;
            int idx = line.IndexOf("] ", StringComparison.Ordinal);
            if (line.Length > 0 && line[0] == '[' && idx > 0) key = line.Substring(idx + 2);

            long now = DateTime.UtcNow.Ticks;
            lock (_lineDedupLock)
            {
                if (key == _lastLineKey && (now - _lastLineTicks) < TimeSpan.TicksPerSecond * 2)
                {
                    return true;   // 2 秒内完全相同的行 → 视为重复
                }
                _lastLineKey = key;
                _lastLineTicks = now;
            }
            return false;
        }

        private void OnLogLineRead(bool isImport, LogLineEventArgs logInfo)
        {
            if (isImport) return;

            if (IsDuplicateLine(logInfo.logLine)) return;

            RawLogWriter.Write(logInfo.logLine);

            try
            {
                _processor?.ProcessLine(logInfo.logLine);
            }
            catch (Exception ex)
            {
                _mainPanel?.AppendLog("[错误] " + ex.Message);
            }

            // 宝物库采集（独立解析，不影响主链路）
            try
            {
                _vaultCollector?.ProcessLine(logInfo.logLine);
            }
            catch (Exception ex)
            {
                _mainPanel?.AppendLog("[采集错误] " + ex.Message);
            }
        }
    }
}

