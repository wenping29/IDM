<p align="center"><img src="assets/logo.svg" alt="FIDM" width="348"></p>

# FIDM · Free IDM

**FIDM = Free IDM**，一个 .NET 8 写的多连接分段下载器：多连接分段 + 断点续传 + 哈希校验 + 站点抓取，带 WPF 桌面窗口、本地 HTTP API 桥与 Chrome 扩展三种入口。

> **命名说明**：FIDM 取「Free IDM」之意，与本机商业软件 Internet Download Manager 无关联，不是它的复刻或破解，只是借用「多连接分段下载」这一思路做的开源实现。内部代号 `FidmSb`（见 UserAgent 与状态目录）。

---

## 特性

| 能力 | 实现要点 |
|---|---|
| 多连接分段 | 初始按连接数切满（单段下限 256 KB）+ 工作窃取调度，慢段对半切回池 |
| 断点续传 | 进度快照落盘，中断后重跑同一 URL 自动接着下 |
| 自动恢复 | API 重启后扫描未完成任务继续，优雅退出转 `Paused` |
| 哈希校验 | SHA256 / MD5，来源优先级见下表，不一致可自动重下 |
| 限速 | 全局令牌桶，所有任务合计共享同一上限；选项页可按「带宽 × 50% / 80%」换算，填 0 解除 |
| 站点抓取 | 按 URL 规则 BFS 抓取，可干跑预览或直接下载 |
| 多协议识别 | HTTP / HTTPS / FTP、迅雷链 / 旋风链 / 快车链 / 磁力链 / `.torrent` / eD2k；专用链解出真实地址后可直接下载，FTP 与 eD2k 按「待接入」明确提示，不静默丢弃 |
| BitTorrent | magnet / `.torrent` / HTTP 上的 `.torrent`，DHT + PEX + 本地节点发现，piece 位图进度、fastresume 续传；MC: MonoTorrent 2.0.7 |
| 状态存储 | SQLite（默认，WAL）或 JSON，首次切库自动迁移 |
| 浏览器集成 | Chrome MV3 扩展：当前页 / 页面链接 / 站点抓取 |
| 桌面界面 | WPF 窗口：菜单 + 工具栏 + 分类栏 + 详细列表，批量下载、实时进度、续传/停止、深色模式 |
| 剪贴板提示 | 复制到剪贴板的文件链接会弹框确认，网页地址不打扰 |
| 状态栏 | 本机实时上下行速率、公网出口 IP（可点击重查）、下载中任务数 |

没有做的事：不解析 JS 渲染的页面、不读 `robots.txt`、不做 FTP 与 eD2k、下载完成后不做种。

---

## 快速开始

### 环境

- .NET 8 SDK（项目用 `net8.0` + C# 12，`InvariantGlobalization=true`）
- 核心、CLI、API 跨平台；WPF 桌面端仅 Windows（`net8.0-windows`）

### 构建

```bash
git clone <repo> && cd <repo目录>
dotnet build -c Release
```

### 桌面窗口（Windows）

```powershell
dotnet run --project src/Fidm.Desktop -c Release
```

界面参照 Internet Download Manager 的布局组织：菜单栏 + 图标工具栏 + 左侧分类栏 + 右侧详细列表 + 底部状态栏。

| 区域 | 内容 |
|---|---|
| 菜单 | 任务（新建/继续/停止/移除记录/退出）、文件（打开目录/导入清单）、下载（开始全部/停止全部/打开/定位）、查看（工具栏/分类/深色模式/刷新）、帮助、注册 |
| 工具栏 | 新建任务、继续、删除全部、选项、计划任务、开始、停止、站点抓取、告诉朋友（后两项为占位，会说明去哪用） |
| 分类栏 | 全部任务、压缩文件、文档、音乐、程序、视频、未完成、已完成；站点抓取方案与队列置灰待做。每项带数量，点击即筛选 |
| 列表 | 文件（类型图标 + 细进度条 + 百分比）、大小、状态、剩余时间、传输速度、最后尝试、描述（URL）。最后一列吃掉窗口剩余宽度 |
| 状态栏 | 活动任务数、总速度、任务总数、存储后端 |

