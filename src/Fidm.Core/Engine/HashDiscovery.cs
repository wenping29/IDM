using System.Net.Http;
using System.Text;
using Fidm.Core.Models;

namespace Fidm.Core.Engine;

/// <summary>
/// 从响应头或侧车文件里发现官方哈希。找不到就返回 null，绝不影响下载。
/// </summary>
public static class HashDiscovery
{
    private static readonly string[] DigestHeaderNames = { "Digest", "Content-Digest", "Repr-Digest" };

    /// <summary>解析 Digest / Content-MD5，可选信任 ETag 当 MD5。</summary>
    public static HashSpec? FromHeaders(HttpResponseMessage response, bool trustETag)
    {
        HashSpec? best = null;

        foreach (var headerName in DigestHeaderNames)
        {
            if (!TryGetHeaderValues(response, headerName, out var values)) continue;

            foreach (var (algorithm, value) in values.SelectMany(SplitDigest))
            {
                var spec = TryBuild(algorithm, value, "digest");
                if (spec is null) continue;
                if (best is null || spec.Strength > best.Strength) best = spec;
            }
        }

        var contentMd5 = response.Content.Headers.ContentMD5;
        if (contentMd5 is { Length: 16 })
        {
            // 注意：Content-MD5 只覆盖 transfer 前的实体，开了压缩就会失效。
            // 我们把 AutomaticDecompression 关掉了，所以这里可以直接信任。
            var spec = new HashSpec
            {
                Algorithm = "md5",
                Hex = Convert.ToHexString(contentMd5).ToLowerInvariant(),
                Source = "content-md5"
            };

            if (best is null || spec.Strength > best.Strength) best = spec;
        }

        if (best is null && trustETag)
        {
            // 仅当 ETag 是纯 32 位十六进制时才当作 MD5。
            // S3 多段上传的 ETag 形如 "<md5>-<partcount>"，nginx 常是 "mtime-size"，都不是 MD5，必须排除。
            var tag = response.Headers.ETag?.Tag?.Trim('"');
            if (tag is { Length: 32 } && !tag.Contains('-') && tag.All(Uri.IsHexDigit))
            {
                best = new HashSpec { Algorithm = "md5", Hex = tag.ToLowerInvariant(), Source = "etag" };
            }
        }

        return best;
    }

    /// <summary>依次尝试 <c>{url}.sha256</c> / <c>{url}.sha512</c> / <c>{url}.md5</c>。</summary>
    public static async Task<HashSpec?> FromSidecarAsync(
        HttpClient http,
        string url,
        CancellationToken ct = default,
        params string[] algorithms)
    {
        var order = algorithms is { Length: > 0 } ? algorithms : new[] { "sha256", "sha512", "md5" };

        foreach (var algorithm in order)
        {
            var candidate = $"{url}.{algorithm}";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, candidate);
                using var response = await http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode) continue;

                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buffer = new byte[4096];
                var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read <= 0) continue;

                var parsed = ParseSidecar(Encoding.UTF8.GetString(buffer, 0, read), algorithm);
                if (parsed is not null) return parsed;
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }

        return null;
    }

    /// <summary>支持 coreutils（<c>hex  file</c>）与 BSD（<c>SHA256 (file) = hex</c>）两种格式。</summary>
    public static HashSpec? ParseSidecar(string text, string algorithm)
    {
        var expectedLength = HashSpec.ExpectedLength(algorithm);
        if (expectedLength == 0) return null;

        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith('#')) continue;

            var equals = line.LastIndexOf('=');
            if (equals > 0)
            {
                var tail = line[(equals + 1)..].Trim();
                if (HashSpec.IsHex(tail, expectedLength))
                {
                    return new HashSpec
                    {
                        Algorithm = algorithm,
                        Hex = tail.ToLowerInvariant(),
                        Source = "sidecar"
                    };
                }
            }

            var head = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (head is not null && HashSpec.IsHex(head, expectedLength))
            {
                return new HashSpec
                {
                    Algorithm = algorithm,
                    Hex = head.ToLowerInvariant(),
                    Source = "sidecar"
                };
            }
        }

        return null;
    }

    private static bool TryGetHeaderValues(HttpResponseMessage response, string name, out IEnumerable<string> values)
    {
        if (response.Headers.TryGetValues(name, out var fromHeaders))
        {
            values = fromHeaders;
            return true;
        }

        if (response.Content.Headers.TryGetValues(name, out var fromContent))
        {
            values = fromContent;
            return true;
        }

        values = Array.Empty<string>();
        return false;
    }

    /// <summary>
    /// RFC 9530 用 <c>sha-256=:base64:</c>，RFC 3230 用 <c>SHA-256=base64</c>；
    /// 少数服务器直接给十六进制。三种都兼容。
    /// </summary>
    private static IEnumerable<(string Algorithm, string Value)> SplitDigest(string raw)
    {
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0) continue;

            var algorithm = part[..equals].Trim().Trim('"');
            var value = part[(equals + 1)..].Trim().Trim('"').Trim(':');
            if (value.Length > 0) yield return (algorithm, value);
        }
    }

    private static HashSpec? TryBuild(string algorithm, string value, string source)
    {
        var normalized = algorithm.Trim().Trim('"').ToLowerInvariant().Replace("-", string.Empty);
        if (normalized is not ("md5" or "sha1" or "sha256" or "sha512")) return null;

        var expectedLength = HashSpec.ExpectedLength(normalized);

        if (HashSpec.IsHex(value, expectedLength))
        {
            return new HashSpec { Algorithm = normalized, Hex = value.ToLowerInvariant(), Source = source };
        }

        try
        {
            var hex = Convert.ToHexString(Convert.FromBase64String(value)).ToLowerInvariant();
            if (hex.Length != expectedLength) return null;
            return new HashSpec { Algorithm = normalized, Hex = hex, Source = source };
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
