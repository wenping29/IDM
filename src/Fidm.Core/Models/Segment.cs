using System.Text.Json.Serialization;

namespace Fidm.Core.Models;

public enum SegmentState
{
    Pending = 0,
    Running = 1,
    Done = 2,
    Failed = 3
}

/// <summary>
/// 文件的一个字节区间。<see cref="End"/> 为 -1 表示长度未知（服务器未给出 Content-Length），
/// 此时只能单连接顺序读，且不具备断点续传能力。
/// </summary>
public sealed class Segment
{
    public long Start { get; set; }

    public long End { get; set; }

    /// <summary>已经写入磁盘的字节数，始终从 Start 起算。</summary>
    public long Done { get; set; }

    public SegmentState State { get; set; } = SegmentState.Pending;

    /// <summary>该区间剩余待下载字节数；长度未知时返回无穷大。</summary>
    [JsonIgnore]
    public long Remaining
    {
        get
        {
            if (End < Start) return long.MaxValue;
            var left = End - Start + 1 - Done;
            return left < 0 ? 0 : left;
        }
    }

    /// <summary>下一次 Range 请求应从哪个绝对偏移开始。</summary>
    [JsonIgnore]
    public long NextOffset => Start + Done;

    [JsonIgnore]
    public bool IsOpenEnded => End < Start;
}