**批量**：「新建任务」里每行一个链接，回车提交、`Shift+Enter` 换行；也可从浏览器多选链接拖进窗口，或拖入 `.txt` / `.csv` 清单文件。单次上限 500 个，同时最多 3 个任务在跑（`MaxConcurrentJobs`），其余排队。

**协议**：识别 `http/https`、`ftp`、`magnet:` 以及 `thunder://`(迅雷) / `qqdl://`(旋风) / `flashget://`(快车) 三种专用链。专用链只是把真实地址做了一次 base64（迅雷还套了 `AA…ZZ`），解开后照常走 HTTP 引擎，所以粘贴迅雷链能直接下载；磁力、FTP、eD2k 当前只做识别，输入框会明确写出「另有 N 个暂不支持」并在提交时跳过，不会静默吞掉。同一 info hash 的不同 magnet 写法会合并成一条。

**剪贴板提示**：在其他程序里复制到文件链接（`.zip` / `.tif` / `.exe` 等，或 GitHub Release、S3 预签名这类无扩展名的产物地址）时，会自动弹框列出识别结果，勾选后加入队列。判断规则刻意排除普通网页地址、GitHub 的 `/blob/` 与 `/tree/` 页面；本窗口处于激活状态时不弹框（避免抢走你正要粘贴的内容），关掉「选项 → 监视剪贴板」可随时停用。

**深色模式**：默认跟随系统（读 `HKCU\...\Themes\Personalize`），「查看 → 深色模式」可在运行期切换。颜色全在 `Themes/Palette.*.xaml`，样式用 `DynamicResource` 引用，换字典即整体换肤。

**「删除」只删记录**：工具栏的「删除全部」和右键「从列表移除记录」只清状态库里的任务记录，不动磁盘文件；在途任务会被跳过。文件本身的清理请自己动手或用 `idm --prune`。

连接数在「新建任务」和「选项」里设，对之后新建的任务生效。**段数就是并发上限**：初始分段按 `文件大小 / 256 KB` 切，最多切到连接数，所以 16 连接要文件 ≥ 4 MB、32 连接要 ≥ 8 MB 才能真正跑满；再小的文件切得更碎只会多付握手开销。限速是引擎级的全局桶，所有任务合计共享一个额度，改完立即作用于进行中的任务（旧版每个任务各建一个桶，并发 3 个任务实际能跑到设定值的 3 倍）。关闭窗口会把在途任务转成 `Paused` 并落盘，下次启动自动续传。桌面端与 API 共用同一套 `JobRegistry` 与状态库，但两者各自持有一份内存任务表，不要同时用两个入口管理同一批任务。

### CLI 下载

```bash
dotnet run --project src/Fidm.Cli -c Release -- https://example.com/big.iso -o D:\iso\big.iso -c 16
```

### 启动本地服务

```bash
dotnet run --project src/Fidm.Api -c Release
# 监听 http://127.0.0.1:5279
curl http://127.0.0.1:5279/api/health
```

### 加载浏览器扩展

1. 打开 `chrome://extensions`，开启「开发者模式」
2. 「加载已解压的扩展程序」，选 `extension/` 目录
3. 直接点扩展图标即可，不需要启动 API 服务

> 扩展已改为浏览器直连：下载走 `chrome.downloads`，站内抓取在扩展后台 `fetch` + 解析 HTML，不请求 `127.0.0.1:5279`。代价是 `host_permissions` 用了 `<all_urls>`，加载时会要求「读取和更改所有网站数据」权限；若不需要站内抓取，可去掉该权限并删掉抓取功能区。

---

## 架构

```mermaid
flowchart TB
    subgraph 入口
        CLI[Fidm.Cli<br/>命令行]
        API[Fidm.Api<br/>127.0.0.1:5279]
        EXT[Chrome 扩展<br/>MV3]
        DESK[Fidm.Desktop<br/>WPF 窗口]
    end

    EXT -->|chrome.downloads| DL[浏览器下载引擎]
    API --> REG[JobRegistry<br/>任务表 + 并发闸门]
    DESK --> REG
    CLI --> ENG
    REG --> ENG[TransferEngine<br/>按来源路由]
    ENG --> HTTP[DownloadEngine<br/>Range 分段]
    ENG --> BT[TorrentEngine<br/>MonoTorrent]

    ENG --> PROBE[RemoteFileProbe<br/>HEAD + Range 探测]
    ENG --> SCHED[SegmentScheduler<br/>工作窃取]
    ENG --> HASH[FileHash<br/>落盘后顺序读]
    ENG --> STORE[(IProgressStore<br/>SQLite / JSON)]

    SCHED --> W1[worker 1..N]
    SCHED --> W2[worker N]
    W1 --> FILE[File.OpenHandle<br/>RandomAccess.WriteAsync]
    W2 --> FILE
    BT --> PIECE[piece 位图<br/>+ fastresume]
```

