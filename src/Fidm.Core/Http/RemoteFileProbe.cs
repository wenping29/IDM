using System.Net;
using System.Net.Http.Headers;
using Fidm.Core.Engine;
using Fidm.Core.Models;

namespace Fidm.Core.Http;

public sealed record ProbeResult
{
    public long TotalBytes { get; init; } = -1;

    public bool SupportsRange { get; init; }

    public string? ETag { get; init; }

    public string? LastModified { get; init; }

    public string? FileName { get; init; }

    /// <summary>服务器声明的哈希（Digest / Content-MD5 / 可选 ETag），没有则为 null。</summary>
    public HashSpec? Hash { get; init; }
}

/// <summary>
/// 探测远端文件的可分段性。
/// 用 <c>GET + Range: bytes=0-0</c> 而不是 HEAD：相当一部分 CDN 对 HEAD 返回 405，
/// 或返回了 Content-Length 却不支持 Range，HEAD 会给出错误结论。
/// </summary>
public static class RemoteFileProbe
{
    public static async Task<ProbeResult> ProbeAsync(
        HttpClient http,
        string url,
        bool trustETag = false,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, 0);

        // ResponseHeadersRead：拿到响应头就返回，绝不读取 body。
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        var isPartial = response.StatusCode == HttpStatusCode.PartialContent;

        long total;
        if (isPartial)
        {
            // Content-Range: bytes 0-0/123456，总长在 Length 上。
            total = response.Content.Headers.ContentRange?.Length ?? -1;
        }
        else
        {
            total = response.Content.Headers.ContentLength ?? -1;
        }

        return new ProbeResult
        {
            TotalBytes = total,
            // 服务器忽略 Range 时返回 200 全量，此时必须降级为单连接。
            SupportsRange = isPartial && total > 0,
            ETag = response.Headers.ETag?.Tag,
            LastModified = response.Content.Headers.LastModified?.ToString("R"),
            FileName = ResolveFileName(response, url),
            Hash = HashDiscovery.FromHeaders(response, trustETag)
        };
    }

    private static string? ResolveFileName(HttpResponseMessage response, string url)
    {
        var disposition = response.Content.Headers.ContentDisposition;

        var candidate = disposition?.FileNameStar ?? disposition?.FileName;
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            var cleaned = Sanitize(candidate.Trim().Trim('"'));
            if (cleaned.Length > 0) return cleaned;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var last = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (!string.IsNullOrEmpty(last))
            {
                var cleaned = Sanitize(Uri.UnescapeDataString(last));
                if (cleaned.Length > 0) return cleaned;
            }
        }

        return null;
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars).Trim();
    }
}
