# SkipDB.tv 片头片尾数据源接入方案

> 范围：为神医助手（StrmAssistant，`StrmAssistantLite`，GUID `63c322b7-a371-41a3-b11f-04f8418b37d8`）新增「SkipDB.tv 片头片尾数据源」。
> 性质：调研 + 方案设计。不含任何功能代码改动，未提交、未推送，未触碰 8096 生产 / 18096 测试容器。
> 日期：2026-12-06。基线分支 `port/emby-4.10-stable`，HEAD `9d4e466`（v1.1.3）。

---

## 一、调研结论

### 1.1 SkipDB.tv 是什么（实测确认）

- SkipDB.tv 是一个**开源、众包的跳过时间戳数据库**，覆盖电影和剧集，数据类型为四类可跳过片段：**intro（片头）、recap（前情回顾）、outro（片尾）、preview（下集预告）**。
- 站点自称规模：**131.2k+ 已审核片段、68.8k+ 集覆盖**（首页实时数据）。
- 代码 AGPL-3.0（仓库 `github.com/SkipDB-TV/skipdb`，TypeScript，2026-12-05 仍有提交，活跃维护）；数据 ODbL 1.0 + reciprocity。README 明确「每日公开数据 dump 到 GitHub Releases」，数据永不闭源。
- 查询主键是 **IMDb id**（电影与剧集通用），时间戳以**毫秒**存储/返回，精度 0.1 秒。
- **读取 API 完全开放、无需 Key**，限流 120 次/分钟；写入（提交/编辑/删除/投票）需要会话或 API Key，我们**只读不写，无需任何鉴权**。

### 1.2 公开 API 实测结果（2026-12-06 直连探测）

Base URL：`https://api.skipdb.tv`

**GET `/api/segments`（核心端点，读取无需鉴权，120 req/min）**

查询参数：

| 参数 | 说明 |
|---|---|
| `imdb_id` * | 必填，如 `tt0903747` |
| `season` / `episode` | 剧集用；**电影两者都省略** |
| `type` | 可选，`intro|recap|outro|preview`，省略则返回全部四类 |
| `duration` | **秒**，强烈建议传；启用「流版本智能平移」（stream-aware matching / smart offset shift）——当请求的流时长与提交时记录的时长不一致时，SkipDB 会自动平移时间戳，返回 `match` 质量 |
| `adjust` | `conservative|greedy|none`，默认 conservative（只允许向前平移，永不把跳过按钮放晚） |

响应示例（实测）：

```json
{
  "imdb_id": "tt0903747", "season": 1, "episode": 1,
  "segments": {
    "intro":  {"start_ms": 229500, "end_ms": 246500, "adjusted": false, "offset_ms": 0, "match": "exact", "confidence": 0.9},
    "recap": null,
    "outro":  {"start_ms": 3434000, "end_ms": 3500000, "adjusted": false, "offset_ms": 0, "match": "exact", "confidence": 0.9},
    "preview": null
  },
  "intro_length_estimate_ms": 17000
}
```

- 每段字段：`start_ms`、`end_ms`、`match`（`exact|shifted|agnostic|out-of-range`）、`adjusted`、`offset_ms`、`confidence`（0–1）。
- `match` 含义：`exact` 时长匹配（差 <2s）；`shifted` 时长差 <15s 且时间已平移；`agnostic` 未传 duration 无比较；`out-of-range` 差异太大、时间点不可信，**应视为不可用**（实测传错 duration 时 outro 返回 out-of-range、confidence 降到 0.6）。
- `outro`（片尾）`end_ms` 可省略，默认到流结束；若距流时长 10s 内会自动吸附。
- `intro_length_estimate_ms`：该季片头长度的中位估计（需 80% 集在 15s 内一致才返回），可用于「无片头数据时提供约 X 秒跳过」的降级提示（可选功能）。
- 片段约束：intro/recap 最长 5 分钟，outro/preview 最长 15 分钟，最短 5 秒；`start_ms=0, end_ms=0` 为「确认该集无此片段」的哨兵值。

