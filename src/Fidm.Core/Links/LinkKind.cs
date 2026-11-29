namespace Fidm.Core.Links;

/// <summary>链接协议。决定它归哪个引擎处理，而不是「看起来像什么」。</summary>
public enum LinkKind
{
    /// <summary>http / https，交给现有的 Range 分段引擎。</summary>
    Http,

    /// <summary>ftp，需要单独的 FTP 客户端（FTP 没有 Range，只能单连接 REST 续传）。</summary>
    Ftp,

    /// <summary>magnet:?xt=urn:btih:…，交给 BT 引擎。</summary>
    Magnet,

    /// <summary>本地 .torrent 文件路径。同样交给 BT 引擎，只是元数据现成、不用等节点。</summary>
    Torrent,

    /// <summary>迅雷专用链，本身不是协议，解码后一般落到 http 或 ftp。</summary>
    Thunder,

    /// <summary>QQ 旋风专用链，base64 包一层普通地址。</summary>
    Qqdl,

    /// <summary>快车专用链，base64 里套 [FLASHGET] 标记。</summary>
    Flashget,

    /// <summary>eD2k 链接，需要 eMule 协议栈，本轮不接。</summary>
    Ed2k,

    /// <summary>无法归类。</summary>
    Unknown
}

/// <summary>当前版本对该链接的处理能力。用户界面上据此决定「能下」还是「只能识别」。</summary>
public enum LinkSupport
{
    /// <summary>可以直接加入下载队列。</summary>
    Supported,

    /// <summary>协议已识别，但引擎还没接上，只能提示不能下载。</summary>
    Pending,

    /// <summary>解不开或技术上不打算支持（如 eD2k），提交时直接丢弃。</summary>
    Invalid
}
