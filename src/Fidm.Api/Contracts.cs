namespace Fidm.Api;

/// <summary>
/// ExpectedHash 支持 <c>sha256:hex</c>、<c>md5:hex</c> 或纯十六进制（按长度推断）。
/// 留空则由服务端自动从 Digest / Content-MD5 / 侧车文件发现。
/// </summary>
/// <param name="FileName">
/// HTTP 任务的目标文件路径；BT 任务忽略它（种子的落盘结构由种子本身决定）。
/// </param>
/// <param name="Directory">BT 任务的保存根目录；为空则用服务端默认下载目录。</param>
public sealed record DownloadRequest(
    string Url,
    string? FileName,
    string? ExpectedHash,
    string? Directory = null);

/// <summary>
/// 站点抓取请求。所有上限都可选，缺省用引擎里的保守默认值。
/// </summary>
public sealed record GrabRequest(
    string StartUrl,
    string[]? Patterns,
    string[]? Exclude,
    int? MaxDepth,
    int? MaxPages,
    int? MaxMatches,
    bool? SameHostOnly);

/// <summary>批量提交。扩展的「全部下载」走这里，避免几百个请求逐个打。</summary>
public sealed record BatchRequest(string[]? Urls, string? Directory);