### 目录结构

| 路径 | 职责 |
|---|---|
| `src/Fidm.Core/Models/` | `DownloadJob` `JobKind` `Segment` `DownloadProgress` `HashSpec` |
| `src/Fidm.Core/Http/` | `RemoteFileProbe`：探测长度、`Accept-Ranges`、ETag |
| `src/Fidm.Core/Engine/` | `TransferEngine` 门面（按来源路由）、`DownloadEngine` 主循环、`SegmentScheduler` 调度、`RateLimiter` 限速、`FileHash`、`HashDiscovery` |
| `src/Fidm.Core/BitTorrent/` | `TorrentEngine`（MonoTorrent 封装）、`TorrentSources` 来源识别、`PieceBitmap` 位图编解 |
| `src/Fidm.Core/Storage/` | `IProgressStore` 及 JSON / SQLite 两个实现、工厂、后端枚举 |
| `src/Fidm.Core/Grab/` | `GrabOptions` `GrabPatterns` `SiteGrabber` |
| `src/Fidm.Core/Jobs/` | `JobRegistry`：任务表、并发闸门、重启恢复，桌面与 API 共用 |
| `src/Fidm.Cli/` | 命令行入口、`GrabCommand` |
| `src/Fidm.Desktop/` | WPF 界面；`MainViewModel` 直接驱动 `JobRegistry`，定时轮询刷新 |
| `src/Fidm.Api/` | Minimal API、`JobRecoveryService` |
| `extension/` | Chrome MV3 扩展（`background.js` 为 service worker，浏览器直连下载，无 API 依赖） |
| `assets/` | Logo 源文件（`logo*.svg`）、`app.ico` 与栅格图，图标唯一来源 |

---

## CLI

```
fidm <url|magnet|.torrent> [选项]
fidm --grab <url> --pattern "*.tif" [选项]
fidm --recover | --list | --prune [天数]
```

| 参数 | 说明 | 默认 |
|---|---|---|
| `-o, --output <path>` | 保存路径 | 非系统盘的 `FIDM Downloads\<url 文件名>` |
| `-c, --connections <n>` | 单文件并发连接数，1–32 | 8 |
| `-l, --limit <KB/s>` | 全局限速，0 不限 | 0 |
| `-r, --retries <n>` | 单段最大重试次数 | 5 |
| `-d, --state-dir <dir>` | 状态目录 | `%LOCALAPPDATA%\FidmSb\state` |
| `--store <sqlite\|json>` | 存储后端 | `sqlite` |
| `--db <path>` | 库文件路径 | `<state-dir>/state.db` |
| `-H, --hash <spec>` | 期望哈希，`sha256:<hex>` / `md5:<hex>` / 纯 hex 按长度推断 | 无 |
| `--no-verify` | 跳过下载后校验 | 校验开启 |
| `--repair` | 哈希不一致时清空重下一次 | 关闭 |
| `--trust-etag` | 把 32 位 hex 的 ETag 当 MD5 | 关闭 |
| `--no-sidecar` | 不尝试 `{url}.sha256/.md5` | 尝试 |
| `--bt-port <n>` | BT 监听端口，0 为系统分配 | 6881 |
| `--no-dht` | 关闭 DHT（magnet 没有 tracker 时基本下不动） | 开启 |
| `--bt-metadata-timeout <秒>` | magnet 等元数据上限，0 为无限 | 120 |
| `--bt-upload <KB/s>` | BT 上传限速，0 不限 | 32 |

### 哈希来源优先级

