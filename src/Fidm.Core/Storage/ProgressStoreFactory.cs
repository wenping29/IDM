namespace Fidm.Core.Storage;

/// <summary>
/// 按配置产出存储实现。集中在这里，CLI、API、引擎三处才能保证落到同一个库文件上 ——
/// 任何一处自己 new 都可能指向不同的路径，表现为「任务消失」。
/// </summary>
public static class ProgressStoreFactory
{
    public static IProgressStore Create(FidmOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // 改名（IdmSb -> FidmSb）后第一次启动，把旧库原样复制过来，续传记录不断档。
        LegacyStateMigration.TryMigrate(options.StateDirectory);

        return options.StorageBackend switch
        {
            ProgressStoreBackend.Json => new JsonProgressStore(options.StateDirectory),

            // 切换到 SQLite 时顺手导入旧 JSON，否则升级一次就丢掉全部断点。
            _ => new SqliteProgressStore(
                options.ResolveDatabasePath(),
                options.MigrateJsonOnStartup ? options.StateDirectory : null)
        };
    }

    /// <summary>给日志/CLI 输出用的一句话描述。</summary>
    public static string Describe(IProgressStore store, FidmOptions options) => store switch
    {
        SqliteProgressStore sqlite => $"SQLite {sqlite.DatabasePath}",
        JsonProgressStore => $"JSON 目录 {options.StateDirectory}",
        _ => store.GetType().Name
    };
}
