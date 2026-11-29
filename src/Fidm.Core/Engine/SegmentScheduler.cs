using Fidm.Core.Models;

namespace Fidm.Core.Engine;

/// <summary>
/// 待下载区间池。每次取「剩余量最大」的段，这是实现动态负载均衡的关键：
/// 快的 worker 会自然抢到更大的剩余量，慢的连接不会被强行均摊。
/// 这是 FIDM 工作窃取调度的一个极简等价实现。
/// </summary>
internal sealed class SegmentScheduler
{
    private readonly object _gate = new();
    private readonly List<Segment> _pending = new();

    public void Push(Segment segment)
    {
        lock (_gate) _pending.Add(segment);
    }

    public Segment? TakeLargest()
    {
        lock (_gate)
        {
            if (_pending.Count == 0) return null;

            var best = 0;
            for (var i = 1; i < _pending.Count; i++)
            {
                if (_pending[i].Remaining > _pending[best].Remaining) best = i;
            }

            var picked = _pending[best];
            _pending.RemoveAt(best);
            return picked;
        }
    }

    public int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }
}
