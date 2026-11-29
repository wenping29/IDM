using System.Collections.Concurrent;
using Idm.Core.Engine;
using Idm.Core.Models;

namespace Idm.Api;

public sealed class JobRuntime
{
    private DownloadProgress _progress;

    public JobRuntime(DownloadJob job) => Job = job;

    public DownloadJob Job { get; }

    public DownloadProgress Progress => _progress;

    public void Update(DownloadProgress progress) => _progress = progress;
}

/// <summary>
/// 内存任务表。进程重启后任务状态仍在（来自 JSON 快照），但不再处于运行态，
/// 由扩展再次提交同一 URL 触发续传。
/// </summary>
public sealed class JobRegistry
{
    private readonly DownloadEngine _engine;
    private readonly ConcurrentDictionary<string, JobRuntime> _jobs = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancels = new();

    public JobRegistry(DownloadEngine engine) => _engine = engine;

    public async Task<JobRuntime> SubmitAsync(
        string url,
        string? fileName,
        HashSpec? expectedHash,
        CancellationToken ct)
    {
        var job = await _engine.PrepareAsync(url, fileName, expectedHash, ct).ConfigureAwait(false);

        if (_jobs.TryGetValue(job.Id, out var existing) && existing.Job.Status == JobStatus.Running)
            return existing;

        var runtime = new JobRuntime(job);
        _jobs[job.Id] = runtime;

        var cts = new CancellationTokenSource();
        _cancels[job.Id] = cts;

        var reporter = new Progress<DownloadProgress>(runtime.Update);

        _ = Task.Run(async () =>
        {
            try
            {
                await _engine.RunAsync(job, reporter, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                job.Status = JobStatus.Canceled;
            }
            catch (Exception ex)
            {
                job.Error = ex.Message;
                if (job.Status is not (JobStatus.Completed or JobStatus.Canceled))
                    job.Status = JobStatus.Failed;
            }
            finally
            {
                _cancels.TryRemove(job.Id, out _);
                cts.Dispose();
            }
        }, CancellationToken.None);

        return runtime;
    }

    public JobRuntime? Get(string id) => _jobs.TryGetValue(id, out var runtime) ? runtime : null;

    public IEnumerable<JobRuntime> All() => _jobs.Values.OrderByDescending(r => r.Job.CreatedAt);

    public bool Cancel(string id)
    {
        if (!_cancels.TryRemove(id, out var cts)) return false;
        cts.Cancel();
        return true;
    }
}
