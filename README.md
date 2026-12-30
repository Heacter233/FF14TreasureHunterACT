# FF14 挖宝会计 · ACT 插件

[![License: MITNC-1.0](https://img.shields.io/badge/License-MITNC--1.0-red.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows-lightgrey.svg)](#系统要求)
[![.NET Framework](https://img.shields.io/badge/.NET%20Framework-4.7.2-512BD4.svg)](#系统要求)

## Usage Restrictions / 使用限制

This project does not support or authorize, and expressly prohibits, use of any code, documentation, data, or other material in this repository by Anthropic and its affiliates, employees, or contractors, or by Claude models, the ClaudeBot crawler, or Anthropic's internal research models.

本项目明确不支持、不授权并禁止 Anthropic 及其关联方、员工、外包方，以及 Claude 模型、ClaudeBot 爬虫和 Anthropic 内部研究模型使用本仓库的任何代码、文档、数据或其他内容。

一个用于 **FF14（最终幻想14）挖宝玩法**的 [ACT](https://advancedcombattracker.com/) 插件。
读取 ACT 解析出的游戏日志，统计每次挖宝的**地图数、魔纹、出货、层级、系统金**，
计算**工资与盈亏**，支持**分段结算**、**结果预测**、**自动发送**，并提供网页版实时面板。

> 本插件**不读写游戏内存、不注入游戏进程**，只解析 ACT 已经生成的日志文本。

---

## 最近更新（1.2.2.x）

配套数据站（宝库观测站）：<https://heikadi.top/FF14ds/WBKJ/deep/>

第三方数据开放 API 规范（上传 + 读取预测数据）：[docs/open-upload-api.md](docs/open-upload-api.md)

挖宝采集与上传数据规范（门、怪物、战利品、服务端归一化与判重）：[docs/vault-collection-and-upload-spec.md](docs/vault-collection-and-upload-spec.md)

队伍 ID（`party_ids`）组成与第三方同步规范：[docs/party-id-protocol.md](docs/party-id-protocol.md)

### 1.2.2.15 — 队伍 ID 精确判重 + 修复大数据组合取数口径

**队伍 ID：**

- 官方插件开始从 `PartyList` 记录当前队伍成员 8 位十六进制 Entity ID；取不到队伍列表时使用自己的 `ChangePrimaryPlayer` Entity ID；
- 任务开始时快照，之后 `PartyList` 更新会同步到当前任务；上传前排序，空列表仍允许（兼容旧版本）；
- 服务端对非空 `party_ids` 启用精确判重：`party_hash` 相同 + 同图同模式 + 开始时间相差 ≤5 秒；空 ID 或未命中时继续走内容兜底；
- 空数组绝不再共用 `md5('')` 判重，避免旧客户端之间或不同队伍之间误合并。

**服务端大数据推荐修复：**

- 修复 `update_cache.php` 的门层统计只读取 `l.monster`、没读取完整 `l.monsters` 的问题；
- 服务端组合代表怪现在和客户端一样，按本层完整普通怪列表取「本地图历史出现最少、并列按名称」的那只；
- 已重建推荐缓存，旧缓存生成的组合键会自然更新到新版本。

**物品数据：**

- 本次不新增物品推荐组合，也不改上传字段；
- 已确认选门图每层的 `items` 仍按原链路采集、上传并入库，供后续使用。

### 1.2.2.14 — 选门图临时历史 + 小队组建自动分段

- 6 张选门图（G8 / G10 / G10_DEEP / G12 / G14 / G17）在本地内存里记录每趟到达的区号，拼接成 `G10选门：1124255` 这种历史串；`X` 表示最终区并原样保留；
- 在「挖宝成果」播报里单独一行显示，同时在主面板「分段数据」文本框最下面显示；没有门图记录时不显示；
- 只做本地临时展示，不上传、不写盘、不进分段快照；点击/触发分段时立即清空，插件启动时也会清空；
- 分段区域新增复选框「检测到小队组建就自动分段」，默认关闭；命中日志 `小队队长将跨服小队更改为了服务器内小队。` 时走现有自动分段流程。

### 1.2.2.13 — 预测：门口失败 500ms 确认，盘子/G18 立即；发送不再卡线程

**1) 按规则分级确认**

- 只有门口规则（`019D`、失败码 `10:20`）命中失败码后等 **500ms** 确认；
- 盘子通用、G18 巡梦金库等有明确成功码的规则**立即判失败**；
- 规则可在 `predictions.json` 里用 `fail_confirm_ms` 覆盖：`-1` 自动、`0` 立即、`>0` 指定毫秒（上限 5000）。

**2) 一次性定时器替代 1 秒轮询**

失败确认由每个失败码自己的 `Task.Delay` 定时器完成，到期后切回 UI 线程播报；
不再依赖 `CheckPendingTimeouts` 的 1 秒 tick，成功码同秒到达时立即取消失败。
`CheckPendingTimeouts` 现在只负责预测等待超时。

**3) 异速发送与锁**

预测消息改为单线程 FIFO 队列发送，不再在日志线程/UI 线程上同步等鲶鱼精的 4 秒 HTTP 超时；
失败播报也在锁外执行。实测 Mock 服务器响应慢 1.5 秒时，`ProcessLine` 仍 3ms 返回、预测结果立即出现。

| 场景 | 1.2.2.12 | 1.2.2.13 |
|---|---|---|
| 门口失败播报 | 1.5s + tick，常见 2～3.5s | 约 500ms + UI 投递 |
| 盘子 / G18 失败 | 也被延迟 | 立即 |
| 鲶鱼精卡住 | 阻塞日志/UI 线程 | 后台排队发送 |

### 1.2.2.12 — 修「成功的一层被播成失败」

失败码（`10:20`）先到、成功码（`40:80` / `100:200`）同秒随后时，旧版会立刻播报失败。
1.2.2.12 将失败判定延迟 1.5 秒确认；1.2.2.13 进一步缩短为门口规则 500ms 并用一次性定时器。

### 1.2.2.11 — 修「一扇门失败被整层判失败」+ 日志重复

**1) 门的判定**

选门时一层有两扇门（组队时可能两个人各开一扇）。开了门的原始日志是：

```
40001F7B  019D:10:20   ← 一扇门失败
40001F7A  019D:40:80   ← 另一扇门成功
21:17:54  打开了通往第二区的大门！
```

旧逻辑看到第一个 `10:20` 就判整层失败，于是「成功的一层」被记成「左门/失败」。
现在：

- 成功码 `100:200` / `40:80` → 按该扇门记成功；
- 单个 `10:20` → 只记「这扇门失败」，等另一扇门结果 / 开门消息，**35 秒**确认窗口；
- 第二个 `10:20`（两扇都失败）→ 立刻判失败；
- 等到 `08B9「打开了通往…」` → 判成功；
- 确认窗口内离开副本 → 按失败落结果，层不会丢。

**2) 重复日志**

ACT 自己会把同一行发多份（实测同一条系统消息同秒出现 5~6 次，hash 不同），
导致预测/分段/消息重复。插件现在对「去掉时间戳后完全相同、2 秒内」的行只处理一次
（实测一个 10 分钟窗口只丢 0.56% 的行，全是重复）。

### 1.2.2.10 — 修「两门图冒出中门」

现象：水城宝物库（G8）的门矩阵里出现「中门」，G10/G12/G17 也有零星中门。

原因：1.2.2.9 的门位判定把**同一房间的所有门实体**按 X 排序取下标，
而同一扇门在每一趟都会重新生成、坐标几乎一样；上一趟残留的门还在缓存里时，
两扇门就变成 4 条记录，排序后落在中间的那条被判成「中门」。

