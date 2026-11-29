using System.Diagnostics;
using System.Text;
using Fidm.Core;
using Fidm.Core.Engine;
using Fidm.Core.Links;
using Fidm.Core.Models;
using Fidm.Core.Storage;

Console.OutputEncoding = Encoding.UTF8;

if (args.Length == 0 || args[0] is "-h" or "--help" or "/?")
{
    PrintUsage();
    return args.Length == 0 ? 1 : 0;
}

// 恢复模式：不接 URL，直接扫状态库把没下完的任务接着下。
if (args[0] is "--recover" or "--list" or "--prune")
{
    var recoverOptions = new FidmOptions();

    // --prune 后面可以跟一个天数（可省略），不能让它落进参数循环被当成未知参数。
    var pruneDays = 7;
    var firstArg = 1;
    if (args[0] == "--prune" && args.Length > 1 && int.TryParse(args[1], out var parsedDays))
    {
        pruneDays = Math.Max(0, parsedDays);
        firstArg = 2;
    }

    for (var i = firstArg; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "-d" or "--state-dir":
                recoverOptions.StateDirectory = NextValue(args, ref i);
                break;
            case "-c" or "--connections":
                recoverOptions.MaxConnections = Math.Clamp(ParseInt(NextValue(args, ref i)), 1, 32);
                break;
            case "-l" or "--limit":
                // 续传常常是「夜间补完」，限速比重新入队时更需要。
                recoverOptions.MaxBytesPerSecond = Math.Max(0, ParseInt(NextValue(args, ref i))) * 1024L;
                break;
            case "--store":
                if (!TryParseBackend(NextValue(args, ref i), out var recoverBackend))
                {
                    Console.Error.WriteLine("--store 只接受 sqlite 或 json。");
                    return 1;
                }

                recoverOptions.StorageBackend = recoverBackend;
                break;
            case "--db":
                recoverOptions.DatabasePath = NextValue(args, ref i);
                break;
            default:
                Console.Error.WriteLine($"未知参数：{args[i]}");
                return 1;
        }
    }

    return args[0] == "--prune"
        ? await PruneAsync(recoverOptions, pruneDays)
        : await RecoverAsync(recoverOptions, listOnly: args[0] == "--list");
}

// 站点抓取模式：fidm --grab <url> --pattern "*.tif"
if (args[0] == "--grab")
{
    return await Fidm.Cli.GrabCommand.RunAsync(args);
}

var url = args[0];
string? output = null;
HashSpec? expectedHash = null;
var options = new FidmOptions();

