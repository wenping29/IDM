#Requires -Version 5.1
<#
.SYNOPSIS
    把 FIDM 后端发布并部署到 Linux 服务器（systemd + 可选 Nginx 反代）。

.DESCRIPTION
    做的事：
      1. 调 build\pack-api.ps1 产出 linux-x64 自包含包
      2. scp 上传 tar.gz 与 install-api.sh 到服务器 /tmp
      3. ssh 执行安装脚本：建用户、解压、写 /etc/fidm/fidm.env、装 systemd 服务、健康检查

    用 root@ 连接最省事；用普通账号则要求该账号有免密 sudo，
    脚本会用 `sudo -n`，不会卡在密码输入上。

.PARAMETER Server
    形如 root@1.2.3.4 或 ubuntu@example.com。

.PARAMETER Listen
    服务监听地址。默认只绑回环，由 Nginx 反代对外。
    想直接对外就传 http://0.0.0.0:5279 —— 但 API 没有鉴权，等于公网可写你磁盘。

.PARAMETER DownloadDir
    服务器上保存文件的目录，默认 /var/lib/fidm/downloads。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File deploy\deploy-api.ps1 -Server root@1.2.3.4

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File deploy\deploy-api.ps1 -Server ubuntu@example.com -KeyFile $HOME\.ssh\id_ed25519
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Server,

    [int]$Port = 22,

    [string]$KeyFile,

    [string]$Listen = 'http://127.0.0.1:5279',

    [string]$DownloadDir = '/var/lib/fidm/downloads',

    [ValidateSet('linux-x64', 'linux-arm64')]
    [string]$Runtime = 'linux-x64',

    [string]$Version,

    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# 让 dotnet / ssh 的中文输出不乱码。
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$repo = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $repo 'dist'

foreach ($tool in @('ssh', 'scp')) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
        throw "找不到 $tool。Windows 10/11 可在「设置 - 应用 - 可选功能」里添加 OpenSSH 客户端。"
    }
}

if (-not $Version) {
    $props = Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw
    if ($props -match '<Version>\s*([^<\s]+)\s*</Version>') {
        $Version = $Matches[1]
    }
    else {
        throw '读不到版本号，请用 -Version 指定。'
    }
}

# ---------- 1. 构建 ----------

if (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot '..\build\pack-api.ps1') -Runtime $Runtime -Version $Version
    if ($LASTEXITCODE -ne 0) { throw '发布失败。' }
}

$archive = Join-Path $dist "fidm-api-$Version-$Runtime.tar.gz"
if (-not (Test-Path -LiteralPath $archive)) {
    throw "找不到 $archive，先跑 build\pack-api.ps1。"
}

$installScript = Join-Path $PSScriptRoot 'install-api.sh'
if (-not (Test-Path -LiteralPath $installScript)) {
    throw "找不到 $installScript。"
}

# ---------- 2. 上传 ----------

$sshArgs = @('-p', "$Port", '-o', 'StrictHostKeyChecking=accept-new')
$scpArgs = @('-P', "$Port", '-o', 'StrictHostKeyChecking=accept-new')

if ($KeyFile) {
    if (-not (Test-Path -LiteralPath $KeyFile)) { throw "找不到私钥：$KeyFile" }
    $sshArgs += @('-i', $KeyFile)
    $scpArgs += @('-i', $KeyFile)
}

$archiveName = [System.IO.Path]::GetFileName($archive)
$remoteArchive = "/tmp/$archiveName"
$remoteScript = '/tmp/install-api.sh'

Write-Host ''
Write-Host "部署到 $Server" -ForegroundColor Cyan
Write-Host "  包体  $archive"
Write-Host "  监听  $Listen"
Write-Host "  下载  $DownloadDir"
Write-Host ''

Write-Host '  上传安装包 ...' -NoNewline
& scp @scpArgs $archive "${Server}:${remoteArchive}"
if ($LASTEXITCODE -ne 0) { throw 'scp 上传失败，检查网络、账号或私钥。' }
Write-Host ' 完成' -ForegroundColor Green

Write-Host '  上传安装脚本 ...' -NoNewline
& scp @scpArgs $installScript "${Server}:${remoteScript}"
if ($LASTEXITCODE -ne 0) { throw 'scp 上传失败。' }
Write-Host ' 完成' -ForegroundColor Green

# ---------- 3. 远程安装 ----------

# .sh 在 Windows 上很容易带 CRLF，bash 会因为 "\r: command not found" 直接挂掉。
# 上传后先统一换行，比要求用户保证 LF 更可靠。
$normalize = "sed -i 's/\r$//' $remoteScript"

$runner = 'bash'
if ($Server -notmatch '^root@') {
    # -n 让 sudo 缺权限时立即失败，而不是卡在密码提示上。
    $runner = 'sudo -n'
}

$remoteCommand = "$normalize && $runner env FIDM_LISTEN='$Listen' FIDM_DOWNLOAD_DIR='$DownloadDir' bash $remoteScript $remoteArchive"

Write-Host '  远程安装 ...'
Write-Host ''

& ssh @sshArgs $Server $remoteCommand
$exit = $LASTEXITCODE

Write-Host ''
if ($exit -ne 0) {
    Write-Host "远程安装失败（退出码 $exit）" -ForegroundColor Red
    Write-Host '  常见原因：'
    Write-Host '    1. 非 root 账号没有免密 sudo —— 用 root@ 连接，或给该账号配 NOPASSWD'
    Write-Host "    2. 服务起不来 —— 到服务器上看 journalctl -u fidm-api -n 50"
    exit $exit
}

Write-Host '部署完成。' -ForegroundColor Green
Write-Host ''
Write-Host '  下一步（对外访问需要）：'
Write-Host '    1. 在服务器上配 Nginx 反代 + Basic Auth，参考 deploy\nginx-fidm.conf'
Write-Host '    2. 把 extension\manifest.json 的 host_permissions 改成你的域名'
Write-Host '    3. 云服务器安全组只放行 443，不要放行 5279'
Write-Host ''