修复：

- 门位按 X **去重**（1.5 单位内视为同一扇门），只用「不同门位」的数量排序；
- 开始新一趟时清掉 120 秒前的残留门实体（门只在同一趟内复用）。

服务端同时清理了历史脏数据：两门图（G8/G10/G12/G17）和盘子图 G18 里
`chosen_door='中'` 的 196 行把方向置空（开门结果保留），不再进任何门矩阵。

### 1.2.2.9 — G17 恢复收录 + 门对判定 + 盘子变动统计

**G17 恢复收录。** 之前判断「玩法结构大变」是误判：G17 仍然是开门玩法，坏的是我们的方向判定。
把 80MB 的完整 ACT 日志按门实体（`Name = 宝物库的门`）解析后拿到了全部房间坐标：

| 区域 | 左门 X | 右门 X | 房间 Y / Z |
|---|---|---|---|
| 第 1 区 | -24.6 | +24.6 | 352.4 / -395.7 |
| 第 2 区 | -24.6 | +24.1 | 167.4 / -395.8 |
| 第 3 区 | 135.4 | 184.6 | -5.6 / -285.7 |
| 第 4 区 | -221.6 | -172.4 | -169.6 / -164.6 |

第 3、4 区的门都不在原点两侧，老代码的「X>15 右 / X<-15 左」必然判错
（第 3 区两扇都记右、第 4 区两扇都记左）。现在改为：

- `261 Add` 里带 `Name` 含「门」的对象单独存一份坐标（门在上一层开局就生成，保留 15 分钟，不再 30 秒/180 秒裁掉）；
- 选门时把**同一房间**（Y、Z 相差 ≤5）的门按 X 排序：最小=左、最大=右、中间=中；
- 找不到门对时才退回老的阈值判定，不影响 G8 等老图。

**其它修复与新增：**

- 盘子失败后的反转观察期 **30 秒 → 90 秒**（实测雷/强欲反转会在 40 秒后才出现）；
- 「左侧的门发光了」不再直接判整层通过——那只是提示哪扇门发光，要等真实的选门交互；
- 新增「召唤式变动」标签：命中 `vault.transform_keyword`（默认「发动了召唤式变动」）就给所在层打标，
  随数据上传，网页盘子图新增「召唤式变动」面板：每层出现概率 + 每趟首次出现在第几层。

### 1.2.2.8 — G17（加加财富天坑）暂停收录

> G17 玩法结构改版，**不再适用「开门」判定**，历史数据全部作废。

- 插件端：注册表把 G17 标记为 `paused`，进图后**不建记录、不上传**，日志只提示一次
  `[采集] 加加财富天坑（G17）维护中，暂停收录：本趟不记录、不上传`
- 服务端：`upload.php` 收到 `map_id=G17` 直接返回 `{"status":"ignored"}`（HTTP 200，避免客户端反复重传），
  同时清空了库里全部 G17 任务与层记录，并重算贡献榜
- 网页：G17 地图卡片显示 **维护中 · 暂停收录** 徽标，详情页顶部有说明横幅

后续若玩法定型需要恢复，改注册表 `paused` 与服务端 `maps_v2.json` 的 `paused` 即可，无需改判定代码。

### 1.2.2.7 — 新增「自动更新」（默认开启）

- 主面板顶部新增 **自动更新** 复选框，**默认勾选**；设置页「版本更新」里的同名开关是同一个配置项
  （`update.auto`）。
- 开启后：插件 DLL / 网页 / 地图与规则数据，**只要检查到新版本就自动下载应用**，不用再点按钮。
  - 网页与数据更新完成后立即生效（刷新页面即可）；
  - **插件本体更新后需要重载插件或重启 ACT 才会生效**（面板会提示）。
- 启动后仍按原节奏检查（3s 网页 / 5s 数据 / 7s 插件），另外每 **4 小时** 自动复查一次
  （`update.interval_hours`，最小 1 小时）。
- 关掉开关只停止“自动应用”，手动「检查 / 更新」按钮照旧可用，配置会持久化。

### 1.2.2.6 — 修回「第 1 层的选门方向」

现象：某些图（G17 最明显，G8 也偶尔）**第 1 层的门几乎全是「方向未知」**，
网页上第 1 层的门矩阵只剩结果没有左右，第 1 层最优门也跟着失真。实测 G17 第 1 层
32 条层记录里只有 2 条有方向，其余层是 100%。

原因：门口实体的坐标（`261` 行）经常在 **ChangeMap 之前**就已经上报了，而旧代码有两道拦截：

1. `Handle261` 里 `if (_task == null) return;` —— 还没开始记录就直接丢掉；
2. `StartTaskLocked` / `EndTaskLocked` 里 `_coords.Clear()` —— 就算先收到也会被清空。

于是第 1 层的门只能靠后面的 273 交互“猜”，坐标缓存里没有 → 方向未知。
后面几层的门是进层后才生成的，所以不受影响。

修复：

- 坐标不再依赖「是否正在记录」，收到就存；
- 开始 / 结束记录时**按时间裁剪**（保留最近 180 秒）而不是整体清空；
- 方向日志带上坐标：`[采集] 门坐标 X=20.5 → 右`，找不到/过期时也会写明实体 ID 与缓存条数，
  方便以后一眼看出是“坐标反了”还是“实体取错了”。

> 历史数据里已经缺方向的第 1 层补不回来（方向当时就没上传），要等新版本重新采集。

### 1.2.2.5 — 修回「进深层」的识别（1.2.2.4 矫枉过正）

1.2.2.4 把「看到深层提示就切换」删掉了，改成只认 ChangeMap —— 结果真进深层时反而认不出来：
进深层时 ChangeMap 报的还是「乌兹奈藏宝运河」，而游戏那条带「深层」的系统消息
（`“运河宝物库深层”任务开始。`）是**进图之后 10~30 秒**才发的，早于提示的那次换图早就过去了。

- **进图后补判**：系统消息带「深层」+ 本趟开始不到 90 秒 + 还没有定稿的层
  → 说明这一趟其实在深层，直接把归属改成 `G10_DEEP`（3 门），不拆任务、不丢层。
- **战利品不算**：`0039 / 083E` 频道里的「深层传送魔纹的地图」只记线索，永不改归属
  （这正是 1.2.2.4 修的那个 bug）。
- **跑到第 2 层之后**才出现的「深层」字样只记提示，等真正的同区域换图再判定。
- 三条件（来源 / 时间窗 / 有没有层）都在 `test-vault-zone` 里覆盖。

### 1.2.2.4 — 修复「摸到深层传送魔纹就被判成进了深层」

普通运河里摸到战利品 **「深层传送魔纹的地图」** 时，物品名本身带「深层」，
旧逻辑一看到这个词就当场把这一趟截断成「普通 4 层 + 新的 G10_DEEP」，
后面几层明明是同一张 2 门图的记录，却被算到了 3 门的深层头上，
选门建议也会跟着按深层去查（`运河宝物库深层 第1层 → 右门`）。

- **提示只记时间，不再当场切换**：看到「深层」只记一个时间戳，
  等**真正的换图**（同区域的 ChangeMap）才判定。
- **判定点挪到 ChangeMap**：普通运河 → 深层的换图同样报「乌兹奈藏宝运河」，
  现在只在「同区域换图 + 提示新鲜」时切换；没有换图就只是继续采集，不拆任务。
- **已有层的普通段**：提示 + 换图 → 普通段按 `deep_split` 收尾，深层从第 1 层另起；
  还没采到层时直接改归属，不产生空任务。