**其他端点（文档存在，实测 404，当前未上线，需后续确认）**

- `GET /api/titles/search?q=`（名称/IMDb 搜索，文档称代理 TMDB）——实测 404。
- `GET /api/titles/{imdbId}`（标题元数据 + 覆盖矩阵）——实测 404。
- `GET /api/dump`（全量数据 dump）——实测 404；README 称每日 dump 发 GitHub Releases，可作离线批量导入的备选，但当前无法实测格式。

**写端点**（本方案不涉及，仅记录）：`POST /api/segments`、`PATCH/DELETE /api/segments/{id}`、`POST /api/segments/{id}/vote`，需 `Authorization: Bearer skdb_...` 或 `X-API-Key`；匿名 Key 经 `POST /api/keys/anonymous` 获取（每 IP 5 个/小时）。

### 1.3 查不到 / 需后续确认的信息

1. **`/api/dump` 与 `/api/titles/*` 三个端点文档存在但实测 404**——数据 dump 的实际格式、可用性，以及名称搜索能力，目前无法从公开渠道确认；若后续需要离线缓存或按名称解析，需再探测或等端点上线（README 的 GitHub Releases 每日 dump 是备选通道）。
2. **数据更新频率**：无公开说明，仅知「每日 dump」与众包提交 + 社区审核机制；单条数据的审核/上线时效未知。
3. **Pro 版（StrmAssistantPro v3.0.0.59）实际用了哪些端点与字段**：闭源无法还原，本方案以公开 API 为准，不假设其内部实现。
4. **TMDB 原生查询**：文档仅支持 `imdb_id`；名称搜索端点未上线，因此只能沿用本插件现有的「IMDb 优先 + 本地库内 TMDB/TVDB 回退解析」链路。

---

## 二、现有片头片尾体系盘点

### 2.1 关键文件

| 文件 | 职责 |
|---|---|
| `StrmAssistant/Common/IntroDbApi.cs` | **现有外部数据源**：双源查询（introdb.app 主、theintrodb.org v4 备），IMDb 索引，磁盘缓存，熔断限速，写章节标记 |
| `StrmAssistant/Options/IntroDbOptions.cs` | IntroDb 配置项（开关、写标记开关、置信度阈值、缓存天数） |
| `StrmAssistant/Options/IntroSkipOptions.cs` | 片头片尾总配置（含 `IntroDbOptions` 嵌套、库/用户/客户端范围、标记时长约束） |
| `StrmAssistant/Common/ChapterApi.cs` | 章节标记读写：`MarkerSuffix = "#SA"`、`MarkerWriteLock`、IntroStart/IntroEnd/CreditsStart 的读写/清除 |
| `StrmAssistant/Common/IntroMarkerHelper.cs` | 标记规范化：最短/最长时长、padding、超界丢弃 |
| `StrmAssistant/Common/FingerprintApi.cs` | 指纹检测管线；`UpdateIntroMarkerForSeason`（剧集，含重检 `RedetectIntroForSeason`）在指纹检测**前**先调 `IntroDbApi.ApplyToSeasonAsync` |
| `StrmAssistant/Common/LibraryApi.cs` | `RefreshMovieMetadata` 中调 `IntroDbApi.ApplyToMovieAsync`（电影片尾） |
| `StrmAssistant/Plugin.cs`（~834 行） | 电影刷新事件中调 `ApplyToMovieAsync` |
| `StrmAssistant/IntroSkip/PlaySessionMonitor.cs` / `PlaySessionData.cs` | 播放侧消费：播放开始时经 `ChapterApi` 读标记，会话内更新 IntroStart/IntroEnd/CreditsStart，驱动跳过逻辑 |
| `StrmAssistant/Common/SourceBackoff.cs` | 按源熔断退避（IntroDbApi 已用，SkipDB 可直接复用） |
| `StrmAssistant/Common/ProxyApi.cs` | HTTP 代理包装（`ProxyApi.Wrap(httpClient)`，SkipDB 沿用） |
| `StrmAssistant/ApiFactory.cs`（~240 行） | `IntroDbApi` 实例化与注入 |
| `tests/StrmAssistant.Verification/` | 验证测试工程（含 `SourceBackoffHttpTests.cs`，HTTP/退避行为有测试基线） |

