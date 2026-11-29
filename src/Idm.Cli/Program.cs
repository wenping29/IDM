using System.Diagnostics;
using System.Text;
using Idm.Core;
using Idm.Core.Engine;
using Idm.Core.Models;
using Idm.Core.Storage;

Console.OutputEncoding = Encoding.UTF8;

if (args.Length == 0 || args[0] is "-h" or "--help" or "/?")
{
    PrintUsage();
    return args.Length == 0 ? 1 : 0;
}

// 恢复模式：不接 URL，直接扫状态目录把没下完的任务接着下。
if (args[0] is "--recover" or "--list")
{
    var recoverOptions = new IdmOptions();
    for (var i = 1; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "-d" or "--state-dir":
                recoverOptions.StateDirectory = NextValue(args, ref i);
                break;
            case "-c" or "--connections":
                recoverOptions.MaxConnections = Math.Clamp(ParseInt(NextValue(args, ref i)), 1, 32);
                break;
            default:
                Console.Error.WriteLine($"未知参数：{args[i]}");
                return 1;
        }
    }

    return await RecoverAsync(recoverOptions, listOnly: args[0] == "--list");
}

// 站点抓取模式：idm --grab <url> --pattern "*.tif"
if (args[0] == "--grab")
{
    return await Idm.Cli.GrabCommand.RunAsync(args);
}

var url = args[0];
string? output = null;
HashSpec? expectedHash = null;
var options = new IdmOptions();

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

var gate = new object();
var clock = Stopwatch.StartNew();

await using var engine = new DownloadEngine(options);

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
    Console.WriteLine($"分段：{job.Segments.Count} 段   支持 Range：{(job.SupportsRange ? "是" : "否（已降级单连接）")}");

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

static async Task<int> RecoverAsync(IdmOptions options, bool listOnly)
{
    var store = new JsonProgressStore(options.StateDirectory);
    var jobs = await store.LoadAllAsync();

    Console.WriteLine($"状态目录：{options.StateDirectory}");

    if (jobs.Count == 0)
    {
        Console.WriteLine("没有任务记录。");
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
        Console.WriteLine($"  {job.Status,-8} {job.Percent,6:F1}%  {Path.GetFileName(job.FilePath),-30}{note}");
    }

    if (listOnly || unfinished.Count == 0) return 0;

    await using var engine = new DownloadEngine(options, store);

    var failed = 0;
    foreach (var saved in unfinished)
    {
        Console.WriteLine();
        Console.WriteLine($"续传：{saved.FilePath}（{saved.Percent:F1}%）");

        try
        {
            var job = await engine.PrepareAsync(saved.Url, saved.FilePath, saved.ExpectedHash);
            var finished = await engine.RunAsync(job);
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

static void PrintUsage()
{
    Console.WriteLine("""
        idm — 分段下载器（.NET 8 骨架）

        用法：
          idm <url> [选项]
          idm --grab <url> --pattern "*.tif" [选项]   站点抓取（详见 idm --grab --help）
          idm --recover [选项]      续传状态目录里所有未完成任务
          idm --list [选项]         只列出任务状态，不下载

        选项：
          -o, --output <path>        保存路径（默认取 URL 文件名，落在 ~/Downloads）
          -c, --connections <n>      并发连接数 1-32（默认 8）
          -l, --limit <KB/s>         全局限速，0 为不限
          -r, --retries <n>          单段最大重试次数（默认 5）
          -d, --state-dir <dir>      续传状态目录
          -H, --hash <spec>          期望哈希：sha256:<hex> / md5:<hex> / 纯 hex（按长度推断）
              --no-verify            跳过下载后的哈希校验
              --repair               哈希不一致时自动清空重下一次
              --trust-etag           把纯 32 位 hex 的 ETag 当 MD5（S3 多段上传会误判，慎用）
              --no-sidecar           不自动尝试 {url}.sha256 / .md5 侧车文件

        哈希来源优先级：--hash 指定 > 响应头 Digest / Content-MD5 > 侧车文件。
        没有期望值时会计算并打印实际 SHA256，方便事后核对。

        示例：
          idm https://example.com/big.iso -o D:\iso\big.iso -c 16
          idm https://example.com/data.zip -H sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08
          idm https://example.com/map.tif -H f1c9645dbc14efddc7d8a322685f26eb --repair

        续传：所有进度都记在状态目录（默认 %LOCALAPPDATA%\IdmSb\state），
        中断后重跑同一 URL 会自动接着下；不带 URL 用 --recover 批量续传。
        """);
}
