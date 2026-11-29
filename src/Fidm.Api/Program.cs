using Fidm.Api;
using Fidm.Core;
using Fidm.Core.Engine;
using Fidm.Core.Grab;
using Fidm.Core.Jobs;
using Fidm.Core.Links;
using Fidm.Core.Models;
using Fidm.Core.Storage;

// ASP.NET Core 的路由库里也有个 LinkParser，这里必须显式指明用哪一个。
using LinkParser = Fidm.Core.Links.LinkParser;

var builder = WebApplication.CreateBuilder(args);

// 监听地址：默认只绑回环，扩展的 host_permissions 与之一致。
// 部署到服务器时必须用 FIDM_LISTEN 覆盖（例：http://0.0.0.0:5279），
// 否则 Kestrel 只监听 127.0.0.1，外网与容器内的反向代理都连不上。
var listen = Environment.GetEnvironmentVariable("FIDM_LISTEN");
if (string.IsNullOrWhiteSpace(listen)) listen = "http://127.0.0.1:5279";
builder.WebHost.UseUrls(listen);

builder.Services.AddCors(o => o.AddDefaultPolicy(policy =>
    policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

var options = new FidmOptions();

// 环境变量覆盖，方便同一台机器跑多个实例（各自的库/下载目录），
// 也是服务器部署的唯一配置入口——容器的环境变量比命令行参数更好管。
if (Environment.GetEnvironmentVariable("FIDM_STATE_DIR") is { Length: > 0 } stateDir)
    options.StateDirectory = stateDir;
if (Environment.GetEnvironmentVariable("FIDM_DB") is { Length: > 0 } dbPath)
    options.DatabasePath = dbPath;
if (Environment.GetEnvironmentVariable("FIDM_DOWNLOAD_DIR") is { Length: > 0 } downloadDir)
    options.DownloadDirectory = downloadDir;
if (int.TryParse(Environment.GetEnvironmentVariable("FIDM_MAX_CONNECTIONS"), out var maxConn) && maxConn > 0)
    options.MaxConnections = Math.Clamp(maxConn, 1, 32);

// 服务端限速（字节/秒），0 或不设为不限。部署在按流量计费的机器上时靠它兜底。
if (long.TryParse(Environment.GetEnvironmentVariable("FIDM_MAX_BPS"), out var maxBps) && maxBps >= 0)
    options.MaxBytesPerSecond = maxBps;

// BT 监听端口与 DHT 开关，容器里端口映射要跟这里一致。
if (int.TryParse(Environment.GetEnvironmentVariable("FIDM_BT_PORT"), out var btPort) && btPort >= 0)
    options.BtListenPort = Math.Clamp(btPort, 0, 65535);
if (Environment.GetEnvironmentVariable("FIDM_BT_DHT") is { Length: > 0 } dht
    && bool.TryParse(dht, out var dhtEnabled))
    options.BtEnableDht = dhtEnabled;
if (Environment.GetEnvironmentVariable("FIDM_STORE") is { Length: > 0 } storeKind
    && Enum.TryParse<ProgressStoreBackend>(storeKind, ignoreCase: true, out var parsedStore))
    options.StorageBackend = parsedStore;

// 目录必须在首次写入前建好：容器里不预先创建会直接抛 DirectoryNotFound。
Directory.CreateDirectory(options.DownloadDirectory);

builder.Services.AddSingleton(options);
builder.Services.AddSingleton<IProgressStore>(_ => ProgressStoreFactory.Create(options));
// 门面自己按来源路由到 HTTP / BT 引擎；两个引擎共用同一个 store 实例。
builder.Services.AddSingleton(sp => new TransferEngine(options, sp.GetRequiredService<IProgressStore>()));
builder.Services.AddSingleton<JobRegistry>();
builder.Services.AddHostedService<JobRecoveryService>();

var app = builder.Build();
app.UseCors();

app.MapGet("/", (IProgressStore store) => Results.Ok(new
{
    service = "fidm",
    version = (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0))
        .ToString(3),
    endpoint = listen,
    maxConnections = options.MaxConnections,
    maxConcurrentJobs = options.MaxConcurrentJobs,
    resumeOnStartup = options.ResumeOnStartup,
    storage = ProgressStoreFactory.Describe(store, options),
    bitTorrent = new
    {
        enabled = true,
        listenPort = options.BtListenPort,
        dht = options.BtEnableDht,
        metadataTimeoutSeconds = (int)options.BtMetadataTimeout.TotalSeconds
    }
}));

app.MapGet("/api/health", () => Results.Ok(new { ok = true }));

app.MapPost("/api/downloads", async (DownloadRequest request, JobRegistry registry, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Url))
        return Results.BadRequest(new { error = "url 不能为空" });

    // 与 CLI / 桌面端共用同一套解析：磁力链、.torrent、迅雷/旋风/快车链都在这里归一化，
    // 否则扩展送来的 thunder:// 会被当成未知协议直接 400。
    var link = LinkParser.Parse(request.Url);
    if (link.Support != LinkSupport.Supported || string.IsNullOrWhiteSpace(link.Url))
        return Results.BadRequest(new { error = $"{link.KindName} 链接无法下载：{link.Note ?? "格式不支持"}" });

    var isTorrent = link.Kind is LinkKind.Magnet or LinkKind.Torrent ||
                    link.Url.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase);

    HashSpec? expectedHash = null;
    if (!isTorrent && !string.IsNullOrWhiteSpace(request.ExpectedHash))
    {
        if (!HashSpec.TryParse(request.ExpectedHash, out var parsed, out var hashError))
            return Results.BadRequest(new { error = hashError });

        expectedHash = parsed;
    }

    try
    {
        // BT 只接受「保存根目录」；FileName 是文件全路径语义，给 BT 会把目录拼成奇怪的名字。
        var target = isTorrent ? request.Directory : request.FileName;

        var runtime = await registry.SubmitAsync(link.Url, target, expectedHash, ct);
        return Results.Ok(ToDto(runtime));
    }
    catch (Exception ex)
    {
        return Results.Problem(title: "提交失败", detail: ex.Message, statusCode: 500);
    }
});

