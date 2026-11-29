using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Fidm.Core.Models;

/// <summary>
/// 一条期望哈希。来源优先级：用户显式指定 &gt; Digest 响应头 &gt; Content-MD5 &gt; 侧车文件。
/// 没有期望值时仍会计算实际哈希并记录，用于事后核对。
/// </summary>
public sealed class HashSpec
{
    /// <summary>md5 / sha1 / sha256 / sha512</summary>
    public string Algorithm { get; set; } = "sha256";

    public string Hex { get; set; } = string.Empty;

    /// <summary>user / digest / content-md5 / etag / sidecar</summary>
    public string Source { get; set; } = "user";

    [JsonIgnore]
    public HashAlgorithmName Name => Algorithm.ToLowerInvariant().Replace("-", string.Empty) switch
    {
        "md5" => HashAlgorithmName.MD5,
        "sha1" => HashAlgorithmName.SHA1,
        "sha256" => HashAlgorithmName.SHA256,
        "sha512" => HashAlgorithmName.SHA512,
        _ => throw new NotSupportedException($"不支持的哈希算法：{Algorithm}")
    };

    [JsonIgnore]
    public int Strength => Algorithm.ToLowerInvariant().Replace("-", string.Empty) switch
    {
        "sha512" => 4,
        "sha256" => 3,
        "sha1" => 2,
        "md5" => 1,
        _ => 0
    };

    public bool Matches(string actualHex) =>
        string.Equals(Hex, actualHex, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析 <c>sha256:hex</c> 形式；只给十六进制串时按长度推断算法
    /// （32=MD5，40=SHA1，64=SHA256，128=SHA512）。
    /// </summary>
    public static bool TryParse(string? text, out HashSpec spec, out string error)
    {
        spec = new HashSpec();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "哈希值为空。";
            return false;
        }

        var raw = text.Trim().Trim('"', '\'');

        var colon = raw.IndexOf(':');
        if (colon > 0)
        {
            var algorithm = raw[..colon].Trim().ToLowerInvariant().Replace("-", string.Empty);
            var hex = raw[(colon + 1)..].Trim();

            if (algorithm is not ("md5" or "sha1" or "sha256" or "sha512"))
            {
                error = $"不支持的哈希算法：{raw[..colon]}。";
                return false;
            }

            if (!IsHex(hex, ExpectedLength(algorithm)))
            {
                error = $"{algorithm} 长度或字符不合法，应为 {ExpectedLength(algorithm)} 位十六进制。";
                return false;
            }

            spec = new HashSpec { Algorithm = algorithm, Hex = hex.ToLowerInvariant(), Source = "user" };
            return true;
        }

        var inferred = raw.Length switch
        {
            32 => "md5",
            40 => "sha1",
            64 => "sha256",
            128 => "sha512",
            _ => null
        };

        if (inferred is null || !IsHex(raw, raw.Length))
        {
            error = "无法识别哈希格式，请写成 sha256:<hex> 或提供正确长度的十六进制串。";
            return false;
        }

        spec = new HashSpec { Algorithm = inferred, Hex = raw.ToLowerInvariant(), Source = "user" };
        return true;
    }

    public override string ToString() => $"{Algorithm}:{Hex}";

    public static int ExpectedLength(string algorithm) => algorithm.Replace("-", string.Empty) switch
    {
        "md5" => 32,
        "sha1" => 40,
        "sha256" => 64,
        "sha512" => 128,
        _ => 0
    };

    public static bool IsHex(string value, int expectedLength) =>
        value.Length == expectedLength && value.All(Uri.IsHexDigit);
}