try
{
    for (var i = 1; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "-o" or "--output":
                output = NextValue(args, ref i);
                break;
            case "-c" or "--connections":
                options.MaxConnections = Math.Clamp(ParseInt(NextValue(args, ref i)), 1, 32);
                break;
            case "-l" or "--limit":
                // 单位 KB/s
                options.MaxBytesPerSecond = Math.Max(0, ParseInt(NextValue(args, ref i))) * 1024L;
                break;
            case "-r" or "--retries":
                options.MaxRetries = Math.Clamp(ParseInt(NextValue(args, ref i)), 0, 20);
                break;
            case "-d" or "--state-dir":
                options.StateDirectory = NextValue(args, ref i);
                break;
            case "--store":
                if (!TryParseBackend(NextValue(args, ref i), out var storeBackend))
                {
                    throw new FormatException("--store 只接受 sqlite 或 json。");
                }

                options.StorageBackend = storeBackend;
                break;
            case "--db":
                options.DatabasePath = NextValue(args, ref i);
                break;
            case "-H" or "--hash":
                if (!HashSpec.TryParse(NextValue(args, ref i), out var spec, out var hashError))
                {
                    throw new FormatException(hashError);
                }

                expectedHash = spec;
                break;
            case "--no-verify":
                options.VerifyEnabled = false;
                break;
            case "--repair":
                options.RepairOnMismatch = true;
                break;
            case "--trust-etag":
                options.TrustETagAsMd5 = true;
                break;
            case "--no-sidecar":
                options.TrySidecarHash = false;
                break;
            case "--bt-port":
                options.BtListenPort = Math.Clamp(ParseInt(NextValue(args, ref i)), 0, 65535);
                break;
            case "--no-dht":
                options.BtEnableDht = false;
                break;
            case "--bt-metadata-timeout":
                // 单位秒，0 表示无限等待（冷门种子可能要几十分钟才有节点）
                options.BtMetadataTimeout = TimeSpan.FromSeconds(Math.Max(0, ParseInt(NextValue(args, ref i))));
                break;
            case "--bt-upload":
                // 单位 KB/s
                options.BtMaxUploadBytesPerSecond = Math.Max(0, ParseInt(NextValue(args, ref i))) * 1024;
                break;
            default:
                Console.Error.WriteLine($"未知参数：{args[i]}");
                PrintUsage();
                return 1;
        }
    }
}
catch (FormatException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

// 专用链（迅雷/旋风/快车）在这里还原成真实地址，与桌面端共用同一套解析规则。
// 解不出的、或引擎还没接上的（磁力/FTP/eD2k）直接报错退出，不要带着 thunder:// 去发 HTTP 请求。
var link = LinkParser.Parse(url);
if (link.Support != LinkSupport.Supported || string.IsNullOrEmpty(link.Url))
{
    Console.Error.WriteLine($"{link.KindName} 链接当前无法下载：{link.Note ?? "格式不支持"}");
    return 2;
}

// 只有专用链是把别的地址包了一层，才值得提示「已解出」；
// .torrent 本地路径会被规范化成绝对路径，那不是解码，说了反而让人以为输错了。
if (link.Kind is LinkKind.Thunder or LinkKind.Qqdl or LinkKind.Flashget
    && !string.Equals(link.Raw, link.Url, StringComparison.Ordinal))
{
    Console.WriteLine($"已从{link.KindName}解出真实地址：{link.Url}");
}

url = link.Url;

var gate = new object();
var clock = Stopwatch.StartNew();

await using var engine = new TransferEngine(options);

engine.StageChanged += message =>
{
    lock (gate)
    {
        Console.Write("\r" + new string(' ', 78) + "\r");
        Console.WriteLine($"  {message}");
    }
};

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Console.WriteLine();
    Console.WriteLine("正在停止，当前进度已保存，下次可续传…");
    cts.Cancel();
};

Console.WriteLine($"目标：{url}");
if (link.Kind is LinkKind.Magnet or LinkKind.Torrent)
{
    Console.WriteLine($"类型：BT（{link.KindName}）   端口：{options.BtListenPort}   DHT：{(options.BtEnableDht ? "开" : "关")}");
}
Console.WriteLine($"并发：{options.MaxConnections}   限速：{(options.MaxBytesPerSecond > 0 ? options.MaxBytesPerSecond / 1024 + " KB/s" : "不限")}   校验：{(options.VerifyEnabled ? "开" : "关")}");
if (expectedHash is not null)
{
    Console.WriteLine($"期望：{expectedHash.Algorithm.ToUpperInvariant()} {expectedHash.Hex}");
}

var progress = new Progress<DownloadProgress>(p => Render(p, gate));

try
{
    var job = await engine.DownloadAsync(url, output, progress, expectedHash, cts.Token);
    clock.Stop();

    Console.WriteLine();
    Console.WriteLine($"完成：{job.FilePath}");
    Console.WriteLine($"大小：{Human(job.TotalBytes)}   耗时：{clock.Elapsed:hh\\:mm\\:ss}   平均：{Human((long)(job.TotalBytes / Math.Max(clock.Elapsed.TotalSeconds, 0.001)))}/s");

    if (job.IsBitTorrent)
    {
        Console.WriteLine($"BT：{job.TorrentName}   信息哈希 {job.InfoHash}");
        Console.WriteLine($"分块：{job.PieceCount} 块 × {Human(job.PieceLength)}   已下 {job.PiecesDone} 块");
    }
    else
    {
        Console.WriteLine($"分段：{job.Segments.Count} 段   支持 Range：{(job.SupportsRange ? "是" : "否（已降级单连接）")}");
    }

    if (job.ExpectedHash is not null)
    {
        var verdict = job.HashVerified switch
        {
            true => "一致",
            false => "不一致",
            null => "未比对"
        };
        Console.WriteLine($"校验：{job.ExpectedHash.Algorithm.ToUpperInvariant()} {verdict}   来源 {job.ExpectedHash.Source}");
        Console.WriteLine($"  期望 {job.ExpectedHash.Hex}");
        Console.WriteLine($"  实际 {job.ActualHash}");
    }
    else if (job.ActualHash is not null)
    {
        Console.WriteLine($"校验：未提供期望值，已记录实际哈希 {job.ActualHash}");
    }
    else if (job.IsBitTorrent)
    {
        Console.WriteLine("校验：每块 SHA1 在写入时已由 BT 引擎核对，无需再算全文件哈希。");
    }

    return 0;
}
catch (OperationCanceledException)
{
    Console.WriteLine("已取消，进度已保存。");
    return 130;
}
catch (Exception ex)
{
    Console.WriteLine();
    Console.Error.WriteLine($"失败：{ex.Message}");
    return 2;
}

