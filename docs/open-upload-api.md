# 挖宝数据开放 API

本接口用于第三方程序向 **宝库观测站** 上传 FF14 挖宝（宝物库）数据，并允许使用同一把开放 API 密钥读取预测数据。  
官方 ACT 插件仍使用原有的 `X-Auth-Key` 通道和 `recommend.php` 旧双密钥通道；本规范描述开放 API 的 `X-API-Key` 通道。

> 本文档只保存在代码仓库中，没有公开网站页面。

## 1. 接口地址

```http
POST https://heikadi.top/FF14ds/WBKJ/deep/upload.php
Content-Type: application/json; charset=utf-8
X-API-Key: <secret>
X-Source-Version: <tool-version>
```

- 只支持 **HTTPS** 与 `POST`；
- 请求头中的 `X-API-Key` 必须来自管理员在后台「开放API」中生成的密钥；
- 同一个请求不能同时携带 `X-API-Key` 和旧接口的 `X-Auth-Key`；
- 请求体必须是 JSON，且 `schema` **必须为 `2`**（开放 API 不接受 v1）。

## 2. 请求头

| Header | 必填 | 说明 |
|---|---|---|
| `Content-Type` | 是 | `application/json; charset=utf-8` |
| `X-API-Key` | 是 | 后台生成的密钥（`vh_` 开头） |
| `X-Source-Version` | 是 | 调用方工具版本，1-64 位，只能包含字母、数字、`.`、`_`、`+`、`-` |
| `User-Agent` | 否 | 建议填写工具名/版本，便于排查 |

**来源标识 `source` 不需要也不能由请求体指定**：服务端直接使用该 `X-API-Key` 绑定的来源，防止伪造或冒名。
每次请求实际使用的密钥 ID 也会记录在任务上。

## 3. 请求体

结构与官方插件 schema v2 一致：

```json
{
  "schema": 2,
  "map_id": "G8",
  "zone_name": "水城宝物库",
  "mode": "door",
  "door_count": 2,
  "start_time": "2026-12-20T19:00:00+08:00",
  "end_time": "2026-12-20T19:10:00+08:00",
  "end_reason": "finish",
  "contributor": "匿名",
  "party_ids": ["1002CAB5", "10026B24"],
  "layers": [
    {
      "layer_num": 1,
      "monster": "水城…",
      "monsters": ["水城…"],
      "monster_id": null,
      "special_monsters": [
        {"name": "哥布林寻宝猎人", "count": 1}
      ],
      "items": ["…"],
      "door": {
        "chosen": "左",
        "result": "success",
        "guaranteed": false,
        "time": "2026-12-20T19:02:00+08:00"
      },
      "plate": null,
      "transform": false
    }
  ]
}
```

### 字段说明

| 字段 | 类型 | 必填 | 说明 |
|---|---|---:|---|
| `schema` | int | 是 | 固定 `2` |
| `map_id` | string | 是 | 必须是下表中的已知地图 |
| `zone_name` | string | 否 | 区域名；服务端可按注册表校正/识别地图 |
| `mode` | string | 是 | `door`（选门）或 `plate`（盘子） |
| `door_count` | int | 是 | 0/2/3；须与注册表一致 |
| `start_time` | string | 是 | ISO 8601 时间，建议带时区 |
| `end_time` | string | 否 | ISO 8601 时间；仅用于展示与结束时间补全，不参与内容去重 |
| `end_reason` | string | 否 | 如 `finish`、`bottom`、`leave`、`deep_split`、`plugin_unload` |
| `contributor` | string | 否 | 贡献者显示名，默认 `匿名` |
| `party_ids` | array | 否（兼容旧客户端） | 0-8 个 8 位十六进制队伍成员 Entity ID；允许空数组或省略；非空时参与精确判重 |
| `layers` | array | 是 | 层数据数组，至少 1 层，最多 50 层 |

### 接受的 `map_id`

| map_id | 地图 | 模式 | 门数 |
|---|---|---|---:|
| `G8` | 水城宝物库 | door | 2 |
| `G10` | 运河宝物库 | door | 2 |
| `G10_DEEP` | 运河宝物库深层 | door | 3 |
| `G10_PLATE` | 运河宝物库神殿 | plate | 0 |
| `G12` | 梦羽宝境 | door | 2 |
| `G12_PLATE` | 梦羽宝殿 | plate | 0 |
| `G14` | 惊奇百宝城 | door | 2 |
| `G15` | 厄尔庇斯育体宝殿 | plate | 0 |
| `G17` | 加加财富天坑 | door | 2 |
| `G18` | 巡梦金库 | plate | 0 |

`UNKNOWN` 不接受；开放 API 会直接拒绝未知地图。

### `party_ids`（可选）与精确判重

队伍 ID 的日志解析、快照时机与第三方同步细节另见 [`party-id-protocol.md`](party-id-protocol.md)。

为了兼容尚未升级的客户端，`party_ids` **允许为空数组或省略**；此时服务端使用下面的内容兜底去重。若提供，则必须是 1-8 个 8 位十六进制 Entity ID，非空队伍 ID 会优先参与 `party_hash` 精确判重。