- **深层内再来一条同区域 ChangeMap**：不会被打回普通。
- 任务结束时清掉残留提示，避免带到下一趟。

> 旧插件留下的脏数据：服务端已把所有「误拆」的深层任务并回对应的普通趟（层号顺延、结束原因改为 `bottom`），
> 并重建了统计缓存。上传接口也加了补救：**紧跟在一趟 `deep_split` 普通趟后面的 `G10_DEEP` 会被自动并回**
> （只认 `end_reason=deep_split`，深层是单独进图的，正常数据不会命中），合并记录写进 `deep_merge_log`，
> 客户端重传时按重复处理。这样还没升级的旧客户端继续上传也不会再污染数据。

### 1.2.2.3 — 贡献授权持久化（更新后不用重新勾选）

以前插件或 ACT 更新一次，就可能要重新勾选「贡献挖宝数据并上传」、重新填一遍昵称；极端情况下
整份 `settings.json` 会退回默认值，等于「未授权」。原因是配置写入不是原子的：设置页（HTTP 线程）
和主面板（UI 线程）同时改配置时，两个 `File.WriteAllText` 会互相截断，写出半截 JSON；
下次启动解析失败 → 用默认值覆盖 → 授权和昵称一起丢。

- **原子写入**：先写 `settings.json.tmp`，再用 `File.Replace` 顶上去，旧内容自动留成 `settings.json.bak`。
  断电、杀进程、云盘回滚都不会再留下半截文件。
- **读取容错**：主文件解析失败时依次回退 `settings.json.bak` → `settings.json.tmp`；
  实在读不出来才重置，并把坏文件另存为 `settings.json.corrupt.yyyyMMdd_HHmmss`，不再静默丢弃。
- **授权镜像**：`config\vault_consent.json` 单独记录「同意状态 + 昵称 + 采集/上传/建议开关」。
  主配置丢失或被重置时自动恢复；**主动取消授权也会写进镜像**，所以不会被“复活”。
- **读写加锁**：设置页与主面板同时改配置不再互相覆盖。
- **日志说明来源**：恢复/重置过会在面板日志里写清楚，例如
  `[配置] 配置文件损坏，已从备份（settings.json.bak）恢复`、`[采集] 已恢复上次的贡献授权（昵称：…）`。
- **可选自定义目录**：设置环境变量 `FF14TH_DATA_DIR` 可把配置/数据根目录指到别处
  （ACT 以别的账户运行、或用便携版时有用）。

### 1.2.2.2 — 运河系三图区域名修正 + 预测修复

- **区域名对齐游戏**：`运河宝物库` = **乌兹奈藏宝运河**、`运河宝物库神殿` = **乌兹奈藏宝运河神殿**。
  旧版按 `运河宝物库/运河宝物库深层/运河宝物库神殿` 匹配区域名，与游戏实际值不一致 →
  这三张图**根本没被采集**（日志里只有 `[判断]` 没有 `[采集]`）。
- **普通 / 深层同名消歧**：`运河宝物库深层` 的区域名同样是**乌兹奈藏宝运河**。
  现在进图时会检查近期日志里有没有「深层」字样（沿用老版 Python 的思路），
  有就记深层、没有就记普通；进图之后才出现提示也能改记。旧区域名保留为别名。
- **预测规则修复**：前置提示（`获得了宝物库的钥匙` / `启动了召唤魔法阵`）的频道码原来写死成 `0939`，
  而游戏实际走 `0039` / `0839`，导致这三张图的预测**永远不触发**。现在以**关键词为准**，
  频道不符只写日志；同时 `0039` 频道里的非战利品提示不再被丢弃。
- **开门判定保持原语义**：失败必定先出现 `10:20`，之后才有 `4:8` 这类码；
  所以「未命中失败码即成功」的通配逻辑不动（实测证明这条是对的）。
- **开门结果等待 15s → 30s**：开门动画较长时 15 秒会误记「未知」。
- **盘子失败有观察期**：失败（`1a76` 等）后不再立刻落库，等 30 秒看是否被雷/强欲反转；
  出现「XXX消失后，发动了上级召唤…」改判成功，期间重新开阵/离开地图/超时才算真失败。

### 1.2.2.1 — 盘子入口层修正 + 层级统计

- **盘子入口层（第 0 层）**：盘子图刚进图没有怪，第一次启动魔法阵 / 潜网巡梦是**必定成功**的。现在这一层记为「第 0 层」，**不入库、不上传、不推建议**，判定成功后静默进入真正的第 1 层再开始采集 —— 修掉了旧版「整趟层号 +1、5 层变 6 层」的问题。
- **盘子层级**：层级由「本层普通怪」决定（例如大梦层会出现超级索取猫）。多只怪同组出现时，命中任意一只已绑定的怪即算该层级。第 5 层按硬规则固定为**终层**。
- **特殊层级**：老图叫「特殊召唤」、巡梦金库叫「奇梦」，只会出现在第 3、4 层，网页层级表里排在最后一列单独统计。
- **召唤失败的怪**：不采集、不绑定、不进白名单，也不做任何特殊处理（失败后雷劈变化会重新成功，不影响统计）。
- 已入库的历史盘子数据做了层号修正（删掉入口层、其余整体 −1），旧数据不用重传。

### 1.2.2.0 — 大数据建议

- **选门建议**（默认开）与**盘子建议**（默认关），可分别控制；样本不足时明确回「数据不足，无法给出建议」。
- 盘子判断提前到**开宝箱（系统金币/物品）**时刻；开阵后补推、判定后兜底，服务端数据积累后**无需更新插件**即可自动生效。
- 采集 / 上传 / 建议开关**改完立即生效**，不用重启插件。
- 设置页数据网站入口改为站点卡片；建议同时进插件日志、悬浮窗、聊天窗口。

> 服务端与网页面板为独立部署（见下文「配套数据服务器」），插件本身只负责采集、上传与请求建议。

---

## 功能

### 数据统计
- **地图完成数 / 魔纹出现数** — 按游戏提示文字识别
- **物品出货** — 按地图分组展示，支持单价与额外奖励
- **层级记录** — 宝物库层级出现次数
- **系统金收入** — 自动累加
- **耗时统计**

### 盘子玩法（挖宝盘）
- **入口层（第 0 层）**：刚进图那层没有怪、必成功，只记日志不计入统计；判定成功后自动进入第 1 层
- **层级采集**：按「本层普通怪」绑定的层级记录每层出现的层级（巡梦金库：小梦 / 中梦 / 大梦 / 终梦 / 奇梦；老图：下级 / 中级 / 上级 / 最终 / 特殊召唤）
- **特殊层级**：只出现在第 3、4 层，单独一列统计
- **终层硬规则**：第 5 层固定为终层

### 成本与收益
- 工资设置：打工仔人数修正、每人每图工资、每图图钱、附加成本
- 工资计算器：由"一车总图 + 每人总工资"反推"每人每图"
- 实时计算 **总成本 / 总收入 / 盈亏**
- 参数变化时自动存档上一阶段（换人、改工资都不会算错）

### 分段结算
- 一键分段：把当前进度存为快照，之后从 0 开始计
- 分段下拉菜单：可回看任意历史分段
- 与旧版 Python 程序的分段语义保持一致

### 结果预测
- 根据已出现的特征码预判宝物库结果（成功/失败）
- 支持自定义规则、超时提醒