app.MapGet("/api/downloads", (JobRegistry registry) => Results.Ok(registry.All().Select(ToDto)));

app.MapGet("/api/downloads/{id}", (string id, JobRegistry registry) =>
    registry.Get(id) is { } runtime ? Results.Ok(ToDto(runtime)) : Results.NotFound());

app.MapPost("/api/downloads/{id}/cancel", (string id, JobRegistry registry) =>
    registry.Cancel(id) ? Results.Ok(new { canceled = true }) : Results.NotFound());

// 手动续传：给启动时探测失败（源站临时不可达）或用户主动取消的任务一个重来入口。
app.MapPost("/api/downloads/{id}/resume", async (string id, JobRegistry registry, CancellationToken ct) =>
{
    try
    {
        var runtime = await registry.ResumeAsync(id, ct);
        return runtime is null ? Results.NotFound() : Results.Ok(ToDto(runtime));
    }
    catch (Exception ex)
    {
        return Results.Problem(title: "续传失败", detail: ex.Message, statusCode: 500);
    }
});

// 站点抓取：只返回匹配列表（干跑），不落盘也不下载。
app.MapPost("/api/grab", async (GrabRequest request, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.StartUrl))
        return Results.BadRequest(new { error = "startUrl 不能为空" });

    if (!Uri.TryCreate(request.StartUrl, UriKind.Absolute, out var start) ||
        (start.Scheme != Uri.UriSchemeHttp && start.Scheme != Uri.UriSchemeHttps))
        return Results.BadRequest(new { error = "只接受 http/https 绝对地址" });

    var patterns = request.Patterns?.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray() ?? Array.Empty<string>();
    if (patterns.Length == 0)
        return Results.BadRequest(new { error = "patterns 不能为空：空规则不等于抓全站" });

    var grabOptions = new GrabOptions
    {
        StartUrl = request.StartUrl,
        IncludePatterns = patterns,
        ExcludePatterns = request.Exclude?.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray() ?? Array.Empty<string>(),
        MaxDepth = Math.Clamp(request.MaxDepth ?? 1, 0, 6),
        MaxPages = Math.Clamp(request.MaxPages ?? 200, 1, 5000),
        MaxMatches = Math.Clamp(request.MaxMatches ?? 500, 1, 5000),
        SameHostOnly = request.SameHostOnly ?? true
    };

    try
    {
        await using var grabber = new SiteGrabber(grabOptions);
        var result = await grabber.GrabAsync(ct);

        return Results.Ok(new
        {
            stats = new
            {
                pages = result.PagesCrawled,
                urls = result.UrlsSeen,
                matches = result.Matches.Count,
                errors = result.Errors.Count,
                truncated = result.Truncated,
                elapsedMs = (int)result.Elapsed.TotalMilliseconds
            },
            matches = result.Matches.Select(m => new { url = m.Url, fileName = m.FileName, path = m.Path, depth = m.Depth }),
            failures = result.Errors.Take(20).Select(e => new { url = e.Url, error = e.Message })
        });
    }
    catch (OperationCanceledException)
    {
        return Results.StatusCode(499);
    }
    catch (Exception ex)
    {
        return Results.Problem(title: "抓取失败", detail: ex.Message, statusCode: 500);
    }
});