1. `--hash` 显式指定
2. 响应头 `Digest`（RFC 9530/3230）/ `Content-MD5`
3. 侧车文件 `{url}.sha256` / `.sha512` / `.md5`
4. 都没有 → 只计算并打印实际 SHA256，不判失败

`--trust-etag` 默认关闭是刻意的：S3 多段上传的 ETag 是 md5-of-md5s，nginx 的是 `mtime-size`，当 MD5 用会稳定误报。

### 站点抓取

```bash
# 干跑：只列匹配项，不落盘
idm --grab https://ftp.gnu.org/gnu/bash/ -p "*.tar.gz"

# 实抓：保留站点目录结构
idm --grab https://example.com/dem/ -p ".tif" -x "*_preview*" --download -o F:\gis\dem
```

| 参数 | 说明 | 默认 |
|---|---|---|
| `-p, --pattern` | 命中规则，逗号分隔。含 `*`/`?` 按通配符全路径匹配；不含通配符按子串匹配；以 `.` 开头视为扩展名 | 必填 |
| `-x, --exclude` | 排除规则，优先级高于命中 | 无 |
| `--depth <n>` | 跟进深度，0 只解析入口页 | 1 |
| `--max-pages <n>` | 最多抓取页面数 | 200 |
| `--max-matches <n>` | 最多收集文件数 | 500 |
| `--all-hosts` | 允许跨主机 | 仅同站 |
| `--delay <ms>` | 页面间请求间隔 | 150 |
| `--download` | 真正下载 | 只列不跑 |

规则别写空：空的 `--pattern` 直接报错，不做「空规则=抓全站」这种危险默认。

### 退出码

| 码 | 含义 |
|---|---|
| 0 | 成功 |
| 1 | 参数错误 |
| 2 | 下载/抓取失败 |
| 130 | 用户中断（Ctrl+C，进度已保存） |

---

## BitTorrent

BT 走独立的 `TorrentEngine`（封装 MonoTorrent），与 HTTP 引擎共用一个 `TransferEngine` 门面与同一套任务表 / 状态库：

```
来源 (magnet / .torrent / http .torrent)
        │  TorrentSources.Detect
        ▼
   TransferEngine ──► TorrentEngine  (piece 校验、DHT/PEX、fastresume)
                 └─► DownloadEngine (Range 分段)
```

```bash
# 磁力链
fidm "magnet:?xt=urn:btih:0123…&dn=ubuntu.iso" -o D://bt

# 本地种子
fidm D://torrents//ubuntu.torrent -o D://bt

# HTTP 上的种子（先取种子再下内容）
fidm https://example.com/ubuntu.torrent -o D://bt

# 桌面端：新建任务 → 选择 .torrent…（可与磁力/普通链接混在一批提交）
```

| 项 | 行为 |
|---|---|
| 任务身份 | `Id = sha256("bt://" + infohash + 保存目录)`，同一资源从 magnet 还是 `.torrent` 进都是同一条记录 |
| 进度 | `PiecesDone` / `PieceCount` + base64 位图；界面显示的是引擎的字节级进度（含片内部分） |
| 续传 | MonoTorrent fastresume（`{state}/bt/fastresume`），重启跳过整盘重校验。位图随进度快照每 2 秒落盘一次，并原子替换 fastresume —— MonoTorrent 只在正常停止时自己写，强杀/断电后留下的会是「0 块」的旧版本，照它走等于重下一遍；比状态库还旧的那份会在装载前被删掉，让引擎改走磁盘校验 |
| 元数据 | magnet 靠 BEP 9 向节点要，超时默认 2 分钟；拿到的种子副本缓存在 `{state}/bt`，二次添加秒开 |
| 落盘 | `{保存目录}/{种子名}`，多文件种子就是同名目录（与主流客户端一致） |
| 完成 | 停止任务并从引擎摘除（释放文件句柄），默认不做种 |
| 端口 | 默认监听 6881，被占用自动退回系统分配；入站端口固定只影响连通率 |
| 参数 | `--bt-port` / `--no-dht` / `--bt-metadata-timeout` / `--bt-upload`；API 侧见 `POST /api/downloads` 的 `directory` 字段 |

---

## HTTP API

