# 生成片屿 ReelIsle 在线更新用的已签名 appcast（NetSparkleUpdater / Ed25519）。
#
# 用法（先构建安装包，再生成 appcast）：
#   pwsh -NoProfile -File .\scripts\build-update-appcast.ps1
#   pwsh -NoProfile -File .\scripts\build-update-appcast.ps1 -Version 2026.12.1 -AppVersion 2026.12.1.0
#
# 输入：
#   release\ReelIsle-<Version>-setup-win-x64.exe
#   私有 Ed25519 密钥（默认 %USERPROFILE%\.agents\local\reelisle-update\keys\NetSparkle_Ed25519.priv）
# 输出：
#   release\update-appcast\appcast.xml
#   release\update-appcast\appcast.xml.signature
#
# 发布时把这两个文件连同安装包一起上传到 GitHub Release（tag 默认 v<Version>）。
# 私钥只留在发布机本地，不入库、不进应用；应用内置的公钥必须与这里的公钥一致。

[CmdletBinding()]
param(
    [string]$Version = '',
    [string]$AppVersion = '',
    [string]$Tag = '',
    [string]$SetupPath = '',
    [string]$OutputDir = '',
    [string]$KeyPath = '',
    [string]$Generator = '',
    [string]$BaseUrl = '',
    [string]$ProductName = '片屿 ReelIsle',
    [string]$ReleasesPage = 'https://github.com/muzlin00-sketch/ReelIsle/releases'
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$expectedPublicKey = 'UmD3gvTKpSaWZwvzihqWPYNW/aZZy89yseFzSBcOjY8='

if (-not $AppVersion) {
    $assemblyInfo = Join-Path $repoRoot 'ReelIsle-WPF\ReelIsle\Properties\AssemblyInfo.cs'
    if (-not (Test-Path -LiteralPath $assemblyInfo)) { throw "找不到 $assemblyInfo，无法推断 AppVersion" }
    $match = Select-String -LiteralPath $assemblyInfo -Pattern 'AssemblyFileVersion\("([^"]+)"\)' | Select-Object -First 1
    if (-not $match) { throw "无法从 AssemblyInfo.cs 读取 AssemblyFileVersion" }
    $AppVersion = $match.Matches[0].Groups[1].Value
}
if ($AppVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "AppVersion 必须是四段文件版本，当前为：$AppVersion"
}
if (-not $Version) {
    $parts = $AppVersion.Split('.')
    if ($parts[3] -eq '0' -and $parts[2] -eq '0') { $Version = "$($parts[0]).$($parts[1])" }
    elseif ($parts[3] -eq '0') { $Version = "$($parts[0]).$($parts[1]).$($parts[2])" }
    else { $Version = $AppVersion }
}
if (-not $Tag) { $Tag = "v$Version" }
if (-not $SetupPath) { $SetupPath = Join-Path $repoRoot "release\ReelIsle-$Version-setup-win-x64.exe" }
if (-not $OutputDir) { $OutputDir = Join-Path $repoRoot 'release\update-appcast' }
if (-not $KeyPath) { $KeyPath = Join-Path $env:USERPROFILE '.agents\local\reelisle-update\keys' }
if (-not $Generator) { $Generator = Join-Path $repoRoot '_buildtools\dotnet-tools\netsparkle-generate-appcast.exe' }
if (-not $BaseUrl) { $BaseUrl = "https://github.com/muzlin00-sketch/ReelIsle/releases/download/$Tag" }
$BaseUrl = $BaseUrl.TrimEnd('/')

if (-not (Test-Path -LiteralPath $SetupPath -PathType Leaf)) {
    throw "找不到安装包：$SetupPath（先跑 scripts\build-installer.ps1）"
}
$SetupPath = (Resolve-Path -LiteralPath $SetupPath).Path
$setupItem = Get-Item -LiteralPath $SetupPath
$peFileVersion = $setupItem.VersionInfo.FileVersion.Trim()
$peProductVersion = $setupItem.VersionInfo.ProductVersion.Trim()
if ($peFileVersion -ne $AppVersion -or $peProductVersion -ne $AppVersion) {
    throw "安装包 PE FileVersion/ProductVersion 为 $peFileVersion / $peProductVersion，与 AppVersion $AppVersion 不一致。`n更新源版本取自安装包 PE 版本信息，请先用匹配的 -AppVersion 重新生成安装包。"
}

$privPath = Join-Path $KeyPath 'NetSparkle_Ed25519.priv'
$pubPath = Join-Path $KeyPath 'NetSparkle_Ed25519.pub'
if (-not (Test-Path -LiteralPath $privPath -PathType Leaf) -or -not (Test-Path -LiteralPath $pubPath -PathType Leaf)) {
    throw "找不到 Ed25519 密钥对：$KeyPath（需要 NetSparkle_Ed25519.priv 与 NetSparkle_Ed25519.pub）"
}
$publicKey = (Get-Content -LiteralPath $pubPath -Raw).Trim()
if ($publicKey -ne $expectedPublicKey) {
    throw "当前密钥的公钥与应用内置公钥不一致，已中止签名。`n密钥目录：$KeyPath"
}

$generatorDir = Split-Path -Parent $Generator
if (-not (Test-Path -LiteralPath $Generator -PathType Leaf)) {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) { throw "找不到 appcast 生成器 $Generator，且未找到 dotnet CLI。请安装 NetSparkleUpdater.Tools.AppCastGenerator 2.9.0 到 --tool-path $generatorDir" }
    New-Item -ItemType Directory -Force -Path $generatorDir | Out-Null
    Write-Host "[1/4] 安装 NetSparkleUpdater.Tools.AppCastGenerator 2.9.0 ..."
    & dotnet tool install NetSparkleUpdater.Tools.AppCastGenerator --version 2.9.0 --tool-path $generatorDir
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $Generator -PathType Leaf)) {
        throw "安装 appcast 生成器失败（exit $LASTEXITCODE）"
    }
} else {
    Write-Host '[1/4] 使用已安装的 appcast 生成器'
}

