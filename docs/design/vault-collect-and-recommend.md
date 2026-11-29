# 第二部分设计：宝物库大数据采集、汇总与推荐

> 状态：**设计稿 v1，待确认**
> 来源：`HeacterToolBox/modules/deep-collector`（C#）+ `plugin/plugins/deep_data_collector`（旧 Python）
> 目标：并入本插件，并从「单一 G10」扩展为「10 张图 + 两种玩法」

---

## 0. 原理回顾

### 0.1 完整闭环

```
游戏日志
   ↓ 采集（状态机）
本地任务记录
   ↓ POST upload.php  （X-Auth-Key 认证）
服务端聚合
   ↓ GET sync.php     （X-Auth-Key，客户端 6 小时一次）
stats_cache.json
   ↓ 推荐算法
游戏内 /e 提示 + 悬浮窗卡片
```

### 0.2 上传认证

```
X-Auth-Key = Base64( interleave( HMAC-SHA256(salt, ts) 32B
                               + device_fp 6B
                               + ts 14B ) )   // 共 52B
```

- 盐：`7d2b6e5d4ecc7a8b9c7abecfd03c2faa`
- 交织表：52 项，`cipher[i] = raw[INV[i]]`
- 限频：两次上传 ≥1200ms（服务端按设备 1 秒）
- 去重：响应含 `duplicate` 视为成功

### 0.3 采集状态机（一层）

```
拿钥匙 → 等选门(60s) → 选门(273/019D) → 等结果(08B9, 15s) → 定案 → 层号+1
         └─ 保送门(0839 含左/右/中) → 直接定案 guaranteed
```

方向判定优先级：**保送 > 261 PosX 坐标 > 34 门实体 ID 算术**

### 0.4 现有数据结构的硬限制

| 维度 | 现状 | 问题 |
|---|---|---|
| 地图 | `deep` / `normal` 二值 | 只描述 G10 |
| 门 | 固定 `左/中/右` | 2 门图会多出「中」 |
| 玩法 | 只有选门 | G15/G18 无门 |

---

## 1. 已确认决策

| 项 | 决策 |
|---|---|
| 服务端 schema | **彻底重构**（旧的 `deep/normal`、三门下标废弃） |
| 推荐范围 | **全部开门图**；盘子图只采集 + 展示 |
| 怪物名单 | **自动学习 + 设置页人工修正** |
| 盘子玩法 | 采集上传，汇总在**服务器网页**展示；插件提示功能后续做 |
| 地图数据 | 可远程更新（随 `data_version` 下发），不写死在代码里 |

> ⚠️ 彻底重构意味着旧的 HeacterToolBox 模块与旧 Python 插件将无法再解析新数据。
> 这是有意取舍：一套 schema 覆盖 10 张图，比为兼容长期背两套划算。

---

## 2. 通用地图注册表

### 2.1 核心原则：`mode` 挂在 zone 上，**不同副本各自独立 `map_id`**

实测确认：同一张宝图可能开出**不同的副本**，玩法也可能不同。

例如 `陈旧的缠尾蛟革地图` 可能开出「梦羽宝境」（开门）或「梦羽宝殿」
（5.4 新增地区，`召唤魔法阵` 转盘 = 盘子）。两者是**两个不同副本地图**，
统计、白名单、图标、推荐都必须分开：

- `map_id` 是**副本**（不是宝图等级）：`G12` = 梦羽宝境，`G12_PLATE` = 梦羽宝殿
- `mode` / `door_count` 是**区域属性**，随 `ChangeMap` 决定的
- 一个 `zones[]` 里通常只放一个区域；区域名是唯一入口，服务端按区域名归位 `map_id`

> 历史坑：早期把「梦羽宝境 / 梦羽宝殿」塞进同一个 `map_id=G12`，
> 结果两个副本的门/盘子统计、白名单混在一起，且网站只显示一个名字。
> 现已拆开：`G12`（梦羽宝境）与 `G12_PLATE`（梦羽宝殿）。

### 2.2 数据结构

独立数据文件 `treasure_maps.json`，随 `data_version` 下发：

