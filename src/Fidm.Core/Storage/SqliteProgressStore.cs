using Fidm.Core.Models;
using Microsoft.Data.Sqlite;

namespace Fidm.Core.Storage;

/// <summary>
/// SQLite 持久化：一个库文件装全部任务，替代「一任务一文件」的 JSON 快照。
///
/// 换掉 JSON 的三个理由：
/// 1. 启动恢复要扫全目录、逐文件反序列化；任务上千后这段是秒级到十秒级的等待。
/// 2. 每次 flush 都是整份快照重写（含全部 segments）；SQLite 只写变化的行。
/// 3. 两个进程（CLI 与 API）同时写同一目录会互相覆盖整份快照；SQLite 有事务与写锁。
///
/// 并发模型：进程内单连接 + 信号量串行（写本来就是串行的，多连接只会换来 SQLITE_BUSY）；
/// 跨进程靠 WAL + busy_timeout 排队，不会写坏库 —— 但两边内存里的任务表仍各自独立，
/// 这是进程内状态的问题，不是存储层能解决的。
/// </summary>
public sealed class SqliteProgressStore : IProgressStore, IAsyncDisposable
{
    /// <summary>
    /// 1：只有 HTTP 任务。2：加 BT（Kind / infohash / piece 位图）。
    /// 升级走「缺列就 ADD COLUMN」而不是整表重建——老库里的断点是用户真实的下载进度。
    /// </summary>
    private const int SchemaVersion = 2;

    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _databasePath;

    private bool _disposed;