### 2.2 现有数据源工作方式（IntroDbApi 内部结构）

- **源枚举** `SegmentSource { Primary, Secondary }`，各源独立熔断（`SourceBackoff`，键 `"introdb:Primary"/"introdb:Secondary"`）、共用全局 `RequestGate`（500ms 请求间隔）、10s 超时。
- **查询链**：先主源，主源无可用数据再问备源；按**段类型**合并（主源有则用主源，主源缺的段类型用备源补），去重。
- **缓存**：内存字典 + 磁盘 `StrmAssistant.IntroDb.json`（插件配置目录下），原子写（tmp+File.Replace），按 `CacheExpiryDays`（默认 30 天）过期裁剪；404 视为「确认无数据」可缓存，传输失败不缓存。
- **标记写入**：解析结果统一转成 `IntroDbCacheEntry`（IntroStartMs/IntroEndMs/IntroConfidence + OutroStartMs/OutroEndMs/OutroEndOpen/OutroConfidence），经 `ApplyMarkers` 走**同一套章节标记存储**：`ChapterApi.MarkerWriteLock` 内加锁、只覆盖本插件自己写的 `#SA` 标记、经过 `IntroMarkerHelper.TryNormalizeRange` 与置信度/时长校验后写 IntroStart/IntroEnd/CreditsStart 章节。
- **IMDb 解析**：`ResolveImdbId`——优先条目自带 IMDb id；仅 TMDB/TVDB 匹配的条目在**本地库内**查找带 IMDb id 的同名条目回退，不额外调外部服务。

### 2.3 调用链（SkipDB 接入后复用同一条链，无需改调用点）

- 剧集：`RedetectIntro` / 扫描触发 → `FingerprintApi.UpdateIntroMarkerForSeason` → `IntroDbApi.ApplyToSeasonAsync` →（新增：SkipDB 作为第三源查询）→ 写标记 → 指纹检测只补缺标记的集。
- 电影：`LibraryApi.RefreshMovieMetadata` / `Plugin.cs:834` → `IntroDbApi.ApplyToMovieAsync` →（新增：SkipDB 电影片尾查询）→ 写插件自己的电影片尾存储。
- 播放：`PlaySessionMonitor` → `ChapterApi.GetIntroStart/GetIntroEnd/GetCreditsStart`——SkipDB 写入的标记天然被识别（同 `#SA` 后缀、同锁、同消费路径）。

**结论：接入点就是 `IntroDbApi` 内部的数据源层，下游存储/播放/配置全部复用。**

---

## 三、接入方案设计

### 3.1 总体思路

**在 `IntroDbApi` 内部新增第三个数据源（SkipDB.tv），把现有「主/备二元源」泛化为「按优先级排列的多源链」，下游缓存、合并、落盘、写标记逻辑全部复用。**

不引入跨文件的新抽象层（避免大改），采用最小侵入方案：

1. `SegmentSource` 枚举扩展为 `Primary | Secondary | SkipDb`；
2. `RequestSegmentsAsync` 的查询链在现有两源之后追加 SkipDB（也可配置为优先级更高，见 3.4）；
3. `BuildUrl` / 解析函数新增 SkipDB 分支（新 DTO + 解析映射）；
4. 缓存键加**源前缀**，使三源原始结果各自缓存、互不覆盖；
5. 合并逻辑（`MergeEntries`）泛化为「按段类型、按优先级取第一个有该段类型的源」。

### 3.2 SkipDB 响应 → 内部统一模型映射

SkipDB 的四类片段中，本插件只消费两类，映射到现有 `IntroDbCacheEntry`：