```jsonc
{
  "schema": 2,
  "updated": "2026-11-28",
  "maps": [
    {
      "map_id": "G8",
      "label": "水城宝物库",
      "zones": [
        { "zone": "水城宝物库", "mode": "door", "door_count": 2, "layer_count": 7 }
      ]
    },
    {
      "map_id": "G10",
      "label": "运河宝物库",
      "zones": [
        { "zone": "运河宝物库", "mode": "door", "door_count": 2, "layer_count": 7 }
      ]
    },
    {
      "map_id": "G10_DEEP",
      "label": "运河宝物库深层",
      "zones": [
        { "zone": "运河宝物库深层", "mode": "door", "door_count": 3, "layer_count": 7 }
      ]
    },
    {
      "map_id": "G10_PLATE",
      "label": "运河宝物库神殿",
      "zones": [
        { "zone": "运河宝物库神殿", "mode": "plate", "door_count": 0 }
      ]
    },
    {
      "map_id": "G12",
      "label": "梦羽宝境",
      "zones": [
        { "zone": "梦羽宝境", "mode": "door", "door_count": 2, "layer_count": 5 }
      ]
    },
    {
      "map_id": "G12_PLATE",
      "label": "梦羽宝殿",
      "zones": [
        { "zone": "梦羽宝殿", "mode": "plate", "door_count": 0 }
      ]
    },
    {
      "map_id": "G14",
      "label": "惊奇百宝城",
      "zones": [
        { "zone": "惊奇百宝城", "mode": "door", "door_count": 2, "layer_count": 5 }
      ]
    },
    {
      "map_id": "G15",
      "label": "厄尔庇斯育体宝殿",
      "zones": [
        { "zone": "厄尔庇斯育体宝殿", "mode": "plate", "door_count": 0 }
      ]
    },
    {
      "map_id": "G17",
      "label": "加加财富天坑",
      "zones": [
        { "zone": "加加财富天坑", "mode": "door", "door_count": 2, "layer_count": 5 }
      ]
    },
    {
      "map_id": "G18",
      "label": "巡梦金库",
      "zones": [
        { "zone": "巡梦金库", "mode": "plate", "door_count": 0 }
      ]
    }
  ]
}
```

### 2.3 区域名直接决定一切

`ChangeMap` 直接给出区域名，**区域名与 `zones[].zone` 一一对应**，
不需要任何推断：

```
ChangeMap 区域名 → 注册表 zones 查找 → 得到 map_id + mode + door_count
```

| 区域名 | map_id | mode | door_count |
|---|---|---|---|
| 水城宝物库 | G8 | door | 2 |
| 运河宝物库 | G10 | door | 2 |
| 运河宝物库深层 | G10_DEEP | door | 3 |
| 运河宝物库神殿 | G10_PLATE | plate | 0 |
| 梦羽宝境 | G12 | door | 2 |
| 梦羽宝殿 | G12_PLATE | plate | 0 |
| 惊奇百宝城 | G14 | door | 2 |
| 厄尔庇斯育体宝殿 | G15 | plate | 0 |
| 加加财富天坑 | G17 | door | 2 |
| 巡梦金库 | G18 | plate | 0 |

**未命中处理**：区域名不在注册表 → 写日志告警 + 悬浮窗提示
「未知区域 XXX，请更新地图数据」，**不采集、不猜**。

> 早期设计中的 `variant` / `continuation` / `mode_source` 均已废弃：
> 区域名足够区分一切，多余概念只会增加出错面。

### 2.4 方向集合

```csharp
string[] DoorsOf(int doorCount) =>
    doorCount == 3 ? new[]{"左","中","右"} :
    doorCount == 2 ? new[]{"左","右"} :
                     new string[0];
```

`_parse_door_entities` 的 ID 算术规则按门数分两支：

| 门数 | 规则 |
|---|---|
| 3 | 连续递增 → 大=左、中=中、小=右；否则相邻对 大=左 小=右，剩下=中 |
| 2 | ID 大的=左，小的=右（已确认游戏内确有左右之分） |

### 2.5 未知区域：不丢数据 + 服务端自动学习（后续实现）

游戏更新出新图，插件没更新时不能白采一趟。设计原则：**先保住数据，再等人归位**。

#### 客户端行为

```
ChangeMap 区域名 不在注册表
   ↓
仍然采集、仍然上传，但：
   map_id   = "UNKNOWN"
   zone_name = 实际区域名（必填，永远发送）
   ↓
悬浮窗提示「未知区域 XXX，已上报，等待服务端收录」
```

