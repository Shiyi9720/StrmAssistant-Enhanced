# Strm Assistant · Emby 4.10 增强版

本项目是 [Emby 神医助手（Strm Assistant）](https://github.com/sjtuross/StrmAssistant) 针对 **Emby Server 4.10.3** 的衍生增强版，原作者 [sjtuross](https://github.com/sjtuross)，覆盖中文媒体库、STRM 播放、多版本管理等能力。非官方项目，个人维护。

- 适配程序集版本：`4.10.3.0`（Emby 4.10.3 稳定版）
- 其它 Emby 版本（4.9.x / 4.11 beta 等）需要按同样方式单独编译，本项目暂不提供
- 支持平台：Linux x64 / arm64、macOS
- 许可证：[GPL-3.0](LICENSE)（沿用原作者项目许可）

---

## 这个项目解决什么问题

如果媒体库是「STRM 指向云端 + 中英文混排条目 + 同片多版本」这种形态，原生 Emby 有几处会难受：起播慢、中文搜不到、多版本挤在一起、片头跳过要每集算。这个构建针对这些点做增强。

本项目基于原作者 [sjtuross](https://github.com/sjtuross) 的开源项目 [StrmAssistant](https://github.com/sjtuross/StrmAssistant)（GPL-3.0）演进而来，主要针对 Emby 4.10 做适配与增强；能力清单见下。

## 致谢

本项目是 **Emby 神医助手（Strm Assistant）** 的衍生增强版，原作者 [sjtuross](https://github.com/sjtuross)。

- 原项目：[sjtuross/StrmAssistant](https://github.com/sjtuross/StrmAssistant)
- 原项目许可：[GPL-3.0](LICENSE)
- 感谢原作者的开源与持续维护，本项目的功能基础与设计均源自于此。

> 本项目基于原项目演进，主要针对 Emby 4.10 做适配与增强；依照原项目的 GPL-3.0 许可发布，完整版权与许可信息见 [LICENSE](LICENSE) 与 [NOTICE.md](NOTICE.md)。

## 能力清单

### 播放与扫描

- 同目录多版本自动合并，合并上限可调到 2–64（原生上限 8）
- 多版本按画质（分辨率/码率）排序，显示名可选「媒体信息风格」或「强制文件名」
- 跨媒体库的多版本分别记录播放进度与收藏，互不覆盖
- STRM 场景优化起播：媒体信息提取、截图、BIF 可持久化，重扫不必重算

### 中文使用体验

- 搜索支持拼音全拼、拼音首字母、繁简互搜、别名与原名、演员名
- 搜索结果按匹配质量分级排序（精确 > 前缀 > 包含 > 模糊），并过滤不可见条目
- 中文元数据补全：豆瓣简介/海报/演员/导演/季集，可关闭、可限速
- 简繁海报与徽标区分，备选语言可设「优先繁中 + 简转繁」
- 插件界面、设置页、任务名均为中文（含繁体）

### 元数据与刮削

- **本地 TMDB 元数据源**：指定一个本地根目录，形成 `cache/`（被动缓存）与 `override/`（人工覆盖）两层
  - 四种模式：优先缓存 / 在线刮削并缓存 / 仅用覆盖缓存 / 关闭
  - 覆盖层支持按 `tmdbid` 只改想改的字段（标题、简介、海报等），未提供的字段仍走在线
  - 支持 `episodegroup.json` 定义本地剧集组（不需要剧集组 ID）
  - 支持 `tags.json` 追加自定义标签
  - 支持统一内容分级、自定义特别篇播出顺序
- 剧集组刮削、原语言海报、替代 TMDB 地址、备选语言顺序
- 元数据/图像更新通知（可选）、合集条目变更通知

### 媒体信息

- ISO / BDMV 内视频的媒体信息提取（UDF 回退 ISO9660、mpls 与 DVD IFO 章节）
- 杜比视界双层（Profile 7）检测，可分辨 MEL / FEL 并显示在标签
- HDR Vivid 识别、Atmos / DTS:X 音频标识
- 截图后处理：按横屏 16:9 / 竖屏 2:3 校正比例
- 截图黑边自动裁剪（默认关闭）：先裁掉上下/左右黑边，再做 16:9 / 2:3 比例校正
  - **仅作用于章节截图**。BIF 缩略图容器由 Emby 自己写入，插件没有逐帧处理的机会，不在裁剪范围内
- 可指定自定义 ffmpeg 与参数（例如解决 DV P5 截图发绿）
- 提取黑名单：按标签或关键字跳过指定条目（媒体信息 / 声纹 / BIF 三套独立）

### 片头片尾与字幕

- 按媒体库配置声纹探测时长，支持并行计算
- 片头片尾数据可接外部库（含第二数据源）
- 可选数据源 SkipDB.tv 与 TheOtherDB（默认关闭），各有独立开关与优先级，可调整查询先后
  - TheOtherDB 按 TMDB id 索引，读取无需密钥；IntroDb / SkipDB 按 IMDb id 索引
- 外挂字幕扫描，并可同时扫描外挂音轨
- 针对 STRM 优化 OpenSubtitles 的搜索与下载路径

### 网络

- 出站请求支持 HTTP / HTTPS 代理，以及 SOCKS5 代理（默认关闭，需显式配置）
  - `socks5://` 由本机解析目标主机名后把地址交给代理；`socks5h://` 把主机名交给代理解析
  - 支持用户名密码认证（RFC 1929）；代理地址中的凭据不会写入日志

### 扩展

- rffmpeg sidecar（SSH 把 `ffprobe` 转给 worker）**已废弃**：改用下面的内置分布式提取，不再需要 sidecar（存档见 `docs/rffmpeg-deployment.md`）
- 分布式媒体信息提取：插件自身发起的信息提取可下发给 worker，失败自动回落本地并分类统计

## 安装

1. **确认版本**：Emby 4.10.3，程序集 `4.10.3.0`。版本不一致会被拒绝加载（日志报 `LoaderException: Could not load ... Version=public-ip-xxx`）。
2. **备份**现有插件目录。
3. 把发布包内 `plugins/` 的内容整体拷入 Emby 插件目录，保持如下结构：
   ```
   plugins/
   ├── StrmAssistantLite.dll
   ├── StrmAssistantLite.deps/        依赖程序集（缺一不可）
   ├── zh/StrmAssistantLite.resources.dll
   └── zh-hant/StrmAssistantLite.resources.dll
   ```
4. **重启** Emby（运行中替换 DLL 不生效）。

设置文件为 `Strm Assistant.json`，从旧版本升级不会丢配置；回滚只需还原备份的 DLL 再重启。

### 更新方式

1. **插件内置更新**（推荐）：计划任务里的 `Update Plugin` 会检查本仓库的 Release，发现新版本时自动下载主程序并提示重启。默认每周运行一次，也可在任务列表里手动触发。
2. **手动更新**：从 [Releases](https://github.com/Shiyi9720/StrmAssistant-Enhanced/releases) 下载完整包，覆盖插件目录后重启。

> 自动更新只替换主 DLL。若新版本改动了依赖或中文资源，Release 说明会注明「请下载完整包」。

### 关于 manifest.json

仓库根目录的 `manifest.json` 是插件清单（版本、下载地址、校验值），供自动化工具使用。**Emby 4.10 本身不支持添加第三方插件源**，安装与更新请按上面的两种方式。

### 反馈问题

请用 [Issue 模板](https://github.com/Shiyi9720/StrmAssistant-Enhanced/issues/new/choose) 提交，并附：Emby 版本、插件版本、复现步骤、`docker logs emby 2>&1 | grep -iE "strm|error|exception" | tail -50` 的输出、设置页截图。


## 常用设置位置

- 插件开关：**设置 → 高级 → 神医助手**
- 任务：**设置 → 计划任务**（搜索索引重建、媒体信息提取、演员刷新、豆瓣缓存预构建等）
- 本地元数据源：填「本地元数据根目录」后自动创建 `cache/` 与 `override/` 结构

多数增强项**默认关闭**，建议按需开启；涉及前端注入或补丁的项目一次只开一个，观察一段时间再加下一个。

## 边界与已知限制

### 设计边界（有意为之，不是缺陷）

- **不接管 Emby 的转码链路**：插件只做媒体信息提取、播放链路增强与片头片尾标记，转码仍由 Emby 本地完成
- **封面抽帧只补缺**：仅在条目处理完仍没有主图时抽一帧，不覆盖已有海报；默认关闭，需在设置页开启
- **所有增强项默认关闭**：升级后行为不变，按需逐项开启

### 已知限制

- 播放进度在 Emby 原生按条目共享；同片多版本、跨库合并的续播由插件自行记录并接管，个别客户端上可能偶有偏移。开启「多版本续播 → 按版本保存播放断点」后，断点按（条目, 版本）分别记录、切换版本时按片长比例换算一次；换算来源可以是同片拆分的其它条目，也可以是**同一合并条目的其它 MediaSource**；已看完状态只对没有自己记录的版本共享。该开关默认关闭
- 杜比视界 P7 分层检测需要静态 ffprobe 9（Emby 自带 5.1 不支持 `-show_stream_groups`）：优先使用插件数据目录 `bin/ffprobe`、`/config/bin/ffprobe` 或设置页里的自定义路径，都没有才会尝试下载（约 15 MB 压缩包 / 36 MB 二进制）；完全离线且未自行放置时该项检测不可用；ffprobe 退出码非 0 且输出中没有任何流信息时按「探测失败」处理（不会被误判成「不是 P7」）；该检测只针对碟片源（ISO/BDMV 双轨流），单轨 P7 的 MKV/REMUX 由 Emby 自己识别为 Profile 7
- 豆瓣、IntroDB、OpenSubtitles 均为第三方数据源，限流或接口变化会导致对应功能暂时不可用；连续失败时插件按阶梯自动退避（10 分钟 → 30 分钟 → 2 小时 → 6 小时），成功后清零

## 声明

- 与 Emby LLC 无任何关联，未获其授权或认可；仅供已合法安装 Emby 的用户做功能增强。
- 完全免费，仅限个人学习、研究与自用，请勿用于商业用途。
- 不包含 Emby 的任何专有组件（DLL、代码、图标等），不修改、不分发 Emby 本身。
- 不绕过任何授权或版权保护机制，不解锁付费功能。
- 按「现状」提供，使用风险自负。

## 许可与致谢

- 本仓库以 **GPL-3.0** 发布，全文见 [LICENSE](LICENSE)
- 原作者：[sjtuross](https://github.com/sjtuross)，原项目 [sjtuross/StrmAssistant](https://github.com/sjtuross/StrmAssistant)（GPL-3.0）
- Emby 4.10 衍生增强版维护：[Shiyi9720](https://github.com/Shiyi9720)，仓库 [Shiyi9720/StrmAssistant-Enhanced](https://github.com/Shiyi9720/StrmAssistant-Enhanced)
- 第三方依赖及其许可见 [NOTICE.md](NOTICE.md)

### 致谢

感谢 [sjtuross 的神医助手](https://github.com/sjtuross/StrmAssistant)：本项目的界面与功能设计源自原作者，在此致谢。

## English

[English README](README.en.md)