| SkipDB 字段 | 内部字段 | 说明 |
|---|---|---|
| `segments.intro.start_ms / end_ms` | `IntroStartMs / IntroEndMs` | 片头 |
| `segments.intro.confidence`（0–1） | `IntroConfidence`（×100） | 与现有百分比口径统一；0 视为未提供，沿用 `PassesConfidence` |
| `segments.outro.start_ms / end_ms` | `OutroStartMs / OutroEndMs` | 片尾 |
| `segments.outro` 缺 `end_ms` | `OutroEndOpen = true` | 「到流结束」，与 theintrodb.org 的开放结尾语义一致 |
| `segments.outro.confidence`（0–1） | `OutroConfidence`（×100） | 同上 |
| `segments.recap / preview` | 忽略 | 插件无对应标记类型，解析时跳过（可记 Debug 日志） |

**新增匹配质量处理（SkipDB 独有，需配置化）：**

- `match = out-of-range`：时间点不可信，默认**整段丢弃**（新增开关 `SkipDbRejectOutOfRange`，默认 true）；
- `match = exact / shifted / agnostic`：正常接受；`shifted`/`agnostic` 的置信度可酌情下调（如 ×0.9，配置化 `SkipDbShiftedConfidencePenalty`，默认不启用，一期可先不做）；
- 404 → `Found = false`（可缓存的否定结果）；429/5xx/超时 → 不缓存 + `SourceBackoff` 熔断，与现有源同路径。

**duration 智能匹配（SkipDB 独有能力，建议默认开启）：**

- 查询时传入条目时长：`duration = item.RunTimeTicks / TicksPerSecond`（秒），剧集与电影均支持；
- 无时长时跳过该参数，SkipDB 返回 `match=agnostic`，仍可正常使用（容错路径）；
- 时长传错会返回 `out-of-range`——由上面的质量过滤兜底。

**可选扩展（一期不做，留扩展位）：** `intro_length_estimate_ms` 可用于「该集暂无片头数据时，提供约 X 秒跳过的降级提示」，需要新增标记语义，风险较高，建议后续单独立项。

### 3.3 数据源扩展设计（关键接口要点）

在 `IntroDbApi.cs` 内（或拆出 `Common/IntroDbSources.cs`）新增：

```csharp
// 枚举扩展
private enum SegmentSource { Primary, Secondary, SkipDb }

// SkipDB 请求构造（现有 BuildUrl 的第三分支）
// https://api.skipdb.tv/api/segments?imdb_id={id}[&season=&episode=][&duration=秒数]
// 剧集：imdb_id + season + episode + duration
// 电影：imdb_id + duration（省略 season/episode）

// SkipDB 解析 DTO（snake_case，与现有 DTO 风格一致）
public class SkipDbSegments
{
    public string imdb_id { get; set; }
    public int? season { get; set; }
    public int? episode { get; set; }
    public SkipDbSegment intro { get; set; }
    public SkipDbSegment recap { get; set; }
    public SkipDbSegment outro { get; set; }
    public SkipDbSegment preview { get; set; }
    public int? intro_length_estimate_ms { get; set; }
}
public class SkipDbSegment
{
    public int? start_ms { get; set; }
    public int? end_ms { get; set; }
    public bool? adjusted { get; set; }
    public int? offset_ms { get; set; }
    public string match { get; set; }   // exact|shifted|agnostic|out-of-range
    public double? confidence { get; set; }
}
```

**缓存键改造：** 现有键 `tv|imdb|S|E` / `movie|imdb` 改为带源前缀，如 `skipdb|tv|tt0903747|1|1`、`skipdb|movie|tt0110912`，三源各自缓存互不覆盖；`IntroDbCacheStore` 结构不变（条目可加 `Source` 字段便于排查）。

**合并逻辑：** 保持「每段类型独立、按源优先级取第一个有该段类型者」的语义，优先级默认 `Primary > Secondary > SkipDb`（可配置为 SkipDB 优先，见 3.4）。`MergeEntries` 泛化为对源列表的顺序归并。

