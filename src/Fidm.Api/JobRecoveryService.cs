using Fidm.Core;
using Fidm.Core.Jobs;

namespace Fidm.Api;

/// <summary>
/// 启动时把上次没下完的任务重新入队，退出时把在途任务转成 Paused。
/// 用 <see cref="IHostedService"/> 而不是 <c>ApplicationStopping.Register</c>：
/// 只有 StopAsync 能等待收尾完成，注册回调里只能同步阻塞，容易和宿主停止流程互锁。
/// </summary>
public sealed class JobRecoveryService : IHostedService
{
    private readonly JobRegistry _registry;
    private readonly FidmOptions _options;
    private readonly ILogger<JobRecoveryService> _log;
    private readonly CancellationTokenSource _stopping = new();

    public JobRecoveryService(JobRegistry registry, FidmOptions options, ILogger<JobRecoveryService> log)
    {
        _registry = registry;
        _options = options;
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.ResumeOnStartup)
        {
            _log.LogInformation("启动恢复已关闭（ResumeOnStartup=false）");
            return Task.CompletedTask;
        }

        // 不能 await：恢复要逐个探测远端，阻塞在这里会拖住整个端口监听。
        _ = Task.Run(RunRecoveryAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RunRecoveryAsync()
    {
        var ct = _stopping.Token;

        try
        {
            if (_options.RecoveryStartupDelay > TimeSpan.Zero)
                await Task.Delay(_options.RecoveryStartupDelay, ct).ConfigureAwait(false);

            var summary = await _registry.RestoreAsync(ct).ConfigureAwait(false);

            _log.LogInformation(
                "任务恢复完成：扫描 {Scanned}，续传 {Resumed}，仅登记 {Skipped}，待重试 {Failed}",
                summary.Scanned, summary.Resumed, summary.Skipped, summary.Failed);
        }
        catch (OperationCanceledException)
        {
            _log.LogInformation("任务恢复被中断（进程正在退出）");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "任务恢复异常，未完成任务保留在状态目录，可下次启动或手动续传");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();

        await _registry.ShutdownAsync(_options.ShutdownGracePeriod).ConfigureAwait(false);

        var active = _registry.All().Count(r => !r.Task.IsCompleted);
        if (active > 0)
            _log.LogWarning("{Count} 个任务未在宽限期内收尾，已按暂停状态落盘", active);
        else
            _log.LogInformation("在途任务已全部转为暂停，下次启动续传");
    }
}
