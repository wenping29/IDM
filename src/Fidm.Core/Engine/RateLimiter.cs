using System.Diagnostics;
using System.Threading;

namespace Fidm.Core.Engine;

/// <summary>
/// 令牌桶限速。一个引擎一个实例，所有任务、所有连接共享同一个桶，
/// 因此这里是「全局速率上限」：同时下 5 个任务也不是 5 倍带宽。
/// 允许 1 秒的初始突发，避免起手阶段被硬卡；速率为 0 表示不限速（直接放行，不进锁）。
/// </summary>
public sealed class RateLimiter : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _rate;
    private double _allowance;
    private double _lastSeconds;

    public RateLimiter(long bytesPerSecond)
    {
        SetRate(bytesPerSecond);
        _allowance = BytesPerSecond; // 允许 1 秒初始突发
    }

    /// <summary>当前上限（字节/秒），0 表示不限速。</summary>
    public long BytesPerSecond => (long)Volatile.Read(ref _rate);

    /// <summary>运行期改速率。只写一个字段，正在排队的读取下一轮就按新速率算。</summary>
    public void SetRate(long bytesPerSecond) =>
        Volatile.Write(ref _rate, bytesPerSecond > 0 ? (double)bytesPerSecond : 0);

    public async Task ConsumeAsync(int bytes, CancellationToken ct = default)
    {
        if (bytes <= 0) return;

        // 不限速时完全不碰锁：否则所有连接的读循环会串行排在同一个信号量上。
        if (Volatile.Read(ref _rate) <= 0) return;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rate = Volatile.Read(ref _rate);
            if (rate <= 0) return;

            var now = _clock.Elapsed.TotalSeconds;

            // 速率被调低时先把旧额度压到新上限，否则改完还要几秒才见效。
            _allowance = Math.Min(_allowance, rate);
            _allowance = Math.Min(rate, _allowance + (now - _lastSeconds) * rate);
            _lastSeconds = now;
            _allowance -= bytes;

            if (_allowance < 0)
            {
                var wait = TimeSpan.FromSeconds(-_allowance / rate);
                _allowance = 0;
                await Task.Delay(wait, ct).ConfigureAwait(false);

                // 等待期已经为这段数据「预付」过额度，不能再算成新令牌；
                // 否则每轮都会多出一份，实际速率会翻倍。
                _lastSeconds = _clock.Elapsed.TotalSeconds;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