### 3.4 与现有配置/逻辑的整合点

**新增配置项（新增 `Options/SkipDbOptions.cs`，挂在 `IntroSkipOptions` 下，与 `IntroDbOptions` 平级，走 Emby 通用设置页自动渲染）：**

| 配置项 | 默认 | 说明 |
|---|---|---|
| `EnableSkipDb` | `false` | 总开关，**默认关闭**，开启后才查询 SkipDB |
| `SkipDbDurationMatching` | `true` | 是否传 `duration` 做流版本智能匹配 |
| `SkipDbRejectOutOfRange` | `true` | `match=out-of-range` 的段直接丢弃 |
| `SkipDbTimeoutMs` | `10000` | 请求超时（可复用现有 10s 常量，独立配置更稳妥） |
| `SkipDbPriority` | `Last` | 源优先级：`Last`（兜底，推荐）/ `First`（首选） |

**复用现有配置（不重复造轮子）：** `IntroDbOptions.MinimumConfidencePercent`（置信度过滤）、`IntroDbOptions.CacheExpiryDays`（缓存过期）、`IntroSkipOptions.IntroMarkerMinDurationSeconds/MaxIntroDurationSeconds/IntroMarkerPaddingSeconds/MaxCreditsDurationSeconds`（标记规范化）——SkipDB 数据走同一套 `ApplyMarkers → IntroMarkerHelper` 约束。若希望 SkipDB 独立控制缓存期，可加 `SkipDbCacheExpiryDays`，否则复用即可。

**复用现有机制（零改动）：**

- 熔断退避：`SourceBackoff`，新键 `"introdb:SkipDb"`（与主备源互不影响）；
- HTTP：`ProxyApi.Wrap` + `IHttpClient`，全局 `RequestGate` 限速（SkipDB 120 req/min 远高于插件实际用量，仍维持串行门）；
- 标记写入：`ChapterApi.MarkerWriteLock` + `IsMarkerAddedByIntroSkip`（只覆盖本插件 `#SA` 标记）+ 时长/置信度校验——SkipDB 写的标记与指纹检测、IntroDb 写的标记完全同构；
- 电影路径：SkipDB 支持电影 outro，写入插件现有 `_movieEntries` 存储（`GetMovieOutro` 可被未来展示面复用）；
- 重检命令：`RedetectIntro` 已走 `UpdateIntroMarkerForSeason` → 自动包含 SkipDB 查询。

### 3.5 需要新增/修改的文件清单

**新增：**
- `StrmAssistant/Options/SkipDbOptions.cs`——SkipDB 配置项；
- `Resources` 中对应 DisplayName/Description 资源项（沿用现有 `Resources.Designer.cs` 模式，中英文资源）；
- （可选）`StrmAssistant/Common/IntroDbSources.cs`——若选择把三源的请求/解析拆成独立类，便于单测；不拆则全部留在 `IntroDbApi.cs`。

**修改：**
- `StrmAssistant/Common/IntroDbApi.cs`——枚举扩源、`BuildUrl` 第三分支、`SkipDbSegments/SkipDbSegment` DTO、解析映射、缓存键加源前缀、`RequestSegmentsAsync`/`MergeEntries` 泛化为三源链；
- `StrmAssistant/Options/IntroSkipOptions.cs`——挂载 `SkipDbOptions` 属性；
- `StrmAssistant/Properties/Resources.*.resx`——新增文案资源（若拆文件则不涉及）；
- `tests/StrmAssistant.Verification/`——新增 SkipDB 解析/合并/熔断单测（参照 `SourceBackoffHttpTests.cs` 的 HTTP 桩模式，不依赖真实网络；真实端点联通性在 18096 隔离实例手动验证）。

**不修改：** `FingerprintApi`、`LibraryApi`、`Plugin.cs`、`ChapterApi`、`PlaySessionMonitor`、`IntroMarkerHelper` 的调用点（全部复用，无需改动）。