`party_ids` 用于服务端生成 `party_hash` 并入库保存。当前官方插件的组成方法是：

1. 来源是 ACT 日志的 `PartyList` 行（网络日志为 `11|timestamp|count|id1|id2|...`）：
   ```
   PartyList 0B:8:100227A5:1002B631:10019565:1001FFCD:100198AC:10026B24:1001FAB8:100273B6
   ```
2. 每个成员 ID 是 **8 位十六进制 Entity ID**（例：`1002B631`），不包含名字、服务器名、序号或自造 ID；
3. 取当前队伍成员 ID（包含自己），去重；任务开始时快照，之后 `PartyList` 更新则同步到当前任务；排序由服务端完成，但提交前建议先按字符串排序；
4. 如果没有 `PartyList`（单人/无法取得队伍列表），用 `ChangePrimaryPlayer`（`02:entityId:name`）里的自己 Entity ID 作为唯一元素；
5. 最多 8 个 ID；可以为空数组或省略；非空 ID 格式不合法会被 400 拒绝。

服务端计算：

```php
sort($party_ids);
$party_hash = md5(implode(',', $party_ids));
```

**同一队伍要命中精确去重，必须使用同一组 Entity ID**；用名字/世界/随机 ID 会导致 `party_hash` 对不上。当前官方使用 `PartyList` 快照，取不到时回退自己的 Entity ID；跨工具组成不一致时精确层会漏判，但仍会进入内容兜底。精确层要求同 `map_id`、同 `mode`，`start_time` 相差 ≤5 秒。

精确层命中后，如果两边层数不同，服务端会先用下面内容兜底的缺层对齐规则判断能否正确合并；能唯一对齐时按较长一侧的层号合并，不能对齐时沿用按相同 `layer_num` 合并的兼容行为。

官方插件 **1.2.2.15** 起按上述方法发送 `party_ids`；1.2.2.14 及更早版本发送空数组，只走内容兜底。空 `party_ids` 永远不参与精确匹配，避免所有旧任务共用 `md5('')` 被误并。

### `layers[]` 字段

| 字段 | 类型 | 说明 |
|---|---|---|
| `layer_num` | int | 层号 |
| `monster` | string | 代表普通怪 |
| `monsters` | array<string> | 本层普通怪列表 |
| `special_monsters` | array | `[{ "name": "...", "count": 1 }]` |
| `items` | array<string> | 本层战利品列表 |
| `door` | object / null | 选门结果：`chosen`（左/中/右）、`result`（success/fail/unknown）、`guaranteed`、`time` |
| `plate` | object / null | 盘子玩法对象，按现有 schema v2 结构 |
| `transform` | bool | 本层是否出现「召唤式变动 / 层级变化」 |

归一化规则（服务端会执行）：

- 2 门图 `door.chosen` 只接受 `左` / `右`；3 门图只接受 `左` / `中` / `右`；
- `plate` 图忽略门字段；
- `result` 只能是 `success` / `fail` / `unknown`；
- 没有怪物、门、物品、特殊怪的层会被丢弃；
- 特殊怪按后台白名单归位；物品在上传阶段原样入库，不在上传时按白名单剔除，统计/展示阶段再按白名单过滤；
- 重复上传识别分两层，先精确、后兜底：
  1. **队伍 ID 精确去重**：`party_ids` 非空时，要求 `party_hash` 相同且 `map_id`、`mode` 相同，`start_time` 相差 ≤5 秒；空 `party_ids` 不参与这一层；
  2. **内容兜底去重**：精确层未命中的，再按同 `map_id`、同 `mode`、`start_time` 相差 ≤10 秒查找；逐层按以下规则判断：
     - **层数相同**：按相同 `layer_num` 逐层比较；
     - **层数不同**：不再直接拒绝，允许缺少开头、结尾或中间层的短记录整体对齐到长记录。短记录必须至少 2 层，层号差为固定偏移量；短记录的每一层都要能映射到长记录并符合下面的逐层规则，且至少 2 个映射层有强证据（门方向、普通怪、特殊怪至少一项两边都有记录且相同）；只接受唯一一个满足条件的偏移量，存在多个可能偏移时不合并；
     - **已记录值冲突则否决**：两边都有选定门方向时方向必须相同；两边都有普通怪集合时必须相同；两边都有特殊怪集合时必须相同；
     - **未记录不算冲突**：一边门方向未知/缺失，或一边普通怪/特殊怪为空时，不因此否决；
     - **每层至少有一项已知内容重合**：门方向、普通怪、特殊怪、物品至少一项两边都有记录且相同；选门方向未知时，由怪物/物品的逐层重合来确认；
     - 普通怪与特殊怪分开比较；忽略出现顺序、重复和数量；
     - 物品只作为辅助证据，两边物品不同不会直接否决；
     - 不比较 `end_time`、开门结果、保送标记和变动标签；
- 命中重复后按层合并（谁的信息全保留谁），不会直接覆盖已有数据；缺层对齐时以较长记录的层号为准，保留原有任务 ID。