**所有上传都必须带 `zone_name`**，不论是否已知。这样日后归位只需一条 UPDATE。

#### 服务端行为

1. `tasks.zone_name` 永久保存区域名（v2 已加此列）
2. `map_id='UNKNOWN'` 的任务**不进入 summary 统计**，避免污染现有数据
3. 可选上报接口 `report_zone.php`（后续）记录候选与命中次数：

```sql
CREATE TABLE IF NOT EXISTS zone_candidates (
    zone_name    TEXT PRIMARY KEY,
    first_seen   TEXT NOT NULL,
    last_seen    TEXT NOT NULL,
    report_count INTEGER DEFAULT 0,
    device_count INTEGER DEFAULT 0,
    status       TEXT DEFAULT 'pending'   -- pending / promoted / rejected
);
```

#### 归位流程（管理脚本，后续）

```php
// 1. 确认新图的玩法参数后，加入 maps_v2.json
// 2. 把历史数据归位
UPDATE tasks SET map_id='G20', mode='door', door_count=2
  WHERE map_id='UNKNOWN' AND zone_name='新区域名';
// 3. 重跑 update_cache.php
```

归位后历史数据自动进入统计，**采集数据一点没浪费**。

#### 防滥用

- 复用 `X-Auth-Key` 认证
- 同一设备同一区域名只计一次 `device_count`
- 区域名长度限制（≤64 字符）与字符白名单，防止注入垃圾

> 本期只做「不丢数据 + zone_name 字段」，上报接口与候选表留接口位，后续实现。

---

## 3. 上传 Schema v2

### 3.1 单次任务

```jsonc
{
  "schema": 2,
  "contributor": "匿名",
  "map_id": "G10",
  "variant": "deep",
  "mode": "door",
  "start_time": "2026-11-28T21:00:00+08:00",
  "end_time":   "2026-11-28T21:40:00+08:00",
  "end_reason": "bottom",
  "client": "FF14TreasureHunterACT/1.1.0.0",
  "party_ids": ["1002CAB5", "..."],
  "layers": [
    {
      "layer_num": 1,
      "monster": "运河浮蝶",
      "monster_id": "40003DB9",
      "special_monsters": [
        { "name": "运河王后", "count": 1 }
      ],
      "items": ["私语羊毛"],
      "door": {
        "chosen": "右",
        "result": "success",       // success | fail | unknown
        "guaranteed": false
      }
    }
  ]
}
```

盘子玩法时 `door` 为 `null`，改带 `plate`：

```jsonc
"plate": {
  "interacted": true,        // 是否触发了交互物
  "descended": true,         // 是否进入下一层
  "reward": "私语羊毛"
}
```

> ⚠️ `plate` 的具体语义**尚未确认**，需要一次 G15/G18 的真实日志才能定字段。
> 本设计先占位，实现时以实测为准。

### 3.2 与旧字段的关系

| 旧 | 新 |
|---|---|
| `map_type: "deep"/"normal"` | `map_id` + `variant` |
| `success: true/false/"guaranteed"` | `door.result` + `door.guaranteed` |
| `chosen_door: "左"/"中"/"右"` | `door.chosen` |

**不做兼容**（按决策）。服务端 `upload.php` 需按 `schema` 字段分流，旧记录保留原样不迁移。

---

## 4. 统计 Schema v2（服务端）

### 4.1 选门图

```
door_stats[map_id][variant][layer][combo_key][door][item] = {total, success, fail}
layer_agg[map_id][variant][layer][combo_key][door]         = {total, success}
guaranteed[map_id][variant][layer][combo_key]              = {doors:{门:次数}, items_all:{物品:次数}}
```

`combo_key` 不变：`怪物名|[{"name":"特殊怪","count":N},…]`

### 4.2 盘子图

```
plate_stats[map_id][layer][combo_key] = {
  total: N,            // 该组合出现次数
  descended: N,        // 其中成功下去的次数
  items: { "物品": 次数 }
}
```

由此可算：

- `P(下去)` = descended / total
- `P(出物品 X)` = items[X] / total
- `P(下去 | 出现怪物 M)` = 按 combo 聚合

### 4.3 顶层汇总