# 生成器初始化时会创建默认存储目录；某些受限环境下需要预先创建。
$storageDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'netsparkle'
if (-not (Test-Path -LiteralPath $storageDir)) {
    New-Item -ItemType Directory -Force -Path $storageDir | Out-Null
}

if (-not (Test-Path -LiteralPath $OutputDir)) { New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null }
$OutputDir = (Resolve-Path -LiteralPath $OutputDir).Path
$appcastPath = Join-Path $OutputDir 'appcast.xml'
$signaturePath = Join-Path $OutputDir 'appcast.xml.signature'
if (Test-Path -LiteralPath $appcastPath) { Remove-Item -LiteralPath $appcastPath -Force }
if (Test-Path -LiteralPath $signaturePath) { Remove-Item -LiteralPath $signaturePath -Force }

Write-Host "[2/4] 生成并签名 appcast（版本 $AppVersion，tag $Tag）..."
& $Generator --single-file $SetupPath `
    -u $BaseUrl `
    -o windows `
    -n $ProductName `
    --description-tag "$ProductName 更新源" `
    --link-tag "$ReleasesPage/latest/download/appcast.xml" `
    -a $OutputDir `
    --key-path $KeyPath `
    --human-readable
if ($LASTEXITCODE -ne 0) { throw "appcast 生成失败（exit $LASTEXITCODE）" }

Write-Host '[3/4] 校验生成的更新源 ...'
if (-not (Test-Path -LiteralPath $appcastPath -PathType Leaf)) { throw "没有生成 $appcastPath" }
if (-not (Test-Path -LiteralPath $signaturePath -PathType Leaf)) { throw "没有生成 $signaturePath" }
$appcastText = Get-Content -LiteralPath $appcastPath -Raw -Encoding UTF8
[xml]$xml = $appcastText
$ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
$ns.AddNamespace('sparkle', 'http://www.andymatuschak.org/xml-namespaces/sparkle')
$item = $xml.SelectSingleNode('/rss/channel/item', $ns)
if (-not $item) { throw 'appcast 缺少 item 节点' }
$appcastVersion = $item.SelectSingleNode('sparkle:version', $ns).InnerText.Trim()
if ($appcastVersion -ne $AppVersion) { throw "appcast 版本为 $appcastVersion，与期望 $AppVersion 不一致" }
$enclosure = $item.SelectSingleNode('enclosure', $ns)
if (-not $enclosure) { throw 'appcast 缺少 enclosure 节点' }
$expectedUrl = "$BaseUrl/$($setupItem.Name)"
if ($enclosure.GetAttribute('url') -ne $expectedUrl) {
    throw "appcast 下载地址为 $($enclosure.GetAttribute('url'))，期望 $expectedUrl"
}
if ($enclosure.GetAttribute('length') -ne [string]$setupItem.Length) {
    throw 'appcast 记录的安装包大小与本地文件不一致'
}
$signature = (Get-Content -LiteralPath $signaturePath -Raw).Trim()
$enclosureSignature = $enclosure.GetAttribute('signature', 'http://www.andymatuschak.org/xml-namespaces/sparkle')
if ([Convert]::FromBase64String($signature).Length -ne 64) { throw 'appcast 文件签名长度不是 64 字节' }
if ([Convert]::FromBase64String($enclosureSignature).Length -ne 64) { throw '安装包签名长度不是 64 字节' }

Write-Host '[4/4] 完成，待上传到 GitHub Release 的文件：'
$setupHash = (Get-FileHash -LiteralPath $SetupPath -Algorithm SHA256).Hash.ToLowerInvariant()
$appcastHash = (Get-FileHash -LiteralPath $appcastPath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "      tag       : $Tag"
Write-Host "      版本      : $AppVersion"
Write-Host "      安装包    : $SetupPath"
Write-Host "      安装包 SHA-256: $setupHash"
Write-Host "      appcast   : $appcastPath"
Write-Host "      appcast SHA-256: $appcastHash"
Write-Host "      签名      : $signaturePath"
Write-Host "      下载地址  : $expectedUrl"
Write-Host "      固定入口  : $ReleasesPage/latest/download/appcast.xml"
Write-Host "      请把安装包、appcast.xml、appcast.xml.signature 上传到 Release $Tag。"
