# 重新打便携版发布包（片屿 ReelIsle）：
#   bin\<Configuration> 的新构建产物 + 仓库自带插件 + Web 静态页 -> 干净白名单暂存目录
#   -> release\ReelIsle-<Version>-portable-win-x64.zip
#
# 用法（先构建 Release）：
#   pwsh -NoProfile -File .\build.ps1 -Configuration Release
#   pwsh -NoProfile -File .\scripts\repack-release.ps1
#
# 与旧版脚本的区别：不再解压旧 zip 覆盖同名文件（那会残留 Jvedio.exe / Jvedio.Core.dll），
# 而是每次清空 _stage_release，从白名单重新装配；最终再逐项校验：
#   - 只允许运行必需文件：新 exe/程序集、原第三方 DLL（原名不变）、四个原爬虫插件、Web、x64/x86、Data\theme.json
#   - 不允许 data\（运行数据）、*.pdb、*.xml 文档、Cache/PlaybackCache、旧 Jvedio* 条目
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Version = '2026.12.2'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repoRoot = Split-Path -Parent $PSScriptRoot
$binDir = Join-Path $repoRoot "ReelIsle-WPF\ReelIsle\bin\$Configuration"
$stage = Join-Path $repoRoot '_stage_release'
$releaseDir = Join-Path $repoRoot 'release'
$zip = Join-Path $releaseDir "ReelIsle-$Version-portable-win-x64.zip"
$shaFile = "$zip.sha256"
$exe = Join-Path $binDir 'ReelIsle.exe'

if (-not (Test-Path -LiteralPath $binDir)) {
    throw "找不到构建产物目录：$binDir（先跑 build.ps1 -Configuration $Configuration）"
}
if (-not (Test-Path -LiteralPath $exe)) { throw "找不到 $exe" }

function Copy-PackFile {
    param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Relative)
    if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) {
        throw "白名单文件缺失：$Source"
    }
    $target = Join-Path $stage $Relative
    $parent = Split-Path -Parent $target
    if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    Copy-Item -LiteralPath $Source -Destination $target -Force
}

function Copy-PackTree {
    param([Parameter(Mandatory)][string]$SourceDir, [Parameter(Mandatory)][string]$RelativeDir, [string[]]$ExcludeExtensions = @('.pdb', '.xml'))
    if (-not (Test-Path -LiteralPath $SourceDir -PathType Container)) { throw "白名单目录缺失：$SourceDir" }
    $files = Get-ChildItem -LiteralPath $SourceDir -Recurse -File
    foreach ($f in $files) {
        if ($ExcludeExtensions -contains $f.Extension.ToLowerInvariant()) { continue }
        $inner = $f.FullName.Substring($SourceDir.Length).TrimStart('\', '/')
        Copy-PackFile -Source $f.FullName -Relative (Join-Path $RelativeDir $inner)
    }
}

# 1. 清空暂存目录（只允许仓库根下的 _stage_release）
if (Test-Path -LiteralPath $stage) {
    $stageFull = [IO.Path]::GetFullPath($stage)
    $expected = [IO.Path]::GetFullPath((Join-Path $repoRoot '_stage_release'))
    if ($stageFull -ne $expected -or (Split-Path -Leaf $stageFull) -ne '_stage_release') {
        throw "暂存目录不是仓库 _stage_release，拒绝清理：$stageFull"
    }
    Remove-Item -LiteralPath $stage -Recurse -Force
}
New-Item -ItemType Directory -Path $stage -Force | Out-Null
Write-Host '[1/5] 已清空并重建暂存目录 _stage_release'

# 2. 构建产物白名单：顶层运行文件（不含 *.pdb / *.xml 文档 / *.log / *.cache / data）
$topFiles = @('ReelIsle.exe', 'ReelIsle.exe.config', 'ReelIsle.exe.manifest', 'ReelIsle.application', 'ReelIsle.ico', 'config.ini')
foreach ($name in $topFiles) {
    $src = Join-Path $binDir $name
    if (Test-Path -LiteralPath $src -PathType Leaf) { Copy-PackFile -Source $src -Relative $name }
}
Get-ChildItem -LiteralPath $binDir -Filter '*.dll' -File | ForEach-Object {
    Copy-PackFile -Source $_.FullName -Relative $_.Name
}
Copy-PackTree -SourceDir (Join-Path $binDir 'AvalonEdit') -RelativeDir 'AvalonEdit' -ExcludeExtensions @()
Copy-PackTree -SourceDir (Join-Path $binDir 'Data') -RelativeDir 'Data' -ExcludeExtensions @('.pdb')
Copy-PackTree -SourceDir (Join-Path $binDir 'x64') -RelativeDir 'x64' -ExcludeExtensions @('.pdb', '.xml')
Copy-PackTree -SourceDir (Join-Path $binDir 'x86') -RelativeDir 'x86' -ExcludeExtensions @('.pdb', '.xml')
Copy-PackTree -SourceDir (Join-Path $binDir 'Update') -RelativeDir 'Update' -ExcludeExtensions @('.pdb', '.xml')
Write-Host '[2/5] 已复制新构建产物（ReelIsle.exe / ReelIsle.Core.dll / 原第三方 DLL 原名 / x64+x86 / AvalonEdit / Data / Update 更新助手）'

# 3. 四个原始爬虫插件（原 DLL 与 main.json/config.json/images 原样打包；CommonNet 依赖放插件根）
$pluginSrc = Join-Path $repoRoot 'plugins'
if (-not (Test-Path -LiteralPath (Join-Path $pluginSrc 'crawlers'))) { throw "缺少自带插件目录：$pluginSrc\crawlers" }
Copy-PackTree -SourceDir $pluginSrc -RelativeDir 'plugins' -ExcludeExtensions @('.pdb')
$pluginCommonNet = Join-Path $binDir 'plugins\crawlers\CommonNet.dll'
if (Test-Path -LiteralPath $pluginCommonNet -PathType Leaf) {
    Copy-PackFile -Source $pluginCommonNet -Relative 'plugins\crawlers\CommonNet.dll'
} else {
    Copy-PackFile -Source (Join-Path $binDir 'CommonNet.dll') -Relative 'plugins\crawlers\CommonNet.dll'
}
Write-Host '[3/5] 已复制四个自带爬虫插件与 plugins\crawlers\CommonNet.dll'

# 4. Web 静态页（把程序内嵌页面与磁盘 Web\index.html 对齐，/api/health 才不会是 stale）
$webSrc = Join-Path $repoRoot 'ReelIsle-WPF\ReelIsle\Resources\Web'
Copy-PackTree -SourceDir $webSrc -RelativeDir 'Web' -ExcludeExtensions @('.pdb', '.xml')
Write-Host '[4/5] 已从源码 Resources\Web 复制 Web 静态页（含第三方许可说明）'

# 5. 校验 + 打包
$required = @(
    'ReelIsle.exe', 'ReelIsle.exe.config', 'ReelIsle.Core.dll', 'SuperUtils.dll', 'CommonNet.dll', 'SuperControls.Style.dll', 'HtmlAgilityPack.dll',
    'Web\index.html', 'config.ini', 'Data\theme.json',
    'Update\ReelIsle.Updater.exe', 'Update\ReelIsle.Updater.exe.config', 'Update\NetSparkle.dll',
    'Update\Chaos.NaCl.dll', 'Update\System.Text.Json.dll', 'Update\System.Text.Encodings.Web.dll',
    'Update\Licenses\NOTICE.txt', 'Update\Licenses\NetSparkle.LICENSE.txt',
    'plugins\crawlers\bus\BusCrawler.dll', 'plugins\crawlers\bus\main.json',
    'plugins\crawlers\db\DBCrawler.dll', 'plugins\crawlers\db\main.json',
    'plugins\crawlers\fc2\FC2Crawler.dll', 'plugins\crawlers\fc2\main.json',
    'plugins\crawlers\library\LibraryCrawler.dll', 'plugins\crawlers\library\main.json',
    'x64\SQLite.Interop.dll', 'x86\SQLite.Interop.dll'
)
foreach ($r in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $stage $r) -PathType Leaf)) { throw "暂存目录缺少必需文件：$r" }
}
$stagedExe = Join-Path $stage 'ReelIsle.exe'
$builtHash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
$stagedHash = (Get-FileHash -LiteralPath $stagedExe -Algorithm SHA256).Hash
if ($builtHash -ne $stagedHash) { throw '暂存目录的 ReelIsle.exe 与构建产物哈希不一致' }