```jsonc
{
  "schema": 2,
  "tasks": { "G8": 0, "G10": 2643, "G12": 0, ... },
  "layer_counts": { "G10|deep": {"1":5028,"2":3054,...} },
  "contributors": [ {"nickname":"...","total_layers":"6946"} ],
  "updated": true,
  "timestamp": "..."
}
```

---

## 5. 推荐算法（通用化）

### 5.1 触发时机

**本层第一个战利品到手后**（掉落物是选门判据）。

保送门已出现 → 不推荐（无意义）。

### 5.2 流程

```csharp
string comboKey = BuildComboKey(monster, specials);   // 特殊怪按名排序
string[] doors  = DoorsOf(zone.DoorCount);            // 2 或 3
string item     = layer.Items.FirstOrDefault();

// 1) 精确：按 (层, 组合, 物品) 查各门成功率
foreach (door in doors)
    if door_stats[map][layer][combo][door][item].total >= MinSamples
        consider(Wilson(success, total), total)

// 2) 降级：按 (层, 组合) 查
if none: layer_agg[map][layer][combo][door]

// 3) 仍无 → 提示样本不足
```

**排序用 Wilson 置信下界，不用裸成功率。**

这一点必须和服务端保持一致：`lib.php` 的 `d_wilson()` 已经在用 Wilson 下界选最优门。
若客户端用裸比率，会出现「网页说左门最优、游戏内推荐右门」的矛盾。

```csharp
// 与 lib.php d_wilson() 完全相同的实现
double Wilson(int wins, int n, double z = 1.96)
{
    if (n <= 0) return 0.0;
    double p = (double)wins / n;
    double d = 1.0 + z * z / n;
    double c = p + z * z / (2.0 * n);
    double m = z * Math.Sqrt((p * (1 - p) + z * z / (4.0 * n)) / n);
    double v = (c - m) / d;
    return v < 0 ? 0.0 : (v > 1 ? 1.0 : v);
}
```

Wilson 下界自动惩罚小样本：`2/2 = 100%` 的得分远低于 `40/64 = 62.5%`，
所以不需要额外的小样本门槛。`MinSamples` 仅作兜底防除零，默认 3。

### 5.3 输出

游戏内三条 `/e`（沿用旧格式，用户已习惯）：

```
根据数据推荐选择右门（61% 148/94）
运河浮蝶+私语羊毛 出现242次
左门93/162  中门97/175  右门148/242
```

悬浮窗对应一张卡片：

```
💡 推荐：右门   61% (148/94)
   运河浮蝶 + 私语羊毛 · 242 次
   左 57% · 中 55% · 右 61%
```

### 5.4 数据可信度

| 样本数 | 显示 |
|---|---|
| < 3 | 不推荐，提示「样本不足」 |
| 3–9 | 推荐 + 「⚠ 样本少」 |
| ≥ 10 | 正常推荐 |

> Wilson 已让排序稳健，这里的标注只是给用户的心理预期，不参与排序。

### 5.5 覆盖范围

全部 `mode == door` 的图。无数据时**静默降级**为「该图暂无样本」，不报错。

---

## 6. 盘子玩法（G15 / G18）

### 6.1 本期范围

- ✅ 采集（怪物、物品、层数、结束原因）
- ✅ 上传
- ✅ 服务端网页汇总展示
- ⏳ 插件内提示功能（后续，本设计预留接口）

### 6.2 采集差异

盘子玩法**没有选门阶段**，状态机简化：

```
进本 → 第N层
  ↓
怪物/物品照常采集
  ↓
交互物触发（唯一对象，自动）
  ↓
判定：是否进入下一层
  ↓
层号+1 或 结束
```

`plate.interacted` / `plate.descended` 的来源需要实测日志确认。

---

## 7. 怪物名单：自动学习 + 人工修正

### 7.1 问题

旧实现硬编码 24 个「运河*」普通怪 + 4 特殊怪，只对 G10 有效。

### 7.2 方案

```
AddCombatant 到达
  ↓
1) 查注册表 monsters/specials → 命中则归类
2) 未命中 → 记入「待确认名单」（按 map_id 分桶）
  ↓
设置页「怪物名单」可查看待确认项，一键归入普通/特殊
  ↓
确认后写入本地覆盖层（下次数据更新不被冲掉）
```

### 7.3 数据存储