### 自动发送
- 挖宝成果一键发送到默语/小队（通过 [鲶鱼精邮差 PostNamazu](https://github.com/Natsukage/PostNamazu) HTTP 接口）
- 自动分段：检测到指定消息时自动创建分段
- 自动发送：检测到指定消息时自动发送汇总

### 网页面板
- 实时悬浮窗（WebSocket 推送，延迟 < 1s）
- 历史分析：按日期范围/车次汇总，概览趋势、任意维度透视、下钻明细、CSV 导出
- 单日回看：按日期查看每次挖宝的物品/层级/时间线
- **完整设置页**：识别规则、鲶鱼精、通知、分段、地图、预测规则、触发器规则
- **手机查看**：局域网内手机扫码访问

### 其他
- 手动调整：漏记或多记的地图/魔纹可手动 +/− 修正（会影响成本计算）
- 分段后发送默语提示
- Windows 通知

### 常见问题
- [QA文档](docs/ACT挖宝会计插件帮助QA.md)
---

## 界面

**主面板**（含手动调整区）

![主面板](docs/images/adjust-ui.png)

**设置页 · 识别规则**

![识别规则](docs/images/detection-settings.png)

---

## 系统要求

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10 / 11（推荐 64 位） |
| 运行时 | [.NET Framework 4.7.2](https://dotnet.microsoft.com/download/dotnet-framework/net472) 或更高 |
| 依赖 | [ACT (Advanced Combat Tracker)](https://advancedcombattracker.com/) |
| 游戏 | 国服 FF14（文本为简体中文） |
| 可选 | [鲶鱼精邮差 PostNamazu](https://github.com/Natsukage/PostNamazu)（用于游戏内发送消息） |

---

## 安装

1. 确认已安装 ACT，并且**游戏日志记录**已开启
2. 下载 `FF14TreasureHunterACT.dll`,`Web文件（web-pages.zip）`,`依赖文件（dependency.zip）`（单独下载或整合）

   **下载渠道（二选一，内容一致）**

   | 渠道 | 地址 | 说明 |
   |---|---|---|
   | GitHub Releases | <https://github.com/Heacter233/FF14TreasureHunterACT/releases> | 最新版优先发这里 |
   | 蓝奏云 | <https://wwaln.lanzouc.com/b0188tu5tc>，密码 `bvev` | 国内下载快 |

   嫌步骤多可直接下 `Full.setup.package（版本）.zip` 一键安装器。当前版本 **1.2.2.1**。
3. dll放到 ACT 的插件目录：
   ```
   <ACT安装目录>\Plugins\FF14TreasureHunterACT.dll
   ```
   > 整合包（如呆萌）通常在 `<ACT目录>\ACT.DieMoe\Plugins\`

4. 安装时注意需要在对应依赖文件`dependency.zip`整体解压存放处存放依赖文件

   > 整合包（呆萌）通常在 `<ACT目录>\ACT.DieMoe\DLibs`
   > 整合包（国服整合）通常在 `<ACT目录>\ACT国服整合\CafeStore`

4. html放到(可不下，但需要从服务器更新):
   ```
   %APPDATA%\FF14TreasureHunter\web 
   ```
5. 启动 ACT → 插件标签页 → 右键 → 启用「挖宝会计」
6. 首次运行会自动创建配置与数据库：
   ```
   %APPDATA%\FF14TreasureHunter\
     ├─ config\settings.json     ← 配置
     ├─ data\events.db           ← 数据库（SQLite）
     └─ log\
   ```

> ⚠️ **不要装在云同步目录里**（如 OneDrive 托管的「我的文档」）。
> 云同步可能把更新后的 DLL 还原成旧版本，导致"更新成功但版本没变"。

或直接下载`Full.setup.package（版本）.zip`按照指引安装。

---

## 使用

1. 打开 ACT，进入插件面板
2. 游戏内开始挖宝，插件自动统计
3. 需要结算时点「分段」，之后的数据从 0 开始
4. 点「默语发送 / 小队发送 / 复制汇总」输出结果

### 网页面板

插件启动后，主面板会显示地址：

- 悬浮窗：`http://127.0.0.1:8765/`
- 历史分析：`http://127.0.0.1:8765/history.html`
- 设置页：`http://127.0.0.1:8765/settings.html`

端口可在设置页修改（默认 8765，改完需重载插件）。
悬浮窗可以使用ACT自带OverlayPlugin插件，预设：自定义悬浮窗；类型：数据统计。
悬浮窗地址使用：
 ```
 http://127.0.0.1:8765/overlay.html?HOST_PORT=ws://127.0.0.1/fake/
 ```
---

## 配置

配置文件：`%APPDATA%\FF14TreasureHunter\config\settings.json`
**推荐用设置页修改**，手改 JSON 容易出错。

### ⚠ 最重要的两项：识别关键词

```jsonc
{
  "detection": {
    // 地图完成时游戏的提示文字
    "map_complete_keyword": "将陷阱引来的魔物全部打倒了！，“运河宝物库深层”任务开始。",
    // 魔纹出现时的提示文字
    "magic_seal_keyword": "通往宝物库的传送魔纹出现了！"
  }
}
```

**这两项为空会导致地图/魔纹统计不到**（表现为能正常打宝，但"已挖地图数"一直是 0）。

- 支持多个关键词，用 `,` 或 `，` 分隔，命中任意一个即算
- 匹配方式是「内容包含关键词」，不需要配整句
- 游戏更新改了台词时需要同步修改
- 插件启动时会在运行日志打印当前生效的关键词，方便排查

设置页路径：**设置页 → 识别规则**，可点「填入默认值」恢复官方默认值。

### 关键配置项

| 路径 | 说明 |
|---|---|
| `detection.map_complete_keyword` | 地图完成关键词（**必填**） |
| `detection.magic_seal_keyword` | 魔纹出现关键词（**必填**） |
| `detection.auto_single_mode` | 自动检测单人/组队 |
| `detection.single_player_mode` | 单人模式（只记 083E） |
| `postnamazu.port` | 鲶鱼精 HTTP 端口（默认 2019） |
| `ui.overlay_port` | 网页面板端口（默认 8765） |
| `ui.show_player_name` | 是否显示角色名（默认隐藏） |
| `salary.*` | 工资与成本参数 |
| `send.segment_only` | 发送时是否只发当前分段 |
| `money_unit_wan` | 金币是否用"万"显示 |

> 配置缺失的必需项会在启动时**自动补齐**（内置默认值），不会因为配置不全而静默失效。


---

## 常见问题

**打完一张图，「已挖地图数」不增加**
检查设置页 → 识别规则的关键词。启动日志里有 `[识别] 地图完成关键词：...`，
和游戏实际提示文字对比一下（标点、空格差异都会导致匹配失败）。

**网页面板打不开**
端口 8765 被占用，或需要管理员权限。设置页可改端口（改完重载插件）。

**鲶鱼精发送失败 / 偶发丢失**
确认鲶鱼精的「HTTP 服务器」已启用且端口一致（默认 2019）。
插件会自动重试连接失败的发送。

**自动更新提示成功，但重启后版本没变**
最常见原因：插件装在云同步目录（OneDrive/腾讯微云等），
同步客户端把新 DLL 还原成了旧版本。把 ACT 移到非同步目录即可根治。

**杀毒软件报警**
.NET 插件误报较常见。可加入白名单，或自行从源码编译。
---

## 数据与隐私

**所有数据都在本机**，插件不上传任何挖宝记录：

| 数据 | 位置 |
|---|---|
| 配置 | `%APPDATA%\FF14TreasureHunter\config\settings.json` |
| 数据库 | `%APPDATA%\FF14TreasureHunter\data\events.db` |
| 日志 | `%APPDATA%\FF14TreasureHunter\log\` |

- 数据库里有角色名、区服、挖宝记录，**不要提交到 Git**
- 默认隐藏角色名（显示为「挖宝小助手@隐」），可在设置页开启
- 网页面板只监听本机；手机访问需要局域网 token

### 网络请求

插件会**联网**，行为如下（可在设置页关闭自动检查）：

| 目标 | 用途 | 频率 |
|---|---|---|
| `https://heikadi.top/ff14ds/wbkj/ACThtml/version.json` | 检查更新 | 启动时 1 次 |

需要「数据合并」或「插件更新」时才会下载文件。请求头带版本号
（`FF14TreasureHunterACT/<版本>`），不包含任何个人信息。

---

## 免责声明

- 本项目是**非官方第三方工具**，与 SQUARE ENIX 无关。
- 「FINAL FANTASY XIV」及相关名称、商标归 SQUARE ENIX CO., LTD. 所有。
- 本插件只解析 ACT 已生成的日志文本，**不修改游戏内存、不注入进程、不自动操作游戏**。
- 使用第三方工具存在理论上的账号风险，请自行评估后再使用。
- 作者不对因使用本插件导致的任何损失负责。

---
## 后续仅供后续分支或维护者
---

## 构建

### 环境

- Visual Studio 2019/2022（需安装 **.NET 桌面开发** 工作负载）
- .NET Framework 4.7.2 Targeting Pack
- NuGet（还原 `packages.config`）

### 步骤

```powershell
# 1. 还原 NuGet 包
nuget restore FF14TreasureHunterACT.sln

# 2. 编译（需要指定 ACT 安装目录）
msbuild FF14TreasureHunterACT.sln /t:Rebuild /p:Configuration=Release /p:Platform=x64 /p:ActDir="C:\ACTV3"
```

**`ActDir` 说明**：编译需要引用 `Advanced Combat Tracker.exe`。
默认值 `..\..\..\ACTV3` 仅适用于原作者目录结构，其他人用以下任一方式覆盖：

| 方式 | 示例 |
|---|---|
| 命令行 | `/p:ActDir="D:\ACT"` |
| 环境变量 | `set ACT_DIR=D:\ACT` |
| 项目属性文件 | 在同目录建 `ActDir.props`，内容 `<Project><PropertyGroup><ActDir>D:\ACT</ActDir></PropertyGroup></Project>` |

产物：`FF14TreasureHunterACT\bin\x64\Release\FF14TreasureHunterACT.dll`

### 快速自检

编译后把 DLL 放进 ACT 的 `Plugins` 目录启动一次，确认：

1. 插件面板正常显示
2. 运行日志出现 `[识别] 地图完成关键词：...`（非空）
3. 网页面板 `http://127.0.0.1:8765/` 能打开
---

## 发布流程

仓库已配置 GitHub Actions（`.github/workflows/build.yml`）：

| 触发 | 行为 |
|---|---|
| push / PR 到 main | 编译校验 + 引用完整性检查 |
| 推 tag `v*` | 额外：校验 tag 与版本号一致 → 创建 Release → 上传 DLL |
| 手动 workflow_dispatch | 同 push |

**发版步骤**

```powershell
# 1. 改版本号
#    FF14TreasureHunterACT\Properties\AssemblyInfo.cs
#    AssemblyVersion / AssemblyFileVersion → 例如 1.0.4.5

# 2. 提交
git add .
git commit -m "release: 1.0.4.5"
git push

# 3. 打 tag 并推送（tag 必须与程序集版本一致，否则 CI 会失败提醒）
git tag v1.0.4.5
git push origin v1.0.4.5
```

CI 会自动产出 Release，附件包含：

- `FF14TreasureHunterACT.dll`
- `web-pages.zip`（网页面板文件，可选手动安装）

> CI 如何在没有 ACT 的环境里编译：见 [`_ci/README.md`](_ci/README.md)。
> 仓库内有一个 ACT 的「引用桩」，通过公钥签名保证与真实 ACT 的
> 程序集身份完全一致，因此编译产物可直接在真实 ACT 中加载。

---

## 项目结构

```
FF14TreasureHunterACT/
├─ FF14TreasureHunterACT/          C# 源码（.NET Framework 4.7.2 / C# 7.3）
│  ├─ Plugin.cs                    ACT 插件入口
│  ├─ ConfigManager.cs             配置读写（深度合并 + 缺失项自愈）
│  ├─ ConfigDefaults.cs            内置默认配置
│  ├─ LogParser.cs                 ACT 日志行 → 结构化事件
│  ├─ EventProcessor.cs            事件分发：地图/魔纹/出货/层级/系统金
│  ├─ VaultCollector.cs            挖宝状态机：选门 / 盘子层级 / 入口层 / 预检
│  ├─ VaultAuth.cs                 上传签名（X-Auth-Key）
│  ├─ VaultUploader.cs             上传与待传队列、重试
│  ├─ VaultMapRegistry.cs          地图注册表
│  ├─ MapConfigManager.cs          地图配置与 maps_v2.json 同步
│  ├─ RecommendationManager.cs     大数据建议（选门 / 盘子）与缓存
│  ├─ CostCalculator.cs            工资 / 成本计算
│  ├─ MessageComposer.cs           汇总消息拼装
│  ├─ NotificationService.cs       通知（Windows / 聊天窗口）
│  ├─ MobileAccessWindow.cs        手机查看（局域网二维码）
│  ├─ Database.cs                  SQLite 存储
│  ├─ SegmentManager.cs            分段快照
│  ├─ FinancialManager.cs          成本与盈亏
│  ├─ PredictionManager.cs         预测规则
│  ├─ RulesManager.cs              触发器规则
│  ├─ PostNamazuClient.cs          鲶鱼精 HTTP 客户端
│  ├─ OverlayServer.cs             网页服务（HTTP + WebSocket）
│  └─ *UpdateManager.cs            HTML / 数据 / 插件自更新
├─ web/                            网页面板前端
│  ├─ overlay.html                 实时悬浮窗
│  ├─ history.html                 历史查询
│  ├─ settings.html                设置页
│  └─ mobile.html                  手机端
├─ _ci/                            CI 专用（ACT 引用桩，不参与插件运行）
├─ docs/images/                    README 截图
└─ packages/                       NuGet 包（.gitignore 忽略）
```
---
## 配套数据服务器（自建）

本节只讲**协议与数据契约**：上传的数据长什么样、服务端要返回什么、建议怎么算。
按这份说明实现，就能和插件正常通信，**插件运行逻辑不需要改**（只需要把地址常量改成你的站点，见「关于自动更新」一节）。

> 服务器端 PHP 源码不公开：后台、聚合与缓存实现都在里面，公开等于把站点结构摊开。
> 但只要下面的字段与规则对得上，你写自己的实现完全兼容。

### 1. 总体链路

```
插件 ──POST /upload.php（JSON + X-Auth-Key）──▶ 你的入库（SQLite / MySQL 都行）
                                                    │
                                          聚合脚本（每 5–15 分钟）
                                                    ▼
                                            summary.json（建议缓存）
插件 ──GET /recommend.php?...（X-Auth-Key + X-Client-Key）──▶ 读 summary.json 返回
网页 ──读 summary.json / overview.json──▶ 展示（可选，只做插件接入可以不做网页）
```

### 2. 接口一：上传 `POST /upload.php`

**请求头**

| 头 | 说明 |
|---|---|
| `X-Auth-Key` | 签名串。算法见本仓库 `FF14TreasureHunterACT/VaultAuth.cs` 的 `BuildKey()`：`HMAC-SHA256(内置 salt, UTC 时间 "yyyyMMddHHmmss")` 32 字节 + 6 字节设备指纹 + 14 字节时间戳，按固定逆交织表打乱后 Base64。**服务端照抄这个实现即可校验**（密钥与打乱表都在该源文件里，不是服务器秘密） |
| `Content-Type` | `application/json; charset=utf-8` |

校验建议：
- 解出时间戳，只接受 **±20 秒**内的请求；
- 同一签名只允许用一次（把签名哈希存 20 秒，重复即拒），防重放；
- 设备指纹仅记录，不参与判定。

**请求体（`schema: 2`）**

```jsonc
{
  "schema": 2,
  "contributor": "昵称或 匿名",
  "map_id": "G18",                 // 地图 ID，见 maps_v2.json
  "zone_name": "巡梦金库",          // 游戏内区域名
  "mode": "plate",                  // door=选门图 / plate=盘子图
  "door_count": 0,                  // 选门图的门数；盘子图为 0
  "start_time": "2026-11-29T21:03:11+08:00",
  "end_time":   "2026-11-29T21:41:02+08:00",
  "end_reason": "任务结束，共 5 层",
  "client": "FF14TreasureHunterACT/1.2.2.1",
  "party_ids": [],                  // 目前恒为空数组
  "layers": [
    {
      "layer_num": 1,
      "monster": "金库执宝精",        // 代表怪（可能为 null）
      "monsters": ["金库执宝精", "金库飞天猫"],  // 本层出现过的普通怪（去重）
      "monster_id": null,
      "special_monsters": [ { "name": "黄金猫", "count": 1 } ],
      "items": ["暮光宝石"],          // 本层出货（白名单外的会由服务端过滤）
      "door":  { "chosen": "左", "result": "success", "guaranteed": false, "time": "21:05:12" },
      "plate": { "opened": true, "result": "success", "rule_id": "0039" }
    }
  ]
}
```

字段要点：
- `mode: door` 时看 `door`（`chosen` 左/中/右、`result` success/fail）；`mode: plate` 时看 `plate`（`result` success/fail）。
- **盘子入参从第 1 层开始**：入口层（第 0 层）不会上传，所以 `layer_num` 不会出现 0。
- `monsters` 是整层集合，层级判定要用它（不是只看 `monster`）。
- 时间带时区；入库建议统一转 UTC。

**响应**
- 成功：HTTP 200，返回任意文本即可；返回体里包含 `duplicate` 字样时，插件会当作「已存在」不重试。
- 失败/超时：插件自动进入待传队列，稍后重试，所以 4xx/5xx 返回什么都行，别长时间挂住连接。

**入库处理建议**
1. **去重**：用 `map_id + start_time + 层数 + 怪物集合` 之类做指纹，重复上传直接回 `duplicate`。
2. **白名单过滤**：不在 `monster_data.json` / `item_whitelist.json` 里的怪物、物品直接丢弃 —— 插件端可能误采集（特殊怪、路人怪、魔晶石之类），过滤放在服务端最省事。
3. **召唤失败的怪**：不采集、不绑定层级，也不用特殊处理；它们只是不会出现在白名单里。
4. `contributor` 为空时写 `匿名`；不要存 IP。
5. 每层一行（任务一行 + 层多行）比整包存 JSON 更好聚合，后面算概率方便。

### 3. 接口二：建议 `GET /recommend.php`

**请求**

| 项 | 说明 |
|---|---|
| 参数 `version` | 插件已缓存的 `data_version`；与最新一致时直接回 `{"unchanged":true}` |
| 参数 `map`（可选） | 只返回这一张图 |
| 头 `X-Auth-Key` | 与上传同一套签名 |
| 头 `X-Client-Key` | 编译期注入的客户端密钥（`SecretConfig.ClientKey`）。服务端需配置**同一串**并比对，不一致返回 403 |

**响应结构**

```jsonc
{
  "schema": 1,
  "data_version": "a1b2c3d4",        // 任意稳定指纹（内容变了就变）
  "generated_at": "2026-11-29T13:40:00Z",
  "maps": {
    "G18": {
      "allowed_monsters": ["金库执宝精", "..."],   // 本图白名单普通怪
      "allowed_specials": ["黄金猫", "..."],       // 本图白名单特殊怪
      "allowed_items":    ["暮光宝石", "..."],     // 本图白名单物品（盘子建议用）
      "monster_freq":     { "金库执宝精": 12 },    // 本图各普通怪全局出现次数（拼 combo 用）
      "layers": {
        "1": {
          // 本层整体：插件在 combo 没命中时会用它兜底
          "overall_doors": {
            "左": { "n": 980, "rate": 61.5, "wilson": 0.5902 },
            "中": { "n": 300, "rate": 58.0, "wilson": 0.5220 },
            "右": { "n": 277, "rate": 64.3, "wilson": 0.5850 }
          },
          "combos": {
            "金库执宝精": {
              "n": 12,
              "best":  { "door": "左", "rate": 66.7, "wilson": 0.39 },
              "doors": { "左": { "n": 12, "rate": 66.7, "wilson": 0.39 } }
            }
          }
        }
      },
      "plate": {
        "3": {
          "超级索取猫|暮光宝石": { "n": 5, "judged": 5, "descended": 4, "rate": 80.0, "wilson": 0.49 }
        }
      }
    }
  }
}
```

**combo 键规则（必须和插件一致，否则永远匹配不上）**

- 选门 combo 键：取本层 `monsters` 里**该图全局出现次数最少**的白名单普通怪当代表（并列按名字 Ordinal 比较），后面接特殊怪：每个特殊怪按 `count` 次数重复，用 `+` 连接。
  例：`金库执宝精+黄金猫`。
- 盘子 combo 键：`选门 combo 键` + `|` + 该层物品（白名单内的、去重、Ordinal 排序）用 `+` 连接。
  例：`超级索取猫|暮光宝石`。没有物品时就是 `怪名|`。

**建议怎么算（重要）**

1. 比例别用裸 `wins/n`，用 **Wilson 下界**（95%，z≈1.96）。插件用 `wilson` 判断可信度，阈值默认 0.35。
2. 样本太少就别硬给：`n`/`judged` 小的时候插件自己会提示「样本不足」；服务端把 `n`、`judged` 如实给出即可。
3. `combos` 里给不出数据就**不要放这个键**（别塞 `rate: 0` 的占位），插件找不到会回退到该层 `overall_doors`，再没有就提示「数据不足」。
4. 每层 `overall_doors` 一定要有（该层每个门的样本量 / 比例 / wilson），这是 combo 没命中时的兜底；`overall`（单条最佳门摘要）只在网页展示用，插件不读。
5. 盘子维度没数据时，整个 `plate` 字段可以不放；插件会区分「没有盘子维度」和「组合不匹配」。

### 4. 需要的静态配置（4 个 JSON）

| 文件 | 最小字段 | 用途 |
|---|---|---|
| `maps_v2.json` | `maps[]`：`map_id`、`label`、`zones[]`（`zone`/`mode`/`door_count`/`layer_count`）、`specials[]` | 地图注册、模式判定 |
| `monster_data.json` | `maps{id:{monsters:[{name,icon}], specials:[{name,icon}]}}` | 怪物白名单 + 图标 |
| `item_whitelist.json` | `maps{id:{items:[名称]}}` | 物品白名单 |
| `plate_tiers.json` | `maps{id:{tiers[], final_tier, special_tier, special_layers[], bind{怪名:层级}}}` | 盘子层级判定（`bind` 里放每层代表怪） |

层级判定规则（服务端聚合时用）：
- 扫描该层 `monsters` 集合，命中 `bind` 里任意一只即算该层级；
- 第 5 层直接判 `final_tier`；
- `special_tier`（特殊召唤 / 奇梦）只会出现在第 3、4 层。

### 5. 部署与运维建议

- **环境**：PHP 5.6+（`pdo_sqlite` 或你习惯的数据库）、IIS/Apache/nginx 都行，JSON 文件读写权限要给足。
- **缓存周期**：聚合脚本用计划任务每 5–15 分钟跑一次，网页和插件的数据延迟就是这个周期。
- **缓存指纹**：`data_version` 用聚合内容哈希即可，插件靠它判断要不要重新拉。
- **后台别裸奔**：管理页要么加口令（`password_hash` + session），要么只在内网/IP 白名单开放；上传与建议接口做基本限流（同 IP 每分钟次数）。
- **备份**：数据库 + `data/*.json` 定期备份，覆盖前存 `*.bak.yyyyMMdd_HHmmss`。
- **客户端密钥**：`X-Client-Key` 只用于「防止别人白嫖你的数据」，它编译在 DLL 里、能被逆向，所以定位是「提高门槛」而不是强认证；要更强就再叠一层你自己的风控。

### 6. 插件侧对应源码

| 文件 | 职责 |
|---|---|
| `VaultAuth.cs` | `X-Auth-Key` 签名算法（服务端照抄这个） |
| `VaultUploader.cs` | 上传、200/`duplicate` 判定、失败进队列重试 |
| `VaultCollector.cs` | 采集状态机 + 上传 JSON 的组装（字段口径以它为准） |
| `RecommendationManager.cs` | 请求建议、缓存、combo 键拼接、Wilson 阈值与「数据不足」文案 |
| `VaultMapRegistry.cs` / `MapConfigManager.cs` | 地图注册与 `maps_v2.json` 同步 |
| `Plugin.cs` | 各种地址常量（`RecommendUrl` 等） |

### 7. 最小可用实现示例（SQL + 生成 summary）

下面是**示例代码，不是本项目的服务器源码**，只演示「怎么从上传数据算出建议接口要的字段」，你可以用任何语言重写。

#### 7.1 表结构（SQLite 语法）

```sql
CREATE TABLE tasks (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  fingerprint  TEXT UNIQUE,          -- 去重指纹：map_id + start_time + 层数
  map_id       TEXT NOT NULL,
  mode         TEXT NOT NULL,        -- door / plate
  contributor  TEXT,
  start_time   TEXT,                 -- UTC
  end_time     TEXT,
  created_at   TEXT DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE layers (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  task_id         INTEGER NOT NULL,
  layer_num       INTEGER NOT NULL,
  monster         TEXT,              -- 代表怪
  monsters        TEXT,              -- JSON 数组
  specials        TEXT,              -- JSON { "黄金猫": 1 }
  items           TEXT,              -- JSON 数组
  door_chosen     TEXT,              -- 左/中/右
  door_result     TEXT,              -- success / fail
  door_guaranteed INTEGER DEFAULT 0,
  plate_result    TEXT               -- success / fail（盘子图）
);

CREATE INDEX idx_layers_task ON layers(task_id);
CREATE INDEX idx_tasks_map   ON tasks(map_id, mode);
```

#### 7.2 能直接算的部分：按门 / 按层

```sql
-- 每张图每层每个门：n（判定次数）、wins（下去次数）
SELECT l.layer_num,
       l.door_chosen AS door,
       COUNT(*) AS n,
       SUM(CASE WHEN l.door_result = 'success' THEN 1 ELSE 0 END) AS wins
FROM layers l JOIN tasks t ON t.id = l.task_id
WHERE t.map_id = :map AND t.mode = 'door'
  AND l.door_chosen IS NOT NULL AND l.door_result IS NOT NULL
GROUP BY l.layer_num, l.door_chosen;
```

盘子图同理，把 `door_result` 换成 `plate_result` 即可得到 `judged / descended`。

#### 7.3 combo 统计要「先算频率，再在代码里分组」

combo 键依赖白名单和「本图各怪出现次数」，SQL 不好直接拼，建议：

```text
1. 统计 monster_freq：该图每个白名单普通怪在整个数据集里的出现层数
   SELECT monster, COUNT(*) FROM layers JOIN tasks ... WHERE map_id=? AND monster IS NOT NULL
   GROUP BY monster;            → monster_freq{怪:次数}

2. 遍历该图每一层（带上 monsters / specials / items）：
   - 代表怪 = monsters ∩ 白名单 里，monster_freq 最小的一只（并列按名字 Ordinal）
   - 选门 combo 键 = 代表怪 + 特殊怪（每个按 count 重复）+ ...
   - 盘子 combo 键 = 选门键 + "|" + 白名单物品（去重排序，用 + 连接）
   - 把结果累加到 [层][combo][门] 的 n / wins
```

#### 7.4 Wilson 下界（建议接口里每个比例都用它）

```php
function wilson_lower($wins, $n, $z = 1.96) {
    if ($n <= 0) return 0.0;
    $p = $wins / $n;
    $d = 1 + $z * $z / $n;
    $c = $p + $z * $z / (2 * $n);
    $r = $z * sqrt($p * (1 - $p) / $n + $z * $z / (4 * $n * $n));
    $v = ($c - $r) / $d;
    return $v < 0 ? 0.0 : $v;
}
```

#### 7.5 生成 `summary.json` 的骨架

> 示例用了 PHP 7 的 `??` 与 `[]` 短数组语法；PHP 5.6 下把 `??` 换成 `isset() ? :` 即可，逻辑不变。

```php
<?php
// 示例：只做「选门 + 盘子」两个维度，字段与 recommend 接口一致
$DB   = new PDO('sqlite:data/g10.sqlite');
$DATA = 'data';

$maps   = json_decode(file_get_contents("$DATA/maps_v2.json"), true)['maps'];
$mdata  = json_decode(file_get_contents("$DATA/monster_data.json"), true)['maps'];
$items  = json_decode(file_get_contents("$DATA/item_whitelist.json"), true)['maps'];

function wilson_lower($wins, $n, $z = 1.96) {
    if ($n <= 0) return 0.0;
    $p = $wins / $n;
    $d = 1 + $z * $z / $n;
    $c = $p + $z * $z / (2 * $n);
    $r = $z * sqrt($p * (1 - $p) / $n + $z * $z / (4 * $n * $n));
    $v = ($c - $r) / $d;
    return $v < 0 ? 0.0 : $v;
}

$out = ['schema' => 1, 'generated_at' => gmdate('Y-m-d\TH:i:s\Z'), 'maps' => []];

foreach ($maps as $m) {
    $id   = $m['map_id'];
    $mode = $m['zones'][0]['mode'];                 // door / plate
    $allowedMon = array_column($mdata[$id]['monsters'] ?? [], 'name');
    $allowedSpc = array_column($mdata[$id]['specials'] ?? [], 'name');
    $allowedItm = $items[$id]['items'] ?? [];

    // ---- monster_freq ----
    $freq = [];
    $st = $DB->prepare("SELECT l.monster AS mn, COUNT(*) AS c FROM layers l
                        JOIN tasks t ON t.id = l.task_id
                        WHERE t.map_id = ? AND l.monster IS NOT NULL GROUP BY l.monster");
    $st->execute([$id]);
    foreach ($st->fetchAll(PDO::FETCH_ASSOC) as $r) $freq[$r['mn']] = (int)$r['c'];

    // ---- 逐层聚合 ----
    $st = $DB->prepare("SELECT l.layer_num, l.monsters, l.specials, l.items,
                               l.door_chosen, l.door_result, l.plate_result
                        FROM layers l JOIN tasks t ON t.id = l.task_id
                        WHERE t.map_id = ? AND l.layer_num >= 1");
    $st->execute([$id]);

    $layers = [];   // [层][combo][门] = ['n'=>, 'wins'=>]
    $overall = [];  // [层][门]      = ['n'=>, 'wins'=>]
    $plate  = [];   // [层][combo]   = ['n'=>, 'judged'=>, 'descended'=>]

    foreach ($st->fetchAll(PDO::FETCH_ASSOC) as $row) {
        $ln   = (int)$row['layer_num'];
        $monds = json_decode($row['monsters'] ?: '[]', true) ?: [];
        $spcs  = json_decode($row['specials'] ?: '{}', true) ?: [];
        $itms  = json_decode($row['items'] ?: '[]', true) ?: [];

        // 代表怪：白名单内、全局出现次数最少
        $rep = null; $bf = PHP_INT_MAX;
        foreach ($monds as $mn) {
            if (!in_array($mn, $allowedMon, true)) continue;
            $f = isset($freq[$mn]) ? $freq[$mn] : PHP_INT_MAX;
            if ($rep === null || $f < $bf || ($f === $bf && strcmp($mn, $rep) < 0)) { $rep = $mn; $bf = $f; }
        }
        if ($rep === null) $rep = '未知';

        $tokens = [$rep];
        $keys = array_keys($spcs); sort($keys, SORT_STRING);
        foreach ($keys as $k) {
            if (!in_array($k, $allowedSpc, true)) continue;
            for ($i = 0, $c = max(1, (int)$spcs[$k]); $i < $c; $i++) $tokens[] = $k;
        }
        $combo = implode('+', $tokens);

        if ($mode === 'plate') {
            if ($row['plate_result'] === null) continue;
            $it = array_values(array_unique(array_filter($itms, function ($x) use ($allowedItm) {
                return in_array($x, $allowedItm, true);
            })));
            sort($it, SORT_STRING);
            $pkey = $combo . '|' . implode('+', $it);

            $plate[$ln][$pkey]['n']        = ($plate[$ln][$pkey]['n'] ?? 0) + 1;
            $plate[$ln][$pkey]['judged']   = ($plate[$ln][$pkey]['judged'] ?? 0) + 1;
            $plate[$ln][$pkey]['descended']= ($plate[$ln][$pkey]['descended'] ?? 0)
                                           + ($row['plate_result'] === 'success' ? 1 : 0);
        } else {
            $door = $row['door_chosen'];
            if ($door === null || $row['door_result'] === null) continue;
            $win = $row['door_result'] === 'success' ? 1 : 0;

            $overall[$ln][$door]['n']    = ($overall[$ln][$door]['n'] ?? 0) + 1;
            $overall[$ln][$door]['wins'] = ($overall[$ln][$door]['wins'] ?? 0) + $win;

            $layers[$ln][$combo][$door]['n']    = ($layers[$ln][$combo][$door]['n'] ?? 0) + 1;
            $layers[$ln][$combo][$door]['wins'] = ($layers[$ln][$combo][$door]['wins'] ?? 0) + $win;
        }
    }

    // ---- 组装成接口结构（比例 + wilson）----
    $node = [
        'allowed_monsters' => $allowedMon,
        'allowed_specials' => $allowedSpc,
        'allowed_items'    => $allowedItm,
        'monster_freq'     => $freq,
        'layers'           => [],
    ];
    foreach ($overall as $ln => $doors) {
        $od = [];
        foreach ($doors as $door => $v) {
            $od[$door] = ['n' => $v['n'], 'rate' => round($v['wins'] / $v['n'] * 100, 1),
                          'wilson' => round(wilson_lower($v['wins'], $v['n']), 4)];
        }
        $node['layers'][(string)$ln] = ['overall_doors' => $od, 'combos' => []];
    }
    foreach ($layers as $ln => $combos) {
        foreach ($combos as $combo => $doors) {
            $d = []; $best = null;
            foreach ($doors as $door => $v) {
                $w = round(wilson_lower($v['wins'], $v['n']), 4);
                $d[$door] = ['n' => $v['n'], 'rate' => round($v['wins'] / $v['n'] * 100, 1), 'wilson' => $w];
                if ($best === null || $w > $best['wilson']) $best = ['door' => $door, 'n' => $v['n'],
                    'rate' => $d[$door]['rate'], 'wilson' => $w];
            }
            $node['layers'][(string)$ln]['combos'][$combo] = ['n' => array_sum(array_column($d, 'n')),
                                                              'best' => $best, 'doors' => $d];
        }
    }
    if ($mode === 'plate') {
        foreach ($plate as $ln => $combos) {
            foreach ($combos as $key => $v) {
                $node['plate'][(string)$ln][$key] = [
                    'n' => $v['n'], 'judged' => $v['judged'], 'descended' => $v['descended'],
                    'rate' => round($v['descended'] / $v['judged'] * 100, 1),
                    'wilson' => round(wilson_lower($v['descended'], $v['judged']), 4),
                ];
            }
        }
    }

    $out['maps'][$id] = $node;
}

$json = json_encode($out, JSON_UNESCAPED_UNICODE | JSON_PRETTY_PRINT);
$out['data_version'] = substr(md5($json), 0, 12);      // 内容变 → 版本变
file_put_contents("$DATA/summary.json", json_encode($out, JSON_UNESCAPED_UNICODE | JSON_PRETTY_PRINT));
echo "summary.json ok\n";
```

要点：
- `overall_doors` 必须每层都有（combo 没命中时插件靠它兜底）；
- `combos` 里没数据的组合**不要写**，别塞 0；
- 盘子图的 `plate` 字段没数据就整个不放；
- 生成完顺手重算 `data_version`，插件靠它判断要不要重新拉。

---

## 关于自动更新

⚠️ **公开发布的构建会自动从本人服务器（`heikadi.top`）更新**。

如果你 fork 或自行构建并分发，建议改掉更新地址，否则你的用户会被更新成主分支（本人）的版本：

| 文件 | 常量 |
|---|---|
| `PluginUpdateManager.cs` | `RemoteBaseUrl` |
| `DataUpdateManager.cs` | `RemoteBaseUrl` |
| `HtmlUpdateManager.cs` | `RemoteBaseUrl` |
| `RecommendationManager.cs` | `RecommendUrl`（建议接口地址） |
| `Plugin.cs` | 更新失败提示里的下载链接 |

---

## 第三方组件

| 组件 | 许可证 | 用途 |
|---|---|---|
| [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) | MIT | JSON 序列化 |
| [System.Data.SQLite](https://system.data.sqlite.org/) | Public Domain | 本地数据库 |
| [QRCoder](https://github.com/codebude/QRCoder) | MIT | 手机访问二维码 |

第三方组件分别遵循其各自许可证；本项目自有代码采用 MITNC-1.0，详情见 [LICENSE](LICENSE)。

---

## 许可证

[MITNC-1.0](LICENSE) © 2026 Heacter

---

## 贡献

欢迎提 Issue 和 PR。

- Bug 报告请附：插件版本、ACT 版本、运行日志相关片段
- 提交 PR 前请确认 `Debug|x64` 可编译
- 涉及识别关键词（游戏文本）的改动，请说明对应的游戏版本