$allFiles = @(Get-ChildItem -LiteralPath $stage -Recurse -File)
$badEntries = @($allFiles | Where-Object {
    $_.Name -clike 'Jvedio*' -or $_.Name -clike 'Jvedio.*' -or
    $_.Extension -in @('.pdb', '.xml', '.log', '.cache', '.tlog') -or
    $_.FullName.Substring($stage.Length + 1) -cmatch '^(data|Cache|PlaybackCache)(\\|$)'
})
if ($badEntries.Count -gt 0) {
    $badList = ($badEntries | ForEach-Object { $_.FullName.Substring($stage.Length + 1) }) -join ', '
    throw "暂存目录含禁止条目：$badList"
}

if (-not (Test-Path -LiteralPath $releaseDir)) { New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null }
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stage, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

$archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
try {
    $entryNames = @($archive.Entries | ForEach-Object { $_.FullName })
    if ($entryNames.Count -ne $allFiles.Count) { throw "zip 条目数（$($entryNames.Count)）与暂存文件数（$($allFiles.Count)）不一致" }
    if ($entryNames | Where-Object { $_ -like 'Jvedio*' }) { throw 'zip 里仍存在 Jvedio* 条目' }
} finally {
    $archive.Dispose()
}

$zipItem = Get-Item -LiteralPath $zip
$zipHash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
Set-Content -LiteralPath $shaFile -Value ("{0}  {1}" -f $zipHash.ToLowerInvariant(), $zipItem.Name) -Encoding ascii
Write-Host '[5/5] 校验通过并已打包'
Write-Host ("      zip      : {0}" -f $zip)
Write-Host ("      大小     : {0} 字节" -f $zipItem.Length)
Write-Host ("      SHA-256  : {0}" -f $zipHash)
Write-Host ("      sha256 文件: {0}" -f $shaFile)
Write-Host ("      条目数   : {0}" -f $allFiles.Count)
Write-Host ("      ReelIsle.exe SHA-256: {0}" -f $stagedHash)
Write-Host '      ---- zip 条目 ----'
$allFiles | ForEach-Object { $_.FullName.Substring($stage.Length + 1) } | Sort-Object | ForEach-Object { Write-Host ("      " + $_) }
