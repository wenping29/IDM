namespace Fidm.Core.Storage;

/// <summary>进度持久化后端。</summary>
public enum ProgressStoreBackend
{
    /// <summary>SQLite 单文件库。任务多、要跨进程并发写时用这个（默认）。</summary>
    Sqlite = 0,

    /// <summary>一任务一 JSON 文件。零依赖、可直接 cat 查看，适合单任务排查。</summary>
    Json = 1
}
