using Fidm.Core.Links;

namespace Fidm.Desktop.Utilities;

/// <summary>
/// 把用户粘贴或拖进来的一坨文本拆成可下载的链接列表。
/// 真正的识别与专用链解码在 <see cref="LinkParser"/>（Core 层，CLI 与 API 也要用），
/// 这里只做「挑出能下的」这一件事，避免界面层各自实现一套正则。
/// </summary>
public static class UrlBatch
{
    /// <summary>与 JobRegistry 的单次批量上限一致，超出的由调用方截断。</summary>
    public const int MaxCount = 500;

    /// <summary>
    /// 只返回当前能直接下载的地址。迅雷/旋风/快车链会在这里变成解出的真实地址，
    /// 所以「粘贴迅雷链直接下」不需要调用方做任何额外处理。
    /// </summary>
    public static List<string> Parse(string? text) => ParseDetailed(text)
        .Where(link => link.Support == LinkSupport.Supported && !string.IsNullOrEmpty(link.Url))
        .Select(link => link.Url!)
        .ToList();

    /// <summary>全部识别结果，含「认得出但引擎没接」的条目，供界面提示用。</summary>
    public static List<ParsedLink> ParseDetailed(string? text) =>
        LinkParser.Extract(text).ToList();
}