## 4. 响应

成功和常见状态都返回 JSON：

```json
// 200 新增成功
{"status":"success","message":"Data uploaded","schema":2,"map_id":"G8","layers":3,"source":"other-tool"}

// 200 同一趟重复上传，按层合并
{"status":"merged","message":"已按层合并（新增 1 层 / 补全 2 层）","source":"other-tool"}

// 200 来源停用/隔离、地图暂停：数据被忽略，客户端不应重试轰炸
{"status":"ignored","message":"Source other-tool is disabled or quarantined"}
```

错误响应：

| HTTP | 示例 `status` | 说明 |
|---:|---|---|
| 400 | `error` | JSON 格式错误、schema 不是 2、未知地图、缺字段、无有效层等 |
| 401/403 | `rejected` | 密钥缺失/无效、密钥停用、来源未配置 |
| 413 | `error` | 请求体超过 1MB |
| 429 | `rate_limited` | 超过该密钥的限速；响应带 `Retry-After` |
| 500 | `error` | 服务端/数据库异常 |

`verify_api_key` 在鉴权时会返回 `403 rejected`（无效/停用密钥）。  
来源被停用或隔离时返回 **200 ignored**，避免客户端反复重试；客户端看到 `ignored` 后应停止发送该来源的数据。

## 5. 限速与大小限制

- 每把密钥有独立限速 `rate_limit_seconds`（后台生成密钥时设置，默认 1 秒/次；`0` 表示不限制）；
- 超限返回 429，`Retry-After` 为需要等待的秒数；
- 请求体最大 1MB；
- 单次最多 50 层。

## 6. 来源与密钥

- 每个密钥绑定一个来源 `source`；
- 管理员在后台「开放API」页面可以：
  - 新增来源；
  - 为来源生成密钥（密钥只显示一次，服务端只保存 SHA-256）；
  - 停用/启用密钥；
  - 轮换密钥（旧密钥立即失效）；
  - 删除密钥；
  - 停用/启用来源；
  - **隔离**来源（后续上传返回 ignored，已有任务从统计中排除）；
  - 解除隔离；
  - **删除来源数据**（仅隔离状态下可用；删除前自动备份数据库）。
- 任务入库时记录：
  - `source`：来源标识（由密钥绑定，不采信请求体）；
  - `source_version`：`X-Source-Version`；
  - `api_key_id`：实际使用的密钥；
- 任务数据隔离基于 `tasks.quarantined`；隔离来源后统计缓存重建时排除这些任务，贡献者汇总也会重算。

## 7. 示例

```bash
curl -X POST 'https://heikadi.top/FF14ds/WBKJ/deep/upload.php' \
  -H 'Content-Type: application/json; charset=utf-8' \
  -H 'X-API-Key: vh_xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx' \
  -H 'X-Source-Version: 1.0.0' \
  -H 'User-Agent: OtherTool/1.0.0' \
  -d @payload.json
```

## 8. 读取预测数据 API

开放 API 密钥也可以读取站点当前的预测数据（与 `recommend.php` 相同的投影），用于第三方工具做选门/盘子建议。

```http
GET https://heikadi.top/FF14ds/WBKJ/deep/recommend.php?map=G8&version=<data_version>
X-API-Key: <secret>
```

- 只需要 `X-API-Key`，不需要旧接口的 `X-Client-Key` / `X-Auth-Key`；
- 如果同时携带旧通道的密钥头，返回 400；
- 查询参数与旧 `recommend.php` 相同：
  - `map`：可选，只返回指定地图（如 `G8`、`G10_DEEP`）；
  - `version`：可选，客户端已缓存的 `data_version`；相同则返回 `{"schema":1,"unchanged":true,"data_version":"..."}`；
- 响应结构仍是 `recommend.php` 原有的 schema 1 投影：
  - `maps.<map_id>.layers.<layer>.overall` / `combos` / `overall_doors`；
  - `maps.<map_id>.plate.<layer>`；
  - `allowed_monsters` / `allowed_specials` / `allowed_items` / `monster_freq`。
- 预测数据由后台缓存生成，已经排除被隔离来源和 `UNKNOWN` 地图的数据；
- 读取接口不使用上传的 `last_used_at` 限速；但**密钥停用**或**来源停用/隔离**时直接返回 403，不会返回预测数据；
- 读取会使该密钥的 `request_count` +1，便于后台查看使用量。

示例：

```bash
curl 'https://heikadi.top/FF14ds/WBKJ/deep/recommend.php?map=G10'
  -H 'X-API-Key: vh_xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx'
```

## 9. 注意事项

- 不要在日志、截图、代码仓库中暴露完整密钥；如泄露，请在后台立即轮换或删除；
- 不要把官方插件的 `X-Auth-Key` 拆出来复用，也不要把本接口密钥用在不同来源的多个程序上；
- 新来源默认直接计入统计（后台创建后可随时隔离）；
- 官方插件通道继续按原 UA/版本规则工作，不受本规范影响。