### 3.6 鉴权与容错

- **鉴权**：读取无需任何 Key，不实现任何写操作（不提交/不投票），因此不引入 API Key 管理、匿名 Key 申请等复杂度，也不产生 ODbL 提交侧义务。
- **容错矩阵**（全部静默降级，不影响扫描与播放）：

| 场景 | 行为 |
|---|---|
| 无网络 / DNS 失败 / 超时 | Debug 日志 + `SourceBackoff` 熔断 + 不缓存失败，下一周期自动重试 |
| 429 / 5xx | 同上（熔断 + 退避） |
| 404 | `Found=false`，可缓存（确认无数据） |
| 无 IMDb id | 跳过查询（沿用 `ResolveImdbId` 本地回退），Debug 日志 |
| 无 duration（时长未知） | 不传 `duration`，`match=agnostic`，正常接受 |
| `match=out-of-range` | 默认丢弃该段（可配置） |
| confidence 低于阈值 | 走现有 `PassesConfidence` 过滤 |
| 任一源异常 | 不影响其他源与指纹检测主链路；整体永远退化为「无数据」 |

### 3.7 风险与注意事项

1. **数据许可（ODbL 1.0 + reciprocity）**：该许可约束的是数据的**再分发**。插件仅在运行时查询、缓存聚合后的片段时间戳（与现有 IntroDb 缓存同性质），不存储、不转售、不再发布 SkipDB 原始数据集，义务最小。AGPL-3.0 只约束其服务端代码——**只调用 API、不 vendor 其代码**，无传染风险。建议在文档/CHANGELOG 中记录数据来源与许可，与现有 IntroDb 源的处理保持一致。
2. **隐私**：仅发送 `imdb_id / season / episode / duration`（时长为秒数），无任何本地文件信息或用户数据；SkipDB 明确无 PII。请求经插件现有 HTTP 代理通道。
3. **对现有功能的影响**：默认关闭；开启后仅在「条目缺标记」时补写（`ApplyMarkers` 只覆盖本插件 `#SA` 标记、尊重写标记开关与时长/置信度约束），**不会覆盖指纹检测已产出的标记**，也不会改变播放侧消费逻辑。零行为变更风险点在缓存键前缀与合并顺序，需在单测中覆盖「三源都有数据 / 只有 SkipDB 有 / 主源失败时 SkipDB 兜底」三种场景。
4. **性能**：每次查询多一次 HTTP（仅在缓存未命中时）；120 req/min 限流远高于插件库扫描场景的峰值，全局 `RequestGate` 串行化保证不打爆上游；磁盘缓存复用现有过期裁剪，不膨胀。
5. **数据质量**：众包 + 社区审核，`confidence` 与 `match` 质量是关键过滤点；`out-of-range` 必须默认丢弃，避免把错误时间点写进标记（这会直接造成错误的跳过行为，比没有跳过更糟）。
6. **依赖风险**：SkipDB 为小团队开源服务（42 stars），存在服务下线风险——但其设计（每日 dump + AGPL 代码）本身就是为此兜底；若未来需要离线/批量，可走 GitHub Releases dump 作为离线源，方案预留了「多源链」的扩展位。
7. **范围纪律**：本次仅接入「片头片尾数据源」；探索频道「已播放/未播放」映射不在本方案范围内。

---

## 四、实施步骤建议（后续实现阶段，不在本次范围）

1. 新增 `SkipDbOptions.cs` + 资源文案，挂到 `IntroSkipOptions`；
2. `IntroDbApi.cs` 扩源：枚举、URL、DTO、解析、缓存键、合并链；
3. 单测：解析映射、out-of-range 过滤、三源合并优先级、熔断；
4. 18096 隔离实例验证：开关默认关闭无行为变化 → 开启后对已知有 SkipDB 数据的剧集/电影实测标记写入与播放侧跳过按钮；
5. 回归：指纹检测主链路、电影片尾、重检命令、配置页渲染。