static async Task<int> RecoverAsync(FidmOptions options, bool listOnly)
{
    var store = ProgressStoreFactory.Create(options);
    var jobs = await store.LoadAllAsync();

    Console.WriteLine($"存储：{ProgressStoreFactory.Describe(store, options)}");

    if (store is SqliteProgressStore { ImportedFromJson: > 0 } migrated)
    {
        Console.WriteLine($"已从旧 JSON 快照导入 {migrated.ImportedFromJson} 个任务，原文件归档到 legacy-json/。");
    }

    if (jobs.Count == 0)
    {
        Console.WriteLine("没有任务记录。");
        await DisposeStoreAsync(store);
        return 0;
    }

    // 与 API 启动恢复同一套判定：只有 Pending / Running / Paused 才自动续传。
    var unfinished = jobs
        .Where(j => j.Status is JobStatus.Pending or JobStatus.Running or JobStatus.Paused)
        .ToList();

    Console.WriteLine($"共 {jobs.Count} 个任务，未完成 {unfinished.Count} 个：");
    foreach (var job in jobs)
    {
        var note = job.Error is null ? string.Empty : $"  {job.Error}";
        Console.WriteLine($"  {job.Status,-8} {job.Kind.Label(),-4} {job.Percent,6:F1}%  {Path.GetFileName(job.FilePath),-30}{note}");
    }

    if (listOnly || unfinished.Count == 0)
    {
        await DisposeStoreAsync(store);
        return 0;
    }

    await using var engine = new TransferEngine(options, store);

    var failed = 0;
    foreach (var saved in unfinished)
    {
        Console.WriteLine();
        Console.WriteLine($"续传：{saved.FilePath}（{saved.Percent:F1}%）");

        try
        {
            var job = await engine.PrepareSavedAsync(saved);
            await engine.RunAsync(job);
            var finished = job;
            Console.WriteLine($"完成：{finished.FilePath}  {finished.Percent:F1}%");
        }
        catch (Exception ex)
        {
            failed++;
            Console.Error.WriteLine($"失败：{ex.Message}");
        }
    }

    return failed == 0 ? 0 : 2;
}

/// <summary>SQLite 连接不释放会留 -wal 文件；JSON 实现是 no-op。</summary>
static async ValueTask DisposeStoreAsync(IProgressStore store)
{
    if (store is IAsyncDisposable disposable) await disposable.DisposeAsync();
}

/// <summary>
/// 清理已结束（Completed / Canceled）的历史任务。换到 SQLite 后库文件只增不减，
/// 必须有个显式的回收口子，否则一年下来几万条记录全在恢复扫描里。
/// </summary>
static async Task<int> PruneAsync(FidmOptions options, int days)
{
    var store = ProgressStoreFactory.Create(options);
    var age = TimeSpan.FromDays(days);
    var cutoff = DateTimeOffset.Now.Subtract(age);

    Console.WriteLine($"存储：{ProgressStoreFactory.Describe(store, options)}");
    Console.WriteLine($"清理 {days} 天前已结束的任务（早于 {cutoff:yyyy-MM-dd HH:mm}）…");

    try
    {
        int removed;

        if (store is SqliteProgressStore sqlite)
        {
            removed = await sqlite.PruneFinishedAsync(age);
        }
        else
        {
            // JSON 没有 UpdatedAt，只能按创建时间近似判断。
            var all = await store.LoadAllAsync();
            var victims = all
                .Where(j => j.Status is JobStatus.Completed or JobStatus.Canceled)
                .Where(j => j.CreatedAt < cutoff)
                .ToList();

            foreach (var job in victims) await store.DeleteAsync(job.Id);
            removed = victims.Count;
        }

        Console.WriteLine(removed == 0 ? "没有需要清理的任务。" : $"已清理 {removed} 个任务。");
        return 0;
    }
    finally
    {
        await DisposeStoreAsync(store);
    }
}

