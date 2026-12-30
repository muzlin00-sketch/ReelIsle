# NOTICE

本仓库包含来自多个来源的代码与二进制组件，各自的版权与许可证如下。
本仓库现用品牌为片屿 / ReelIsle（2026-12-27 起）；以下上游项目、原作者、GPL 归属与第三方组件来源保持不变，历史名称原样保留。

## 上游项目

- **Jvedio** — https://github.com/hitchao/Jvedio
  作者：hitchao 及贡献者
  许可证：GNU General Public License v3.0（见 [LICENSE](LICENSE)）
  本仓库是其修改版；当前变更见 [CHANGELOG.md](CHANGELOG.md)，历史改动见 [项目文档/维护/历史改动.md](项目文档/维护/历史改动.md)，构建环境见 [MAINTAINING.md](MAINTAINING.md)。
  按 GPL-3.0 要求，本仓库同样以 GPL-3.0 发布。

## 自建替代组件

- **SuperUtils**（`ReelIsle-WPF/ReelIsle.SuperUtils/Shim.cs`）
  原先由闭源二进制 `SuperUtils.dll` 提供，现已按公开 API 面重新实现，
  以同名程序集输出，供主程序与插件绑定。源码在本仓库内，随本仓库以 GPL-3.0 发布。

## 仓库内的第三方二进制（`ReelIsle-WPF/ReelIsle/Reference/`）

这些文件不是本仓库原创，保留各自许可证，仅作为构建/运行依赖分发：

| 文件 | 来源 | 许可证（以官方为准） |
|---|---|---|
| `MediaInfo.dll` / `MediaInfoNET.dll` | MediaArea MediaInfo | BSD-2-Clause / 见 MediaInfo 官网 |
| `SuperControls.Style.dll` | 见下方说明 | 随上游以 GPL-3.0 分发 |
| `CommonNet.dll` | 见下方说明 | 随上游以 GPL-3.0 分发 |
| `ICSharpCode.AvalonEdit.dll` | AvalonEdit | MIT |
| `Newtonsoft.Json.dll` | Newtonsoft.Json | MIT |
| `HtmlAgilityPack.dll` | HtmlAgilityPack | MIT |
| `MihaZupan.HttpToSocks5Proxy.dll` | HttpToSocks5Proxy | MIT |
| `SQLite.Interop.dll`（`Data/x64`、`Data/x86`） | System.Data.SQLite | Public Domain |

### 关于 `SuperControls.Style.dll` 与 `CommonNet.dll`

这两个程序集由上游项目 [hitchao/Jvedio](https://github.com/hitchao/Jvedio) 的作者提供，
在上游仓库中以 GPL-3.0 分发，本仓库**原样保留、未做任何修改**，仅因构建与运行需要：

- `SuperControls.Style.dll`：桌面端界面控件与主题库，主程序大量 XAML 直接依赖其中的类型与资源，
  源码未公开。移除它等于重写整个 UI 层，因此暂时保留。
- `CommonNet.dll`：刮削器插件的契约库，提供 `CommonNet.Crawler.ICrawler` /
  `Jvedio.CommonNet.Crawler.AbstractCrawler`。第三方插件在运行时按此契约绑定，
  仓库只包含契约本身，不包含任何站点插件的实现。

如果上游作者对这些二进制另有授权声明，以作者声明为准；届时会按声明替换或移除。
除此之外，本仓库自研的 `SuperUtils.dll`（`ReelIsle-WPF/ReelIsle.SuperUtils/`）已完全以源码形式提供；程序集仍按原名 `SuperUtils.dll`、既有类型与 ABI 绑定。

其余 NuGet 依赖（EntityFramework、MySql.Data、BouncyCastle、ExCSS、Fare、FontAwesome.WPF 等）
在构建时由 NuGet 还原，不随仓库分发，许可证见各包页面。

## 更新助手随附的第三方组件（`ReelIsle.Updater`）

自 `2026.12.2` 起，安装包与便携包的 `Update\` 目录随附独立更新助手及其依赖。这些程序集均为未修改的第三方二进制，只随更新助手分发；许可证原文随附在 `ReelIsle-WPF/ReelIsle.Updater/Licenses/`，并复制到发布包的 `Update\Licenses\`。

| 组件 / 程序集 | 来源 | 许可证 | 随附文本 |
|---|---|---|---|
| NetSparkleUpdater / `NetSparkle.dll` 3.1.0 | [NetSparkleUpdater/NetSparkle](https://github.com/NetSparkleUpdater/NetSparkle)（Deadpikle、Dirk Eisenberg 及贡献者） | MIT | `Licenses/NetSparkle.LICENSE.txt` |
| Chaos.NaCl / `Chaos.NaCl.dll` 0.9.4（NetSparkleUpdater 维护） | [NetSparkleUpdater/Chaos.NaCl](https://github.com/NetSparkleUpdater/Chaos.NaCl)（Deadpikle、CodesInChaos 等） | MIT；部分实现来自 BouncyCastle（MIT）与 Public Domain，详见随附文本 | `Licenses/Chaos.NaCl.LICENSE.txt` |
| Microsoft .NET 组件：`System.Text.Json` 10.0.7、`System.IO.Pipelines` 10.0.7、`System.Text.Encodings.Web` 10.0.7、`Microsoft.Bcl.AsyncInterfaces` 10.0.7、`System.Buffers` 4.6.1、`System.Memory` 4.6.3、`System.Runtime.CompilerServices.Unsafe` 6.1.2、`System.Threading.Tasks.Extensions` 4.6.3、`System.Numerics.Vectors` 4.5.0、`System.ValueTuple` 4.6.2 | [dotnet/runtime](https://github.com/dotnet/runtime)、[dotnet/maintenance-packages](https://github.com/dotnet/maintenance-packages)（.NET Foundation and Contributors） | MIT | `Licenses/dotnet.LICENSE.txt`、`Licenses/dotnet.THIRD-PARTY-NOTICES.txt` |

更新助手使用上述组件读取并校验 Sparkle appcast、做 Ed25519 验签与下载安装调度。

## 自带的刮削器插件（`plugins/crawlers/bus/`）

`plugins/crawlers/bus/` 下是 **JavBus 番号插件**（`BusCrawler.dll` 1.4.0，2023-09-29）：

- 来源：[hitchao/Jvedio-Plugin](https://github.com/hitchao/Jvedio-Plugin) 的
  `plugins/crawlers/bus/`，与作者在「插件中心」分发的版本字节一致，本仓库**原样分发、未做修改**。
- 用途：番号类资源（如 `SSIS-001`）的刮削，程序启动时从 `plugins/crawlers/` 自动加载。
- 授权：随上游以 GPL-3.0 分发（该仓库本身未单独附 LICENSE 文件，版权归插件作者）。
  如果作者另有授权声明，以作者声明为准，届时会移除或替换。
- 其他插件（fc2 / library / db、主题皮肤）不在本仓库内，请在程序内「插件中心」自行安装，
  安装来源同样是上述上游仓库。

## 文档与图片

`ReelIsle-WPF/Document/` 与 `项目文档/` 下的设计文档、截图由本项目与上游作者编写，
随本仓库以 GPL-3.0 发布；引用的第三方商标、素材归各自所有者。
