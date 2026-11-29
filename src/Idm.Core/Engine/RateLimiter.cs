using System.Diagnostics;

namespace Idm.Core.Engine;

/// <summary>
/// 令牌桶限速。所有 worker 共享一个实例，因此是「全局速率上限」而非单连接上限。
/// 允许 1 秒的初始突发，避免起手阶段被硬卡。
/// </summary>
public sealed class RateLimiter : IDisposable
{
    private readonly double _rate;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _allowance;
    private double _lastSeconds;

    public RateLimiter(long bytesPerSecond)
    {
        _rate = Math.Max(1, bytesPerSecond);
        _allowance = _rate;
    }

    public async Task ConsumeAsync(int bytes, CancellationToken ct = default)
    {
        if (bytes <= 0) return;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _clock.Elapsed.TotalSeconds;
            _allowance = Math.Min(_rate, _allowance + (now - _lastSeconds) * _rate);
            _lastSeconds = now;
            _allowance -= bytes;

            if (_allowance < 0)
            {
                var wait = TimeSpan.FromSeconds(-_allowance / _rate);
                _allowance = 0;
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