static void Render(DownloadProgress p, object gate)
{
    lock (gate)
    {
        const int width = 26;
        var filled = (int)Math.Round(width * p.Percent / 100d);
        var bar = new string('█', filled) + new string('·', width - filled);
        var eta = p.Eta is { } t ? t.ToString(@"mm\:ss") : "--:--";
        Console.Write($"\r[{bar}] {p.Percent,5:F1}%  {Human((long)p.BytesPerSecond),9}/s  {p.ActiveConnections} conn  ETA {eta}   ");
    }
}

static string Human(long bytes)
{
    string[] units = { "B", "KB", "MB", "GB", "TB" };
    double value = bytes;
    var unit = 0;
    while (value >= 1024 && unit < units.Length - 1)
    {
        value /= 1024;
        unit++;
    }

    return unit == 0 ? $"{value:F0} {units[unit]}" : $"{value:F1} {units[unit]}";
}

static string NextValue(string[] args, ref int index)
{
    if (index + 1 >= args.Length) throw new FormatException($"参数 {args[index]} 缺少取值。");
    return args[++index];
}

static int ParseInt(string text) =>
    int.TryParse(text, out var value) ? value : throw new FormatException($"无法解析为整数：{text}");

static bool TryParseBackend(string text, out ProgressStoreBackend backend) =>
    Enum.TryParse(text, ignoreCase: true, out backend) && Enum.IsDefined(backend);

static void PrintUsage()
{
    Console.WriteLine("""
        fidm — 分段下载器（.NET 8 骨架）

        用法：
          fidm <url|magnet|.torrent> [选项]
          fidm --grab <url> --pattern "*.tif" [选项]   站点抓取（详见 fidm --grab --help）
          fidm --recover [选项]      续传状态库里所有未完成任务
          fidm --list [选项]         只列出任务状态，不下载
          fidm --prune [天数] [选项]  清理 N 天前已完成/已取消的任务（默认 7 天）

        选项：
          -o, --output <path>        保存路径（默认取 URL 文件名，落在非系统盘的 FIDM Downloads）
          -c, --connections <n>      并发连接数 1-32（默认 8）
          -l, --limit <KB/s>         全局限速，0 为不限
          -r, --retries <n>          单段最大重试次数（默认 5）
          -d, --state-dir <dir>      续传状态目录
              --store <sqlite|json>  进度存储后端（默认 sqlite）
              --db <path>            SQLite 库路径（默认 <state-dir>/state.db）
          -H, --hash <spec>          期望哈希：sha256:<hex> / md5:<hex> / 纯 hex（按长度推断）
              --no-verify            跳过下载后的哈希校验
              --repair               哈希不一致时自动清空重下一次
              --trust-etag           把纯 32 位 hex 的 ETag 当 MD5（S3 多段上传会误判，慎用）
              --no-sidecar           不自动尝试 {url}.sha256 / .md5 侧车文件
              --bt-port <n>          BT 监听端口（默认 6881，0 为系统分配）
              --no-dht               关闭 DHT（magnet 没有 tracker 时会找不到节点）
              --bt-metadata-timeout <秒>  magnet 等元数据的上限，0 为无限（默认 120）
              --bt-upload <KB/s>     BT 上传限速，0 为不限（默认 32）

        哈希来源优先级：--hash 指定 > 响应头 Digest / Content-MD5 > 侧车文件。
        没有期望值时会计算并打印实际 SHA256，方便事后核对。
        BT 任务不需要 --hash：每个 piece 写入时都用种子里的 SHA1 校验过。

        BT：直接给 magnet: 链接或 .torrent 路径；http(s) 上以 .torrent 结尾的地址
        会先取种子再按 BT 下载。下载完成后停止做种。进度与 fastresume 记在
        <state-dir>/bt，中断后重跑同一条命令会接着下，不会整盘重新校验。

        示例：
          fidm https://example.com/big.iso -o D:\iso\big.iso -c 16
          fidm "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567" -o D:\bt
          fidm D:\torrents\ubuntu.torrent -o D:\bt
          fidm https://example.com/data.zip -H sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08
          fidm https://example.com/map.tif -H f1c9645dbc14efddc7d8a322685f26eb --repair

        续传：所有进度都记在状态库（默认 %LOCALAPPDATA%\FidmSb\state\state.db），
        中断后重跑同一 URL 会自动接着下；不带 URL 用 --recover 批量续传。
        首次切换到 SQLite 时会自动导入旧的 *.json 快照并归档到 legacy-json/。
        """);
}