    /// <summary>
    /// <c>SQLitePCLRaw.bundle_e_sqlite3</c> 只提供原生库，provider 必须显式装载一次；
    /// 放在静态构造函数里，保证任意线程首次触碰本类型时已经就绪。
    /// </summary>
    static SqliteProgressStore()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    /// <param name="databasePath">库文件路径，父目录不存在会自动创建。</param>
    /// <param name="legacyJsonDirectory">
    /// 旧版 JSON 快照目录。库为空时把其中的 <c>*.json</c> 导入后移到子目录归档，避免丢掉断点。
    /// 传 null 表示不迁移。
    /// </param>
    public SqliteProgressStore(string databasePath, string? legacyJsonDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        _databasePath = Path.GetFullPath(databasePath);
        var dir = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // 自己持有唯一连接，交给池管理只会让句柄生命周期不可控。
            Pooling = false
        }.ToString());

        _connection.Open();

        Configure();
        CreateSchema();

        if (!string.IsNullOrEmpty(legacyJsonDirectory))
        {
            ImportLegacyJson(legacyJsonDirectory);
        }
    }

    public string DatabasePath => _databasePath;

    /// <summary>本次构造从旧 JSON 快照导入的任务数，0 表示没有迁移发生。</summary>
    public int ImportedFromJson { get; private set; }

    public async Task SaveAsync(DownloadJob job, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);

        // 快照必须在锁内做：worker 仍在改 Segment.End / Done，
        // 边读边写会拿到撕裂状态（Done 已加、End 还没回填之类）。
        DownloadJob snapshot;
        List<Segment> segments;

        lock (job.Segments)
        {
            segments = job.Segments
                .Select(s => new Segment { Start = s.Start, End = s.End, Done = s.Done, State = s.State })
                .ToList();

            snapshot = new DownloadJob
            {
                Id = job.Id,
                Kind = job.Kind,
                Url = job.Url,
                FilePath = job.FilePath,
                SaveDirectory = job.SaveDirectory,
                InfoHash = job.InfoHash,
                TorrentName = job.TorrentName,
                PieceLength = job.PieceLength,
                PieceCount = job.PieceCount,
                PiecesDone = job.PiecesDone,
                PieceBitmap = job.PieceBitmap,
                TotalBytes = job.TotalBytes,
                SupportsRange = job.SupportsRange,
                ETag = job.ETag,
                LastModified = job.LastModified,
                Status = job.Status,
                ExpectedHash = job.ExpectedHash,
                ActualHash = job.ActualHash,
                HashVerified = job.HashVerified,
                HashError = job.HashError,
                CreatedAt = job.CreatedAt,
                Error = job.Error
            };
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // IMMEDIATE：一开始就拿写锁，避免「先读后写」的锁升级在多进程下变成死锁。
            using var tx = _connection.BeginTransaction(deferred: false);

            UpsertJob(tx, snapshot);
            ReplaceSegments(tx, snapshot.Id, segments);

            tx.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DownloadJob?> LoadAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(id)) return null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            DownloadJob? job = null;

            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = SelectJobColumns + " WHERE Id = $id;";
                cmd.Parameters.AddWithValue("$id", id);

                using var reader = cmd.ExecuteReader();
                if (reader.Read()) job = ReadJob(reader);
            }

            if (job is null) return null;

            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT Start, End, Done, State FROM segments WHERE JobId = $id ORDER BY Seq;";
                cmd.Parameters.AddWithValue("$id", id);

                using var reader = cmd.ExecuteReader();
                while (reader.Read()) job.Segments.Add(ReadSegment(reader));
            }

            return job;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 一次查完全部任务与其分段，不做 N+1。行数上千时这是一条顺序扫描 + 一次索引查找。
    /// </summary>
    public async Task<IReadOnlyList<DownloadJob>> LoadAllAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var jobs = new List<DownloadJob>();
            var index = new Dictionary<string, DownloadJob>(StringComparer.Ordinal);

            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = SelectJobColumns + " ORDER BY CreatedAt ASC;";

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();

                    var job = ReadJob(reader);
                    // 缺 Id 或 Url 的行无法恢复，直接忽略而不是让整轮失败。
                    if (string.IsNullOrEmpty(job.Id) || string.IsNullOrEmpty(job.Url)) continue;

                    jobs.Add(job);
                    index[job.Id] = job;
                }
            }

            using (var cmd = _connection.CreateCommand())
            {
                // 只取本次需要的分段，避免全表扫描历史遗留的孤儿行。
                cmd.CommandText = """
                    SELECT JobId, Start, End, Done, State FROM segments
                    WHERE JobId IN (SELECT Id FROM jobs)
                    ORDER BY JobId, Seq;
                    """;

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();

                    var jobId = reader.GetString(0);
                    if (!index.TryGetValue(jobId, out var job)) continue;

                    job.Segments.Add(new Segment
                    {
                        Start = reader.GetInt64(1),
                        End = reader.GetInt64(2),
                        Done = reader.GetInt64(3),
                        State = (SegmentState)reader.GetInt32(4)
                    });
                }
            }

            return jobs;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(id)) return;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var tx = _connection.BeginTransaction(deferred: false);

            // 显式删分段，不依赖外键级联：外键要每个连接开 PRAGMA，漏一次就留孤儿行。
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM segments WHERE JobId = $id;";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }

            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM jobs WHERE Id = $id;";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 清理已结束的历史任务（Completed / Canceled）。SQLite 版最容易踩的坑是库无限增长，
    /// 而 JSON 版删文件很直观，容易忘了这里也要清。
    /// </summary>
    /// <returns>删除的任务数。</returns>
    public async Task<int> PruneFinishedAsync(TimeSpan olderThan, CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.UtcNow.Subtract(olderThan).ToUnixTimeMilliseconds();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var tx = _connection.BeginTransaction(deferred: false);

            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    DELETE FROM segments WHERE JobId IN (
                        SELECT Id FROM jobs
                        WHERE Status IN ($completed, $canceled) AND UpdatedAt < $cutoff
                    );
                    """;
                cmd.Parameters.AddWithValue("$completed", (int)JobStatus.Completed);
                cmd.Parameters.AddWithValue("$canceled", (int)JobStatus.Canceled);
                cmd.Parameters.AddWithValue("$cutoff", cutoff);
                cmd.ExecuteNonQuery();
            }

            int removed;
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    DELETE FROM jobs
                    WHERE Status IN ($completed, $canceled) AND UpdatedAt < $cutoff;
                    """;
                cmd.Parameters.AddWithValue("$completed", (int)JobStatus.Completed);
                cmd.Parameters.AddWithValue("$canceled", (int)JobStatus.Canceled);
                cmd.Parameters.AddWithValue("$cutoff", cutoff);
                removed = cmd.ExecuteNonQuery();
            }

            tx.Commit();

            // 删了大批行之后页不会自动还给文件系统，VACUUM 才是真缩容。
            if (removed > 0) Vacuum();

            return removed;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;

            // 关闭前把 WAL 合并回主库并截断：否则 -wal 一直挂着，
            // 主 .db 文件里看不到最新进度，备份只拷 .db 就会丢数据。
            try
            {
                Execute("PRAGMA wal_checkpoint(TRUNCATE);");
            }
            catch (SqliteException)
            {
                // 别的进程还连着时截断会失败，不是错误：WAL 下次照常重放。
            }

            _connection.Close();
            _connection.Dispose();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    // ---------- 内部实现 ----------

    private const string SelectJobColumns = """
        SELECT Id, Url, FilePath, TotalBytes, SupportsRange, ETag, LastModified, Status,
               HashAlgorithm, HashHex, HashSource, ActualHash, HashVerified, HashError,
               CreatedAt, Error,
               Kind, InfoHash, TorrentName, SaveDirectory, PieceLength, PieceCount,
               PiecesDone, PieceBitmap
        FROM jobs
        """;

    private void Configure()
    {
        // WAL：读写不互斥，崩溃后靠 -wal 文件恢复；NORMAL 下只在 checkpoint 时 fsync，
        // 断点续传场景丢最后几秒进度可接受（末尾有哈希校验兜底）。
        Execute("PRAGMA journal_mode = WAL;");
        Execute("PRAGMA synchronous = NORMAL;");
        Execute("PRAGMA temp_store = MEMORY;");
        // 跨进程排队上限：CLI 与 API 同时写时，让对方等而不是直接抛 SQLITE_BUSY。
        Execute("PRAGMA busy_timeout = 5000;");
    }

    private void CreateSchema()
    {
        using var tx = _connection.BeginTransaction(deferred: false);

        Execute("""
            CREATE TABLE IF NOT EXISTS jobs (
                Id            TEXT    NOT NULL PRIMARY KEY,
                Url           TEXT    NOT NULL,
                FilePath      TEXT    NOT NULL,
                TotalBytes    INTEGER NOT NULL,
                SupportsRange INTEGER NOT NULL,
                ETag          TEXT,
                LastModified  TEXT,
                Status        INTEGER NOT NULL,
                HashAlgorithm TEXT,
                HashHex       TEXT,
                HashSource    TEXT,
                ActualHash    TEXT,
                HashVerified  INTEGER,
                HashError     TEXT,
                CreatedAt     INTEGER NOT NULL,
                UpdatedAt     INTEGER NOT NULL,
                Error         TEXT,
                Kind          INTEGER NOT NULL DEFAULT 0,
                InfoHash      TEXT,
                TorrentName   TEXT,
                SaveDirectory TEXT,
                PieceLength   INTEGER NOT NULL DEFAULT 0,
                PieceCount    INTEGER NOT NULL DEFAULT 0,
                PiecesDone    INTEGER NOT NULL DEFAULT 0,
                PieceBitmap   TEXT
            );
            """, tx);

        // v1 建的库不会因为上面的 CREATE IF NOT EXISTS 多出列，必须逐列补。
        MigrateJobColumns(tx);

        Execute("""
            CREATE TABLE IF NOT EXISTS segments (
                JobId TEXT    NOT NULL,
                Seq   INTEGER NOT NULL,
                Start INTEGER NOT NULL,
                End   INTEGER NOT NULL,
                Done  INTEGER NOT NULL,
                State INTEGER NOT NULL,
                PRIMARY KEY (JobId, Seq)
            ) WITHOUT ROWID;
            """, tx);

        // 恢复时按 CreatedAt 排序；清理时按 Status + UpdatedAt 过滤。
        Execute("CREATE INDEX IF NOT EXISTS ix_jobs_created ON jobs(CreatedAt);", tx);
        Execute("CREATE INDEX IF NOT EXISTS ix_jobs_status ON jobs(Status, UpdatedAt);", tx);

        Execute($"PRAGMA user_version = {SchemaVersion};", tx);

        tx.Commit();
    }

    /// <summary>
    /// 给 v1 的库补齐 BT 需要的列。ADD COLUMN 是元数据操作，百万行也不重建表，
    /// 老任务的 Kind 默认 0（HTTP），语义正好对得上。
    /// </summary>
    private void MigrateJobColumns(SqliteTransaction tx)
    {
        HashSet<string> existing;
        using (var cmd = _connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "PRAGMA table_info(jobs);";

            existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) existing.Add(reader.GetString(1));
        }

        void Add(string name, string definition)
        {
            if (existing.Contains(name)) return;
            Execute($"ALTER TABLE jobs ADD COLUMN {name} {definition};", tx);
        }

        Add("Kind", "INTEGER NOT NULL DEFAULT 0");
        Add("InfoHash", "TEXT");
        Add("TorrentName", "TEXT");
        Add("SaveDirectory", "TEXT");
        Add("PieceLength", "INTEGER NOT NULL DEFAULT 0");
        Add("PieceCount", "INTEGER NOT NULL DEFAULT 0");
        Add("PiecesDone", "INTEGER NOT NULL DEFAULT 0");
        Add("PieceBitmap", "TEXT");
    }

    private void UpsertJob(SqliteTransaction tx, DownloadJob job)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO jobs (
                Id, Url, FilePath, TotalBytes, SupportsRange, ETag, LastModified, Status,
                HashAlgorithm, HashHex, HashSource, ActualHash, HashVerified, HashError,
                CreatedAt, UpdatedAt, Error,
                Kind, InfoHash, TorrentName, SaveDirectory, PieceLength, PieceCount,
                PiecesDone, PieceBitmap
            ) VALUES (
                $id, $url, $path, $total, $range, $etag, $lastmod, $status,
                $halgo, $hhex, $hsrc, $actual, $verified, $herr,
                $created, $updated, $error,
                $kind, $infohash, $tname, $savedir, $plen, $pcount,
                $pdone, $pbitmap
            )
            ON CONFLICT(Id) DO UPDATE SET
                Url           = excluded.Url,
                FilePath      = excluded.FilePath,
                TotalBytes    = excluded.TotalBytes,
                SupportsRange = excluded.SupportsRange,
                ETag          = excluded.ETag,
                LastModified  = excluded.LastModified,
                Status        = excluded.Status,
                HashAlgorithm = excluded.HashAlgorithm,
                HashHex       = excluded.HashHex,
                HashSource    = excluded.HashSource,
                ActualHash    = excluded.ActualHash,
                HashVerified  = excluded.HashVerified,
                HashError     = excluded.HashError,
                UpdatedAt     = excluded.UpdatedAt,
                Error         = excluded.Error,
                Kind          = excluded.Kind,
                InfoHash      = excluded.InfoHash,
                TorrentName   = excluded.TorrentName,
                SaveDirectory = excluded.SaveDirectory,
                PieceLength   = excluded.PieceLength,
                PieceCount    = excluded.PieceCount,
                PiecesDone    = excluded.PiecesDone,
                PieceBitmap   = excluded.PieceBitmap;
            """;

        cmd.Parameters.AddWithValue("$id", job.Id);
        cmd.Parameters.AddWithValue("$url", job.Url);
        cmd.Parameters.AddWithValue("$path", job.FilePath);
        cmd.Parameters.AddWithValue("$total", job.TotalBytes);
        cmd.Parameters.AddWithValue("$range", job.SupportsRange ? 1 : 0);
        AddNullable(cmd, "$etag", job.ETag);
        AddNullable(cmd, "$lastmod", job.LastModified);
        cmd.Parameters.AddWithValue("$status", (int)job.Status);
        AddNullable(cmd, "$halgo", job.ExpectedHash?.Algorithm);
        AddNullable(cmd, "$hhex", job.ExpectedHash?.Hex);
        AddNullable(cmd, "$hsrc", job.ExpectedHash?.Source);
        AddNullable(cmd, "$actual", job.ActualHash);
        // 三态：null=未比对，0=不一致，1=一致。别用 AddWithValue(bool?) —— null 会写成 NULL 但 bool 会走 0/1，这里显式转换。
        AddNullable(cmd, "$verified", job.HashVerified is null ? null : job.HashVerified.Value ? 1 : 0);
        AddNullable(cmd, "$herr", job.HashError);
        cmd.Parameters.AddWithValue("$created", job.CreatedAt.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        AddNullable(cmd, "$error", job.Error);

        cmd.Parameters.AddWithValue("$kind", (int)job.Kind);
        AddNullable(cmd, "$infohash", job.InfoHash);
        AddNullable(cmd, "$tname", job.TorrentName);
        AddNullable(cmd, "$savedir", job.SaveDirectory);
        cmd.Parameters.AddWithValue("$plen", job.PieceLength);
        cmd.Parameters.AddWithValue("$pcount", job.PieceCount);
        cmd.Parameters.AddWithValue("$pdone", job.PiecesDone);
        AddNullable(cmd, "$pbitmap", job.PieceBitmap);

        cmd.ExecuteNonQuery();
    }

    private void ReplaceSegments(SqliteTransaction tx, string jobId, List<Segment> segments)
    {
        // 分段会分裂、合并、增删，逐段 upsert 反而要处理「消失的段」。
        // 段数是个位到几十的量级，整体替换更简单且不会留残行。
        using (var del = _connection.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM segments WHERE JobId = $id;";
            del.Parameters.AddWithValue("$id", jobId);
            del.ExecuteNonQuery();
        }

        if (segments.Count == 0) return;

        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO segments (JobId, Seq, Start, End, Done, State)
            VALUES ($id, $seq, $start, $end, $done, $state);
            """;

        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pSeq = cmd.Parameters.Add("$seq", SqliteType.Integer);
        var pStart = cmd.Parameters.Add("$start", SqliteType.Integer);
        var pEnd = cmd.Parameters.Add("$end", SqliteType.Integer);
        var pDone = cmd.Parameters.Add("$done", SqliteType.Integer);
        var pState = cmd.Parameters.Add("$state", SqliteType.Integer);

        pId.Value = jobId;

        for (var i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            pSeq.Value = i;
            pStart.Value = s.Start;
            pEnd.Value = s.End;
            pDone.Value = s.Done;
            pState.Value = (int)s.State;
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 按列名取值而不是按下标：BT 那一批列是后加的，下标一改就静默串列，
    /// 而串列的后果是把 infohash 当成文件名写进界面。
    /// </summary>
    private static DownloadJob ReadJob(SqliteDataReader r)
    {
        string? Text(string column) => r.IsDBNull(r.GetOrdinal(column)) ? null : r.GetString(r.GetOrdinal(column));

        var job = new DownloadJob
        {
            Id = r.GetString(r.GetOrdinal("Id")),
            Url = r.GetString(r.GetOrdinal("Url")),
            FilePath = r.GetString(r.GetOrdinal("FilePath")),
            TotalBytes = r.GetInt64(r.GetOrdinal("TotalBytes")),
            SupportsRange = r.GetInt32(r.GetOrdinal("SupportsRange")) != 0,
            ETag = Text("ETag"),
            LastModified = Text("LastModified"),
            Status = (JobStatus)r.GetInt32(r.GetOrdinal("Status")),
            ActualHash = Text("ActualHash"),
            HashVerified = r.IsDBNull(r.GetOrdinal("HashVerified"))
                ? null
                : r.GetInt32(r.GetOrdinal("HashVerified")) != 0,
            HashError = Text("HashError"),
            Error = Text("Error"),
            Kind = (JobKind)r.GetInt32(r.GetOrdinal("Kind")),
            InfoHash = Text("InfoHash"),
            TorrentName = Text("TorrentName"),
            SaveDirectory = Text("SaveDirectory"),
            PieceLength = r.GetInt32(r.GetOrdinal("PieceLength")),
            PieceCount = r.GetInt32(r.GetOrdinal("PieceCount")),
            PiecesDone = r.GetInt32(r.GetOrdinal("PiecesDone")),
            PieceBitmap = Text("PieceBitmap")
        };

        // 时间以 UTC 毫秒存储，取出来转本地再交给上层显示。
        job.CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(r.GetOrdinal("CreatedAt"))).ToLocalTime();

        // 三者齐全才算一条有效的期望哈希；缺任何一项都当作「无期望值」，
        // 否则会出现 Algorithm 有值、Hex 为空的半残对象，校验时直接抛异常。
        var algorithm = Text("HashAlgorithm");
        var hex = Text("HashHex");
        if (algorithm is not null && hex is not null)
        {
            job.ExpectedHash = new HashSpec
            {
                Algorithm = algorithm,
                Hex = hex,
                Source = Text("HashSource") ?? "user"
            };
        }

        return job;
    }

    private static Segment ReadSegment(SqliteDataReader r) => new()
    {
        Start = r.GetInt64(0),
        End = r.GetInt64(1),
        Done = r.GetInt64(2),
        State = (SegmentState)r.GetInt32(3)
    };

    /// <summary>
    /// 把旧版 JSON 快照导入库，成功后移到 <c>legacy-json/</c> 归档（不删，便于回滚）。
    /// 只在库为空时执行，避免每次启动重复导入。
    /// </summary>
    private void ImportLegacyJson(string jsonDirectory)
    {
        if (!Directory.Exists(jsonDirectory)) return;

        var files = Directory.GetFiles(jsonDirectory, "*.json");
        if (files.Length == 0) return;

        using (var cmd = _connection.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM jobs;";
            if (Convert.ToInt64(cmd.ExecuteScalar()) > 0) return;
        }

        var archive = Path.Combine(jsonDirectory, "legacy-json");
        var imported = 0;

        using var tx = _connection.BeginTransaction(deferred: false);

        foreach (var file in files)
        {
            DownloadJob? job;
            try
            {
                var bytes = File.ReadAllBytes(file);
                job = System.Text.Json.JsonSerializer.Deserialize<DownloadJob>(
                    bytes, JsonProgressStore.JsonOptions);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
            {
                // 损坏的快照：留着不动，让人能自己看一眼；不阻塞其余任务迁移。
                continue;
            }

            if (job is null || string.IsNullOrEmpty(job.Id) || string.IsNullOrEmpty(job.Url)) continue;
            if (!string.Equals(Path.GetFileNameWithoutExtension(file), job.Id, StringComparison.OrdinalIgnoreCase))
                continue;

            UpsertJob(tx, job);
            ReplaceSegments(tx, job.Id, job.Segments);
            imported++;
        }

        tx.Commit();

        ImportedFromJson = imported;
        if (imported == 0) return;

        Directory.CreateDirectory(archive);
        foreach (var file in files)
        {
            try
            {
                File.Move(file, Path.Combine(archive, Path.GetFileName(file)), overwrite: true);
            }
            catch (IOException)
            {
                // 归档失败不影响已导入的数据，留着下次再说。
            }
        }
    }

    private void Vacuum()
    {
        try
        {
            Execute("PRAGMA wal_checkpoint(TRUNCATE);");
            Execute("VACUUM;");
        }
        catch (SqliteException)
        {
            // VACUUM 需要独占锁：别的进程正在读时跳过，下次清理再缩容。
        }
    }

    private void Execute(string sql, SqliteTransaction? tx = null)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void AddNullable(SqliteCommand cmd, string name, object? value) =>
        cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
}