```jsonc
// %APPDATA%\FF14TreasureHunter\data\monster_learned.json
{
  "G10": {
    "confirmed_normal":  ["运河浮蝶"],
    "confirmed_special": ["运河王后"],
    "pending": [ {"name":"运河新怪","first_seen":"2026-11-28","count":3} ]
  }
}
```

合并优先级：`远程注册表` → `本地确认列表` → `待确认`

### 7.4 判定普通怪 vs 特殊怪

自动判定依据（启发式，仅作建议）：

- 同一 `entity_id` 在**同一层**重复出现 → 普通怪
- 出现后紧接着有战利品 → 普通怪
- 名称出现在多个玩家记录里 → 普通怪

> 拿不准就留给人工确认，不猜。

---

## 8. 插件内实现结构

### 8.1 新增文件

| 文件 | 职责 |
|---|---|
| `TreasureMapRegistry.cs` | 读取 `treasure_maps.json`，区域→map_id 解析 |
| `VaultCollector.cs` | 采集状态机（移植 deep-collector） |
| `DoorResolver.cs` | 方向判定（保送/261/34） |
| `VaultUploader.cs` | Schema v2 上传 + 重试队列 |
| `VaultStatsSync.cs` | sync.php 拉取 + 本地缓存 |
| `VaultRecommender.cs` | 推荐计算 |
| `MonsterLearner.cs` | 怪物名单学习与覆盖 |

### 8.2 修改文件

| 文件 | 改动 |
|---|---|
| `LogParser.cs` | 补 `261` / `34` / `08B9` / `0139` 解析；内容分类层（与第一部分共用） |
| `OverlayServer.cs` | 新 API：`/api/vault/status`、`/api/vault/recommend`、`/api/vault/stats` |
| `web/overlay.html` | 推荐卡片 + 采集状态 |
| `web/settings.html` | 采集开关、怪物名单、样本阈值 |
| `ConfigDefaults.cs` | 新配置项 |
| `DataUpdateManager.cs` | 下发 `treasure_maps.json` |

### 8.3 新增配置

```jsonc
"vault": {
  "collect_enabled": true,
  "upload_enabled": true,
  "contributor_nickname": "",
  "notify_start_end": false,
  "recommend_enabled": true,
  "recommend_min_samples": 3,
  "recommend_send_game_message": true,
  "stats_sync_hours": 6,
  "debug_log": false
}
```

---

## 9. 与第一部分的关系

| 依赖 | 说明 |
|---|---|
| **内容分类层** | 第一部分建的 `ClassifyContent` 是第二部分的地基（`0039` 多义、`0839` 多义） |
| **0039 战利品** | 采集器要拿到「本层第一个物品」，与出货统计共用同一份解析结果 |
| **数据库** | 采集数据独立存表，不混入 `loot_items`，避免口径互相污染 |
| **悬浮窗** | 两部分的 UI 改动要合并规划，避免改两次 |

**建议顺序**：第一部分阶段 1（分类层）→ 第二部分采集 → 第一部分其余 → 第二部分推荐 UI。

理由：分类层是两边共同的地基，先做能省一次返工。

---

## 10. 实施顺序

| # | 内容 | 验收 |
|---|---|---|
| 1 | `treasure_maps.json` + 注册表加载 | 10 个区域名全部能解析到 map_id |
| 2 | 采集状态机移植（选门图） | 喂假日志，层/怪/物品/门/结果全部正确 |
| 3 | 方向判定泛化（2/3 门） | 单测：两种门数的 ID 算术 |
| 4 | 怪物学习器 | 未知怪进 pending，确认后生效 |
| 5 | Schema v2 上传 + 重试 | 假服务器验证 body 与认证头 |
| 6 | sync.php 拉取 + 缓存 | 假响应验证解析与降级 |
| 7 | 推荐引擎 | 用真实 stats_cache 验证 G10 输出 |
| 8 | 悬浮窗推荐卡片 | 截图 |
| 9 | 设置页（开关/名单/阈值） | 交互可用 |
| 10 | 盘子玩法采集 | 待真实日志确认字段后实现 |

---

## 11. 已确认 / 待确认

### 已确认

| 项 | 结论 |
|---|---|
| 特殊图 id | `G10_DEEP`（深层）、`G10_PLATE`（神殿） |
| 梦羽宝境/宝殿 | **两个不同副本**：`G12`（梦羽宝境，开门）、`G12_PLATE`（梦羽宝殿，盘子） |
| 2 门图方向 | 区分左/右 |
| 网页前端 | 本期一并改（index/layer/map.php） |
| 服务端改造 | 先于客户端，已 SSH 连通，改动前备份至本地 `_server_backup/deep` |

