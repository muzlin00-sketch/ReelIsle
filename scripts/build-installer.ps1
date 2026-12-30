# 用便携版发布包打一个安装包（Inno Setup）—— 片屿 ReelIsle
#
# 用法：
#   pwsh -NoProfile -File .\scripts\build-installer.ps1
#   pwsh -NoProfile -File .\scripts\build-installer.ps1 -Version 2026.12.3 -AppVersion 2026.12.3.0
#
# 前置：装了 Inno Setup 6（winget install JRSoftware.InnoSetup）。
# 输入：release\ReelIsle-<短版本>-portable-win-x64.zip（默认 2026.12.3）
# 输出：release\ReelIsle-<短版本>-setup-win-x64.exe
#
# 安装器使用新 AppId、默认装到 %LOCALAPPDATA%\Programs\ReelIsle，与旧 Jvedio 安装并存：
# 不覆盖、不卸载、不关闭旧版。安装包不签名，首次运行会有 SmartScreen 提示，README 里写了怎么过。

param(
    [string]$Version = '2026.12.3',
    [string]$AppVersion = '2026.12.3.0',
    [string]$PortableZip = ''
)

$ErrorActionPreference = 'Stop'

if ($AppVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "AppVersion 必须是四段文件版本（如 2026.12.1.0），当前为：$AppVersion。在线更新源的版本号取自安装包 PE FileVersion。"
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$releaseDir = Join-Path $repoRoot 'release'
$installerDir = Join-Path $repoRoot 'scripts\installer'
$stageDir = Join-Path $releaseDir '_stage_installer'

if (-not $PortableZip) {
    $PortableZip = Join-Path $releaseDir "ReelIsle-$Version-portable-win-x64.zip"
}
if (-not (Test-Path -LiteralPath $PortableZip)) {
    throw "找不到便携版发布包：$PortableZip（先跑 scripts\repack-release.ps1）"
}

# 找 ISCC.exe：先看用户级安装，再看全局安装
$isccCandidates = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe'
)
$iscc = $isccCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $iscc) {
    throw '找不到 ISCC.exe，请先安装 Inno Setup 6：winget install JRSoftware.InnoSetup'
}

Write-Host "[1/3] 解压便携版到暂存目录 ..."
if (Test-Path -LiteralPath $stageDir) {
    $stageFull = [IO.Path]::GetFullPath($stageDir)
    $expected = [IO.Path]::GetFullPath((Join-Path $releaseDir '_stage_installer'))
    if ($stageFull -ne $expected) { throw "暂存目录异常，拒绝清理：$stageFull" }
    Remove-Item -LiteralPath $stageDir -Recurse -Force
}
Expand-Archive -LiteralPath $PortableZip -DestinationPath $stageDir -Force
$exePath = Join-Path $stageDir 'ReelIsle.exe'
if (-not (Test-Path -LiteralPath $exePath)) {
    throw "暂存目录里没有 ReelIsle.exe，发布包结构不对：$stageDir"
}
$updaterExePath = Join-Path $stageDir 'Update\ReelIsle.Updater.exe'
if (-not (Test-Path -LiteralPath $updaterExePath)) {
    throw "便携包里缺少 Update\ReelIsle.Updater.exe，发布包不是带自动更新的构建：$stageDir"
}
$exeSize = (Get-Item -LiteralPath $exePath).Length
Write-Host "      ReelIsle.exe = $exeSize 字节"
Write-Host "      更新助手 = $((Get-Item -LiteralPath $updaterExePath).Length) 字节"

Write-Host "[2/3] 编译安装包 ..."
$issPath = Join-Path $installerDir 'ReelIsle.iss'
& $iscc "/DSourceDir=$stageDir" "/DOutputDir=$releaseDir" "/DAppVersion=$AppVersion" "/DShortVersion=$Version" $issPath
if ($LASTEXITCODE -ne 0) {
    throw "ISCC 编译失败，退出码 $LASTEXITCODE"
}

Write-Host '[3/3] 校验产物 ...'
$setupPath = Join-Path $releaseDir "ReelIsle-$Version-setup-win-x64.exe"
if (-not (Test-Path -LiteralPath $setupPath)) {
    throw "没有生成安装包：$setupPath"
}
$setupSize = (Get-Item -LiteralPath $setupPath).Length
$setupFileVersion = (Get-Item -LiteralPath $setupPath).VersionInfo.FileVersion.Trim()
if ($setupFileVersion -ne $AppVersion) {
    throw "安装包 PE FileVersion 为 $setupFileVersion，与 AppVersion $AppVersion 不一致；在线更新 appcast 会生成错误版本号。"
}
Write-Host ("      安装包: {0}  ({1:N2} MB)" -f $setupPath, ($setupSize / 1MB))
Write-Host "      文件版本: $setupFileVersion"
Write-Host ("      SHA-256: {0}" -f (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash)

Remove-Item -LiteralPath $stageDir -Recurse -Force
Write-Host '      已清理暂存目录'
