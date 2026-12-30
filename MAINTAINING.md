# 片屿 ReelIsle 构建说明

本项目是 [hitchao/Jvedio](https://github.com/hitchao/Jvedio) 维护分支的现用品牌：片屿 / ReelIsle。
上游已于 **2026-04-14 归档为只读**，最后代码提交为 2023-12-18，最后发布版本 5.4（2023-09-29）。

> **本文定位（2026-11-01 起）**：只讲**构建环境**——需要什么、怎么打通、目录长什么样、哪些区域别碰。
> 其余内容都在各自文档里，本文不复述：
> - 构建步骤、打包发布、端口与验证 → [项目文档/部署.md](项目文档/部署.md)
> - 改过什么、当时怎么验证 → [项目文档/维护/历史改动.md](项目文档/维护/历史改动.md)
> - 闭源二进制现状与替换进度 → [项目文档/闭源依赖替换.md](项目文档/闭源依赖替换.md)
> - 功能现状与实现要点 → [项目文档/modules/](项目文档/modules/)
> - 踩过的坑与通用判据 → [项目文档/踩坑约定.md](项目文档/踩坑约定.md)
>
> 「按任务该读哪份」见 [AGENTS.md](AGENTS.md)。

## 快速开始

```powershell
# Debug 构建（默认）
pwsh -NoProfile -File .\build.ps1

# 全新重建
pwsh -NoProfile -File .\build.ps1 -Clean

# Release 构建
pwsh -NoProfile -File .\build.ps1 -Configuration Release
```

构建成功后产物位于 `ReelIsle-WPF\ReelIsle\bin\Debug\ReelIsle.exe`。

## 环境要求

**不需要安装 Visual Studio。** 本机（Windows + .NET 10 SDK）已验证可用，构建链路如下：

| 组件 | 来源 | 说明 |
|---|---|---|
| MSBuild | 系统自带 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe` | .NET Framework 版，非 `dotnet msbuild` |
| WPF 编译器 | 系统自带 `Microsoft.WinFX.targets` | 已随 .NET Framework 安装 |
| C# 编译器 | NuGet `Microsoft.Net.Compilers.Toolset 4.8.0` | 系统自带只有 C# 5.0，无法编译 `$""` 插值与 `using static` |
| net472 参考程序集 | NuGet `Microsoft.NETFramework.ReferenceAssemblies.net472 1.0.3` | 本机无 VS，缺 Targeting Pack |

两个 NuGet 工具包由 `build.ps1` 自动安装，并在 `ReelIsle.csproj` 中通过 `CscToolPath` 与 `TargetFrameworkRootPath` 接入。

> 如果以后安装了 Visual Studio 2022（含 .NET Framework 4.7.2 SDK 与目标包），上述两处 override 会被条件判断自动跳过，不影响原生 VS 构建。

## 已修复的上游构建阻塞

上游仓库 clone 下来**无法直接编译**，本副本修复了以下 5 处：

1. **`Lib\` 目录不存在** —— `ReelIsle.csproj` 中 `MediaInfoNET.dll`、`PInvoke.dll`、`QueryEngine.dll`、`UsnOperation.dll` 四个引用的 `HintPath` 写作 `Lib\...`，但这 4 个文件实际都在 `Reference\` 下。已改为 `Reference\...`。
2. **PreBuildEvent 硬编码作者本机路径** —— 原内容包含 `XCOPY "<作者目录>\SuperStudio\Newtonsoft.Json\..."`、`<作者目录>\SuperStudio\SuperUtils\...`、`<作者目录>\SuperStudio\SuperControls\...`。这些目录只存在于原作者机器上，XCOPY 失败导致构建中断。已删除，因为 `Reference\` 中已提供对应 DLL。
3. **`CommonNet.dll` 引用指向已删除的仓库** —— 原为 `..\..\..\Jvedio-Crawler\Common\bin\Debug\CommonNet.dll`，而 `hitchao/Jvedio-Crawler` 仓库已 404。已改为 `Reference\CommonNet.dll`（该文件在仓库中有提交）。
4. **`mkdir` 非幂等导致 PostBuildEvent 失败** —— 目录已存在时 `mkdir` 返回非零退出码，中断构建。已改为 `if not exist ... mkdir ...`。
5. **语言版本过低** —— 系统 MSBuild 默认调用 C# 5.0 编译器，全项目 100+ 处 `$""` 插值语法直接报 CS1056。已接入 Roslyn 并设 `LangVersion=7.3`。

## 构建环境注意事项

**NuGet 缓存目录权限异常。** 本机 `%TEMP%\NuGetScratch` 与 `%LOCALAPPDATA%\NuGet\v3-cache` 无法被 nuget.exe 写入（报 "Unable to obtain lock file access" / "访问被拒绝"），但对应目录的 ACL 本身正常。`build.ps1` 已通过重定向 `TEMP`、`NUGET_PACKAGES`、`NUGET_HTTP_CACHE_PATH`、`NUGET_SCRATCH` 到 `_buildtools\` 规避。

手动执行 nuget 命令时需先设置同样的环境变量，否则会失败。

## 目录说明

```
ReelIsle/
├─ build.ps1                  # 一键构建（SuperUtils → Core → 主程序 → 更新助手 → 测试）
├─ _stage_release/            # 打包暂存（脚本重建，git 忽略）
├─ scripts/
│  ├─ repack-release.ps1      # 从构建产物按白名单干净装配便携版 zip
│  ├─ build-installer.ps1     # 由便携版 zip 生成安装版 exe
│  ├─ build-update-appcast.ps1 # 生成并 Ed25519 签名在线更新源 appcast.xml
│  └─ ...                     # check-startup / deploy-install / installer/ReelIsle.iss
├─ _buildtools/               # nuget.exe 与各类缓存（可删除，脚本会重建，git 忽略）
├─ plugins/crawlers/          # 自带的四个番号插件（上游二进制，原样分发）
├─ ReelIsle-WPF/                # 唯一在维护的子项目
│  ├─ ReelIsle/                 # 主程序：WPF 界面、业务与内嵌资源
│  ├─ ReelIsle.Core/            # 跨平台核心库（netstandard2.0，dotnet build）
│  ├─ ReelIsle.SuperUtils/      # 自建 SuperUtils.dll 源码
│  ├─ ReelIsle.Updater/         # 独立更新助手（net472 WPF + NetSparkleUpdater；构建后复制到主程序输出 Update\）
│  ├─ ReelIsle.Test/            # MSTest 测试（含 Appium UI 测试，依赖较重）
│  ├─ Document/               # 开发者文档、插件开发文档、Wiki 快照
│  └─ packages/               # NuGet 还原产物（git 忽略）
├─ 项目文档/                  # 总览、踩坑、设计规范、部署、模块与维护文档
├─ docs/images/               # README 用截图
└─ release/                   # ReelIsle 2026.12.3 便携版 zip、.zip.sha256、安装版 exe；update-appcast/ 为已签名更新源
```

> `release/ReelIsle-2026.12.3-portable-win-x64.zip` 由 `scripts/repack-release.ps1` 从当前 `ReelIsle-WPF\ReelIsle\bin\Release` 按白名单干净装配（含主输出 `Update\` 更新助手与许可证）；`ReelIsle-2026.12.3-setup-win-x64.exe` 由 `scripts/build-installer.ps1` 以该 zip 为输入、用 `scripts/installer/ReelIsle.iss`（新 AppId）构建；`scripts/build-update-appcast.ps1` 以安装包 PE 版本生成并签名 `release/update-appcast/appcast.xml`。
> 当前冻结（2026-12-31）：Release 构建（含 `ReelIsle.Updater` 与 `ReelIsle.Test`）、repack、安装器与签名 appcast 均成功；PE/程序集 `2026.12.3.0`、显示版本 `2026.12.3`、`RELEASE_DATE=2026-12-31`。`release/` 当前附件：便携版 zip（12,288,189 B，SHA-256 `66d28a9e5de13617cfd3bbff2271c01fdab0bb0a2645bddd3cd6870ac7c7d3e2`）、`.zip.sha256` 侧车（107 B）、安装版 setup（10,466,783 B，SHA-256 `6be3f8f7ddef3c447f13bf8b436ea4c7fe1c3945c15b4916f81489ca2b021859`）与 `update-appcast/appcast.xml`（SHA-256 `88ce4338eab5ba3347a860962d7f78d146496b6bdc7d80ebfb32e2ff543476f2`）及签名。GitHub Release [`v2026.12.3`](https://github.com/muzlin00-sketch/ReelIsle/releases/tag/v2026.12.3) 为 latest；`2026.12.1` 因下载文件名扩展名缺陷、`2026.12.2` 因更新助手关闭窗口后可能残留进程均已撤回（Release/tag 删除）。更新助手的检查/下载/验签、优雅关闭与安装批处理、窗口关闭退出、默认 GitHub 源真实下载和安装器文件级升级/保留数据测试见[项目文档/部署.md](项目文档/部署.md)当前快照；**交互桌面上的开始菜单/卸载注册表集成与实际 GUI 点击未验证**。
> Ed25519 私钥只保存在发布机 `%USERPROFILE%\.agents\local\reelisle-update\keys\`，不入库、不进应用；公钥硬编码在 `ReelIsle.Updater\UpdateConstants.cs`，`build-update-appcast.ps1` 会先校验密钥公钥与内置值一致。发布新版本时需同步修改主程序、Core、更新助手的版本号和安装器默认版本，再重新打包/签名并上传 Release。

## 维护边界建议

| 可维护 | 需绕行 | 基本不可维护 |
|---|---|---|
| UI/交互、扫描导入流程、NFO 解析、数据库层、任务调度、日志、局域网 API、**内置刮削器**（源码在 `Core/Crawler/Builtin/`） | 识别码规则（可在调用侧后处理）、图片路径策略 | 番号插件本体（上游第三方 DLL，要改只能自己重写）、`SuperControls.Style` 界面层、Everything 全盘扫描内核 |

## 更细的资料在哪

| 想知道什么 | 看这里 |
|---|---|
| 改过哪些东西、为什么、当时怎么验证的 | [项目文档/维护/历史改动.md](项目文档/维护/历史改动.md) |
| 上游 119 个未关闭 issue 的主题分布 | [项目文档/维护/上游issue.md](项目文档/维护/上游issue.md) |
| 闭源二进制还剩哪些、替换到哪一步 | [项目文档/闭源依赖替换.md](项目文档/闭源依赖替换.md) |
| 刮削怎么配、插件机制 | [项目文档/刮削与插件.md](项目文档/刮削与插件.md)、[项目文档/modules/刮削.md](项目文档/modules/刮削.md) |
| 构建、打包、发布 | [项目文档/部署.md](项目文档/部署.md)、`build.ps1`、`scripts/repack-release.ps1`、`scripts/build-installer.ps1` |