基址 `http://127.0.0.1:5279`。

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/` | 服务信息、并发配置、存储后端描述 |
| GET | `/api/health` | 存活探针 |
| POST | `/api/downloads` | 提交单个任务 `{ url, fileName?, expectedHash?, directory? }`；url 可为 http / ftp / magnet / `.torrent` 路径，BT 用 `directory` 指定保存根目录 |
| GET | `/api/downloads` | 任务列表（含进度、速率、哈希状态） |
| GET | `/api/downloads/{id}` | 单任务 |
| POST | `/api/downloads/{id}/cancel` | 取消 |
| POST | `/api/downloads/{id}/resume` | 续传（含启动时探测失败的任务） |
| POST | `/api/downloads/batch` | 批量提交 `{ urls[], directory? }` |
| POST | `/api/grab` | 抓取干跑，只返回匹配列表 |

```bash
curl -X POST http://127.0.0.1:5279/api/downloads \
  -H 'Content-Type: application/json' \
  -d '{"url":"https://example.com/data.zip","expectedHash":"sha256:9f86d0..."}'
```

任务 DTO 里 `running` 按真实 `JobStatus` 判定，排队等并发槽的任务状态仍是 `Pending`，不会谎报在跑。BT 任务额外带 `kind`（`BT`）、`infoHash`、`pieces` / `piecesDone`、`peers`。

### 环境变量

| 变量 | 作用 | 默认 |
|---|---|---|
| `FIDM_LISTEN` | 监听地址，Kestrel 的 `UseUrls` 入参 | `http://127.0.0.1:5279` |
| `FIDM_STATE_DIR` | 覆盖状态目录 | `%LOCALAPPDATA%\FidmSb\state` |
| `FIDM_DOWNLOAD_DIR` | 覆盖下载目录 | 非系统盘最后一块盘的 `FIDM Downloads` |
| `FIDM_DB` | 覆盖库文件路径 | `<状态目录>/state.db` |
| `FIDM_STORE` | `sqlite` / `json` | `sqlite` |
| `FIDM_MAX_CONNECTIONS` | 每任务连接数，1–32 | `8` |
| `FIDM_MAX_BPS` | 服务端限速（字节/秒），0 不限 | `0` |
| `FIDM_BT_PORT` | BT 监听端口，0 为系统分配 | `6881` |
| `FIDM_BT_DHT` | 是否启用 DHT（`true`/`false`） | `true` |

同一台机器跑多实例时用它隔离各自的库与下载目录。服务器部署只认这几个变量，不需要改配置文件。

---

## 浏览器扩展

`extension/` 不依赖本地服务，四个功能区：

- **下载**：输入或读取当前标签页地址，直接调用 `chrome.downloads.download`；`Alt+Shift+D` 快捷键同效；右键链接/图片/视频也能直接下
- **抓取**：填规则与深度，在扩展后台 `fetch` 页面并解析 `href`/`src`，先干跑看命中，再「全部下载」（4 并发，限 120 页 / 500 个文件 / 90 秒）
- **本页链接**：注入脚本扫描 `href`/`src`，可只筛数据类文件，勾选后批量提交
- **任务**：轮询 `chrome.downloads.search` 显示进度，暂停或可续传的中断任务点「继续」，完成项点「显示」定位文件

MV3 的 service worker 会休眠，所以状态靠弹窗定时轮询而非长连接。权限说明：`downloads` 用于落盘，`activeTab` + `scripting` 用于扫描当前页，`<all_urls>` 仅用于抓取时跨域读 HTML；下载本身不需要本地服务或额外权限。

---

## 打包与部署

三个脚本，都在仓库根执行。

### 桌面安装包

```powershell
powershell -ExecutionPolicy Bypass -File build\pack-app.ps1
```

产物落在 `dist/`：

| 文件 | 说明 | 实测体积 |
|---|---|---|
| `FIDM-1.0.0-win-x64/` | 目录形态，拷走就能跑 | 164 MB |
| `FIDM-1.0.0-win-x64.zip` | 便携版 | 68 MB |
| `FIDM-1.0.0-win-x64.msi` | 安装包，装到 `Program Files\FIDM`，带开始菜单与桌面快捷方式 | 54 MB |

默认自包含发布，目标机不需要装 .NET；加 `-FrameworkDependent` 换成框架依赖（约 15 MB，需 .NET 8 Desktop Runtime）。