### 待确认

1. **盘子玩法的关键日志**：进入下一层的提示文本、交互物触发消息码。
   需要一次 G15/G18/G12宝殿 的真实 Debug 日志。
2. **`G10_PLATE` / `G15` / `G18` / `G12宝殿` 的层数上限**（用于 UI 进度显示，不影响统计）。
3. **服务端前端页面兼容**：改成 `map_id` 后旧的 `type=deep|normal` 链接会失效，
   是否需要 301 式重定向老链接（外部可能有人收藏了）。

---

## 12. 服务端改造计划

### 12.1 现状

| 文件 | 大小 | 需改 |
|---|---|---|
| `upload.php` | 9.8 KB | ✅ map_type → map_id/mode |
| `update_cache.php` | 23.9 KB | ✅ 全文按 map_type 分组 → 按 map_id |
| `lib.php` | 9.1 KB | ✅ `d_doors()`、`d_layer_icon()`、怪物图标 |
| `sync.php` | 3.9 KB | ⚠️ 基本不用改（只转发 summary.json） |
| `index.php` | 22.5 KB | ✅ 前端 map_type 参数 |
| `layer.php` | 18.2 KB | ✅ 同上 |
| `map.php` | 16.4 KB | ✅ 同上 |
| `init_db.php` | 1.1 KB | ✅ 建表加新列 |

### 12.2 数据库迁移

新增 `data/migrate_v2.php`（一次性脚本，不挂 web 入口）：

```php
ALTER TABLE tasks ADD COLUMN map_id TEXT;
ALTER TABLE tasks ADD COLUMN mode TEXT;
ALTER TABLE tasks ADD COLUMN door_count INTEGER;
ALTER TABLE tasks ADD COLUMN schema_version INTEGER DEFAULT 1;
ALTER TABLE layers ADD COLUMN door_result TEXT;
ALTER TABLE layers ADD COLUMN door_guaranteed INTEGER DEFAULT 0;
ALTER TABLE layers ADD COLUMN plate_json TEXT;

-- 旧数据映射
UPDATE tasks SET map_id='G10_DEEP', mode='door', door_count=3, schema_version=1
  WHERE map_type='deep';
UPDATE tasks SET map_id='G10',      mode='door', door_count=2, schema_version=1
  WHERE map_type='normal';

-- layers.success: 3=guaranteed → door_guaranteed=1 + result='success'
UPDATE layers SET door_guaranteed=1 WHERE success=3;
UPDATE layers SET door_result = CASE success
    WHEN 1 THEN 'success'
    WHEN 0 THEN 'fail'
    ELSE 'unknown' END
  WHERE success IS NOT NULL;
```

> `map_type` 列**保留不删**，作为历史痕迹；新数据写 `map_id`，`map_type` 留空。
> 这样万一要回滚，旧代码仍能读到旧数据。

### 12.3 实施顺序

| # | 步骤 | 验证 |
|---|---|---|
| 1 | 备份（已完成，本地 `_server_backup/deep`） | — |
| 2 | 写 `migrate_v2.php`，在副本库上跑 | 记录数不变，新旧字段对应正确 |
| 3 | 改 `upload.php` 支持 schema 2（同时兼容接收 v1） | 用假请求测试 |
| 4 | 改 `update_cache.php` 按 map_id 聚合 | summary.json 结构正确 |
| 5 | 改 `lib.php` 的 `d_doors`/图标 | 页面不报错 |
| 6 | 改三个前端页面的参数 | 各图都能打开 |
| 7 | 同步上线 | 用真实客户端验证 |

### 12.4 回滚方案

`_server_backup/deep` 是改造前完整快照。若上线后出错：

```
1. 停 IIS 或改 web.config 限制访问
2. 用备份覆盖回 C:\inetpub\wwwroot\FF14ds\WBKJ\deep
3. 数据库 g10.sqlite 也一并回滚（备份里含线上库）
```

> ⚠️ 备份里的 `data/g10.sqlite` 是**下载那一刻**的快照。
> 上线期间会产生新数据，回滚会丢失这部分（但都是可重采的采集数据）。
