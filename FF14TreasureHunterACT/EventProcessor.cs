// EventProcessor.cs
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FF14TreasureHunterACT
{
    /// <summary>预测等待实例（等待 273 判断行）</summary>
    public class PendingPrediction
    {
        public string RuleId { get; set; }
        public double TriggerTime { get; set; }
    }

    /// <summary>两步规则等待实例（等待第二步条件）</summary>
    public class PendingRuleInstance
    {
        public string RuleName { get; set; }
        public double TriggerTime { get; set; }
    }

    /// <summary>
    /// 事件处理器：解析日志 → 更新状态 → 写数据库 → 触发预测/规则/通知。
    /// 对应 Python 的 event_processor.py
    /// </summary>
    public class EventProcessor
    {
        private readonly Database _db;
        private readonly StateTracker _state;
        private readonly MapConfigManager _mapConfig;
        private readonly RulesManager _rulesManager;
        private readonly PredictionManager _predictionManager;
        private readonly PostNamazuClient _postnamazu;
        private readonly LogParser _parser;
        private readonly Action<string> _logCallback;
        private readonly Action<string> _notifyCallback;

        private string _currentRunLabel;

        // 布尔开关（由 Plugin / MainPanel 修改）
        public volatile bool PredictionEnabled = true;
        public volatile bool AdvancedOutputEnabled = true;
        public volatile bool GlobalActionsEnabled = true;
        public volatile bool MapActionsEnabled = true;

        private readonly List<PendingPrediction> _pendingPredictions = new List<PendingPrediction>();
        private readonly List<PendingRuleInstance> _pendingInstances = new List<PendingRuleInstance>();
        private readonly object _lock = new object();

        // 失败码延迟确认（仅按需延迟的规则，例如门口 019D 的 10:20）：
        // 组队时两扇门各由一个人开，失败码先到、成功码同毫秒随后。
        // 不再依赖 1 秒 tick 轮询：每个失败码单独挂一个一次性定时器（Task.Delay），
        // 成功后取消；到期后切回 UI 线程播报失败。
        private const int DefaultDoorFailConfirmMs = 500;
        private const int MaxFailConfirmMs = 5000;

        private sealed class DeferredFail
        {
            public string RuleId;
            public long Token;
        }

        private readonly Dictionary<string, DeferredFail> _deferredFails = new Dictionary<string, DeferredFail>();
        private long _deferSeq;

        // 预测消息发送队列：单线程顺序发送，避免在 UI/日志线程上同步等 4 秒 HTTP 超时。
        private sealed class OutboundPrediction
        {
            public PredictionRule Rule;
            public string Text;
        }
        private readonly object _sendQueueLock = new object();
        private readonly Queue<OutboundPrediction> _sendQueue = new Queue<OutboundPrediction>();
        private bool _sendWorkerStarted;

        private double _lastTimeoutCheck = 0;

        /// <summary>延迟动作调度器：参数 (延迟毫秒, 回调)。由 Plugin 注入。</summary>
        public Action<int, Action> Scheduler { get; set; }
        /// <summary>把回调切回 UI 线程（由 Plugin 注入；测试环境为空时直接执行）。</summary>
        public Action<Action> PostToUi { get; set; }
        /// <summary>预测结果回调：(type, text)。type: "success" / "fail"</summary>
        public Action<string, string> OnPredictionResult { get; set; }

        public string CurrentRunLabel => _currentRunLabel;

        public EventProcessor(
            Database db,
            StateTracker state,
            MapConfigManager mapConfig,
            RulesManager rulesManager,
            PredictionManager predictionManager,
            PostNamazuClient postnamazu,
            Action<string> logCallback,
            Action<string> notifyCallback = null)
        {
            _db = db;
            _state = state;
            _mapConfig = mapConfig;
            _rulesManager = rulesManager;
            _predictionManager = predictionManager;
            _postnamazu = postnamazu;
            _parser = new LogParser();
            _logCallback = logCallback;
            _notifyCallback = notifyCallback;
            _currentRunLabel = RunLabelManager.Generate();
        }

        // ============================================================
        // 入口
        // ============================================================

        public void ProcessLine(string line)
        {
            ParsedEvent evt;
            try
            {
                evt = _parser.ParseLine(line);
            }
            catch (Exception ex)
            {
                _logCallback?.Invoke($"[解析异常] {ex.Message}");
                return;
            }
            if (evt == null) return;

            try
            {
                HandleEvent(evt);
            }
            catch (Exception ex)
            {
                _logCallback?.Invoke($"[处理异常] {ex.Message}");
            }
        }

        private void HandleEvent(ParsedEvent evt)
        {
            switch (evt.EventType)
            {
                case "loot": HandleLoot(evt); break;
                case "system_gold": HandleSystemGold(evt); break;
                case "map_change": HandleMapChange(evt); break;
                case "map_event": HandleMapEvent(evt); break;
                case "party_list": HandlePartyList(evt); break;
                case "self_update": HandleSelfUpdate(evt); break;
                case "player_info": HandlePlayerInfo(evt); break;
                case "tell_message":
                case "party_message": HandleChatMessage(evt); break;
                case "net_judge": HandleNetJudge(evt); break;
            }

            // 预测与规则（无论何种事件都跑一遍）
            ProcessPredictions(evt);
            ExecuteRules(evt);
        }

        // ============================================================
        // 各类事件处理
        // ============================================================

        private void HandleLoot(ParsedEvent evt)
        {
            string itemName = evt.Data["item_name"].ToString();
            int quantity = Convert.ToInt32(evt.Data["quantity"]);
            bool isOthers = evt.Data.ContainsKey("is_others") && (bool)evt.Data["is_others"];

            // 他人获得 → 跳过
            if (isOthers) return;

            // ========== 单人 / 组队模式过滤 ==========
            // 组队模式：只处理 0039 —— ROLL 点获得
            // 单人模式：只处理 083E —— 直接进背包
            // 避免"老板"同时记录两条（0039 + 083E）造成重复计数
            string lootType = evt.TypeCode ?? "";
            bool singleMode;

            bool autoMode = ConfigManager.GetBool("detection.auto_single_mode", true);
            if (autoMode)
            {
                // 自动模式：队伍人数 > 1 → 组队模式；≤ 1 → 单人模式
                singleMode = _state.Party.Count <= 1;
            }
            else
            {
                singleMode = ConfigManager.GetBool("detection.single_player_mode", false);
            }

            if (singleMode)
            {
                if (lootType != "083E") return;
            }
            else
            {
                if (lootType != "0039") return;
            }


            var match = _mapConfig.GetItemByName(itemName);
            if (match.Item1 == null || match.Item2 == null) return;
            if (!match.Item1.Enabled) return;

            long? vaultId = _state.VaultSm.CurrentVaultSegmentId;
            long eid = _db.LogEvent(evt.Timestamp, "loot", evt.RawLog, null, _currentRunLabel);
            _db.AddLoot(eid, itemName, quantity, _state.CurrentMap, vaultId);

            _logCallback?.Invoke($"[物品] {itemName} ×{quantity}");
        }

        private void HandleSystemGold(ParsedEvent evt)
        {
            double amount = Convert.ToDouble(evt.Data["amount"]);
            _db.LogEvent(evt.Timestamp, "system_gold", evt.RawLog,
                          amount.ToString(), _currentRunLabel);
            _logCallback?.Invoke($"[系统金] {amount:F0}");
        }

        private void HandleMapChange(ParsedEvent evt)
        {
            string mapName = evt.Data["map_name"].ToString();
            _state.UpdateMap(mapName);
            _logCallback?.Invoke($"[地图] {mapName}");
        }

        /// <summary>检测到小队组建的系统消息时，按开关请求自动分段。</summary>
        private void CheckPartyFormationAutoSegment(string content)
        {
            if (string.IsNullOrEmpty(content)) return;
            if (!ConfigManager.GetBool("auto_segment.party_formed_enabled", false)) return;
            if (content.IndexOf("小队队长将跨服小队更改为了服务器内小队", StringComparison.Ordinal) < 0) return;
            _state.PendingAutoSegment = true;
            _logCallback?.Invoke("[分段] 检测到小队组建，将自动分段");
        }

        private void HandleMapEvent(ParsedEvent evt)
        {
            string content = evt.Data["content"].ToString();
            CheckPartyFormationAutoSegment(content);

            // 1. 地图完成关键词（多关键词 OR）
            string mapCompleteKw = ConfigManager.GetString("detection.map_complete_keyword", "");
            if (!string.IsNullOrEmpty(mapCompleteKw) && ContainsAny(content, mapCompleteKw))
            {
                _db.LogEvent(evt.Timestamp, "map_complete", evt.RawLog, null, _currentRunLabel);
                _logCallback?.Invoke("[地图完成]");
                return;
            }

            // 2. 魔纹出现关键词
            string magicSealKw = ConfigManager.GetString("detection.magic_seal_keyword", "");
            if (!string.IsNullOrEmpty(magicSealKw) && ContainsAny(content, magicSealKw))
            {
                _db.LogEvent(evt.Timestamp, "magic_seal", evt.RawLog, null, _currentRunLabel);
                _state.VaultSm.OnMagicSeal(evt.Timestamp);
                _logCallback?.Invoke("[魔纹出现]");
                return;
            }

            // 3. 层级关键词（多关键词 OR，跨地图匹配）
            var m = _mapConfig.MatchLayerContent(content);
            if (m.Map != null && m.Layer != null)
            {
                long? vaultId = _state.VaultSm.CurrentVaultSegmentId;
                long eid = _db.LogEvent(evt.Timestamp, "layer", evt.RawLog,
                                         _state.CurrentMap, _currentRunLabel);
                string displayName = string.IsNullOrEmpty(m.Layer.Nickname)
                    ? m.Layer.Keyword : m.Layer.Nickname;
                _db.AddLayer(eid, displayName, vaultId);
                _logCallback?.Invoke($"[层级] {displayName}");
            }
        }

        private void HandlePartyList(ParsedEvent evt)
        {
            int count = Convert.ToInt32(evt.Data["count"]);
            var ids = evt.Data["member_ids"] as List<string>;
            _state.UpdatePartyFromEvent(ids, count);
            _logCallback?.Invoke($"[队伍] {count} 人");
        }

        private void HandleSelfUpdate(ParsedEvent evt)
        {
            string name = evt.Data["player_name"].ToString();
            string eid = evt.Data["entity_id"].ToString();
            _state.UpdateSelfEntity(eid);

            var saved = _db.GetPlayerState();
            string world = (saved != null ? saved.Value.SelfWorld : "") ?? "";
            _state.UpdateSelf(name, world);
        }

        private void HandlePlayerInfo(ParsedEvent evt)
        {
            string eid = evt.Data["entity_id"].ToString();
            string name = evt.Data["name"].ToString();
            string world = evt.Data["world"].ToString();
            _state.UpdatePlayerInfo(eid, name, world);
        }

        private void HandleChatMessage(ParsedEvent evt)
        {
            string content = evt.Data.ContainsKey("content") ? evt.Data["content"].ToString() : "";
            string entity = evt.Data.ContainsKey("entity") ? evt.Data["entity"].ToString() : "";

            _logCallback?.Invoke($"[消息] {entity}: {content}");

            // 检测到小队组建（跨服小队转为服务器内小队）→ 自动分段
            CheckPartyFormationAutoSegment(content);

            // ---------- 自动分段 ----------
            if (ConfigManager.GetBool("auto_segment.enabled", false))
            {
                string segMsg = ConfigManager.GetString("auto_segment.message_code", "00");
                string segType = ConfigManager.GetString("auto_segment.type_code", "");
                string segKeyword = ConfigManager.GetString("auto_segment.keyword", "");

                bool ok = true;
                if (!string.IsNullOrEmpty(segMsg) && segMsg != evt.MessageCode) ok = false;
                if (ok && !string.IsNullOrEmpty(segType) && segType != evt.TypeCode) ok = false;
                if (ok && !string.IsNullOrEmpty(segKeyword) && !content.Contains(segKeyword)) ok = false;
                if (ok) _state.PendingAutoSegment = true;
            }

            // ---------- 自动发送 ----------
            bool autoTell = ConfigManager.GetBool("auto_send.tell_enabled", false);
            bool autoParty = ConfigManager.GetBool("auto_send.party_enabled", false);
            if (!autoTell && !autoParty) return;

            string tellText = ConfigManager.GetString("auto_send.tell_text", "");
            string partyText = ConfigManager.GetString("auto_send.party_text", "");
            string tellType = GetPureCode(ConfigManager.GetString("auto_send.tell_type", ""));
            string partyType = GetPureCode(ConfigManager.GetString("auto_send.party_type", ""));
            string evType = evt.TypeCode;

            if (autoTell && tellText == content)
            {
                if (string.IsNullOrEmpty(tellType) || tellType == evType)
                    _state.PendingAutoSend = "tell";
            }
            else if (autoParty && partyText == content)
            {
                if (string.IsNullOrEmpty(partyType) || partyType == evType)
                    _state.PendingAutoSend = "party";
            }
        }

        private void HandleNetJudge(ParsedEvent evt)
        {
            // 判断行由 ProcessPredictions 消费；此处只做日志
            _logCallback?.Invoke($"[判断] {evt.Data["category"]}: {evt.Data["params"]}");
        }

        // ============================================================
        // 预测
        // ============================================================

        private void ProcessPredictions(ParsedEvent evt)
        {
            if (_predictionManager == null || !PredictionEnabled) return;

            // ---------- 阶段1：预备（命中前置关键词） ----------
            // 前置提示可能走 0839（系统消息）、0039 / 083E（战利品频道里夹带的提示），
            // 所以这里不能只看 map_event：只要带内容的聊天事件都参与匹配。
            // 频道码只作参考，关键词才是硬条件（各版本频道写法不同，死抠会整条链路静默失效）。
            string prepContent = GetChatContent(evt);
            if (!string.IsNullOrEmpty(prepContent))
            {
                foreach (var rule in _predictionManager.Rules)
                {
                    if (!rule.Enabled) continue;

                    bool alreadyPending;
                    lock (_lock)
                    {
                        alreadyPending = _pendingPredictions.Exists(p => p.RuleId == rule.RuleId);
                    }
                    if (alreadyPending) continue;

                    if (!VaultZone.TypeListMatches(rule.PrepType, evt.TypeCode)) continue;
                    if (!ContainsAny(prepContent, rule.PrepKeywords)) continue;

                    lock (_lock)
                    {
                        _pendingPredictions.Add(new PendingPrediction
                        {
                            RuleId = rule.RuleId,
                            TriggerTime = NowSeconds()
                        });
                    }
                    _logCallback?.Invoke($"[预测] 等待判断: {rule.Name}");
                }
            }

            // ---------- 阶段2：判断（273 行） ----------
            if (evt.EventType == "net_judge")
            {
                string category = evt.Data["category"].ToString();
                string paramsStr = evt.Data["params"].ToString();

                List<PendingPrediction> snapshot;
                lock (_lock)
                {
                    snapshot = new List<PendingPrediction>(_pendingPredictions);
                }

                foreach (var pending in snapshot)
                {
                    var rule = _predictionManager.GetRuleById(pending.RuleId);
                    if (rule == null) { RemovePending(pending.RuleId); continue; }

                    if (!string.IsNullOrEmpty(rule.JudgeType) &&
                        !rule.JudgeType.Equals(category, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var failCodes = ParseCodePatterns(rule.FailCodes);
                    var successCodes = ParseCodePatterns(rule.SuccessCodes);
                    string lowerParams = paramsStr.ToLower();

                    bool failed = false;
                    foreach (var fc in failCodes)
                        if (lowerParams.Contains(fc)) { failed = true; break; }

                    if (failed)
                    {
                        int confirmMs = ResolveFailConfirmMs(rule);
                        if (confirmMs <= 0)
                        {
                            bool taken;
                            lock (_lock) { taken = TakePendingLocked(rule.RuleId); }
                            if (taken) ExecutePredictionAction(rule, "fail");
                        }
                        else
                        {
                            ScheduleDeferredFail(rule, confirmMs);
                        }
                        continue;
                    }

                    // 成功 / 未知 / 忽略：先结束等待并取消挂起的失败，再播报
                    bool taken2;
                    lock (_lock) { taken2 = TakePendingLocked(rule.RuleId); }
                    if (!taken2) continue;

                    if (successCodes.Count > 0)
                    {
                        bool matched = false;
                        foreach (var sc in successCodes)
                            if (lowerParams.Contains(sc)) { matched = true; break; }

                        if (matched)
                        {
                            ExecutePredictionAction(rule, "success");
                        }
                        else
                        {
                            // 成功特征码有值但都没匹配 → 按 unknown_action 处理
                            if (rule.UnknownAction == "send_unknown")
                                QueuePredictionMessage(rule, "/e 未知");
                            // ignore → 什么都不做
                        }
                    }
                    else
                    {
                        // 成功特征码为空 = "通配"：只要失败没匹配就算成功（Python 语义）
                        _logCallback?.Invoke($"[预测] {rule.Name}: 未命中失败码，按成功处理");
                        ExecutePredictionAction(rule, "success");
                    }
                }
            }
        }

        private void ExecutePredictionAction(PredictionRule rule, string result)
        {
            string text = result == "fail" ? rule.FailText : rule.SuccessText;

            if (result == "fail")
            {
                if (rule.FailSend) QueuePredictionMessage(rule, rule.FailText);
            }
            else if (result == "success")
            {
                if (rule.SuccessSend) QueuePredictionMessage(rule, rule.SuccessText);
            }

            // 推送到悬浮窗
            try
            {
                if (OnPredictionResult != null && !string.IsNullOrEmpty(text))
                    OnPredictionResult(result, text);
            }
            catch { }

            NotificationService.Send("预测结果",
                result == "fail" ? rule.FailText : rule.SuccessText, "prediction");
        }

        /// <summary>
        /// 决定一条规则命中失败码后要等多久确认（毫秒）。
        /// 自动模式（fail_confirm_ms &lt; 0）：只有 019D 门口规则（失败码 10:20）等 500ms，
        /// 盘子通用 / G18 等有明确成功码的规则立即判失败。
        /// </summary>
        private static int ResolveFailConfirmMs(PredictionRule rule)
        {
            int ms = rule.FailConfirmMs;
            if (ms < 0)
            {
                bool door = string.Equals(rule.JudgeType, "019D", StringComparison.OrdinalIgnoreCase)
                            && FailCodeIsDoor(rule.FailCodes);
                ms = door ? DefaultDoorFailConfirmMs : 0;
            }
            if (ms > MaxFailConfirmMs) ms = MaxFailConfirmMs;
            return ms;
        }

        private static bool FailCodeIsDoor(string failCodes)
        {
            var list = ParseCodePatterns(failCodes);
            foreach (var p in list)
            {
                if (p == "10:20" || p.StartsWith("10:20:", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>在锁内结束等待并取消挂起的失败确认；返回是否确实有等待中的规则。</summary>
        private bool TakePendingLocked(string ruleId)
        {
            bool existed = _pendingPredictions.RemoveAll(p => p.RuleId == ruleId) > 0;
            _deferredFails.Remove(ruleId);
            return existed;
        }

        /// <summary>挂起一次失败确认（同一规则只挂一个，先到的失败码决定截止时间）。</summary>
        private void ScheduleDeferredFail(PredictionRule rule, int confirmMs)
        {
            long token;
            lock (_lock)
            {
                if (!_pendingPredictions.Exists(p => p.RuleId == rule.RuleId)) return;
                if (_deferredFails.ContainsKey(rule.RuleId)) return;
                token = ++_deferSeq;
                _deferredFails[rule.RuleId] = new DeferredFail { RuleId = rule.RuleId, Token = token };
            }

            string ruleId = rule.RuleId;
            Task.Delay(confirmMs).ContinueWith(_ =>
            {
                try { ResolveDeferredFail(ruleId, token); } catch { }
            }, TaskScheduler.Default);
        }

        /// <summary>一次性定时器到期：这段时间里没有成功判定 → 切回 UI 线程播报失败。</summary>
        private void ResolveDeferredFail(string ruleId, long token)
        {
            PredictionRule rule = null;
            lock (_lock)
            {
                DeferredFail df;
                if (!_deferredFails.TryGetValue(ruleId, out df) || df.Token != token) return;
                _deferredFails.Remove(ruleId);
                _pendingPredictions.RemoveAll(p => p.RuleId == ruleId);
                rule = _predictionManager?.GetRuleById(ruleId);
            }
            if (rule == null) return;

            Action run = () => ExecutePredictionAction(rule, "fail");
            var post = PostToUi;
            if (post != null)
            {
                try { post(run); return; } catch { }
            }
            run();
        }

        /// <summary>把预测消息放入单线程发送队列，立刻返回（不阻塞 UI/日志线程）。</summary>
        private void QueuePredictionMessage(PredictionRule rule, string text)
        {
            if (rule == null || string.IsNullOrEmpty(text)) return;
            bool start = false;
            lock (_sendQueueLock)
            {
                _sendQueue.Enqueue(new OutboundPrediction { Rule = rule, Text = text });
                if (!_sendWorkerStarted)
                {
                    _sendWorkerStarted = true;
                    start = true;
                }
            }
            if (start) Task.Run((Action)DrainSendQueue);
        }

        private void DrainSendQueue()
        {
            while (true)
            {
                OutboundPrediction item;
                lock (_sendQueueLock)
                {
                    if (_sendQueue.Count == 0)
                    {
                        _sendWorkerStarted = false;
                        return;
                    }
                    item = _sendQueue.Dequeue();
                }
                try { SendPredictionMessage(item.Rule, item.Text); } catch { }
            }
        }

        private void SendPredictionMessage(PredictionRule rule, string text)
        {
            // 不再用 Connected 当前置条件（会导致一次失败后永久静默丢弃）。
            // 每次尝试发送；真失败了才降级为本地通知。
            bool ok = false;
            if (_postnamazu != null)
            {
                try { ok = _postnamazu.SendCommand(text); }
                catch { ok = false; }
            }

            if (!ok)
                _notifyCallback?.Invoke($"{rule.Name}: {text}（鲶鱼精发送失败：{_postnamazu?.LastError}）");
        }

        private void RemovePending(string ruleId)
        {
            lock (_lock)
            {
                _pendingPredictions.RemoveAll(p => p.RuleId == ruleId);
                _deferredFails.Remove(ruleId);
            }
        }

        /// <summary>由 Plugin 定时调用（建议每 1 秒）：只负责预测等待超时，失败确认由各自的一次性定时器完成。</summary>
        public void CheckPendingTimeouts()
        {
            double now = NowSeconds();
            if (now - _lastTimeoutCheck < 1.0) return;
            _lastTimeoutCheck = now;

            lock (_lock)
            {
                // 预测超时
                var expiredPred = new List<PendingPrediction>();
                foreach (var p in _pendingPredictions)
                {
                    var r = _predictionManager?.GetRuleById(p.RuleId);
                    double t = r?.Timeout ?? 30;
                    if (now - p.TriggerTime > t) expiredPred.Add(p);
                }
                foreach (var p in expiredPred)
                {
                    var r = _predictionManager?.GetRuleById(p.RuleId);
                    if (r != null) _notifyCallback?.Invoke($"预测规则 '{r.Name}' 等待超时");
                    _deferredFails.Remove(p.RuleId);   // 超时结束等待，挂起的失败确认也一并作废
                    _pendingPredictions.Remove(p);
                }

                // 两步规则超时
                var expiredInst = new List<PendingRuleInstance>();
                foreach (var inst in _pendingInstances)
                {
                    var r = FindRuleByName(inst.RuleName);
                    double t = r?.Timeout ?? 30;
                    if (now - inst.TriggerTime > t) expiredInst.Add(inst);
                }
                foreach (var inst in expiredInst)
                {
                    var r = FindRuleByName(inst.RuleName);
                    // 不检查 Connected：一次失败后永久跳过会让超时提示再也发不出去
                    if (r != null && r.TimeoutSend && _postnamazu != null)
                    {
                        try { _postnamazu.SendCommand("/e " + r.TimeoutText); }
                        catch (Exception ex) { _notifyCallback?.Invoke("[超时提示] 发送失败：" + ex.Message); }
                    }
                    _pendingInstances.Remove(inst);
                }
            }
        }

        // ============================================================
        // 触发器规则
        // ============================================================

        private void ExecuteRules(ParsedEvent evt)
        {
            if (_rulesManager == null) return;

            // 1. 已有等待实例 → 匹配第二步
            List<PendingRuleInstance> toRemove = null;
            lock (_lock)
            {
                foreach (var inst in _pendingInstances)
                {
                    var rule = FindRuleByName(inst.RuleName);
                    if (rule == null)
                    {
                        (toRemove ?? (toRemove = new List<PendingRuleInstance>())).Add(inst);
                        continue;
                    }
                    Match m;
                    if (MatchConditions(evt, rule.SecondConditions, out m))
                    {
                        ExecuteActions(rule, evt, m, 0);
                        (toRemove ?? (toRemove = new List<PendingRuleInstance>())).Add(inst);
                    }
                }
                if (toRemove != null)
                    foreach (var inst in toRemove) _pendingInstances.Remove(inst);
            }

            // 2. 遍历所有启用规则
            foreach (var rule in _rulesManager.GetRules(null, null, true))
            {
                if (rule.Scope == "global" && !GlobalActionsEnabled) continue;
                if (rule.Scope == "map")
                {
                    if (!MapActionsEnabled) continue;
                    var mc = _mapConfig.GetMapByName(rule.MapName);
                    if (mc != null && !mc.Enabled) continue;
                }

                if (rule.TriggerMode == "two_step")
                {
                    bool alreadyPending;
                    lock (_lock)
                    {
                        alreadyPending = _pendingInstances.Exists(x => x.RuleName == rule.Name);
                    }
                    if (alreadyPending) continue;

                    Match m;
                    if (MatchConditions(evt, rule.FirstConditions, out m))
                    {
                        lock (_lock)
                        {
                            _pendingInstances.Add(new PendingRuleInstance
                            {
                                RuleName = rule.Name,
                                TriggerTime = NowSeconds()
                            });
                        }
                    }
                }
                else
                {
                    var cond = new TriggerCondition
                    {
                        MessageCode = rule.MessageCode,
                        TypeCode = rule.TypeCode,
                        Keyword = rule.Keyword,
                        UseRegex = rule.UseRegex
                    };
                    Match m;
                    if (MatchConditions(evt, new List<TriggerCondition> { cond }, out m))
                        ExecuteActions(rule, evt, m, 0);
                }
            }
        }

        private bool MatchConditions(ParsedEvent evt, List<TriggerCondition> conds, out Match match)
        {
            match = null;
            if (conds == null || conds.Count == 0) return false;

            foreach (var c in conds)
            {
                if (!string.IsNullOrEmpty(c.MessageCode) && c.MessageCode != evt.MessageCode)
                    return false;

                if (!string.IsNullOrEmpty(c.TypeCode))
                {
                    if (string.IsNullOrEmpty(evt.TypeCode) ||
                        !c.TypeCode.Equals(evt.TypeCode, StringComparison.OrdinalIgnoreCase))
                        return false;
                }

                if (!string.IsNullOrEmpty(c.Keyword))
                {
                    if (c.UseRegex)
                    {
                        var m = Regex.Match(evt.RawLog, c.Keyword);
                        if (!m.Success) return false;
                        match = m;
                    }
                    else
                    {
                        if (evt.RawLog.IndexOf(c.Keyword, StringComparison.OrdinalIgnoreCase) < 0)
                            return false;
                    }
                }
            }
            return true;
        }

        private void ExecuteActions(TriggerRule rule, ParsedEvent evt, Match match, int index)
        {
            if (index >= rule.Actions.Count) return;

            var action = rule.Actions[index];
            int delay = Math.Max(50, action.DelayMs);

            if (action.ActionType == "record")
            {
                double value = 1;
                if (action.RecordValue == "+")
                {
                    if (match != null && match.Groups.Count > 1)
                        double.TryParse(match.Groups[1].Value, out value);
                }
                else
                {
                    double.TryParse(action.RecordValue, out value);
                }

                long eid = _db.LogEvent(evt.Timestamp, "custom",
                                         "rule: " + rule.Name, rule.MapName, _currentRunLabel);
                string recName = string.IsNullOrEmpty(action.RecordName) ? rule.Name : action.RecordName;
                _db.AddCustomRecord(eid, recName, value);
            }
            else if (action.ActionType == "output")
            {
                string text = action.OutputText ?? "";
                if (!text.StartsWith("/")) text = "/e " + text;
                // 直接尝试发送，不检查 Connected（详见 PostNamazuClient.SendCommand 注释）
                if (_postnamazu != null)
                {
                    try { _postnamazu.SendCommand(text); }
                    catch (Exception ex) { _notifyCallback?.Invoke("[输出] 发送失败：" + ex.Message); }
                }
            }

            if (Scheduler != null)
            {
                Scheduler(delay, () => ExecuteActions(rule, evt, match, index + 1));
            }
            else
            {
                ExecuteActions(rule, evt, match, index + 1);
            }
        }

        private TriggerRule FindRuleByName(string name)
        {
            if (_rulesManager == null) return null;
            foreach (var r in _rulesManager.Rules)
                if (r.Name == name) return r;
            return null;
        }

        // ============================================================
        // 工具
        // ============================================================

        private static bool ContainsAny(string text, string commaSeparated)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(commaSeparated)) return false;
            // 同时支持英文逗号 ',' 和中文逗号 '，'（用户配置里可能两种都用）
            var parts = commaSeparated.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var kw in parts)
            {
                var k = kw.Trim();
                if (!string.IsNullOrEmpty(k) && text.Contains(k)) return true;
            }
            return false;
        }

        /// <summary>取出事件里可用于关键词匹配的聊天正文（没有则返回空）</summary>
        private static string GetChatContent(ParsedEvent evt)
        {
            if (evt == null || evt.Data == null) return "";
            object v;
            if (evt.Data.TryGetValue("content", out v) && v != null)
            {
                string s = v.ToString();
                if (!string.IsNullOrEmpty(s)) return s;
            }
            // 战利品事件：正文只保留了物品名，用物品名兜底（一般不会命中前置关键词）
            if (evt.Data.TryGetValue("item_name", out v) && v != null) return v.ToString();
            return "";
        }

        /// <summary>
        /// 解析预测规则中的"特征码"字段，兼容两种格式：
        ///   格式 A（多独立码）："1a79,1a73,1a76"  → 拆成 3 个独立字符串
        ///   格式 B（位置序列）："10|20"           → 转成 "10:20" 后作为整体匹配
        /// 返回的每一项均已小写，且把 Python 的 '|' 转成 C# 日志的 ':'。
        /// </summary>
        private static List<string> ParseCodePatterns(string s)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(s)) return list;

            // 按逗号分隔 → 得到多个模式
            var rawParts = s.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var p in rawParts)
            {
                var t = p.Trim();
                if (string.IsNullOrEmpty(t)) continue;

                // 把 Python 的管道符换成 C# 日志分隔符
                string normalized = t.Replace("|", ":").Replace(" ", "").ToLower();
                if (!string.IsNullOrEmpty(normalized))
                    list.Add(normalized);
            }
            return list;
        }
        private static string GetPureCode(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            int idx = s.IndexOf('/');
            return (idx >= 0 ? s.Substring(0, idx) : s).Trim();
        }

        private static double NowSeconds()
        {
            return (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }
    }
}

