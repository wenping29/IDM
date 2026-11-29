using Fidm.Core;
using Fidm.Core.Engine;
using Fidm.Core.Grab;
using Fidm.Core.Models;

namespace Fidm.Cli;

/// <summary>
/// <c>fidm --grab &lt;url&gt; --pattern "*.tif"</c> 的实现。
/// 默认只列出匹配项（干跑），加 <c>--download</c> 才真正下载，避免手滑把整站拉下来。
/// </summary>
internal static class GrabCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? start = null;
        string? outputRoot = null;
        var include = new List<string>();
        var exclude = new List<string>();
        var options = new FidmOptions();

        var depth = 1;
        var maxPages = 200;
        var maxMatches = 500;
        var sameHost = true;
        var download = false;
        var delayMs = 150;

        try
        {
            for (var i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "-h" or "--help":
                        PrintUsage();
                        return 0;
                    case "-p" or "--pattern":
                        include.AddRange(GrabPatterns.Split(Next(args, ref i)));
                        break;
                    case "-x" or "--exclude":
                        exclude.AddRange(GrabPatterns.Split(Next(args, ref i)));
                        break;
                    case "--depth":
                        depth = Math.Clamp(ParseInt(Next(args, ref i)), 0, 6);
                        break;
                    case "--max-pages":
                        maxPages = Math.Clamp(ParseInt(Next(args, ref i)), 1, 5000);
                        break;
                    case "--max-matches":
                        maxMatches = Math.Clamp(ParseInt(Next(args, ref i)), 1, 5000);
                        break;
                    case "--delay":
                        delayMs = Math.Clamp(ParseInt(Next(args, ref i)), 0, 10000);
                        break;
                    case "--all-hosts":
                        sameHost = false;
                        break;
                    case "--download":
                        download = true;
                        break;
                    case "-o" or "--output":
                        outputRoot = Next(args, ref i);
                        break;
                    case "-c" or "--connections":
                        options.MaxConnections = Math.Clamp(ParseInt(Next(args, ref i)), 1, 32);
                        break;
                    case "-d" or "--state-dir":
                        options.StateDirectory = Next(args, ref i);
                        break;
                    case "-H" or "--hash":
                        // 站点抓取不比对哈希：不同文件的期望值不一样。
                        throw new FormatException("站点抓取模式不支持 --hash。");
                    default:
                        if (start is null && !args[i].StartsWith('-'))
                        {
                            start = args[i];
                            break;
                        }

                        throw new FormatException($"未知参数：{args[i]}");
                }
            }
        }
        catch (FormatException ex)
        {
            Console.Error.WriteLine(ex.Message);
            PrintUsage();
            return 1;
        }

        if (string.IsNullOrWhiteSpace(start))
        {
            Console.Error.WriteLine("缺少入口地址。例如：fidm --grab https://example.com/data/ --pattern \"*.tif\"");
            return 1;
        }

        if (include.Count == 0)
        {
            Console.Error.WriteLine("缺少 --pattern。空规则不等于抓全站，至少给一条。");
            return 1;
        }

        var grabOptions = new GrabOptions
        {
            StartUrl = start,
            IncludePatterns = include,
            ExcludePatterns = exclude,
            MaxDepth = depth,
            MaxPages = maxPages,
            MaxMatches = maxMatches,
            SameHostOnly = sameHost,
            DelayBetweenRequests = TimeSpan.FromMilliseconds(delayMs)
        };

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        Console.WriteLine($"入口：{start}");
        Console.WriteLine($"规则：{string.Join(", ", include)}" +
                          (exclude.Count > 0 ? $"   排除：{string.Join(", ", exclude)}" : string.Empty));
        Console.WriteLine($"深度：{depth}   页数上限：{maxPages}   匹配上限：{maxMatches}   " +
                          (sameHost ? "仅同站" : "允许外站"));
        Console.WriteLine();

        GrabResult result;
        try
        {
            await using var grabber = new SiteGrabber(grabOptions);
            grabber.PageVisited += page =>
            {
                var indent = new string(' ', Math.Min(page.Depth, 6) * 2);
                Console.WriteLine($"  {indent}├ {Trim(page.Url, 78)}  ({page.Links} 链接 / {page.Matches} 命中)");
            };

            result = await grabber.GrabAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("抓取已中断。");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"抓取失败：{ex.Message}");
            return 2;
        }

        Console.WriteLine();
        Console.WriteLine($"页面 {result.PagesCrawled}   候选 URL {result.UrlsSeen}   匹配 {result.Matches.Count}   " +
                          $"错误 {result.Errors.Count}   耗时 {result.Elapsed.TotalSeconds:F1}s" +
                          (result.Truncated ? "   [已达上限，结果被截断]" : string.Empty));

        if (result.Matches.Count == 0)
        {
            Console.WriteLine("没有匹配到文件。检查一下规则是否写得太严，或试试加 --depth。");
            return 0;
        }

        Console.WriteLine();
        for (var i = 0; i < result.Matches.Count; i++)
        {
            var match = result.Matches[i];
            Console.WriteLine($"  {i + 1,3}. {Trim(match.Path, 70)}");
        }

        if (result.Errors.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("请求失败：");
            foreach (var error in result.Errors.Take(10))
            {
                Console.WriteLine($"  - {Trim(error.Url, 70)}  {error.Message}");
            }
        }

        if (!download)
        {
            Console.WriteLine();
            Console.WriteLine("以上为干跑结果，加 --download 才会真正下载。");
            return 0;
        }

        var root = Path.GetFullPath(outputRoot ?? options.DownloadDirectory);
        Directory.CreateDirectory(root);

        Console.WriteLine();
        Console.WriteLine($"开始下载到 {root}");
        Console.WriteLine();

        await using var engine = new DownloadEngine(options);
        engine.StageChanged += message => Console.WriteLine($"  · {message}");

        var failed = 0;
        for (var i = 0; i < result.Matches.Count; i++)
        {
            var match = result.Matches[i];
            var target = TargetPath(root, match);
            Console.WriteLine($"[{i + 1}/{result.Matches.Count}] {Trim(match.Path, 70)}");

            try
            {
                var job = await engine.DownloadAsync(match.Url, target, null, null, cts.Token);
                Console.WriteLine($"    -> {job.FilePath}  {job.TotalBytes} 字节" +
                                  (job.HashVerified == true ? "  校验通过" : string.Empty));
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("已中断，进度已保存。");
                return 130;
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"    失败：{ex.Message}");
            }
        }

        Console.WriteLine();
        Console.WriteLine(failed == 0
            ? $"全部完成：{result.Matches.Count} 个文件"
            : $"完成 {result.Matches.Count - failed} 个，失败 {failed} 个");

        return failed == 0 ? 0 : 2;
    }

    /// <summary>保留站点目录结构落盘，避免 /a/data.tif 与 /b/data.tif 撞名。</summary>
    private static string TargetPath(string root, GrabMatch match)
    {
        var segments = match.Path
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Sanitize)
            .ToArray();

        // 路径以 / 结尾（目录）时退化成用文件名。
        return segments.Length == 0 || match.Path.EndsWith('/')
            ? Path.Combine(root, Sanitize(match.FileName))
            : Path.Combine(new[] { root }.Concat(segments).ToArray());
    }

    private static string Sanitize(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) || segment is "." or "..") return "_";

        var chars = segment.ToCharArray();
        var invalid = Path.GetInvalidFileNameChars();

        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
        }

        return new string(chars);
    }

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : value[..(max - 1)] + "…";

    private static string Next(string[] args, ref int index)
    {
        if (index + 1 >= args.Length) throw new FormatException($"参数 {args[index]} 缺少取值。");
        return args[++index];
    }

    private static int ParseInt(string text) =>
        int.TryParse(text, out var value) ? value : throw new FormatException($"无法解析为整数：{text}");

    public static void PrintUsage()
    {
        Console.WriteLine("""
            站点抓取用法：
              fidm --grab <url> --pattern <规则> [选项]

            必备：
              --grab <url>               入口地址
              -p, --pattern <规则>       命中规则，逗号分隔。
                                         含 * / ? 按通配符全路径匹配：*.tif、"*/2024/*.zip"
                                         不含通配符按子串匹配：dem、"data"
                                         以 . 开头视作扩展名：.tif 等价 *.tif
              -x, --exclude <规则>       排除规则，优先级高于命中规则

            范围控制（默认值已偏保守，别随手放大）：
                  --depth <n>            跟进深度，0 只解析入口页（默认 1）
                  --max-pages <n>        最多抓取页面数（默认 200）
                  --max-matches <n>      最多收集文件数（默认 500）
                  --all-hosts            允许跨主机（默认仅同站）
                  --delay <ms>           页面间请求间隔（默认 150）

            下载：
                  --download             真正下载（默认只列出匹配项）
              -o, --output <dir>         下载根目录，保留站点目录结构（默认非系统盘的 FIDM Downloads）
              -c, --connections <n>      单文件并发连接数（默认 8）

            示例：
              fidm --grab https://example.com/data/ -p "*.tif,*.zip" --depth 2
              fidm --grab https://example.com/dem/ -p ".tif" -x "*_preview*" --download -o F:\gis\dem
            """);
    }
}
