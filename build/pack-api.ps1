#Requires -Version 5.1
<#
.SYNOPSIS
    发布 FIDM 后端（Fidm.Api）：默认产出 Linux x64 自包含包，供服务器部署。

.DESCRIPTION
    默认 self-contained，服务器上不需要预装 .NET 运行时，解压即跑。
    产物：
      dist/fidm-api-<版本>-linux-x64/          目录
      dist/fidm-api-<版本>-linux-x64.tar.gz    部署包（保留可执行权限）

    注意：tar.gz 必须用 tar 打包而不是 Compress-Archive —— 后者会丢掉
    Unix 可执行位，解压出来的 Fidm.Api 没有 +x，systemd 直接报 203/EXEC。

.PARAMETER Runtime
    linux-x64（默认，服务器）或 win-x64（本机调试 / 内网 Windows 服务器）。

.PARAMETER FrameworkDependent
    框架依赖发布，包体从 ~100MB 降到 ~10MB，但服务器要先装
    ASP.NET Core 8 Runtime（apt install aspnetcore-runtime-8.0）。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File build\pack-api.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File build\pack-api.ps1 -Runtime win-x64
#>
[CmdletBinding()]
param(
    [ValidateSet('linux-x64', 'linux-arm64', 'win-x64')]
    [string]$Runtime = 'linux-x64',

    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$Version,

    [switch]$FrameworkDependent,

    [switch]$SkipArchive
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

$name = "fidm-api-$Version-$Runtime"
$stage = Join-Path $dist $name

Write-Host ''
Write-Host 'FIDM 后端发布' -ForegroundColor Cyan
Write-Host "  版本  $Version"
Write-Host "  目标  $Runtime ($Configuration)"
Write-Host "  输出  $stage"
Write-Host ''

New-Item -ItemType Directory -Path $dist -Force | Out-Null
if (Test-Path -LiteralPath $stage) {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
New-Item -ItemType Directory -Path $stage -Force | Out-Null

$selfContained = 'true'
if ($FrameworkDependent) { $selfContained = 'false' }

Write-Host '  发布 Api ...' -NoNewline
& dotnet publish (Join-Path $repo 'src\Fidm.Api\Fidm.Api.csproj') `
    -c $Configuration `
    -r $Runtime `
    --self-contained $selfContained `
    -p:Version=$Version `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $stage `
    --nologo -v minimal

if ($LASTEXITCODE -ne 0) { throw '发布失败，看上面的 dotnet 输出。' }
Write-Host ' 完成' -ForegroundColor Green

# pdb 与调试配置文件对生产没用。
Get-ChildItem -LiteralPath $stage -Recurse -Filter *.pdb -File |
    ForEach-Object { [System.IO.File]::Delete($_.FullName) }
foreach ($debugOnly in @('appsettings.Development.json', 'Fidm.Api.staticwebassets.endpoints.json')) {
    $p = Join-Path $stage $debugOnly
    if (Test-Path -LiteralPath $p) { [System.IO.File]::Delete($p) }
}

$sizeMb = [math]::Round(((Get-ChildItem -LiteralPath $stage -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
$fileCount = (Get-ChildItem -LiteralPath $stage -Recurse -File).Count
Write-Host ("  文件数 {0}，体积 {1} MB" -f $fileCount, $sizeMb)

if (-not $SkipArchive) {
    $archive = Join-Path $dist "$name.tar.gz"
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }

    $tar = Get-Command tar -ErrorAction SilentlyContinue
    if (-not $tar) {
        Write-Warning '本机没有 tar，跳过归档。Windows 10 1803+ 自带 tar.exe；或用 zip 手动打包（注意丢失可执行位）。'
    }
    else {
        Write-Host '  打包 tar.gz ...' -NoNewline

        # -C 切到暂存目录再打 "."，避免包里多出一层绝对路径。
        # 已知限制：Windows 文件没有 Unix 可执行位，包里的 Fidm.Api 是 644。
        # install-api.sh 与 Dockerfile 都会 chmod 0755 补回来，手动解压的需自己加。
        & tar -czf $archive -C $stage .

        if ($LASTEXITCODE -ne 0) { throw 'tar 打包失败。' }

        $archiveMb = [math]::Round((Get-Item -LiteralPath $archive).Length / 1MB, 1)
        Write-Host (" 完成 {0} MB" -f $archiveMb) -ForegroundColor Green
        Write-Host "  归档  $archive"
    }
}

Write-Host ''
Write-Host '完成。部署到服务器：' -ForegroundColor Cyan
Write-Host "  powershell -ExecutionPolicy Bypass -File deploy\deploy-api.ps1 -Server root@<你的服务器IP>"
Write-Host ''
