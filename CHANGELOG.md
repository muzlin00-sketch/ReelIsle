# 更新日志

本文件记录对外可见的变化。构建环境与目录说明见 [MAINTAINING.md](MAINTAINING.md)，
历史改动记录见 [项目文档/维护/历史改动.md](项目文档/维护/历史改动.md)，跨模块陷阱清单在 [项目文档/踩坑约定.md](项目文档/踩坑约定.md)。

自 `2026.12.0` 起采用日历版本：PE 四段文件版本 `2026.12.0.0`，包/安装器短版本 `2026.12`，GitHub Release tag `v2026.12.0`。上游 5.4 及更早的维护版条目作为历史保留在下方。

## 2026.12.3（自动更新首版，2026-12-31）

> 首个内置自动更新的正式版（PE/程序集 `2026.12.3.0`，显示版本 `2026.12.3`，发布包短版本 `2026.12.3`，发布日期 `2026-12-31`）。`2026.12.1` 构建因下载文件名缺少 `.exe` 扩展名的问题已撤回；`2026.12.2` 因更新助手被用户关闭窗口后可能留在后台的问题已撤回，两者均未作为正式版本提供。完整构建指纹、发布资产与验收边界见[部署当前快照](项目文档/部署.md)。

### 自动更新

- 新增独立更新助手 `ReelIsle.Updater`（`Update\ReelIsle.Updater.exe`），基于 NetSparkleUpdater 3.1.0 的 Sparkle appcast 流程，隔离在独立进程中，避免为其引入的 `System.Text.Json` 等依赖影响主程序。
- 更新源固定为 `https://github.com/muzlin00-sketch/ReelIsle/releases/latest/download/appcast.xml`，安装包与 appcast 均使用 Ed25519 签名；应用内置公钥，验签失败（篡改 appcast 或安装包）即拒绝更新。下载文件名固定取自 appcast，避免 GitHub 重定向后的资产 URL 造成 `.exe` 扩展名丢失。
- 「设置 → 基本 → 更新」新增「启动后自动检查更新（每 24 小时）」与「发现更新后自动下载」；启动 60 秒后最多检查一次，状态记录在本机 `%LOCALAPPDATA%\ReelIsle\Update\`（不可写时回退到安装目录 `data\<用户>\Update\`）。下载并验签完成后仍需用户点击「重启并安装」。
- 安装前由主程序的本机命名事件请求正常退出，更新助手退出后由 NetSparkleUpdater 的批处理等待并调用 Inno Setup 静默安装；安装参数包含 `/SILENT /SUPPRESSMSGBOXES /NORESTART /DIR="<安装目录>" /LOG="..."`。升级保留 `config.ini`、`Data\theme.json` 与 `data\` 用户数据，完成后自动重新拉起主程序。
- 手动「检查更新」菜单改为启动更新助手；旧 Jvedio 上游更新/公告源保持停用，公告检查未恢复。主程序缺失更新助手或启动失败时回退到提示手动前往 Releases 页面。

### 发布与验证

- 新增 `scripts\build-update-appcast.ps1`（调用 `NetSparkleUpdater.Tools.AppCastGenerator` 2.9.0 生成并校验签名更新源）；构建链新增更新助手与许可证文本；Inno 安装器改用四段 `VersionInfoVersion={#AppVersion}` 并排除 `config.ini`、`Data\theme.json` 的覆盖（首次安装才写入默认值）。
- Release 构建、便携包、安装包、签名 appcast 均成功；GitHub Release [`v2026.12.3`](https://github.com/muzlin00-sketch/ReelIsle/releases/tag/v2026.12.3) 已发布为 latest（非 draft、非 pre-release）：
  - 便携包 `ReelIsle-2026.12.3-portable-win-x64.zip`：12,288,189 B，SHA-256 `66d28a9e5de13617cfd3bbff2271c01fdab0bb0a2645bddd3cd6870ac7c7d3e2`（90 个条目；附 `.zip.sha256`）。
  - 安装包 `ReelIsle-2026.12.3-setup-win-x64.exe`：10,466,783 B，SHA-256 `6be3f8f7ddef3c447f13bf8b436ea4c7fe1c3945c15b4916f81489ca2b021859`。
  - `appcast.xml`：SHA-256 `88ce4338eab5ba3347a860962d7f78d146496b6bdc7d80ebfb32e2ff543476f2`；`appcast.xml.signature`：SHA-256 `b46d3a905db70570a135ffa7c1f9a6256c7c61bb500c6244209c973eebf5691a`。GitHub 资产摘要与本地一致。
- 更新助手实测：本地签名源发现更新、下载与验签成功；篡改安装包/篡改 appcast 均被拒绝；同版本返回无更新；优雅关闭事件（.NET Framework 进程）、安装批处理等待安装器退出及重新拉起主程序均通过。最终 Release 助手直接访问 GitHub 固定更新源，下载 `2026.12.3` 安装包得到 `ReelIsle-2026.12.3-setup-win-x64.exe`，Ed25519 验签成功，下载文件 SHA-256 与发布值一致。
- 窗口生命周期：已实测手动检查窗口（`--manual`）在收到系统标准关闭消息后正常退出，退出码 0，不残留后台进程；安装流程开始后忽略窗口关闭请求的守卫已编入 Release，但未做安装中关闭窗口的 UI 自动化验证。
- 安装器文件级验证（关闭开始菜单/卸载注册表项的同规则测试变体，受当前受限会话无法写用户开始菜单与 HKCU 的限制）：旧 `2026.12.0` 目录静默升级后主程序与 `Update\` 助手为 `2026.12.3.0`，`config.ini`、`Data\theme.json`、`data\` 标记文件哈希全部保持不变；空目录静默安装正确写入默认配置。
- **验证边界**：未在真实交互桌面完成开始菜单/卸载注册表集成与实际点击「重启并安装」的图形界面操作，也未对安装过程中关闭更新窗口做 UI 自动化；未对正式生产实例执行原地升级（截至本节记录时生产实例仍为 `2026.12.0.0`，需先从 Releases 手动升级到本版一次）。从本版起后续版本才具备应用内自动更新能力。

## 2026.12.0（片屿 / ReelIsle 品牌首版，2026-12-27）

> 片屿 / ReelIsle 品牌首版（发布日期 2026-12-27），日历版本从头计；**承接维护版 5.4 全部功能**，版本号重置不代表功能回退。当前构建、资产与验收记录见[部署当前快照](项目文档/部署.md)。

### 改名与发布

- 产品名改为**片屿 / ReelIsle**；主程序与 Windows 进程为 `ReelIsle.exe`，核心库/项目为 `ReelIsle.Core`、`ReelIsle.SuperUtils`、`ReelIsle.Test`，源码路径为 `ReelIsle-WPF/`。程序集输出与插件 ABI 中必须保留的第三方/契约名不变（如 `SuperUtils.dll`、`SuperControls.Style.dll`、`CommonNet.dll`、四个插件原始 DLL、`Jvedio.CommonNet.Crawler.AbstractCrawler` 等）。
- 新品牌资源为 `ReelIsle.ico`、`Resources/Picture/ReelIsle.png`、`logo.png`、`Title.png`，视觉沿用项目设计体系（暖灰 + 莫兰迪浅绿 token：accent #87A48E、accent-deep #5A7A63，见设计规范）；移动端同步更新页面标识/标题/提示与本地存储主键。
- 安装器使用独立 AppId `{B4E7C9A2-3F61-4D8A-9C52-6E1F0D7A8B93}`，显示名「片屿 ReelIsle」，默认安装到 `%LOCALAPPDATA%\Programs\ReelIsle`，与旧 Jvedio 安装并存、不原地覆盖旧目录或卸载项。
- GitHub 仓库已改名公开为 `https://github.com/muzlin00-sketch/ReelIsle`；Release `v2026.12.0` 已发布（非 draft/pre-release、latest，标题「片屿 ReelIsle 2026.12.0 · 品牌首版」），对应 `ReelIsle-2026.12-portable-win-x64.zip`、`.zip.sha256` 侧车与 `ReelIsle-2026.12-setup-win-x64.exe`。旧 `Jvedio` `v5.4.0` 两附件原摘要不变保留历史，旧仓库/Release/附件 URL 实测 301 到新仓库对应 URL。

### 旧数据迁移与回滚

- 首次启动由 `LegacyDataImporter` 从旧 Jvedio 安装**只读**读取数据：先把数据库（含 WAL/SHM/journal）、配置、图片等复制到新目录内 staging，逐文件校验 SHA-256/长度并对 SQLite 做 `PRAGMA integrity_check`；全部通过后才用完整目录切换提交，提交后再校验完成标记、数据库哈希与图片总量。可写路径（`PicPathJson.Absolute`、`NFOSavePath`）首次启动即映射并物化到新版安装根，不再沿用旧可写路径；外部 `FFmpeg`/`VideoPlayer` 与未知自定义路径仅在映射目标存在时改写，否则保留只读旧绝对路径。
- **旧安装保持只读原样**，作为独立回滚点，不自动另建备份，也不在新版运行后反向同步。旧进程仍在运行、旧库损坏/完整性校验失败或目标空间不足时，以**退出码 2** 阻断启动：不创建新版数据库、不改旧目录；失败副本留在隔离位置/恢复提交前目录，排除问题后下次启动可重试。没有旧安装时正常以新库启动。迁移回归覆盖成功/重复启动、无旧版、目标目录已存在、提交前后故障恢复、WAL/SHM/journal、并发启动互斥与各阻断场景。
- 手动跳过自动导入：启动前设置 `ReelIsle_LEGACY_IMPORT=0`（`false`/`off` 同样）；`ReelIsle_LEGACY_INSTALL_ROOT`、空间/故障注入等测试排障覆盖只在显式指定 fixture 时生效，生产默认使用安全发现与空间检测。新版使用自己的安装目录、AppId 和单实例名 `ReelIsle`。

### 兼容与保留

- **数据契约**：数据库 schema、`ConfigName`、分隔符与外部媒体路径不改；旧安装数据与数据库沿用，不因品牌改名重建库。
- **鉴权/前端状态**：HMAC 旧签名域保留，已有登录 token 继续有效。服务端同时接受 Cookie 新名 `reelisle_token` 与旧名 `jvedio_token`（新优先）；内置前端登录实际拿 JSON token 写 `localStorage` 并以 `Authorization: Bearer` 请求，不自动 `Set-Cookie`。移动端新键 `reelisle_token`、`reelisle.progress.v1`、`reelisle_quality_pref_v1`、`reelisle.searchHistory.v1`、session `reelisle.listState`，兼容双读旧 `jvedio*` 键并回写新键；Bearer/新 Cookie/旧 Cookie 三路分别验证。
- **环境变量**：读取时新 `ReelIsle_HLS_*` / `ReelIsle_FASTSTART_*` **非空优先**；未设置或空串才回退旧 `Jvedio_HLS_*` / `Jvedio_FASTSTART_*`。新名非空但非法/0/越界时沿用各变量默认值与范围约束，不回退旧名。单实例名改为 `ReelIsle`；AV1/HLS/faststart/等待提示/播放器与投屏能力承接 5.4。
- **更新与公告**：旧 hitchao 自动更新/公告源已停用，应用不创建 `SuperUpgrader`、不请求旧更新 feed 或公告源，公告控件隐藏且不展示旧缓存；「检查更新」只提示手动前往[本项目 Releases](https://github.com/muzlin00-sketch/ReelIsle/releases)查看。插件列表、服务端 jar、Wiki/帮助与主题等上游历史资源链接保留，另行标注不属发布渠道。
- **插件与上游归属**：四个自带番号插件原始 DLL 不改名继续加载；`CommonNet.Crawler.ICrawler` / `Jvedio.CommonNet.Crawler.AbstractCrawler`、`SuperUtils.dll`、`SuperControls.Style.dll` 原契约名保留。LICENSE、NOTICE、上游 Wiki/插件示例与历史审计保留原作者、GPL 与旧名，不把上游归属改成新品牌。

### 上线发布与正式迁移（2026-12-27 已实测）

- **GitHub 发布完成**：Release [`v2026.12.0`](https://github.com/muzlin00-sketch/ReelIsle/releases/tag/v2026.12.0) 已上线，Release commit/tag 对象 `e49b959f2d3b0f72c8a4656308c2bca590dd10be`；main push `e49b959` 的 [GitHub Actions `build`](https://github.com/muzlin00-sketch/ReelIsle/actions/runs/51991848799) 成功，其后仅文档同步 commit，未再改产物/tag。服务器返回三附件 SHA-256 与本地一致（zip `17d1b7de…d3687`、sidecar `4bf5179a…00b0`、setup `d0120e24…fd85`）；旧 `v5.4.0` 的 `Jvedio` 两附件摘要不变保留。
- **正式实例迁移上线**：旧 `D:\app\Jvedio-5.4` 已切换到 `D:\app\ReelIsle`，唯一运行 `D:\app\ReelIsle\ReelIsle.exe`（SHA-256 `158bc6119364a1f6ff66e5c6fb0286f55e64861f11a88a12e337ab867c4ec32f`，与 Release 一致）。迁移前先优雅关闭旧 Jvedio 进程并创建私有备份（不写路径）；旧目录原样保留作回滚点：旧 exe SHA-256 仍为 `d90a12dbbaeba48b896960ee119a57183da28cffcd3633d946901834651c369d`，旧库仍 `integrity_check=ok`，新版本未写旧安装。
- **数据/缓存/运行实测**：启动前复制 SQLite 哈希与停稳后旧源相等；新实例首次启动更新自身 DB/配置后 `PRAGMA integrity_check=ok`，配置 18 行，`metadata` 2373、`actor_info` 667、`app_databases` 3、`common_picture_exist` 204 与迁移前完全一致；`Cache` cover 938 文件/16,352,781 B、preview 219 文件/12,472,464 B 复制后数量字节一致；`PlaybackCache` 可重建未迁移，旧目录保留。本地 `http://127.0.0.1:5200` `/api/health` 200、ok、disk/embedded 同 1,053,810 B、consistent/stale=false，根页 200、同哈希 `abb48d08…d9ecdac`、标题「片屿 · ReelIsle」。兼容旧域名 `https://jvedio.dayucreate.site/` 现由新正式实例经原隧道服务，公网 health 200 一致、根页 HTTPS 200 同 1,053,810 B/哈希/标题。新域名 `https://reelisle.dayucreate.site/` 仍无 DNS/TLS、未上线，需另行配置 DNSPod A 与双名证书。桌面快捷方式当前入口已更新为「片屿 ReelIsle.lnk」并备份旧快捷方式，不声称控制面板旧安装已删除。
- **未验证边界保留**：未签名安装器未实际交互安装/卸载；无真实硬件断电、真实手机硬解、真实联网刮削；UI 238/238 的边界不变。

### 视觉纠正（2026-12-27 12:31 重建）

- 上一版重塑误将品牌视觉改成深海青 + 珊瑚橙并改动顶栏/登录页/favicon 版式，偏离 [设计规范](项目文档/设计规范.md)。本次已恢复：移动端顶栏原文字标结构、登录页强调色圆形字标、原内联 SVG favicon；桌面位图改用同一套 token（#87A48E / #5A7A63 / #3A3A35）。
- 重建后 Release `ReelIsle.exe` 3,316,736 B `158bc611…4ec32f`；便携包 11,540,094 B `ac200fb1…2921fe4`；setup 9,995,605 B `2edd81df…37275a`；页面 1,053,810 B `1ed4b9a5…762a415`。
- 移动端回归 238/238 全过（品牌断言按恢复后的原设计对齐，其余用例原样通过）。正式实例与 GitHub `v2026.12.0` 三附件均已替换为纠正后产物。

### 正式域名切换（2026-12-27 15:26）

- **新域名上线**：`https://reelisle.dayucreate.site/` 经同一香港反向隧道提供服务，Let's Encrypt 独立证书（ECDSA，至 2027-03-27 自动续期）；限流、安全响应头与登录节流沿用原配置。
- **旧域名下线**：`jvedio.dayucreate.site` 的 DNSPod A 记录已删除（解析 NXDOMAIN），HK 侧 vhost 与证书一并移除；旧 vhost 文件留存 `/root/removed-jvedio.dayucreate.site-vhost.conf`。
- **验证**：新域名公网 `/api/health` 200 且 `consistent=true`，首屏 1,053,810 B 与本地实例同哈希。

### 最终构建与验证（2026-12-27 12:31 视觉纠正后冻结）

- **构建产物**：Debug、Release、repack、installer 全部 exit 0（含 `ReelIsle.Test` 构建）。最终 PE/程序集版本 `2026.12.0.0`、显示版本 `2026.12`、`RELEASE_DATE=2026-12-27`；`ReelIsle.Core` 信息版本带基线 `ce70c52`；`SuperUtils.dll` 保持 `1.2.0.0`。Release `ReelIsle.exe` 3,316,736 B SHA-256 `158bc6119364a1f6ff66e5c6fb0286f55e64861f11a88a12e337ab867c4ec32f`；Release `ReelIsle.Core.dll` 42,496 B SHA-256 `b344f5d5097ed2f49473386643012659877bb12c4d96fdfc5b2f1c218f121861`；`SuperUtils.dll` 43,008 B SHA-256 `9142f2e32b7969dde6992cf1c3f813fd6d4659b1034469f79335ee453eab85d1`。
- **发布文件**：便携版 `ReelIsle-2026.12-portable-win-x64.zip` 11,540,094 B SHA-256 `ac200fb119c1846062ac0b8c7884b9b5efaa5dd7210324825ec6bc8722921fe4`（72 entries、CRC 全过、无旧名/PDB/XML/运行 data/cache，只含 `Data/theme.json`；包内 exe/core/SuperUtils 与 Release 一致，包内 `Web/index.html` 1,053,810 B SHA-256 `1ed4b9a59aa4ff56faaf7a3e7bd95c908e6a9bb1033c58290cd42a16c762a415`，Notices 2,838 B SHA-256 `a8011ff83659157a950684b2c235067612ec7d28cf91b8cc7cca192e4e3c47b9`；四原始 crawler DLL、CommonNet、SuperControls.Style、HtmlAgilityPack 哈希与基线一致）。侧车 `.zip.sha256` 105 B SHA-256 `c440bd474340b5ade0b7421a9e59bd746ee584e1da07aa8297643ec507f737a2`，内容匹配 zip。安装版 `ReelIsle-2026.12-setup-win-x64.exe` 9,995,605 B SHA-256 `2edd81df4831ddcf3a2ae375250cdac6579cfb29a094abeebfe418e59337275a`，Inno Setup 6.7.3 编译成功，PE `2026.12.0.0`。
- **启动/鉴权/插件**：最终新 exe 隔离 fresh 启动标题「欢迎使用ReelIsle」、日志版本 `2026.12.0.0`/display `2026.12`/date `2026-12-27`、根 title「片屿 · ReelIsle」；`/api/health` ok 且 disk/embedded 同为 1,053,810 B consistent、stale=false；Bearer、新 `reelisle_token` Cookie、旧 `jvedio_token` Cookie、旧 HMAC 域独立 token 均 200、错 token 401（`AUTH-COMPAT OK`）；环境变量校验 16 PASS（`ENV-COMPAT OK`）；四个原始 crawler DLL 实际加载/实例化成功（`PLUGIN-PROBE OK`，未真实联网刮削）。
- **迁移回归**：**23 个 case 函数（22 个真实 exe 场景 + 1 个源码持久化守卫）、446 项断言连续两次 446/446**。新增/覆盖：可写路径物化与映射（首次目标 pic 不存在时 `PicPathJson.Absolute`、`NFOSavePath` 映射新根，不再保留旧可写路径；外部 FFmpeg/VideoPlayer/未知自定义路径仅映射目标存在时改写，否则保留只读旧路径）；真实 `App.Init`/`ConfigManager.Init`/`Mapper.Init` + `Video.GetScreenShot/GetBig/GetSmall/GetGif/GetExtraImage` 写图探针 `PIC-WRITE-PROBE OK`（5 payload 全写新根，旧树 hash/尺寸/目录不变）；markers/journal 记录 DB 哈希/大小、图片数量/字节、KeyFiles/插件哈希；`WriteDurableAtomic` temp+`Flush(true)`+原子替换+目录 `FlushFileBuffers`，复制校验后 `Flush(true)`，提交/恢复共用 `TryVerifyCommittedTarget`；after-move 后篡改 DB/marker stamp/删图片/残留 wal/隔离失败不能 finalize，隔离失败 Blocked exit2/journal 保留/无 manifest，解除后重导成功。覆盖另有目标目录空/残留、WAL-only 源只读、pending journal/无效完成标记、切目录前/恢复失败 exit2、并发仅一次导入、旧进程/损坏库/空间不足 exit2 且旧树不变不建新库、test override 仅 fixture 生效。边界：测试是非真实硬件断电（进程硬杀+落盘副本篡改注入），目录刷盘 best-effort；旧 `backup/`、`olddata/`、`log/` 不迁移；大库同步复制无进度条。
- **更新/公告与 UI**：最终上游更新/公告停用守卫 **35/35（17 条源码守卫 + 18 条运行/日志验证）**，无 `SuperUpgrader`、无旧 feed/notice 请求、隐藏旧公告缓存、无 60 秒自动检查。UI 回归 **238/238 连续两次**（原 213 +25 项品牌/存储/真实迁移；S1–S25），内联 hls.js 624,826 字符原哈希 `b711b139b45a3352c571f8db1f47cc5ecc0522fbbf31dc4aa2a1dc2dc6229a58` 不变；这两次 UI 运行在最终 Web 页面（`index.html` 1,053,810 B SHA-256 `1ed4b9a59aa4ff56faaf7a3e7bd95c908e6a9bb1033c58290cd42a16c762a415`，与最终 zip 相同）上，**早于最终 02:18 Release exe**，未声称最终新 exe 重跑整套 238；最终新 exe 仅完成 fresh/health/version/date、鉴权、插件、env 与迁移探针。**实际交互安装/卸载受当前环境/SmartScreen 限制仍未验证，不宣称已实装；未真实联网刮削。** 完整记录见[部署当前快照](项目文档/部署.md)。

## 5.4.0（2026-12-26 更新发布）

### 新增

- **AV1 硬件高效档**：服务端提供 AV1 档，且 Chrome/Edge 等浏览器支持 MSE 与本机显卡硬解通过时，才自动显示 AV1 高效档（如 480P · AV1，公网已验证真实 CFR 规则源可自动显示并起播/前进）；**默认仍无损原画、不自动切换**，只有用户主动选择或记住同档偏好后才用 AV1。AV1 失败先回同档 H.264 并提示，不循环；软件解码、不支持硬解、Safari 原生或 VFR/帧间隔不规则源不显示 AV1。高分辨率 AV1 目前只验证编码/资格路径。
- **无损快速起播缓存**：合格的简单轨 MP4/MOV 在后台生成无损 faststart 缓存，就绪后自动使用；未就绪或不满足条件仍原画，缓存失效自动回退并提示，源文件只读。多音轨、字幕、数据/章节等不缓存。
- **硬盘慢唤醒与频繁定位的等待提示**：首次等待按 3.5s/8s/30s 渐进提示（继续等待不清加载）；首个画面后普通缓冲约 2.5s 仅更新转圈文案、18s 才给操作提示；真实快进/拖动定位有 8s/60s 耐心提示，继续等待不清 seek、重试只重发当前目标。均不自动降档或自动切 AV1。
- **画质偏好与回退**：只记住用户主动点选过的画质档（不记片 id、路径或口令），选「原画」恢复默认；AV1 失败先回同档 H.264，H.264 也失败才走原画错误/重试，不自动循环。
- 注：v5.4.0 的便携版与安装包附件已于 2026-12-26 同步更新为本次构建；哈希与验收见 [部署验收快照](项目文档/部署.md)。

- **安装包**：`Jvedio-5.4-setup-win-x64.exe`，双击装完就能用。装到 `%LOCALAPPDATA%\Programs\Jvedio`，
  不需要管理员权限，开始菜单带快捷方式和卸载；**卸载不删 `data\`**（影片库和封面在里面）。
  便携版 zip 继续提供，两者内容一致。打包脚本 `scripts/build-installer.ps1`。
- **内置刮削器**：普通影片（电影 / 剧集 / 动画）按文件名自动刮削，源码内置豆瓣 / TMDB / Bangumi 三个源，
  不依赖插件。TMDB 需在设置里填自己申请的免费 API Key，豆瓣与 Bangumi 免 Key。
  命中即停止，未命中再回落到插件刮削器。
- **自带四个番号插件**：`plugins/crawlers/` 下的 bus（JavBus，默认启用）/ db（JavDB）/ library（JavLibrary）/
  fc2（FC2 PPV DB），来自上游插件仓库原样分发。首次启动会自动补好四条源记录，勾选即用；
  其余主题插件仍在插件中心安装。

### 修复

- **写库失败不再静默**：持久化层以前把写失败 `catch` 掉返回 `-1`，调用方普遍不看返回值，
  于是「显示已导入 N 条」和「一条都没进库」可以同时成立。现在写失败直接抛异常，
  「允许失败」的点（幂等建表、补偿删除、统计类写入）改走显式的 `TryExecuteNonQuery`。
  用户操作触发的写（打标记、删关联、评分、删除）失败会明确提示，不再无声无息。
- **导入的视频不进库（严重）**：重写的 ORM 拼 `INSERT` 时把基类 `MetaData` 的列（`DBId`/`Title`/`Path`…）
  也算成了 `metadata_video` 的列，语句必然失败；同时枚举被写成文本 `'Video'` 而不是 `0`，
  列表的 `DataType='0'` 又过滤一次。表现是「扫描显示已导入 N 个，但列表里一个都看不到」，
  而且每次重扫还会重复插入 `metadata` 行。列集合改为只取本类声明的属性，枚举按整数写入。
- **扫描导入不再"半截成功"**：`metadata` 与 `metadata_video` 跨表写入没有事务，子表失败就留孤儿行；
  现在主表写成功、子表失败会**补偿删除主表行**，并且两张表都成功才计入「已导入」。
  写入用 `InsertBatch` 回写的真实自增 ID，不再用 `before++` 推算（两表序列早已不同步，推算必然错位）。
- **扫描失败现在能看见**：扫描线程的异常以前无人观察，任务会永远停在「运行中」；失败走的是「取消」通道，
  界面只写一行日志。现在失败会弹窗说明原因并附统计（总数/已导入/更新/未导入），扫描详情里的「查看日志」也不再是空的。
- **重扫同一目录不再重复插**：判重 SQL 用了 `metadata_video JOIN metadata`（INNER JOIN），
  孤儿行永远选不出来；改成 `LEFT JOIN`，并在扫描开始前自检残留孤儿、在日志里给出清理语句。
- **筛选器点年份列表必空**：年份按钮的选项来自 `ReleaseDate`，过滤却用 `ReleaseYear`，而这一列全库为 0。
  改成按 `ReleaseDate` 的年份前缀过滤。
- **侧边栏数字与点进去的条数对不上**：计数用精确匹配、列表用 `LIKE '%值%'`。类别（多值字段）改成
  两端补分隔符的 token 匹配，系列/厂商/导演改精确匹配；桌面与手机共用同一份实现。
- **筛选/搜索不重置页码**：在第 N 页应用筛选会请求越界页，列表空白。现在应用筛选与搜索都会回到第 1 页。
- **筛选器「时长 >3h」实际筛 ≥6h**：档位换算错，改成 180 分钟对齐文案。
- **筛选器「海报/缩略图」对调**：`ImageType` 是 `Small=0, Big=1`，面板顺序相反，建成图片索引后会筛反。
- **「新增影片」写出 DataID=0 的孤儿行**：`Video.DataID` 与基类字段是两个属性，`Insert` 的回写只落在基类上。
- **编辑保存会把没参与编辑的列写一遍**：`PathExist`、`ExtraInfo` 没进查询列，保存后归零/清空。
- **改识别码/分段会改到别的片子**：`UpdateFieldById` 按 `MVID` 更新，调用方传的是 `DataID`，
  两表序列已不同步。新增 `UpdateFieldByDataID` 并改用。
- **删除影片先删界面再写库**：写库失败时界面已删、库里还在；改成写库成功后再动界面，失败提示可重试。
- **启动失败不再带病继续**：配置读取单点失败、建表失败以前只提示不退出，会带着半初始化数据库运行。
  现在配置读取逐项隔离，建表失败按致命处理并退出，提示文案区分「首次建库失败」与「老库打不开」。
- **旧库迁移的翻译映射全丢**：`TransaltionID` 列名错字（真实列是 `TranslationID`），而且 `MoveTranslate`
  开头那句 `MAX(TransaltionID)` 双错，异常被吞后直接 `return`——整个翻译迁移从未执行过。
  同批修掉用下标冒充 `DataID`、演员刮削码对象别名、裸 SQL 不转义、三个 handler 共用 try 连坐。
- **手机筛选面板混入其它库的选项**：`/api/filters` 注释写着支持 `?dbId=` 但没用上，前端也没传。
  现在服务端按库过滤、前端按当前库请求并在切库时失效缓存。
- **换网络后手机访问地址不更新**：`LanServer.BaseUrl` 以前在服务启动时算一次就缓存，换 Wi-Fi、
  插拔网线、开关 VPN、休眠唤醒换 IP 之后，设置页和提示里还是旧地址，手机连不上。现在改成每次读取时现算。
- **设置页显示的地址可能选到 VPN 网卡**：设置页原来用「连 8.8.8.8 看出口网卡」判断本机 IP，
  开着 VPN 时会拿到 VPN 地址。现在与局域网服务统一用同一套选择逻辑（优先私有网段、排除 /32 点对点地址）。
- **按「导入时间」看不到最新导入的片子**：切到时间类排序项（导入时间 / 创建时间 / 发行日期）时默认降序，
  以前沿用上一次方向，最新的全排在最后一页；老配置会在启动时一次性迁移成降序（只迁一次，之后手动选的升序不被覆盖）。
  另外「创建时间」的排序键错用了 `FirstScanDate`，与表头显示的 `CreateDate` 不是同一列，已改正；
  并为分页补了第二排序键 `DataID`（大量同值时翻页会重复或漏条）。
- **识别码尾缀残留**：NFO 导入和投屏标题直接用原始识别码，会显示 `MIDV-906C` 这类带标记尾缀的值；
  现在统一走 `Identify.NormalizeVID`，与扫描入口、手机端接口口径一致。
- **排序键与界面显示的不是同一份数据**：排序走 SQL 的数据库列，显示走渲染前的 C# 兜底，两边从来没对齐。
  现在：标题在入库时就写入文件名（存量一次性回填，显示效果不变但排序/搜索/手机端一次对齐）；
  「评分」排序改按界面上的星（`Grade`，`Rating` 是源站分数且全库为 0）；
  「发行日期」排序按「有发行日期用发行日期、否则用导入日期」，与显示兜底完全等价；
  「导入日期」改用 `FirstScanDate`（以前是每次扫描都刷新的 `LastScanDate`）。
  列表查询也补上了 `Rating` / `FirstScanDate`——以前这两列根本没被查出来，等于「按看不见的列排序」。
- **回填标题后自动刮削会失效**：`ToDownload()` 用「标题是否为空」判断要不要下载信息，
  入库即写文件名后新片会被当成「信息已完整」而跳过。现在把「标题只是文件名」也算未刮削。
- **番号插件装上了却用不了**：全新安装的数据库里没有 `Servers` 配置，`VideoDownLoader.GetCrawlerServer`
  直接抛 `CrawlerNotFoundException`（提示像"没装插件"）。现在 `ServerConfig.Read()` 在没有记录时
  补一条 `crawler/bus` 默认源，用户改过之后照旧以数据库为准。
- **`SuperUtils` 的程序集版本是 `0.0.0.0`**：旧式 csproj 里的 `<AssemblyVersion>` 不生效，版本号改用
  `Properties/AssemblyInfo.cs` 声明为 `1.2.0.0`，与闭源 `CommonNet.dll` 及全部番号插件的引用一致。
- 刮削结果里的评分（`float` 属性）以前根本写不进实体，`Video.ParseDictInfo` 现在支持 `float` / `double` / `decimal` / 数字字符串。
- 设置窗口以前只有点「应用」才保存下载与刮削配置，直接关窗口会丢；现在关窗口也会落盘。
- 文件名解析修正：`让子弹飞 (2010).mp4` 这类带括号年份的文件，标题不再被截成 `让子弹飞 (`。
- `build.ps1 -Configuration Release` 以前必然失败（`SuperUtils` 引用路径写死 `Debug`），现已修正。
- **列表一条都加载不出来（严重，11-13 那版）**：列表查询把 `metadata_video.ExtraInfo` 写成了 `metadata.ExtraInfo`，
  `metadata` 表没有这一列，整条 SQL 直接报 `no such column`，启动后主界面列表空白，
  而 `/api/health` 返回 200（它只探静态资源、不碰数据库），部署验证全绿。列名已归位，
  启动时还会逐列校验查询字段并把具体列名写进日志；部署验证补了 `scripts/check-startup.ps1`
  （端口 / 页面 / health / 列表接口 / 日志一起判），见 [踩坑约定 #37](项目文档/踩坑约定.md)。
- **发布包里的手机页面一直是旧的**：`bin\` 下没有 `Web\` 目录，重打包时 `Web\index.html` 永远按旧包原样保留，
  于是 exe 内嵌新页面、磁盘副本还是旧的（`/api/health` 报 `stale=true`，手机端拿到旧页面）。
  现在打包时从源码 `Resources\Web` 覆盖。
- **插件中心一打开就「程序异常」**：自建 `SuperUtils` 里 `CrawlerHeader` 写成了「无参构造 + 静态 `Default`」，
  而闭源控件库要的是「`CrawlerHeader(IWebProxy)` + 实例 `Default`」，缺方法只在运行时炸
  （`MissingMethodException` 被包进 `TypeInitializationException`，弹窗只说"程序异常"）。
  已按原版签名改回，见 [踩坑约定 #38](项目文档/踩坑约定.md)。
- **番号插件刮削报「类型无法转换」**：网络层换成自家的 `RequestHeader` 之后，反射调插件
  `GetInfo(SuperUtils.NetWork.Entity.RequestHeader, …)` 传的是另一个同形类型，运行期抛
  `InvalidCastException: 类型 "Jvedio.Core.Net.RequestHeader" 的对象无法转换为类型 "SuperUtils.NetWork.Entity.RequestHeader"`。
  现在 `Jvedio.Core.Net.RequestHeader` 直接继承 SuperUtils 的那个类型，插件接口能原样接住，
  见 [踩坑约定 #39](项目文档/踩坑约定.md)。

### 变更

- 移除 `Reference/` 下 4 个已废弃的闭源二进制（`JvedioLib` / `PInvoke` / `QueryEngine` / `UsnOperation`），
  它们自 2026-10-29 起已被自研实现取代，构建产物里本来就不带。
- 构建脚本不再对整个解决方案执行 `nuget restore`，避免 SDK 风格项目引发的 `MSB4066` 噪声。

## 5.4 维护版基线

- 手机网页版（内嵌 HTTP 服务 + 单文件 SPA）、访问口令鉴权、投屏、自定义播放器控件。
- 相似推荐（演员 / 导演 / 剧情 / 文件名多维度打分）。
- 番号识别白名单式后缀剥离（`ABC-123-ch`、`-HD` 会被剥离，`HRV-030A` 保留）。
- `SuperUtils` 由源码重建，USN 全盘扫描改为自研实现，详见 [项目文档/闭源依赖替换.md](项目文档/闭源依赖替换.md)。
