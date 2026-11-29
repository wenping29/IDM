#Requires -Version 5.1
<#
.SYNOPSIS
    打包 FIDM 桌面版：发布 -> 组装目录 -> zip -> MSI。

.DESCRIPTION
    默认自包含（self-contained）发布，目标机不需要预装 .NET 运行时。
    桌面端与命令行发布到同一目录，共用一份 runtime，避免安装包翻倍。

    产物全部落在仓库根的 dist/ 下：
      dist/FIDM-<版本>-win-x64/        目录形态，可直接拷走运行
      dist/FIDM-<版本>-win-x64.zip     便携版
      dist/FIDM-<版本>-win-x64.msi     安装包（需要 wix 工具）

.PARAMETER Version
    版本号，默认从 Directory.Build.props 的 <Version> 读取。

.PARAMETER FrameworkDependent
    改为框架依赖发布，体积从 ~150MB 降到 ~15MB，但目标机必须先装
    .NET 8 Desktop Runtime。分发给不特定用户时别用。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File build\pack-app.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File build\pack-app.ps1 -Version 1.0.1 -SkipMsi
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$Runtime = 'win-x64',

    [string]$Version,

    [switch]$SkipMsi,

    [switch]$SkipZip,

    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# dotnet 子进程的中文输出默认按 GBK 出来，与脚本自身的 UTF-8 混在一起就是乱码。
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$repo = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $repo 'dist'

if (-not $Version) {
    $propsPath = Join-Path $repo 'Directory.Build.props'
    $props = Get-Content -LiteralPath $propsPath -Raw
    if ($props -match '<Version>\s*([^<\s]+)\s*</Version>') {
        $Version = $Matches[1]
    }
    else {
        throw '读不到 Directory.Build.props 里的 <Version>，请用 -Version 显式指定。'
    }
}

$stage = Join-Path $dist "FIDM-$Version-$Runtime"
$zipPath = Join-Path $dist "FIDM-$Version-$Runtime.zip"
$msiPath = Join-Path $dist "FIDM-$Version-$Runtime.msi"

Write-Host ''
Write-Host "FIDM 打包" -ForegroundColor Cyan
Write-Host "  版本  $Version"
Write-Host "  配置  $Configuration / $Runtime"
Write-Host "  输出  $stage"
Write-Host ''

New-Item -ItemType Directory -Path $dist -Force | Out-Null

# 必须清空重建：上一次发布的旧版本 dll 会被一起打进包里，
# 表现为「装完还是老版本」，排查起来很费时间。
if (Test-Path -LiteralPath $stage) {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
New-Item -ItemType Directory -Path $stage -Force | Out-Null

$selfContained = 'true'
if ($FrameworkDependent) { $selfContained = 'false' }

$projects = @(
    @{ Label = '桌面端'; Path = 'src\Fidm.Desktop\Fidm.Desktop.csproj' },
    @{ Label = '命令行'; Path = 'src\Fidm.Cli\Fidm.Cli.csproj' }
)

foreach ($project in $projects) {
    Write-Host ("  发布 {0} ..." -f $project.Label) -NoNewline
    $projPath = Join-Path $repo $project.Path

    & dotnet publish $projPath `
        -c $Configuration `
        -r $Runtime `
        --self-contained $selfContained `
        -p:Version=$Version `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $stage `
        --nologo -v minimal

    if ($LASTEXITCODE -ne 0) { throw "发布失败：$($project.Path)" }
    Write-Host ' 完成' -ForegroundColor Green
}

# 扩展源码一起带上：Chrome 加载未打包扩展需要 manifest.json 与 icons 同目录。
$extensionSrc = Join-Path $repo 'extension'
if (Test-Path -LiteralPath $extensionSrc) {
    Copy-Item -LiteralPath $extensionSrc -Destination (Join-Path $stage 'extension') -Recurse -Force
}

$readme = Join-Path $repo 'README.md'
if (Test-Path -LiteralPath $readme) {
    Copy-Item -LiteralPath $readme -Destination $stage -Force
}

# pdb 对最终用户没用，几百 KB 一个，顺手清掉。
# 走 .NET 删除而不是管道给 Remove-Item：某些受策略约束的环境里后者会报
# 「missing path operand」，-LiteralPath 形式才正常。
Get-ChildItem -LiteralPath $stage -Recurse -Filter *.pdb -File |
    ForEach-Object { [System.IO.File]::Delete($_.FullName) }

$fileCount = (Get-ChildItem -LiteralPath $stage -Recurse -File).Count
Write-Host ("  文件数 {0}" -f $fileCount)

if (-not $SkipZip) {
    Write-Host '  生成 zip ...' -NoNewline
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $stage,
        $zipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false)

    $zipMb = [math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 1)
    Write-Host (" 完成 {0} MB" -f $zipMb) -ForegroundColor Green
}

if (-not $SkipMsi) {
    # wix 是 dotnet 全局工具，可能不在 PATH 里（新开的终端才刷新），两条路都找一遍。
    $wix = $null
    $cmd = Get-Command wix -ErrorAction SilentlyContinue
    if ($cmd) {
        $wix = $cmd.Source
    }
    elseif (Test-Path -LiteralPath (Join-Path $env:USERPROFILE '.dotnet\tools\wix.exe')) {
        $wix = Join-Path $env:USERPROFILE '.dotnet\tools\wix.exe'
    }

    if (-not $wix) {
        Write-Warning '未找到 wix 工具，跳过 MSI。安装：dotnet tool install --global wix --version 5.0.2; wix extension add -g WixToolset.UI.wixext/5.0.2'
    }
    else {
        Write-Host '  生成 MSI ...' -NoNewline
        if (Test-Path -LiteralPath $msiPath) { Remove-Item -LiteralPath $msiPath -Force }

        & $wix build (Join-Path $repo 'installer\Fidm.wxs') `
            -arch x64 `
            -d "SourceDir=$stage" `
            -d "ProductVersion=$Version" `
            -o $msiPath

        if ($LASTEXITCODE -ne 0) { throw 'MSI 构建失败，看上面的 wix 输出。' }

        # wix 会顺带生成 .wixpdb（调试符号），对分发没用。
        $wixpdb = [System.IO.Path]::ChangeExtension($msiPath, '.wixpdb')
        if (Test-Path -LiteralPath $wixpdb) { [System.IO.File]::Delete($wixpdb) }

        $msiMb = [math]::Round((Get-Item -LiteralPath $msiPath).Length / 1MB, 1)
        Write-Host (" 完成 {0} MB" -f $msiMb) -ForegroundColor Green
    }
}

Write-Host ''
Write-Host '打包完成：' -ForegroundColor Cyan
Write-Host "  目录  $stage"

if (-not $SkipZip) {
    Write-Host "  ZIP   $zipPath"
}
if ((-not $SkipMsi) -and (Test-Path -LiteralPath $msiPath)) {
    Write-Host "  MSI   $msiPath"
}
Write-Host ''
