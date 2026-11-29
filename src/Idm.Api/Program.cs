using Idm.Api;
using Idm.Core;
using Idm.Core.Engine;
using Idm.Core.Models;
using Idm.Core.Storage;

var builder = WebApplication.CreateBuilder(args);

// 固定回环端口：扩展的 host_permissions 必须与之一致。
builder.WebHost.UseUrls("http://127.0.0.1:5279");

builder.Services.AddCors(o => o.AddDefaultPolicy(policy =>
    policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

var options = new IdmOptions();
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<IProgressStore>(_ => new JsonProgressStore(options.StateDirectory));
builder.Services.AddSingleton(sp => new DownloadEngine(options, sp.GetRequiredService<IProgressStore>()));
builder.Services.AddSingleton<JobRegistry>();
builder.Services.AddHostedService<JobRecoveryService>();

var app = builder.Build();
app.UseCors();

app.MapGet("/", () => Results.Ok(new
{
    service = "idm-bridge",
    version = "0.2.0",
    endpoint = "http://127.0.0.1:5279",
    maxConnections = options.MaxConnections,
    maxConcurrentJobs = options.MaxConcurrentJobs,
    resumeOnStartup = options.ResumeOnStartup
}));

app.MapGet("/api/health", () => Results.Ok(new { ok = true }));

app.MapPost("/api/downloads", async (DownloadRequest request, JobRegistry registry, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Url))
        return Results.BadRequest(new { error = "url 不能为空" });

    if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) ||
        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        return Results.BadRequest(new { error = "只接受 http/https 绝对地址" });

    HashSpec? expectedHash = null;
    if (!string.IsNullOrWhiteSpace(request.ExpectedHash))
    {
        if (!HashSpec.TryParse(request.ExpectedHash, out var parsed, out var hashError))
            return Results.BadRequest(new { error = hashError });

        expectedHash = parsed;
    }

    try
    {
        var runtime = await registry.SubmitAsync(request.Url, request.FileName, expectedHash, ct);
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

app.Run();

static object ToDto(JobRuntime runtime) => new
{
    id = runtime.Job.Id,
    url = runtime.Job.Url,
    file = runtime.Job.FilePath,
    status = runtime.Job.Status.ToString(),
    supportsRange = runtime.Job.SupportsRange,
    total = runtime.Job.TotalBytes,
    downloaded = runtime.Job.DownloadedBytes,
    percent = Math.Round(runtime.Job.Percent, 2),
    speed = Math.Round(runtime.Progress.BytesPerSecond, 0),
    segments = runtime.Job.Segments.Count,
    running = !runtime.Task.IsCompleted,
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