// 批量提交：扩展「全部下载」走这里，避免几百个请求逐个打。
app.MapPost("/api/downloads/batch", (BatchRequest request, JobRegistry registry) =>
{
    if (request.Urls is null || request.Urls.Length == 0)
        return Results.BadRequest(new { error = "urls 不能为空" });

    var accepted = registry.ScheduleBatch(request.Urls, request.Directory);
    return Results.Ok(new { accepted });
});

app.Run();

static object ToDto(JobRuntime runtime) => new
{
    id = runtime.Job.Id,
    kind = runtime.Job.Kind.Label(),
    url = runtime.Job.Url,
    file = runtime.Job.FilePath,
    status = runtime.Job.Status.ToString(),
    supportsRange = runtime.Job.SupportsRange,
    total = runtime.Job.TotalBytes,
    downloaded = runtime.Job.DownloadedBytes,
    percent = Math.Round(runtime.Job.Percent, 2),
    speed = Math.Round(runtime.Progress.BytesPerSecond, 0),
    segments = runtime.Job.Segments.Count,
    // BT 侧：节点数与分块进度，HTTP 任务这两项恒为 0。
    infoHash = runtime.Job.InfoHash,
    pieces = runtime.Job.PieceCount,
    piecesDone = runtime.Job.PiecesDone,
    peers = runtime.Progress.ActiveConnections,
    // 排队等并发槽的任务也「在跑」，但状态还是 Pending，这里按真实状态给。
    running = runtime.Job.Status == JobStatus.Running,
    // 前端据此决定是否显示「继续」按钮：已完成的不给，其余停止态都能重来。
    resumable = runtime.Task.IsCompleted &&
                runtime.Job.Status is JobStatus.Pending or JobStatus.Paused or JobStatus.Failed or JobStatus.Canceled,
    expectedHash = runtime.Job.ExpectedHash is null
        ? null
        : new
        {
            algorithm = runtime.Job.ExpectedHash.Algorithm,
            hex = runtime.Job.ExpectedHash.Hex,
            source = runtime.Job.ExpectedHash.Source
        },
    actualHash = runtime.Job.ActualHash,
    hashVerified = runtime.Job.HashVerified,
    hashError = runtime.Job.HashError,
    error = runtime.Job.Error
};
