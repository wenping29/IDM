using System.Net.Http;
using System.Text.RegularExpressions;

namespace Fidm.Desktop.Utilities;

/// <summary>
/// 查询公网出口 IP。按顺序试多个纯文本服务，任一成功即返回：
/// 国内网络对 ipify 这类境外服务不一定通，所以把 ipip.net 排在第一位。
/// </summary>
internal sealed class PublicIp : IDisposable
{
    private static readonly (string Url, string Name)[] Sources =
    {
        ("https://myip.ipip.net", "myip.ipip.net"),
        ("https://api.ipify.org", "api.ipify.org"),
        ("https://ifconfig.me/ip", "ifconfig.me"),
        ("https://ipv4.icanhazip.com", "icanhazip.com")
    };

    private static readonly Regex V4 = new(
        @"\b(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex V6 = new(
        @"\b(?:[0-9a-fA-F]{1,4}:){2,7}[0-9a-fA-F]{1,4}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };

    public PublicIp()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("FidmSb/1.0");
    }

    public async Task<(string? Ip, string Source, string? Error)> ResolveAsync(CancellationToken ct = default)
    {
        var errors = new List<string>();

        foreach (var (url, name) in Sources)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var text = await _http.GetStringAsync(url, ct).ConfigureAwait(false);
                var ip = Extract(text);
                if (ip is not null) return (ip, name, null);

                errors.Add($"{name} 返回内容里没有 IP");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                errors.Add($"{name} 超时");
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException)
            {
                errors.Add($"{name} 不可达");
            }
        }

        return (null, string.Empty, errors.Count > 0 ? string.Join("，", errors) : "没有可用的查询服务");
    }

    private static string? Extract(string text)
    {
        var v4 = V4.Match(text);
        if (v4.Success) return v4.Value;

        var v6 = V6.Match(text);
        return v6.Success ? v6.Value : null;
    }

    public void Dispose() => _http.Dispose();
}
