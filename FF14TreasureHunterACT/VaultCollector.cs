// VaultCollector.cs
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace FF14TreasureHunterACT
{
    /// <summary>一层的数据</summary>
    public class VaultLayer
    {
        public int LayerNum;
        public string Monster;          // 代表怪物（兼容旧字段）
        public string MonsterId;
        public List<string> Monsters = new List<string>();   // 本层出现的普通怪（去重）
        public Dictionary<string, int> Specials = new Dictionary<string, int>(StringComparer.Ordinal);
        public List<string> Items = new List<string>();
        public string DoorChosen;
        public string DoorResult;      // success / fail / unknown / null
        public bool DoorGuaranteed;
        public string DoorTime;

        // ---------- 盘子玩法 ----------
        public bool PlateOpened;        // 本层是否开过盘子
        public string PlateResult;      // success / fail / unknown
        public string PlateRuleId;      // 判定所用规则
        public bool PlatePreCheckFired; // 本次尝试是否已经提前推过建议（判定前）
        /// <summary>本层出现过「召唤式变动」（层级变化）</summary>
        public bool Transformed;
    }

    /// <summary>一次挖宝任务</summary>
    public class VaultTask
    {
        public string MapId = "";
        public string ZoneName = "";
        public string Mode = "door";
        public int DoorCount;
        public string StartTime;
        public string EndTime;
        public string EndReason = "";
        public List<VaultLayer> Layers = new List<VaultLayer>();
        /// <summary>本趟开始时的队伍成员 Entity ID（8 位十六进制，服务端排序后算 party_hash）</summary>
        public List<string> PartyIds = new List<string>();
    }

    /// <summary>
    /// 宝物库数据采集器（schema 2，选门玩法）。
    ///
    /// 为什么是自包含解析：
    /// 采集需要 261 / 273 / 08B9 等消息，现有 LogParser 不处理这些；
    /// 独立解析可以避免改动主链路，风险最小。
    ///
    /// 限制（本版本）：
    ///   - 只采集 mode=door 的图；盘子玩法暂不支持（避免上传无意义数据）
    ///   - 方向判定依赖 261 的 PosX；拿不到时为 null（服务端接受空门名）
    ///   - 特殊怪名单为全局固定表，后续可配置
    /// </summary>
    public class VaultCollector
    {
        private static readonly Regex LineRegex = new Regex(
            @"^\[(\d{2}:\d{2}:\d{2}\.\d{3})\]\s+(\S+)\s+(.*)$", RegexOptions.Compiled);

        private const int DoorWaitTimeoutMs = 60000;
        // 开门结果（08B9「打开了通往…」）等待时长：开门动画有时很长，15 秒会误记「未知」
        private const int DoorResultTimeoutMs = 30000;
        // 一扇门失败后，等另一扇门结果的时间（组队时两扇门各由一个人开）
        private const int DoorFailConfirmMs = 35000;
        private const int ItemDedupeMs = 2500;
        // 盘子提前判断：开宝箱后等物品报完再推（合并窗口）
        private const int PlatePreCheckDelayMs = 800;
        // 盘子失败后的观察期：失败可能被「雷/强欲」反转继续下去，等 30 秒再下结论
        private const int PlateFailWaitMs = 90000;   // 雷/强欲反转可能要 40 秒以上才出现

        // 「获得了 X 金币」——盘子层开宝箱的系统金币
        private static readonly Regex GoldRegex =
            new Regex(@"获得了?\s*([\d,]+)\s*金币", RegexOptions.Compiled);

        private static readonly HashSet<string> SpecialMonsters = new HashSet<string>(StringComparer.Ordinal)
        {
            "强欲陷阱", "艾卜哈拉木", "运河王后", "鲶鱼精盗贼"
        };

        /// <summary>
        /// 额外特殊怪判断（由插件注入：查服务端下发的白名单）。
        /// 内置表只覆盖运河系的老四个名字；水城等新图的特殊怪（阿尔戈斯 / 哥布林寻宝猎人…）
        /// 必须靠后台维护的白名单来认，否则会被当成普通怪传上去、网页看不到。
        /// 参数：mapId, name
        /// </summary>
        public Func<string, string, bool> SpecialNameCheck;

        private readonly object _lock = new object();
        private readonly VaultUploader _uploader;
        private readonly Action<string> _log;

        private VaultTask _task;
        private VaultLayer _layer;
        /// <summary>本趟开始时刻（UTC，机器时间）：判断「刚进图」用</summary>
        private DateTime _taskStartedUtc = DateTime.MinValue;
        private int _currentLayer;
        /// <summary>本趟最后到达的区号：1-9 或 X（最终区），只用于临时选门历史</summary>
        private string _zonePosition;
        private static readonly Regex ZoneNumRegex = new Regex(@"第([一二三四五六七八九十]+)区", RegexOptions.Compiled);
        private readonly List<string> _partyIds = new List<string>();
        private string _selfEntityId = "";
        private static readonly Regex PartyIdRegex = new Regex(@"^[0-9A-Fa-f]{8}$", RegexOptions.Compiled);
        private VaultZone _zone;

        // ---------- 同名区域消歧（乌兹奈藏宝运河：普通 / 深层 共用区域名） ----------
        // 游戏里普通与深层的 ChangeMap 都报「乌兹奈藏宝运河」，
        // 只能靠日志里是否出现「深层」字样来区分（老版 Python 就是这么做的）。
        private const int DeepHintWindowSeconds = 180;
        // 刚进图多少秒内出现的「深层」系统消息，可以认定为“这一趟其实在深层”
        // （进深层时区域名不变，但游戏会在进图后十几秒发一条带「深层」的任务/系统消息）
        private const int DeepEntryWindowSeconds = 90;
        private DateTime _deepHintAt = DateTime.MinValue;
        private bool _deepHintFromItem = false;
        private string _lastDeepHintText = "";
        /// <summary>「维护中，暂停收录」提示的节流时间（避免每次换图都刷日志）</summary>
        private DateTime _pausedNoticeAt = DateTime.MinValue;

        // 本层是否已经有一扇门失败（组队时两扇门可能各由一个人开，失败≠整层结束）
        private bool _doorFailSeen;
        private string _doorFailDir;

        // 选门阶段
        private bool _doorWaiting;
        private bool _doorPending;
        private string _pendingDirection;
        private string _glowDirection;
        private string _lastKeyTime;
        private Timer _doorTimer;
        private Timer _resultTimer;
        private Timer _platePreTimer;
        private VaultLayer _platePreTarget;

        // 盘子失败观察期（失败可能被雷/强欲反转，先不下结论）
        private bool _plateFailPending;
        private string _plateFailCode = "";
        private Timer _plateFailTimer;

        // 本层是否还在收集怪物（拿到钥匙后停止）
        private bool _acceptMonsters = true;

        // 门坐标（entityId → PosX）
        private readonly Dictionary<string, double> _coords =
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        // 每条坐标的观测时刻：进图前生成的门口实体不能被「开始记录」清掉（否则第 1 层没方向）
        private readonly Dictionary<string, DateTime> _coordAt =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        // 「宝物库的门」实体（Name 含“门”）的精确坐标：用于按同房间门对定左右
        private readonly Dictionary<string, DoorMark> _doors =
            new Dictionary<string, DoorMark>(StringComparer.OrdinalIgnoreCase);
        // 门是上一层刚开时就生成的，可能要 5 分钟才用到，不能按 180 秒裁掉
        private const int DoorCoordMaxAgeSeconds = 180;

        // 物品去重
        private readonly Dictionary<string, DateTime> _recentItems =
            new Dictionary<string, DateTime>(StringComparer.Ordinal);

        // 战利品口径（任务开始时刷新）
        private bool _lootSoloMode;
        private static HashSet<string> _lootBlacklist = new HashSet<string>(StringComparer.Ordinal);
        private static readonly object _lootBlacklistLock = new object();

        public volatile bool Enabled = true;

        /// <summary>拿到钥匙时触发：本层数据已齐（怪物集合 / 特殊怪 / 物品），可用于推荐</summary>
        public event Action<VaultLayer, string, string> OnLayerReady;   // layer, mapId, mapLabel
        /// <summary>盘子层结果确定时触发（本层怪物 / 物品 / 是否下去 已齐）</summary>
        public event Action<VaultLayer, string, string> OnPlateLayerReady;
        /// <summary>
        /// 盘子提前判断：本层开宝箱（系统金币）/ 拿到物品后合并 0.8s 触发一次（每层每次尝试一次），
        /// 时机在「启动魔法阵 / 操纵潜网巡梦」之前。供推荐模块提前给建议。
        /// </summary>
        public event Action<VaultLayer, string, string> OnPlatePreCheck;

        /// <summary>新任务开始采集时触发（可挂后台刷新推荐数据；回调里不要做耗时操作）</summary>
        public event Action<string, string> OnTaskStarted;              // mapId, mapLabel

        /// <summary>一趟任务上传完成时触发（true=服务端已接收；false=失败或未发送）</summary>
        public event Action<bool> OnUploadCompleted;

        public VaultCollector(VaultUploader uploader, Action<string> log)
        {
            _uploader = uploader;
            _log = log;
        }

        /// <summary>当前是否在记录中（供 UI 显示）</summary>
        public bool IsCollecting
        {
            get { lock (_lock) { return _task != null; } }
        }

        /// <summary>当前地图标识（供 UI 显示）</summary>
        public string CurrentMapId
        {
            get { lock (_lock) { return _task != null ? _task.MapId : ""; } }
        }

        /// <summary>当前层号（供 UI 显示）</summary>
        public int CurrentLayer
        {
            get { lock (_lock) { return _task != null ? _currentLayer : 0; } }
        }

        // ============================================================
        // 入口
        // ============================================================

        public void ProcessLine(string rawLine)
        {
            if (!Enabled || string.IsNullOrEmpty(rawLine)) return;

            Match m;
            try { m = LineRegex.Match(rawLine); }
            catch { return; }
            if (!m.Success) return;

            string timeStr = m.Groups[1].Value;
            string logType = m.Groups[2].Value;
            string payload = m.Groups[3].Value.Trim();

            try
            {
                switch (logType)
                {
                    case "ChatLog": HandleChat(payload, timeStr); break;
                    case "ChangeMap": HandleChangeMap(payload); break;
                    case "PartyList": HandlePartyList(payload); break;
                    case "ChangePrimaryPlayer": HandlePrimaryPlayer(payload); break;
                    case "AddCombatant": HandleAddCombatant(payload); break;
                    case "261": Handle261(payload); break;
                    case "273": Handle273(payload); break;
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("[采集异常] " + ex.Message);
            }
        }

        // ============================================================
        // 同名区域消歧
        // ============================================================

        /// <summary>
        /// 记录「深层」提示：**只记时间戳，不做切换**。
        ///
        /// 为什么不能见到提示就切：
        /// 普通运河里摸到战利品「深层传送魔纹的地图」时，物品名本身就带「深层」，
        /// 但人还在普通层里；真正的换图要等玩家用掉道具后的 ChangeMap。
        /// 旧逻辑在这里直接 EndTask + StartTask，等于把一趟普通砍成
        /// 「普通 4 层 + 假的深层 N 层」，后面的 2 门数据全被算到 3 门的深层头上。
        ///
        /// 现在只记时间，交给 HandleChangeMap 在真的换图时说话。
        /// 必须在 _lock 内调用。
        /// </summary>
        private void RecordDeepHintLocked(string content, bool fromLoot)
        {
            _deepHintAt = DateTime.UtcNow;
            _deepHintFromItem = fromLoot;
            _lastDeepHintText = Shorten(content, 60);

            if (_task == null || _task.MapId != "G10") return;

            // 战利品频道里的「深层」（深层传送魔纹的地图）只能算线索：
            // 拿在手上不代表已经进深层，等真正的换图再说。
            if (fromLoot)
            {
                _log?.Invoke("[采集] 收到「深层」提示（战利品），等下一次同区域换图再判定");
                return;
            }

            // 系统消息 + 刚进图 + 还没有定稿的层 → 这一趟其实就在深层。
            // 进深层时 ChangeMap 报的区域名和普通完全一样，游戏是在进图之后
            // 才发「…深层…」这条消息的（实测 10~30 秒），所以只能在这里补判。
            double age = (DateTime.UtcNow - _taskStartedUtc).TotalSeconds;
            bool young = age <= DeepEntryWindowSeconds;
            bool nothingYet = _task.Layers.Count == 0 && _currentLayer <= 1;

            if (young && nothingYet)
            {
                var deep = VaultMapRegistry.Find("乌兹奈藏宝运河", VaultMapRegistry.DeepHintKeyword);
                if (deep != null && deep.MapId == "G10_DEEP")
                {
                    _zone = deep;
                    _task.MapId = deep.MapId;
                    _task.DoorCount = deep.DoorCount;
                    _log?.Invoke("[采集] 进图后用「深层」提示确认 → 本趟改记为 "
                                 + deep.Label + "（" + deep.MapId + "）");
                    return;
                }
            }

            _log?.Invoke("[采集] 收到「深层」提示（系统消息），等下一次同区域换图再判定");
        }

        // ============================================================
        // 区域 / 任务
        // ============================================================

        private void HandleChangeMap(string payload)
        {
            // 28:1059:区域:副本名:
            var parts = payload.Split(':');
            if (parts.Length < 4) return;
            string zone = parts[3];

            lock (_lock)
            {
                // 同名区域（乌兹奈藏宝运河）需要看最近有没有「深层」提示。
                // 提示只在这次换图上生效一次，随后清掉。
                double hintAge = (DateTime.UtcNow - _deepHintAt).TotalSeconds;
                bool hasDeepHint = hintAge <= DeepHintWindowSeconds;
                string hint = hasDeepHint ? VaultMapRegistry.DeepHintKeyword : null;
                var def = VaultMapRegistry.Find(zone, hint);

                if (VaultMapRegistry.IsAmbiguous(zone))
                {
                    _log?.Invoke("[采集] 区域「" + zone + "」有多个归属，按「" + VaultMapRegistry.HintKeywordsOf(zone)
                                 + "」判定 → " + (def == null ? "未收录" : def.Label + "（" + def.MapId + "）"));
                }

                // 提示词已消费，避免下一趟误判
                _deepHintAt = DateTime.MinValue;
                _lastDeepHintText = "";
                _deepHintFromItem = false;

                if (def == null)
                {
                    // 离开宝物库或未收录区域
                    if (_task != null)
                    {
                        _log?.Invoke("[采集] 离开宝物库（" + zone + "），结束当前记录");
                        EndTaskLocked("leave");
                    }
                    return;
                }

                // 暂停收录的地图（G17 玩法改版）：不建记录、不上传，只提示一次
                if (def.Paused)
                {
                    if (_task != null) EndTaskLocked("leave");
                    if (_pausedNoticeAt == DateTime.MinValue ||
                        (DateTime.UtcNow - _pausedNoticeAt).TotalSeconds > 30)
                    {
                        _pausedNoticeAt = DateTime.UtcNow;
                        _log?.Invoke("[采集] " + def.Label + "（" + def.MapId + "）维护中，暂停收录：本趟不记录、不上传");
                    }
                    return;
                }

                // 盘子和选门都采集；判定规则由注册表内置（不可改）

                // 同区域重复上报：只按区域名判断（乌兹奈藏宝运河 普通/深层 同名，
                // 深层是靠「深层」提示切换的，不能被一次 ChangeMap 又打回普通）。
                // 但「普通 → 深层」本身也是一条同区域 ChangeMap，必须在这里处理，
                // 否则只能靠提示词提前切（那就又会把「摸到深层传送魔纹」误判成进深层）。
                if (_task != null && _task.ZoneName == zone)
                {
                    if (hasDeepHint && _task.MapId == "G10" && def.MapId == "G10_DEEP")
                    {
                        bool nothingYet = _task.Layers.Count == 0 && _currentLayer <= 1;

                        if (nothingYet)
                        {
                            _zone = def;
                            _task.MapId = def.MapId;
                            _task.DoorCount = def.DoorCount;
                            _log?.Invoke("[采集] 同区域换图 + 「深层」提示 → 本趟改记为 "
                                         + def.Label + "（" + def.MapId + "）");
                        }
                        else
                        {
                            _log?.Invoke("[采集] 同区域换图 + 「深层」提示 → 普通段结束，另起一趟："
                                         + def.Label + "（" + def.MapId + "）");
                            EndTaskLocked("deep_split");
                            StartTaskLocked(def);
                        }
                    }
                    return;
                }

                if (_task != null) EndTaskLocked("interrupted");

                StartTaskLocked(def);
            }
        }

        private void StartTaskLocked(VaultZone def)
        {
            CancelTimersLocked();
            ResetDoorFieldsLocked();

            // 新任务清掉上一趟的失败观察期
            _plateFailPending = false;
            _plateFailCode = "";
            CancelPlateFailTimerLocked();

            // 战利品口径：单人模式收全部（去黑名单），队伍模式只收队伍 R 点
            _lootSoloMode = ConfigManager.GetBool("detection.single_player_mode", false);
            ReloadLootBlacklist();

            // 新任务清空物品去重缓存（避免上一趟的同名物品把这一趟吃掉）
            _recentItems.Clear();

            _zone = def;

            // 队伍 ID（8 位十六进制 Entity ID）：优先当前 PartyList，没有队伍列表时用自己
            var partySnapshot = new List<string>(_partyIds);
            if (partySnapshot.Count == 0 && !string.IsNullOrEmpty(_selfEntityId))
                partySnapshot.Add(_selfEntityId);

            _task = new VaultTask
            {
                MapId = def.MapId,
                ZoneName = def.Zone,
                Mode = def.Mode,
                DoorCount = def.DoorCount,
                StartTime = NowIso(),
                PartyIds = partySnapshot
            };
            _currentLayer = def.Mode == "plate" ? 0 : 1;
            _zonePosition = def.Mode == "door" ? "1" : null;

            _layer = new VaultLayer { LayerNum = _currentLayer };
            _taskStartedUtc = DateTime.UtcNow;
            _acceptMonsters = true;
            // 不能整体清空：进图时门口实体往往在 ChangeMap 之前就已经 261 Add 过了，
            // 清掉会让第 1 层的选门方向永远是未知（G17 实测只有 6% 的层有方向）。
            PruneCoordsLocked();
            // 但上一趟残留的门要清掉：同一房间坐标一样，残留会让门位重复计数
            PruneStaleDoorsLocked(120);

            // 盘子玩法：刚进图没有怪、第一次启动魔法阵/潜网巡梦是必成功的「入口层（第0层）」，
            // 这一层不计入统计、不上传、不推建议；真正第 1 层从入口过渡之后开始。
            _log?.Invoke(def.Mode == "plate"
                ? "[采集] 开始记录 " + def.Label + "（" + def.MapId + "，盘子）入口层（第0层，必成功、不计入统计）"
                : "[采集] 开始记录 " + def.Label + "（" + def.MapId + "，"
                  + def.DoorCount + " 门）第 1 层");

            // 通知外部「新一趟开始」：回调必须极轻（只做判断 + 丢线程池）
            var started = OnTaskStarted;
            if (started != null)
            {
                try { started(def.MapId, def.Label); } catch { }
            }
        }

        private void NotifyUploadCompleted(bool ok)
        {
            var h = OnUploadCompleted;
            if (h != null)
            {
                try { h(ok); } catch { }
            }
        }

        private void EndTaskLocked(string reason)
        {
            if (_task == null) return;

            // 这一趟结束了，残留的「深层」提示不能带去下一趟
            _deepHintAt = DateTime.MinValue;
            _lastDeepHintText = "";
            _deepHintFromItem = false;

            // 失败观察期内结束（离开/下底）：这把就是真失败，先落结果
            if (_plateFailPending)
            {
                _plateFailPending = false;
                CancelPlateFailTimerLocked();
                if (_layer != null)
                {
                    _layer.PlateResult = "fail";
                    _layer.PlateRuleId = _zone != null ? _zone.RuleId : "";
                }
                _log?.Invoke("[采集] 第" + _currentLayer + "层盘子失败（观察期内结束，确认失败）");
            }

            // 选门失败的确认窗口内结束（离开 / 下底）：这一层就是真失败，先落结果
            if (_doorFailSeen)
            {
                _doorFailSeen = false;
                if (_layer != null)
                {
                    _layer.DoorChosen = _doorFailDir;
                    _layer.DoorResult = "fail";
                    _layer.DoorGuaranteed = false;
                    _layer.DoorTime = _lastKeyTime;
                }
                _log?.Invoke("[采集] 第" + _currentLayer + "层选门失败（确认窗口内结束，按失败记录）");
            }

            // 入口层（盘子第0层）不入库：没有怪、必成功，统计上没有意义
            if (_layer != null && _layer.LayerNum >= 1)
            {
                _task.Layers.Add(_layer);
            }
            _layer = null;

            _task.EndTime = NowIso();
            _task.EndReason = reason;

            // 选门图：每趟结束记一个最终区号（含 X），只放内存临时历史，分段时清空
            if (_task.Mode == "door" && !string.IsNullOrEmpty(_zonePosition))
                VaultDoorHistory.Append(_task.MapId, _zonePosition);

            var finished = _task;
            _task = null;
            _currentLayer = 0;
            _zonePosition = null;
            _zone = null;
            CancelTimersLocked();
            ResetDoorFieldsLocked();
            PruneCoordsLocked();

            _log?.Invoke("[采集] 结束记录：" + ReasonText(reason) + "，共 " + finished.Layers.Count + " 层");

            // 无有效层的任务不上传（避免脏数据）
            bool hasContent = false;
            foreach (var l in finished.Layers)
            {
                if (!string.IsNullOrEmpty(l.Monster) || l.Monsters.Count > 0 || l.Items.Count > 0 ||
                    l.Specials.Count > 0 || !string.IsNullOrEmpty(l.DoorChosen))
                {
                    hasContent = true;
                    break;
                }
            }
            if (!hasContent)
            {
                _log?.Invoke("[采集] 无有效内容，跳过上传");
                return;
            }

            // 上传开关（关掉时只采集不发送，便于排查）
            if (!ConfigManager.GetBool("vault.upload_enabled", true))
            {
                _log?.Invoke("[采集] 上传已在设置中关闭，本趟数据未发送");
                return;
            }

            // 未明确同意贡献数据 → 绝不上传（双保险，界面与配置都改不动它）
            if (!ConfigManager.GetBool("vault.consent_given", false))
            {
                _log?.Invoke("[采集] 未同意贡献数据，本趟数据未上传");
                return;
            }

            try
            {
                string json = BuildJson(finished);
                var r = _uploader.Upload(json);
                if (r.Ok)
                {
                    _log?.Invoke(r.Duplicate
                        ? "[上传] 服务端已有相同记录（duplicate）"
                        : "[上传] 成功（" + finished.MapId + "，" + finished.Layers.Count + " 层）");
                }
                else
                {
                    _log?.Invoke("[上传] 失败（HTTP " + r.Status + "）：" + Shorten(r.Message, 80)
                                 + "，已加入待上传队列");
                }
                NotifyUploadCompleted(r.Ok);
            }
            catch (Exception ex)
            {
                _log?.Invoke("[上传] 异常：" + ex.Message);
                NotifyUploadCompleted(false);
            }
        }

        private static string ReasonText(string r)
        {
            switch (r)
            {
                case "bottom": return "下底出图";
                case "deep_split": return "进入深层（拆分为两趟）";
                case "finish": return "任务结束";
                case "leave": return "离开宝物库";
                case "interrupted": return "新任务打断";
                default: return r ?? "-";
            }
        }

        // ============================================================
        // 队伍 ID（PartyList / ChangePrimaryPlayer）
        // ============================================================

        /// <summary>
        /// ACT 的 PartyList 行：0B:count:id1:id2:...
        /// 取全部 8 位十六进制 Entity ID；与服务端 party_hash 的输入一致。
        /// </summary>
        private void HandlePartyList(string payload)
        {
            if (string.IsNullOrEmpty(payload)) return;
            var parts = payload.Split(':');
            if (parts.Length < 2) return;
            int count;
            if (!int.TryParse(parts[1], out count)) return;

            var ids = new List<string>();
            for (int i = 2; i < parts.Length && ids.Count < count; i++)
            {
                string id = parts[i].Trim();
                if (PartyIdRegex.IsMatch(id)) ids.Add(id.ToUpperInvariant());
            }
            ids = new List<string>(new HashSet<string>(ids, StringComparer.Ordinal));

            lock (_lock)
            {
                _partyIds.Clear();
                _partyIds.AddRange(ids);
                if (_task != null)
                    _task.PartyIds = new List<string>(ids);
            }
        }

        /// <summary>ACT 的 ChangePrimaryPlayer 行：02:entityId:name；保留自己的 ID 作为单人兜底</summary>
        private void HandlePrimaryPlayer(string payload)
        {
            if (string.IsNullOrEmpty(payload)) return;
            var parts = payload.Split(':');
            if (parts.Length < 2) return;
            string id = parts[1].Trim();
            if (!PartyIdRegex.IsMatch(id)) return;
            id = id.ToUpperInvariant();
            lock (_lock)
            {
                _selfEntityId = id;
                if (_task != null && _task.PartyIds.Count == 0)
                    _task.PartyIds.Add(id);
            }
        }

        // ============================================================
        // 聊天消息
        // ============================================================

        private void HandleChat(string payload, string timeStr)
        {
            var parts = payload.Split(new[] { ':' }, 4);
            if (parts.Length < 3) return;

            string typeCode = parts[1];
            string content = parts.Length > 3 ? parts[3] : "";

            lock (_lock)
            {
                // ---- 同名区域消歧：只记录「深层」提示（不在这里切换，见 RecordDeepHintLocked） ----
                if (!string.IsNullOrEmpty(content) &&
                    content.IndexOf(VaultMapRegistry.DeepHintKeyword, StringComparison.Ordinal) >= 0)
                {
                    bool isLootChannel = typeCode.Equals("0039", StringComparison.OrdinalIgnoreCase)
                                      || typeCode.Equals("083E", StringComparison.OrdinalIgnoreCase);
                    RecordDeepHintLocked(content, isLootChannel);
                }

                if (_task == null) return;

                // 选门图区进度（记录本趟最后到达的区号，供本地临时历史使用）
                UpdateZonePositionLocked(content);

                // ---- 召唤式变动（层级变化）：打标签，供统计「第几层开始变动」 ----
                if (!_layer.Transformed && IsTransformText(content))
                {
                    _layer.Transformed = true;
                    _log?.Invoke("[采集] 第" + _currentLayer + "层出现「变动」（层级变化）");
                }

                // ---- 任务结束 ----
                if (content.IndexOf("最终闸区的封锁解除了", StringComparison.Ordinal) >= 0)
                {
                    EndTaskLocked("bottom");
                    return;
                }
                if (content.IndexOf("任务结束了", StringComparison.Ordinal) >= 0)
                {
                    EndTaskLocked("finish");
                    return;
                }

                // ---- 盘子失败观察期：出现「XXX消失后，发动了上级召唤…」→ 反转成功 ----
                if (_plateFailPending && _task.Mode == "plate" && IsPlateReverseText(content))
                {
                    ReversePlateFailLocked("系统提示：" + Shorten(content, 40));
                    return;
                }

                // ---- 盘子：开宝箱（系统金币）→ 提前判断 ----
                // 时机：拿到本层物品之后、「启动魔法阵 / 操纵潜网巡梦」之前。
                // 真正推送由合并定时器在 0.8s 后统一做，避免物品还没报完就开始查。
                if (_task.Mode == "plate" && content.IndexOf("金币", StringComparison.Ordinal) >= 0 &&
                    GoldRegex.IsMatch(content))
                {
                    SchedulePlatePreCheckLocked();
                }

                // ---- 盘子：开阵（规则内置）----
                // 频道码只作参考：同一句提示在不同版本可能走 0039 / 0839，
                // 死抠频道会让整条链路静默失效（旧版就是这里对不上）。
                if (_task.Mode == "plate" && _zone != null)
                {
                    bool typeMismatch;
                    if (_zone.IsPrepMatch(typeCode, content, out typeMismatch))
                    {
                        if (typeMismatch)
                        {
                            _log?.Invoke("[采集] 开阵提示频道为 " + typeCode + "（配置 " + _zone.PrepType
                                         + "），已按关键词命中处理");
                        }
                        // 失败观察期内又开了一次盘子 → 上一把确认失败
                        if (_plateFailPending) ConfirmPlateFailLocked("失败后重新开阵");
                        if (_layer != null && !_layer.PlateOpened)
                        {
                            _layer.PlateOpened = true;
                            _layer.PlateRuleId = _zone.RuleId;
                            _log?.Invoke("[采集] 第" + _currentLayer + "层开盘子（规则 " + _zone.RuleName + "），等待判定");

                            // 已经开阵：判定马上就来，提前判断不能等 0.8s，尽快推
                            if (!_layer.PlatePreCheckFired) SchedulePlatePreCheckLocked(80);
                        }
                        return;
                    }
                }

                // ---- 拿到钥匙 ----
                if (content.IndexOf("获得了宝物库的钥匙", StringComparison.Ordinal) >= 0)
                {
                    OnKeyObtainedLocked();
                    return;
                }

                // ---- 保送门提示（0839 含左/中/右）----
                // 这只是「哪扇门会发光」，不是玩家选了哪扇；以前在这里直接判整层通过，
                // 会把还没选的层提前记成 success，必须等真实的 273 选门。
                if (typeCode.Equals("0839", StringComparison.OrdinalIgnoreCase))
                {
                    string dir = null;
                    if (content.IndexOf("左侧", StringComparison.Ordinal) >= 0) dir = "左";
                    else if (content.IndexOf("右侧", StringComparison.Ordinal) >= 0) dir = "右";
                    else if (content.IndexOf("中间", StringComparison.Ordinal) >= 0) dir = "中";

                    if (dir != null && _doorWaiting)
                    {
                        _glowDirection = dir;
                        _log?.Invoke("[采集] 第" + _currentLayer + "层发光门：" + dir + "（等真实选门）");
                        return;
                    }
                }

                // ---- 开门结果（08B9）----
                if (typeCode.Equals("08B9", StringComparison.OrdinalIgnoreCase))
                {
                    if (content.IndexOf("打开了通往", StringComparison.Ordinal) >= 0)
                    {
                        if (_doorPending)
                        {
                            CancelResultTimerLocked();
                            FinalizeLayerLocked(_pendingDirection, "success", false);
                        }
                        else if (_doorFailSeen)
                        {
                            // 先失败了一扇，另一扇开了：整层还是成功（方向未知就留空）
                            CancelResultTimerLocked();
                            _doorFailSeen = false;
                            FinalizeLayerLocked(null, "success", false);
                        }
                    }
                    return;
                }

                // ---- 战利品 ----
                // 队伍模式：只认 0039（队伍 ROLL 点获得的贵重品）
                // 单人模式：0039 / 083E 都认，但过滤黑名单里的大批量物品
                if (typeCode.Equals("0039", StringComparison.OrdinalIgnoreCase) ||
                    typeCode.Equals("083E", StringComparison.OrdinalIgnoreCase))
                {
                    HandleLootLocked(content, typeCode, timeStr);
                }
            }
        }

        private void HandleLootLocked(string content, string typeCode, string timeStr)
        {
            bool isPartyLoot = typeCode.Equals("0039", StringComparison.OrdinalIgnoreCase);

            // 队伍模式只收 0039（队伍 R 点贵重品）；单人模式两者都收
            if (!_lootSoloMode && !isPartyLoot) return;

            string item = ExtractItemName(content);
            if (string.IsNullOrEmpty(item)) return;

            // 黑名单：魔晶石 / 之晶簇 / 之水晶 / 之碎晶 这类大批量物品
            if (IsBlacklisted(item))
            {
                _log?.Invoke("[采集] 跳过黑名单物品：" + item);
                return;
            }

            // 去重（同一物品短时间内重复上报）
            DateTime last;
            if (_recentItems.TryGetValue(item, out last) &&
                (DateTime.UtcNow - last).TotalMilliseconds < ItemDedupeMs)
                return;
            _recentItems[item] = DateTime.UtcNow;

            if (_layer == null) return;
            if (_layer.Items.Contains(item)) return;

            _layer.Items.Add(item);
            _log?.Invoke("[采集] 第" + _currentLayer + "层战利品：" + item);

            // 盘子层：物品也是提前判断的输入，合并后一起推
            if (_task != null && _task.Mode == "plate") SchedulePlatePreCheckLocked();
        }

        /// <summary>物品名是否命中黑名单关键词</summary>
        private static bool IsBlacklisted(string item)
        {
            if (string.IsNullOrEmpty(item) || _lootBlacklist.Count == 0) return false;
            foreach (var kw in _lootBlacklist)
            {
                if (kw.Length > 0 && item.IndexOf(kw, StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        /// <summary>从配置读取黑名单关键词（任务开始时刷新）</summary>
        private static void ReloadLootBlacklist()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var s in ConfigManager.GetStringList("vault.loot_blacklist"))
                {
                    if (!string.IsNullOrWhiteSpace(s)) set.Add(s.Trim());
                }
            }
            catch { }

            // 配置缺失时用内置默认（与 ConfigDefaults 保持一致）
            if (set.Count == 0)
            {
                set.Add("魔晶石");
                set.Add("之晶簇");
                set.Add("之水晶");
                set.Add("之碎晶");
            }

            lock (_lootBlacklistLock)
            {
                _lootBlacklist = set;
            }
        }

        private static string ExtractItemName(string content)
        {
            string raw = ExtractItemNameRaw(content);
            return StripCountSuffix(raw);
        }

        /// <summary>去掉「×2」「x12」「＊3」这类数量后缀</summary>
        private static string StripCountSuffix(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            string r = s.Trim();
            // ×N / xN / XN / *N / ＊N，允许前缀空格
            var m = Regex.Match(r, @"[\u00D7\uFF58\uFF38xX*\uFF0A]\s*(\d+)\s*$");
            if (m.Success)
            {
                r = r.Substring(0, m.Index).Trim();
            }
            return r;
        }

        private static string ExtractItemNameRaw(string content)
        {
            // 单人：获得了新的战利品XXX。
            const string selfPrefix = "获得了新的战利品";
            if (content.StartsWith(selfPrefix, StringComparison.Ordinal))
            {
                string s = content.Substring(selfPrefix.Length).Trim().TrimEnd('。', '.');
                return StripIcons(s);
            }

            // 通用：获得了“XXX”×N
            var m = Regex.Match(content, "获得了[\u201C\u201D\u300C\u300D](.+?)[\u201C\u201D\u300C\u300D]");
            if (m.Success) return StripIcons(m.Groups[1].Value.Trim());

            return null;
        }

        private static string StripIcons(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return Regex.Replace(s, @"[\uE000-\uF8FF]", "").Trim();
        }

        // ============================================================
        // 怪物
        // ============================================================

        private void HandleAddCombatant(string payload)
        {
            // 03:实体ID:名称:job:level:ownerId:world:...:HP:...
            //   玩家   : id=1xxxxxxx, job≠00, ownerId=0000, world 有值
            //   怪物   : id=4xxxxxxx, job=00,   ownerId=0000, world=00
            //   召唤兽 : id=4xxxxxxx, job=00,   ownerId≠0000（非零＝有主人）
            var parts = payload.Split(':');
            if (parts.Length < 3) return;

            string entityId = parts[1];
            string name = StripIcons(parts[2]);
            if (string.IsNullOrEmpty(name)) return;

            string ownerId = parts.Length > 5 ? parts[5] : "";
            bool isPet = !string.IsNullOrEmpty(ownerId) && ownerId != "0000";

            lock (_lock)
            {
                if (_task == null || _layer == null) return;

                // 特殊怪：只认怪物（宠物同名也要排除），只进 specials
                bool knownSpecial = !isPet && SpecialMonsters.Contains(name);
                bool wlSpecial = false;
                if (!isPet && !knownSpecial && SpecialNameCheck != null && _zone != null)
                {
                    try { wlSpecial = SpecialNameCheck(_zone.MapId, name); }
                    catch { wlSpecial = false; }
                }
                if (knownSpecial || wlSpecial)
                {
                    int c;
                    _layer.Specials.TryGetValue(name, out c);
                    _layer.Specials[name] = c + 1;
                    _log?.Invoke("[采集] 第" + _currentLayer + "层特殊怪：" + name + "×" + (c + 1)
                                 + (wlSpecial ? "（白名单）" : ""));
                    return;
                }

                // 宠物/召唤兽：直接忽略，绝不能当成怪物
                if (isPet) return;

                // 钥匙到手后不再收集（本层怪物只统计「进层 → 拿钥匙」区间）
                if (!_acceptMonsters) return;

                // 普通怪：NPC（id 以 4 开头），本层出现过的都记（去重）
                if (entityId.Length > 0 && entityId[0] == '4')
                {
                    if (!_layer.Monsters.Contains(name))
                    {
                        _layer.Monsters.Add(name);
                        if (_layer.Monster == null)
                        {
                            _layer.Monster = name;      // 兼容旧字段
                            _layer.MonsterId = entityId;
                        }
                        _log?.Invoke("[采集] 第" + _currentLayer + "层怪物：" + name);
                    }
                }
            }
        }

        // ============================================================
        // 261：门坐标
        // ============================================================

        private void Handle261(string payload)
        {
            var parts = payload.Split(':');
            // 105:Add:实体ID:Key:Value:Key:Value...
            if (parts.Length < 4) return;

            string kind = parts[1];
            string entityId = parts[2];
            if (string.IsNullOrEmpty(entityId)) return;

            // 实体消失 → 立刻回收，避免拿到旧坐标
            if (kind.Equals("Remove", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock)
                {
                    _coords.Remove(entityId);
                    _coordAt.Remove(entityId);
                    _doors.Remove(entityId);
                }
                return;
            }

            if (!kind.Equals("Add", StringComparison.OrdinalIgnoreCase) || parts.Length < 6) return;

            double? posX = null, posY = null, posZ = null;
            string name = "";
            for (int i = 3; i + 1 < parts.Length; i += 2)
            {
                double v;
                switch (parts[i])
                {
                    case "PosX":
                        if (double.TryParse(parts[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) posX = v;
                        break;
                    case "PosY":
                        if (double.TryParse(parts[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) posY = v;
                        break;
                    case "PosZ":
                        if (double.TryParse(parts[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) posZ = v;
                        break;
                    case "Name":
                        name = parts[i + 1];
                        break;
                }
            }
            if (!posX.HasValue) return;

            lock (_lock)
            {
                // 不要求「正在记录」：进图时门口实体往往在 ChangeMap 之前就已经 Add 过了，
                // 那时候还没有 task。丢掉它们会直接导致第 1 层选门方向永远是未知。
                if (_coords.Count > 800) PruneCoordsLocked(true);   // 防御性上限
                _coords[entityId] = posX.Value;
                _coordAt[entityId] = DateTime.UtcNow;

                // 「宝物库的门」是选门交互的真实对象，带精确坐标；
                // G17 第 3/4 区的门不在原点两侧（135/184、-221/-172），固定阈值判不出来，
                // 必须靠同房间两扇门的相对位置来定左右。
                if (!string.IsNullOrEmpty(name) && name.IndexOf("门", StringComparison.Ordinal) >= 0
                    && posY.HasValue && posZ.HasValue)
                {
                    _doors[entityId] = new DoorMark
                    {
                        X = posX.Value,
                        Y = posY.Value,
                        Z = posZ.Value,
                        At = DateTime.UtcNow,
                        Name = name
                    };
                }
            }
        }

        /// <summary>门的坐标（261 Add 里 Name 含「门」的对象）</summary>
        private class DoorMark
        {
            public double X, Y, Z;
            public DateTime At;
            public string Name = "";
        }

        /// <summary>开始新一趟时清掉上一趟残留的门坐标（门只在同一趟内复用）</summary>
        private void PruneStaleDoorsLocked(int maxAgeSeconds)
        {
            if (_doors.Count == 0) return;
            DateTime cutoff = DateTime.UtcNow.AddSeconds(-maxAgeSeconds);
            var stale = new List<string>();
            foreach (var kv in _doors)
            {
                if (kv.Value.At < cutoff) stale.Add(kv.Key);
            }
            foreach (var key in stale) _doors.Remove(key);
        }

        /// <summary>按同房间的门对判定方向：X 最小=左，最大=右，中间=中</summary>
        private string ResolveByDoorPairLocked(string entityId, DoorMark self)
        {
            // 同一房间的「不同 X 位置」——同一扇门在不同趟会被重新生成，
            // 坐标几乎一样；必须先去重，否则上一趟残留的门会把排序挤成 4 条，
            // 中间那条就被判成「中门」（G8 两门图出现中门就是这个原因）。
            var xs = new List<double>();
            foreach (var kv in _doors)
            {
                var d = kv.Value;
                if (Math.Abs(d.Y - self.Y) > 5 || Math.Abs(d.Z - self.Z) > 5) continue;
                if (Math.Abs(d.X - self.X) > 80) continue;

                bool dup = false;
                foreach (var x in xs)
                {
                    if (Math.Abs(x - d.X) <= 1.5) { dup = true; break; }
                }
                if (!dup) xs.Add(d.X);
            }
            if (xs.Count < 2) return null;

            xs.Sort();
            int idx = -1;
            double best = double.MaxValue;
            for (int i = 0; i < xs.Count; i++)
            {
                double dist = Math.Abs(xs[i] - self.X);
                if (dist < best) { best = dist; idx = i; }
            }
            if (idx < 0 || best > 2.0) return null;

            string dir = idx == 0 ? "左" : (idx == xs.Count - 1 ? "右" : "中");
            _log?.Invoke("[采集] 门坐标 X=" + self.X.ToString("0.#", CultureInfo.InvariantCulture)
                         + "（同房间 " + xs.Count + " 个门位："
                         + string.Join(" / ", xs.ConvertAll(x => x.ToString("0.#", CultureInfo.InvariantCulture)).ToArray())
                         + "）→ " + dir);
            return dir;
        }

        /// <summary>
        /// 清掉过期的门坐标。必须保留「最近两分钟内」的条目：
        /// 进图时门口实体是在 ChangeMap 之前 Add 的，整体清空会让第 1 层的方向永远缺失。
        /// </summary>
        private void PruneCoordsLocked(bool force = false)
        {
            DateTime cutoff = DateTime.UtcNow.AddSeconds(-DoorCoordMaxAgeSeconds);
            var stale = new List<string>();
            foreach (var kv in _coordAt)
            {
                if (kv.Value < cutoff) stale.Add(kv.Key);
            }
            foreach (var key in stale)
            {
                _coords.Remove(key);
                _coordAt.Remove(key);
            }
            // 极端情况（实体疯狂刷新）下兜底：仍然超量就整体丢掉重来
            if (force && _coords.Count > 800)
            {
                _coords.Clear();
                _coordAt.Clear();
            }

            // 门单独按 15 分钟回收：它在上一层开局就生成，可能几分钟后才被选
            DateTime doorCutoff = DateTime.UtcNow.AddMinutes(-15);
            if (_doors.Count > 0)
            {
                var staleDoors = new List<string>();
                foreach (var kv in _doors)
                {
                    if (kv.Value.At < doorCutoff) staleDoors.Add(kv.Key);
                }
                foreach (var key in staleDoors) _doors.Remove(key);
            }
        }

        /// <summary>
        /// 解析「打开了通往第N区 / 最终区…」「距第N区被封锁…」「第N区的封锁解除了…」等区进度消息，
        /// 记录本趟最后到达的区号（1-9 或 X）。仅在门地图任务内生效。
        /// </summary>
        private void UpdateZonePositionLocked(string content)
        {
            if (_task == null || _task.Mode != "door" || string.IsNullOrEmpty(content)) return;

            bool isZoneMsg = content.IndexOf("打开了通往", StringComparison.Ordinal) >= 0
                             || content.IndexOf("封锁", StringComparison.Ordinal) >= 0;
            if (!isZoneMsg) return;

            if (content.IndexOf("最终区", StringComparison.Ordinal) >= 0
                || content.IndexOf("最终闸区", StringComparison.Ordinal) >= 0)
            {
                _zonePosition = "X";
                return;
            }

            var m = ZoneNumRegex.Match(content);
            if (!m.Success) return;

            int n = ChineseNumeralToInt(m.Groups[1].Value);
            if (n >= 1 && n <= 9) _zonePosition = n.ToString();
        }

        private static int ChineseNumeralToInt(string s)
        {
            switch (s)
            {
                case "一": return 1;
                case "二": return 2;
                case "三": return 3;
                case "四": return 4;
                case "五": return 5;
                case "六": return 6;
                case "七": return 7;
                case "八": return 8;
                case "九": return 9;
                case "十": return 10;
                default: return 0;
            }
        }

        // ============================================================
        // 273：选门交互
        // ============================================================

        private void Handle273(string payload)
        {
            var parts = payload.Split(':');
            if (parts.Length < 4) return;

            string entityId = parts[1];
            string category = parts[2];

            // 盘子玩法走独立判定
            if (_task != null && _task.Mode == "plate")
            {
                HandlePlateJudge(parts, category);
                return;
            }

            if (!category.Equals("019D", StringComparison.OrdinalIgnoreCase)) return;

            lock (_lock)
            {
                if (_task == null) return;
                if (!_doorWaiting && !_doorPending && !_doorFailSeen) return;
                if (_doorPending) return;   // 已记录，等开门结果（08B9）

                string dir = ResolveDirectionLocked(entityId);

                string code = parts.Length >= 5 ? (parts[3] + ":" + parts[4]) : "";

                // 成功码：100:200 / 40:80（G8、G17 实测都是这两个），以及规则里配置的码
                bool isSuccess = (code == "100:200" || code == "40:80" || code == "100:200:0:0");
                if (!isSuccess && _zone != null && !string.IsNullOrEmpty(_zone.SuccessCodes))
                {
                    foreach (var token in _zone.SuccessCodes.Split(','))
                    {
                        string tk = token.Trim();
                        if (tk.Length > 0 && tk.Equals(code, StringComparison.OrdinalIgnoreCase))
                        {
                            isSuccess = true;
                            break;
                        }
                    }
                }

                if (isSuccess)
                {
                    CancelTimersLocked();
                    _doorWaiting = false;
                    _doorFailSeen = false;
                    _log?.Invoke("[采集] 第" + _currentLayer + "层开门成功（判定码 " + code + "）");
                    FinalizeLayerLocked(dir, "success", false);
                    return;
                }

                // 10:20 = 这一扇门失败。组队时另一扇门可能由队友在开，
                // 所以不能立刻判整层失败，先等另一扇门的结果 / 开门消息。
                if (parts.Length >= 5 && parts[3] == "10" && parts[4] == "20")
                {
                    if (_doorFailSeen)
                    {
                        CancelTimersLocked();
                        _doorWaiting = false;
                        _doorFailSeen = false;
                        _log?.Invoke("[采集] 第" + _currentLayer + "层两扇门都失败（10/20）");
                        FinalizeLayerLocked(_doorFailDir ?? dir, "fail", false);
                        return;
                    }

                    _doorFailSeen = true;
                    _doorFailDir = dir;
                    _doorWaiting = false;
                    CancelTimersLocked();
                    _resultTimer = new Timer(OnResultTimeout, null, DoorFailConfirmMs, Timeout.Infinite);
                    _log?.Invoke("[采集] 第" + _currentLayer + "层一扇门失败（10/20"
                                 + (dir == null ? "" : " · " + dir + "门")
                                 + "），等待另一扇门 / 开门确认（" + (DoorFailConfirmMs / 1000) + " 秒）");
                    return;
                }

                // 其它码（4:8 / 4:4 / 1:2 …）不是开门结果：已有一扇失败时继续等
                if (_doorFailSeen) return;

                CancelTimersLocked();
                _doorWaiting = false;
                _doorPending = true;
                _pendingDirection = dir;
                _resultTimer = new Timer(OnResultTimeout, null, DoorResultTimeoutMs, Timeout.Infinite);

                _log?.Invoke("[采集] 第" + _currentLayer + "层选门："
                             + (dir == null ? "方向未知" : dir + "门")
                             + "（判定码 " + string.Join(":", parts, 3, parts.Length - 3) + "）"
                             + "，等待开门结果（15 秒）");
            }
        }

        // ============================================================
        // 盘子玩法
        // ============================================================

        /// <summary>
        /// 盘子判定：273 的交互类别与码表由注册表内置规则提供。
        ///   parts[0]=111, parts[1]=entityId, parts[2]=category, parts[3]=code
        /// </summary>
        private void HandlePlateJudge(string[] parts, string category)
        {
            var zone = _zone;
            if (zone == null) return;
            if (!category.Equals(zone.JudgeType, StringComparison.OrdinalIgnoreCase)) return;

            string code = parts.Length > 3 ? parts[3] : "";

            lock (_lock)
            {
                if (_task == null || _layer == null) return;
                if (!_layer.PlateOpened) return;        // 没开过盘子，忽略其它交互

                if (zone.IsFailCode(code))
                {
                    // 失败不一定真的失败：摇骰子出雷 / 强欲可能把这一层「反转」继续下去。
                    // 先挂起 30 秒观察，等到「XXX消失后，发动了上级召唤…」再改判成功。
                    if (_plateFailPending) return;          // 同一层的重复失败消息，忽略

                    _plateFailPending = true;
                    _plateFailCode = code;
                    _acceptMonsters = false;                // 观察期内不收怪（失败怪不算本层）
                    CancelPlateFailTimerLocked();
                    _plateFailTimer = new Timer(OnPlateFailTimeout, null, PlateFailWaitMs, Timeout.Infinite);

                    _log?.Invoke("[采集] 第" + _currentLayer + "层盘子失败（" + code
                                 + "），等待 " + (PlateFailWaitMs / 1000) + " 秒确认是否被反转");
                    return;
                }

                if (zone.IsSuccessCode(code))
                {
                    _log?.Invoke("[采集] 第" + _currentLayer + "层盘子成功，下去了（" + code + "）");
                    FinalizePlateLocked(true);
                    return;
                }

                _log?.Invoke("[采集] 第" + _currentLayer + "层盘子判定码未知：" + code + "（规则 " + zone.RuleId + "）");
            }
        }

        /// <summary>
        /// 盘子收尾：成功 → 层号 +1；失败 → 层号不变（同层再次开盘子算新的一次尝试）
        /// </summary>
        /// <summary>
        /// 盘子失败观察期结束：没有被反转 → 确认失败。
        /// </summary>
        private void OnPlateFailTimeout(object state)
        {
            lock (_lock)
            {
                if (!_plateFailPending || _task == null || _layer == null) return;
                _plateFailPending = false;
                CancelPlateFailTimerLocked();
                _log?.Invoke("[采集] 第" + _currentLayer + "层盘子失败（观察期结束，确认失败）");
                FinalizePlateLocked(false);
            }
        }

        private void CancelPlateFailTimerLocked()
        {
            if (_plateFailTimer != null) { try { _plateFailTimer.Dispose(); } catch { } _plateFailTimer = null; }
        }

        /// <summary>
        /// 失败被「反转」的判定：游戏会发「XXX消失后，发动了上级召唤，YYY出现了」这类系统消息。
        /// </summary>
        private static bool IsPlateReverseText(string content)
        {
            if (string.IsNullOrEmpty(content)) return false;
            if (content.IndexOf("召唤", StringComparison.Ordinal) < 0) return false;
            return content.IndexOf("消失后", StringComparison.Ordinal) >= 0
                || content.IndexOf("发动了", StringComparison.Ordinal) >= 0;
        }

        /// <summary>是否「召唤式变动」（层级变化）：G10/G12/G14 盘子有，G18 没有</summary>
        private static bool IsTransformText(string content)
        {
            if (string.IsNullOrEmpty(content)) return false;
            string kw = null;
            try { kw = ConfigManager.GetString("vault.transform_keyword", ""); } catch { }
            if (string.IsNullOrEmpty(kw)) kw = "发动了召唤式变动";
            foreach (var one in kw.Split(','))
            {
                string k = one.Trim();
                if (k.Length > 0 && content.IndexOf(k, StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        /// <summary>失败被反转 → 改判成功并进入下一层。必须在 _lock 内调用。</summary>
        private void ReversePlateFailLocked(string reason)
        {
            if (!_plateFailPending) return;
            _plateFailPending = false;
            CancelPlateFailTimerLocked();
            _log?.Invoke("[采集] 第" + _currentLayer + "层盘子失败后被反转（" + reason + "），按成功继续");
            FinalizePlateLocked(true);
        }

        /// <summary>确认失败（例如失败后又重新开了一次盘子）。必须在 _lock 内调用。</summary>
        private void ConfirmPlateFailLocked(string reason)
        {
            if (!_plateFailPending) return;
            _plateFailPending = false;
            CancelPlateFailTimerLocked();
            _log?.Invoke("[采集] 第" + _currentLayer + "层盘子失败（" + reason + "）");
            FinalizePlateLocked(false);
        }

        private void FinalizePlateLocked(bool success)
        {
            if (_task == null || _layer == null) return;

            _layer.PlateResult = success ? "success" : "fail";
            _layer.PlateRuleId = _zone != null ? _zone.RuleId : "";

            // ---------- 入口层（第0层）：必成功，直接过渡到真正的第1层 ----------
            // 不写库、不触发大盘子事件（也就是不推建议）、不参与上传。
            if (_currentLayer < 1)
            {
                _log?.Invoke("[采集] 入口层（第0层）"
                             + (success ? "必成功" : "结果非成功，仍按入口处理")
                             + " → 进入真正的第 1 层（本层不计入统计）");
                _currentLayer = 1;
                _layer = new VaultLayer { LayerNum = _currentLayer };
                _acceptMonsters = true;
                CancelTimersLocked();
                ResetDoorFieldsLocked();
                return;
            }

            var finished = _layer;
            _task.Layers.Add(finished);
            _layer = null;

            _log?.Invoke("[采集] 第" + _currentLayer + "层记录完成：盘子"
                         + (success ? "成功" : "失败"));

            try
            {
                var h = OnPlateLayerReady;
                if (h != null) h(finished, _task.MapId, _zone != null ? _zone.Label : _task.MapId);
            }
            catch { }

            if (success) _currentLayer++;

            _layer = new VaultLayer { LayerNum = _currentLayer };
            _acceptMonsters = true;
            CancelTimersLocked();
            ResetDoorFieldsLocked();
        }
        /// <summary>方向判定：同房间门对（最可靠）&gt; 保送提示 &gt; 261 坐标阈值</summary>
        private string ResolveDirectionLocked(string entityId)
        {
            // 1) 门实体：按同房间的门对排序（X 最小=左、最大=右、中间=中）
            DoorMark door;
            if (!string.IsNullOrEmpty(entityId) && _doors.TryGetValue(entityId, out door))
            {
                string rel = ResolveByDoorPairLocked(entityId, door);
                if (rel != null) return rel;
                _log?.Invoke("[采集] 门坐标 X=" + door.X.ToString("0.#", CultureInfo.InvariantCulture)
                             + " 但同房间只找到这一扇，改用兜底判定");
            }

            // 2) 保送提示（发光门）
            if (_glowDirection != null) return _glowDirection;

            // 3) 老地图：门就在原点两侧，用固定阈值
            double posX;
            DateTime seenAt;
            if (!string.IsNullOrEmpty(entityId) && _coords.TryGetValue(entityId, out posX))
            {
                bool fresh = !_coordAt.TryGetValue(entityId, out seenAt)
                             || (DateTime.UtcNow - seenAt).TotalSeconds <= DoorCoordMaxAgeSeconds;

                if (fresh)
                {
                    // 带上坐标：出问题时能直接看出是“坐标反了”还是“实体取错了”
                    string x = posX.ToString("0.#", CultureInfo.InvariantCulture);
                    if (posX > 15) { _log?.Invoke("[采集] 门坐标 X=" + x + " → 右"); return "右"; }
                    if (posX < -15) { _log?.Invoke("[采集] 门坐标 X=" + x + " → 左"); return "左"; }
                    if (posX >= -2 && posX <= 2) { _log?.Invoke("[采集] 门坐标 X=" + x + " → 中"); return "中"; }
                    _log?.Invoke("[采集] 门坐标 X=" + x + " 超出预期范围，方向记为未知");
                }
                else
                {
                    _log?.Invoke("[采集] 门坐标已过期（实体 " + Shorten(entityId, 10) + "），方向记为未知");
                }
            }
            else
            {
                _log?.Invoke("[采集] 未找到门坐标（实体 " + Shorten(entityId, 10) + "，缓存 "
                             + _coords.Count + " 条），方向记为未知");
            }

            return null;
        }

        // ============================================================
        // 层推进
        // ============================================================

        private void OnKeyObtainedLocked()
        {
            if (_task == null || _layer == null) return;
            if (_doorWaiting || _doorPending) return;

            CancelTimersLocked();

            _lastKeyTime = NowIso();
            _acceptMonsters = false;   // 钥匙到手，本层怪物收集结束
            _doorWaiting = true;

            // 本层信息齐全 → 通知推荐模块
            try
            {
                var h = OnLayerReady;
                if (h != null && _layer != null)
                {
                    h(_layer, _task.MapId, _zone != null ? _zone.Label : _task.MapId);
                }
            }
            catch { }
            _doorPending = false;
            _pendingDirection = null;
            _glowDirection = null;

            _doorTimer = new Timer(OnDoorWaitTimeout, null, DoorWaitTimeoutMs, Timeout.Infinite);

            _log?.Invoke("[采集] 第" + _currentLayer + "层拿到钥匙，等待选门（60 秒）");
        }

        private void OnDoorWaitTimeout(object state)
        {
            lock (_lock)
            {
                if (!_doorWaiting || _task == null) return;

                // 60 秒没等到 273：不能拿「发光门」顶替玩家选择，按未知结束
                _log?.Invoke("[采集] 第" + _currentLayer + "层等待选门超时");
                FinalizeLayerLocked(null, null, false);
            }
        }

        private void OnResultTimeout(object state)
        {
            lock (_lock)
            {
                if (_task == null) return;

                // 一扇门失败后的确认窗口到期：另一扇门也没开 → 整层失败
                if (_doorFailSeen && !_doorPending)
                {
                    _doorFailSeen = false;
                    _log?.Invoke("[采集] 第" + _currentLayer + "层确认失败（另一扇门没有打开）");
                    FinalizeLayerLocked(_doorFailDir, "fail", false);
                    return;
                }

                if (!_doorPending) return;
                _log?.Invoke("[采集] 第" + _currentLayer + "层开门结果超时，记为未知");
                FinalizeLayerLocked(_pendingDirection, "unknown", false);
            }
        }

        private void FinalizeLayerLocked(string direction, string result, bool guaranteed)
        {
            if (_task == null || _layer == null)
            {
                CancelTimersLocked();
                ResetDoorFieldsLocked();
                return;
            }

            _layer.DoorChosen = direction;
            _layer.DoorResult = guaranteed ? "success" : result;
            _layer.DoorGuaranteed = guaranteed;
            _layer.DoorTime = _lastKeyTime;

            var finishedLayer = _layer;
            _task.Layers.Add(finishedLayer);
            _layer = null;

            _log?.Invoke("[采集] 第" + _currentLayer + "层完成："
                         + (direction == null ? "未选门" : direction + "门")
                         + " / " + ResultText(finishedLayer));

            _currentLayer++;
            _layer = new VaultLayer { LayerNum = _currentLayer };
            _acceptMonsters = true;   // 新的一层重新开始收怪物

            CancelTimersLocked();
            ResetDoorFieldsLocked();
        }

        private static string ResultText(VaultLayer l)
        {
            if (l == null) return "-";
            if (l.DoorGuaranteed) return "保送";
            if (l.DoorResult == "success") return "成功";
            if (l.DoorResult == "fail") return "失败";
            return "未知";
        }

        private void CancelTimersLocked()
        {
            if (_doorTimer != null) { try { _doorTimer.Dispose(); } catch { } _doorTimer = null; }
            if (_resultTimer != null) { try { _resultTimer.Dispose(); } catch { } _resultTimer = null; }
            if (_platePreTimer != null) { try { _platePreTimer.Dispose(); } catch { } _platePreTimer = null; }
            _platePreTarget = null;
        }

        // ============================================================
        // 盘子提前判断
        // ============================================================

        /// <summary>
        /// 调度一次「开宝箱后的提前判断」：每次尝试只会推一条。
        /// 必须在 _lock 内调用。重复事件（多个金币 / 多件物品）只会把定时器顺延。
        /// </summary>
        private void SchedulePlatePreCheckLocked()
        {
            SchedulePlatePreCheckLocked(PlatePreCheckDelayMs);
        }

        /// <summary>
        /// 调度一次「开宝箱后的提前判断」：每次尝试只会推一条。
        /// delayMs 用不同值区分：拿到金币/物品后合并等 0.8s；已开阵但还没判定时尽快（几十毫秒）推。
        /// </summary>
        private void SchedulePlatePreCheckLocked(int delayMs)
        {
            if (_task == null || _task.Mode != "plate") return;
            if (_layer == null) return;
            if (_layer.LayerNum < 1) return;         // 入口层（第0层）不推建议
            if (_layer.PlatePreCheckFired) return;
            if (_layer.PlateResult != null) return;   // 已经出结果 → 提前判断没意义

            _platePreTarget = _layer;
            if (_platePreTimer == null)
                _platePreTimer = new Timer(OnPlatePreCheckTimer, null, delayMs, Timeout.Infinite);
            else
                _platePreTimer.Change(delayMs, Timeout.Infinite);
        }

        private void OnPlatePreCheckTimer(object state)
        {
            try
            {
                VaultLayer layer = null;
                string mapId = null;
                string label = null;

                lock (_lock)
                {
                    var target = _platePreTarget;
                    if (target == null || !ReferenceEquals(target, _layer)) return;
                    if (_task == null || _task.Mode != "plate") return;
                    if (target.PlateResult != null) return;
                    if (target.PlatePreCheckFired) return;

                    target.PlatePreCheckFired = true;
                    layer = target;
                    mapId = _task.MapId;
                    label = _zone != null ? _zone.Label : _task.MapId;
                }

                var h = OnPlatePreCheck;
                if (h != null) h(layer, mapId, label);
            }
            catch { }   // 定时器线程上的任何异常都不能把插件带走
        }

        private void CancelResultTimerLocked()
        {
            if (_resultTimer != null) { try { _resultTimer.Dispose(); } catch { } _resultTimer = null; }
        }

        private void ResetDoorFieldsLocked()
        {
            _lastKeyTime = null;
            _doorWaiting = false;
            _doorPending = false;
            _pendingDirection = null;
            _glowDirection = null;
            _doorFailSeen = false;
            _doorFailDir = null;
        }

        /// <summary>插件卸载时调用</summary>
        public void Shutdown()
        {
            lock (_lock)
            {
                if (_task != null) EndTaskLocked("plugin_unload");
                CancelTimersLocked();
            }
        }

        // ============================================================
        // 构建上传 JSON（schema 2）
        // ============================================================

        private string BuildJson(VaultTask t)
        {
            var layers = new JArray();
            foreach (var l in t.Layers)
            {
                var specials = new JArray();
                foreach (var kv in l.Specials)
                    specials.Add(new JObject { ["name"] = kv.Key, ["count"] = kv.Value });

                var items = new JArray();
                foreach (var it in l.Items) items.Add(it);

                var door = new JObject
                {
                    ["chosen"] = l.DoorChosen == null ? JValue.CreateNull() : new JValue(l.DoorChosen),
                    ["result"] = l.DoorResult == null ? JValue.CreateNull() : new JValue(l.DoorResult),
                    ["guaranteed"] = l.DoorGuaranteed,
                    ["time"] = l.DoorTime == null ? JValue.CreateNull() : new JValue(l.DoorTime)
                };

                JObject plate = null;
                if (l.PlateOpened)
                {
                    plate = new JObject
                    {
                        ["opened"] = true,
                        ["result"] = l.PlateResult == null ? JValue.CreateNull() : new JValue(l.PlateResult),
                        ["rule_id"] = l.PlateRuleId == null ? JValue.CreateNull() : new JValue(l.PlateRuleId)
                    };
                }

                var monsterArr = new JArray();
                foreach (var mn in l.Monsters) monsterArr.Add(mn);

                layers.Add(new JObject
                {
                    ["layer_num"] = l.LayerNum,
                    ["monster"] = l.Monster == null ? JValue.CreateNull() : new JValue(l.Monster),
                    ["monsters"] = monsterArr,
                    ["monster_id"] = l.MonsterId == null ? JValue.CreateNull() : new JValue(l.MonsterId),
                    ["special_monsters"] = specials,
                    ["items"] = items,
                    ["door"] = door,
                    ["plate"] = plate == null ? JValue.CreateNull() : (JToken)plate,
                    ["transform"] = l.Transformed
                });
            }

            string nickname = ConfigManager.GetString("vault.nickname", "");
            if (string.IsNullOrWhiteSpace(nickname)) nickname = "匿名";

            var partyIds = new JArray();
            var sortedPartyIds = new List<string>(t.PartyIds);
            sortedPartyIds.Sort(StringComparer.Ordinal);
            foreach (var pid in sortedPartyIds) partyIds.Add(pid);

            var obj = new JObject
            {
                ["schema"] = 2,
                ["contributor"] = nickname,
                ["map_id"] = t.MapId,
                ["zone_name"] = t.ZoneName,
                ["mode"] = t.Mode,
                ["door_count"] = t.DoorCount,
                ["start_time"] = t.StartTime,
                ["end_time"] = t.EndTime,
                ["end_reason"] = t.EndReason,
                ["client"] = PluginInfo.UserAgent,
                ["party_ids"] = partyIds,
                ["layers"] = layers
            };

            return obj.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static string NowIso()
        {
            return DateTime.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        }

        private static string Shorten(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }
    }
}


