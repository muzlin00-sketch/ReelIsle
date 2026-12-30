# 把便携版发布包部署到「片屿 ReelIsle」已安装目录（覆盖式升级，仅限新目录）
#
# 用法：
#   pwsh -NoProfile -File .\scripts\deploy-install.ps1
#   pwsh -NoProfile -File .\scripts\deploy-install.ps1 -InstallDir 'D:\app\ReelIsle'
#
# 并存原则：
#   1. 只部署到 ReelIsle 自己的目录（默认 D:\app\ReelIsle）；拒绝把目标指向旧 Jvedio* 安装目录，
#      不删除、不覆盖旧安装与旧 data（旧版是回滚点）。
#   2. 只覆盖发布包里有的文件，不删除安装目录里多出来的东西（.bak、插件中心装的用户插件都保留）
#   3. data\ 与 Cache\ 完全不碰；覆盖前把目录其余部分（不含这两项）备份一份
#   4. 覆盖后逐项校验哈希，并确认 data\ 只多了 Data\theme.json（见 踩坑约定 第 35 条）

param(
    [string]$InstallDir = 'D:\app\ReelIsle',
    [string]$Zip = ''
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $Zip) {
    $Zip = Join-Path $repoRoot 'release\ReelIsle-2026.12.3-portable-win-x64.zip'
}
foreach ($p in @($InstallDir, $Zip)) {
    if (-not (Test-Path -LiteralPath $p)) { throw "路径不存在：$p" }
}

$leaf = Split-Path -Leaf ([IO.Path]::GetFullPath($InstallDir)).TrimEnd('\')
if ($leaf -match '(?i)^jvedio') {
    throw "目标目录是旧 Jvedio 安装：$InstallDir。本脚本只部署片屿 ReelIsle，不得原地覆盖旧版/回滚点。"
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backupDir = Join-Path (Split-Path -Parent $InstallDir) ("_backup-" + (Split-Path -Leaf $InstallDir) + "-$stamp")
$stageDir = Join-Path (Split-Path -Parent $InstallDir) '_stage_reelisle_new'

Write-Host '[0/6] 前置检查'
$running = Get-Process -Name 'ReelIsle' -ErrorAction SilentlyContinue
if ($running) {
    $running | ForEach-Object { Write-Host ('      运行中: PID=' + $_.Id + '  ' + $_.Path) }
    throw 'ReelIsle 还在运行，先关掉再部署'
}
$oldRunning = Get-Process -Name 'Jvedio' -ErrorAction SilentlyContinue
if ($oldRunning) {
    Write-Host '      提示：旧版 Jvedio 仍在运行；它与新版是独立目录/独立数据，本脚本不会关闭或修改它'
}
Write-Host '      没有 ReelIsle 进程在跑'

$dataDir = Join-Path $InstallDir 'data'

# data\ 里唯一允许变动的是 Data\theme.json（程序资源与用户数据目录同名，见踩坑约定 35），
# 所以快照两边都把它排除，否则「本来就有」也会被判成变化
$themeFile = Join-Path $dataDir 'theme.json'
function Get-DataSnapshot {
    Get-ChildItem -LiteralPath $dataDir -Recurse -File |
        Where-Object { $_.FullName -ne $themeFile } |
        Sort-Object FullName |
        ForEach-Object { $_.FullName.Replace($dataDir, '<data>') + '|' + $_.Length + '|' + $_.LastWriteTimeUtc.Ticks }
}

$dataBefore = @(Get-DataSnapshot)
Write-Host ('      data\ 当前 ' + $dataBefore.Count + ' 个文件（不含 theme.json）')
$oldExeItem = Get-Item -LiteralPath (Join-Path $InstallDir 'ReelIsle.exe') -ErrorAction SilentlyContinue
if ($oldExeItem) { Write-Host ('      当前 ReelIsle.exe: ' + $oldExeItem.Length + ' 字节, ' + $oldExeItem.LastWriteTime) }

Write-Host '[1/6] 备份安装目录（跳过 data 与 Cache）'
New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
$skip = @('data', 'Cache')
$copied = 0
foreach ($item in Get-ChildItem -LiteralPath $InstallDir -Force) {
    if ($skip -contains $item.Name) { continue }
    $dest = Join-Path $backupDir $item.Name
    if ($item.PSIsContainer) {
        Copy-Item -LiteralPath $item.FullName -Destination $dest -Recurse -Force
        $copied += (Get-ChildItem -LiteralPath $dest -Recurse -File).Count
    } else {
        Copy-Item -LiteralPath $item.FullName -Destination $dest -Force
        $copied += 1
    }
}
Write-Host ('      -> ' + $backupDir + '（' + $copied + ' 个文件）')

Write-Host '[2/6] 解压发布包到暂存'
if (Test-Path -LiteralPath $stageDir) {
    $stageFull = [IO.Path]::GetFullPath($stageDir)
    $expected = [IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $InstallDir) '_stage_reelisle_new'))
    if ($stageFull -ne $expected) { throw "暂存目录异常，拒绝清理：$stageFull" }
    Remove-Item -LiteralPath $stageDir -Recurse -Force
}
Expand-Archive -LiteralPath $Zip -DestinationPath $stageDir -Force
Write-Host ('      ' + (Get-ChildItem -LiteralPath $stageDir -Recurse -File).Count + ' 个文件')
$newExe = Get-Item -LiteralPath (Join-Path $stageDir 'ReelIsle.exe')
Write-Host ('      新 ReelIsle.exe: ' + $newExe.Length + ' 字节')