MSI 由 WiX 5 生成，首次使用先装工具：

```powershell
dotnet tool install --global wix --version 5.0.2
```

没装 wix 时脚本只出 zip 并打印提示，不会中断。版本号取自 `Directory.Build.props` 的 `<Version>`，也可用 `-Version 1.0.1` 覆盖。

### 后端部署到 Linux 服务器

```powershell
powershell -ExecutionPolicy Bypass -File deploy\deploy-api.ps1 -Server root@1.2.3.4
```

做四件事：发布 `linux-x64` 自包含包 → scp 上传 → 远程执行 `install-api.sh` → 健康检查。

服务器端会建 `fidm` 系统用户、解压到 `/opt/fidm`、写 `/etc/fidm/fidm.env`、装 systemd 服务（`ProtectSystem=strict`，只能写 `/var/lib/fidm`）、启动并验证 `/api/health`。

| 参数 | 默认 | 说明 |
|---|---|---|
| `-Listen` | `http://127.0.0.1:5279` | 只绑回环，对外走 Nginx |
| `-DownloadDir` | `/var/lib/fidm/downloads` | 服务器上的保存目录 |
| `-KeyFile` | 走 ssh 默认密钥 | 私钥路径 |
| `-Port` | `22` | SSH 端口 |

手动部署：

```bash
powershell -ExecutionPolicy Bypass -File build\pack-api.ps1
scp -P 22 dist/fidm-api-1.0.0-linux-x64.tar.gz root@host:/tmp/
scp -P 22 deploy/install-api.sh root@host:/tmp/
ssh root@host "FIDM_LISTEN=http://127.0.0.1:5279 bash /tmp/install-api.sh /tmp/fidm-api-1.0.0-linux-x64.tar.gz"
```

用 Docker 则参考 `deploy/Dockerfile`（头部有 build / run 命令）。

### 对外暴露前必须做的事

API **没有内置鉴权**，任何能连到端口的人都能提交任务、往服务器磁盘写文件、跑满带宽。因此：

1. 保持 `FIDM_LISTEN=127.0.0.1`，由 Nginx 反代 —— 配置见 `deploy/nginx-fidm.conf`（含 Basic Auth，并对 CORS 预检放行）
2. 云服务器安全组只放 443，**不要放行 5279**
3. 浏览器扩展已不走 API 通道，无需为它配置域名白名单（API 仍只给 CLI / 桌面端用）
4. 磁盘配额与清理策略要自己加，否则服务器会被下满

> 流量：文件只下到服务器不回传，花的是入方向流量（通常不计费）；要让文件回到本机，按文件大小计出方向流量。

---

## 状态存储

默认 SQLite（`Microsoft.Data.Sqlite.Core` + 内置 `e_sqlite3`，离线可用），WAL 模式 + `busy_timeout=5000`，写事务用 `BEGIN IMMEDIATE`。

```sql
jobs(Id PK, Url, FilePath, TotalBytes, SupportsRange, ETag, LastModified,
     Status, HashAlgorithm/Hex/Source, ActualHash, HashVerified, HashError,
     CreatedAt, UpdatedAt, Error,
     Kind, InfoHash, TorrentName, SaveDirectory, PieceLength, PieceCount,
     PiecesDone, PieceBitmap)          -- Kind/InfoHash/Piece* 为 SchemaVersion 2 新增
segments(JobId, Seq, Start, End, Done, State, PK(JobId, Seq)) WITHOUT ROWID
```

`segments` 用整体 DELETE + INSERT 而非逐行 UPDATE —— 段会被切分和合并，逐行维护的复杂度不划算。时间统一存 Unix 毫秒。

**为什么不用 JSON**：任务上千后，每次快照都要整份重写、启动要全目录扫描。本地 SSD 单进程实测（5000 任务 × 4 段）：

| 指标 | JSON | SQLite | 倍数 |
|---|---|---|---|
| 5000 任务写入 | 50985 ms | 1937 ms | 26× |
| 全量加载 | 2567 ms | 51 ms | 50× |
| 库体积 | 4743 KB | 2100 KB | 2.3× 更小 |

