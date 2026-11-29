using System.Diagnostics;
using System.Net.NetworkInformation;

namespace Fidm.Desktop.Utilities;

/// <summary>
/// 本机整体上下行速率，按网卡的累计字节数做差分。
/// 只用 Up 状态、非回环、非隧道的网卡：回环会把本机内部流量算进来，
/// 隧道（VPN）的字节已经在物理网卡上计过一次。
/// 已知偏差：Hyper-V/WSL 的虚拟网卡会让同一份流量被统计两遍，数值略偏大。
/// </summary>
internal sealed class NetworkSpeed
{
    private long _down = -1;
    private long _up;
    private long _stamp;

    /// <summary>返回距上次调用期间的 (下行, 上行) 字节/秒；第一次调用返回 0。</summary>
    public (double Down, double Up) Sample()
    {
        var (down, up) = Totals();
        var stamp = Stopwatch.GetTimestamp();

        if (_down < 0)
        {
            _down = down;
            _up = up;
            _stamp = stamp;
            return (0, 0);
        }

        var seconds = (stamp - _stamp) / (double)Stopwatch.Frequency;
        var deltaDown = down - _down;
        var deltaUp = up - _up;

        _down = down;
        _up = up;
        _stamp = stamp;

        // 网卡重置会让累计值归零，出现负增量时只把基线挪过去，不产生尖峰。
        if (seconds <= 0 || deltaDown < 0 || deltaUp < 0) return (0, 0);

        return (deltaDown / seconds, deltaUp / seconds);
    }

    private static (long Down, long Up) Totals()
    {
        long down = 0;
        long up = 0;

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            try
            {
                var stats = nic.GetIPStatistics();
                down += stats.BytesReceived;
                up += stats.BytesSent;
            }
            catch (NetworkInformationException)
            {
            }
        }

        return (down, up);
    }
}