Write-Host '[3/6] 覆盖程序文件'
Copy-Item -Path (Join-Path $stageDir '*') -Destination $InstallDir -Recurse -Force

Write-Host '[4/6] 校验'
$checks = @('ReelIsle.exe', 'ReelIsle.Core.dll', 'SuperUtils.dll', 'Web\index.html',
            'plugins\crawlers\bus\main.json', 'plugins\crawlers\bus\BusCrawler.dll',
            'plugins\crawlers\db\DBCrawler.dll', 'plugins\crawlers\fc2\FC2Crawler.dll',
            'plugins\crawlers\library\LibraryCrawler.dll', 'x64\SQLite.Interop.dll')
$bad = @()
foreach ($c in $checks) {
    $src = Join-Path $stageDir $c
    $dst = Join-Path $InstallDir $c
    if (-not (Test-Path -LiteralPath $dst)) { $bad += "$c（缺失）"; continue }
    if ((Get-FileHash -LiteralPath $src -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash) {
        $bad += "$c（哈希不一致）"
    }
}
if ($bad.Count -gt 0) { throw ('校验失败: ' + ($bad -join '; ')) }
Write-Host ('      关键文件哈希一致：' + $checks.Count + ' 项')

$pluginDirs = Get-ChildItem -LiteralPath (Join-Path $InstallDir 'plugins\crawlers') -Directory |
    Select-Object -ExpandProperty Name
Write-Host ('      插件目录: ' + ($pluginDirs -join ', '))

$dataAfter = @(Get-DataSnapshot)
if (Compare-Object $dataBefore $dataAfter) {
    Compare-Object $dataBefore $dataAfter | ForEach-Object { Write-Host ('      差异 ' + $_.SideIndicator + ' ' + $_.InputObject) }
    throw 'data\ 内容发生变化（除 theme.json 外），立即停止并回滚'
}
Write-Host ('      data\ 未变化：' + $dataAfter.Count + ' 个文件')

Write-Host '[5/6] 清理暂存'
Remove-Item -LiteralPath $stageDir -Recurse -Force

Write-Host '[6/6] 完成'
Write-Host ('      安装目录: ' + $InstallDir)
Write-Host ('      回滚备份: ' + $backupDir)
Write-Host '      下一步：手动启动 ReelIsle.exe，然后跑启动自检（见踩坑约定 #37）：'
Write-Host ('        pwsh -NoProfile -File .\scripts\check-startup.ps1 -Port 5200 -AppDir ''' + $InstallDir + '''')