**迁移**：首次启动发现库为空且状态目录有 `*.json` 快照，自动导入后把原文件移到 `legacy-json/`。验证过迁移后的未完成任务能接着续传（42.6% → 100%，末尾哈希一致）。

**v1 → v2**（加入 BT）：`PRAGMA user_version` 判版本，逐列 `ALTER TABLE ADD COLUMN` 补齐 BT 字段，老任务的 `Kind` 默认 0（HTTP），不重建表、不动已有断点。BT 的进度不是 `segments` 行，而是 `PiecesDone` + `PieceBitmap`（base64 位图，与 BitTorrent 的位序一致）。

**回收**：库只增不减，用 `--prune 30` 清掉 30 天前已结束的任务。

---

## 关键实现决策

| 问题 | 做法 | 原因 |
|---|---|---|
| 大文件超时 | `HttpClient.Timeout = Infinite` + 30s 读停滞超时 | 总超时会砍掉正常的长下载；不设总超时又会被「连上但不吐数据」挂死 |
| 乱序写入 | `File.OpenHandle` + `RandomAccess.WriteAsync` | 定点写不推进共享文件指针，多 worker 无需抢锁 |
| 乱序算哈希 | 落盘后单遍顺序读 | `IncrementalHash` 要求顺序喂数据，乱序分段根本喂不进去 |
| 不支持 Range | 降级单连接，切段与 worker 数同时受约束 | 否则降级模式下仍在反复请求 206 |
| 续传正确性 | 要求文件存在且长度 == `TotalBytes` | 曾出现复用失效进度产出全零文件的 bug |
| 退出即丢进度 | `DisposeAsync` 里 `wal_checkpoint(TRUNCATE)` | 数据全躺在 `-wal` 里，不 checkpoint 就等于没落盘 |
| 并发过多 | 任务级 `SemaphoreSlim`，默认 3 | 真实连接数是任务数 × 每任务连接数，两个一起调大会打爆对端 |
| 同名冲突 | 批内去重加 ` (2)` 后缀，跨批次不去重 | 跨批次去重会破坏续传语义 |

---

## 已知限制

- **API 无鉴权**：当前 CORS 是 `AllowAnyOrigin`，任何网页都能 `fetch('http://127.0.0.1:5279/api/downloads')` 往本地塞任务、写文件到任意路径。仅适合本机自用；对外暴露前必须加 token + `Origin` 校验。
- **跨进程内存表独立**：CLI 新建的任务要等 API 重启才在它的列表里出现。库是共享的，内存表不是。
- **纯断电可能丢最后几秒进度**：靠快照间隔（2s）与末尾哈希兜底，不保证精确到最后一段。
- **不执行 JS、不读 robots.txt**：只解析 HTML 里的 `href`/`src`；浏览器扩展同样只做静态解析，动态渲染页面请先用「扫描本页链接」。
- **API 批量下载平铺**：不保留站点目录结构（CLI 抓取会保留）。
- **BT 不做种**：下完即停止并释放文件句柄（否则刚下完的视频被占用打不开）。要长期做种得另开客户端。
- **BT 限速是按任务算的**：MonoTorrent 的限速器挂在 `TorrentManager` 上，不是全局桶。HTTP 与 BT 同时跑时，两者的上限互不共享（HTTP 侧仍是全局共享桶）。
- **`.torrent` 靠后缀识别**：`/download.php?id=123` 这类不带后缀的种子地址会被当成普通文件下载，需要先存成本地 `.torrent` 再添加。

---

## 路线图

- [ ] API 鉴权（token 文件 + Origin / `Sec-Fetch-Site` 校验）
- [x] BT 引擎（MonoTorrent 2.0.7）：magnet / `.torrent` / DHT / PEX / fastresume，`DownloadJob.Kind` + piece 位图进度，状态库 v1→v2 加列迁移
- [ ] BT 选择性下载（只下种子里的部分文件）与完成后做种
- [ ] FTP 下载引擎（FluentFTP）：FTP 无 Range，只能单连接 + `REST` 续传
- [ ] 抓取结果按文件大小、深度排序，支持选择性下载
- [ ] 单写者进程或本地消息通道，解决跨进程内存表不一致
- [ ] 失败任务的可配置退避重排，替代「开机重试全部」
