namespace Idm.Api;

/// <summary>
/// ExpectedHash 支持 <c>sha256:hex</c>、<c>md5:hex</c> 或纯十六进制（按长度推断）。
/// 留空则由服务端自动从 Digest / Content-MD5 / 侧车文件发现。
/// </summary>
public sealed record DownloadRequest(string Url, string? FileName, string? ExpectedHash);
