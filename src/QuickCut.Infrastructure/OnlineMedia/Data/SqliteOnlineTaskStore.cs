using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Services;

namespace QuickCut.Infrastructure.OnlineMedia.Data;

/// <summary>下载任务 / 下载缓存记录的 SQLite 存储（与主库同一数据库文件，独立表 download_tasks）。</summary>
public sealed class SqliteOnlineTaskStore : IOnlineTaskStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public string DatabasePath { get; }

    public SqliteOnlineTaskStore(string databasePath)
    {
        DatabasePath = databasePath;
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 8000;";
        await pragma.ExecuteNonQueryAsync(ct);
        return conn;
    }

    private static SqliteCommand Cmd(SqliteConnection conn, string sql, params (string Name, object? Value)[] ps)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in ps)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        await _initLock.WaitAsync(ct);
        try
        {
            if (_initialized) return;
            await using var conn = await OpenAsync(ct);
            await using (var wal = conn.CreateCommand())
            {
                wal.CommandText = "PRAGMA journal_mode = WAL;";
                await wal.ExecuteNonQueryAsync(ct);
            }
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = SchemaSql;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await EnsureColumnsAsync(conn, ct);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS download_tasks (
            id TEXT PRIMARY KEY,
            url TEXT NOT NULL,
            platform TEXT NOT NULL DEFAULT 'unknown',
            remote_id TEXT NOT NULL DEFAULT '',
            extractor TEXT NOT NULL DEFAULT '',
            title TEXT NOT NULL DEFAULT '',
            uploader TEXT NOT NULL DEFAULT '',
            duration_ms INTEGER NOT NULL DEFAULT 0,
            thumbnail_url TEXT NULL,
            thumbnail_path TEXT NULL,
            format_selector TEXT NOT NULL DEFAULT 'best',
            format_label TEXT NOT NULL DEFAULT '',
            extension TEXT NULL,
            video_width INTEGER NOT NULL DEFAULT 0,
            video_height INTEGER NOT NULL DEFAULT 0,
            estimated_size_bytes INTEGER NULL,
            status TEXT NOT NULL DEFAULT 'ready',
            progress_percent REAL NOT NULL DEFAULT 0,
            downloaded_bytes INTEGER NULL,
            total_bytes INTEGER NULL,
            speed_bps REAL NULL,
            eta_seconds REAL NULL,
            phase TEXT NOT NULL DEFAULT '等待下载',
            file_path TEXT NULL,
            file_size_bytes INTEGER NOT NULL DEFAULT 0,
            error_message TEXT NULL,
            error_detail TEXT NULL,
            source_video_id TEXT NULL,
            sort_order INTEGER NOT NULL DEFAULT 0,
            in_queue INTEGER NOT NULL DEFAULT 1,
            formats_json TEXT NOT NULL DEFAULT '[]',
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            started_at TEXT NULL,
            completed_at TEXT NULL,
            media_mode TEXT NOT NULL DEFAULT 'video',
            audio_format TEXT NOT NULL DEFAULT 'original'
        );
        CREATE INDEX IF NOT EXISTS ix_download_tasks_remote ON download_tasks(platform, remote_id);
        CREATE INDEX IF NOT EXISTS ix_download_tasks_status ON download_tasks(status);
        CREATE INDEX IF NOT EXISTS ix_download_tasks_sort ON download_tasks(sort_order, created_at);
        CREATE INDEX IF NOT EXISTS ix_download_tasks_queue ON download_tasks(in_queue);
        """;

    /// <summary>轻量迁移：旧数据库补上媒体模式 / 音频格式列（视频 / 仅音频模式）。</summary>
    private static async Task EnsureColumnsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var info = conn.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(download_tasks)";
            await using var r = await info.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) existing.Add(r.GetString(1));
        }
        foreach (var (name, ddl) in new[]
                 {
                     ("media_mode", "ALTER TABLE download_tasks ADD COLUMN media_mode TEXT NOT NULL DEFAULT 'video'"),
                     ("audio_format", "ALTER TABLE download_tasks ADD COLUMN audio_format TEXT NOT NULL DEFAULT 'original'")
                 })
        {
            if (existing.Contains(name)) continue;
            await using var alter = conn.CreateCommand();
            alter.CommandText = ddl;
            await alter.ExecuteNonQueryAsync(ct);
        }
    }

    private const string SelectColumns = """
        SELECT id, url, platform, remote_id, extractor, title, uploader, duration_ms, thumbnail_url, thumbnail_path,
               format_selector, format_label, extension, video_width, video_height, estimated_size_bytes,
               status, progress_percent, downloaded_bytes, total_bytes, speed_bps, eta_seconds, phase,
               file_path, file_size_bytes, error_message, error_detail, source_video_id, sort_order, in_queue,
               formats_json, created_at, updated_at, started_at, completed_at, media_mode, audio_format
        FROM download_tasks
        """;

    public async Task<IReadOnlyList<DownloadTask>> GetTasksAsync(bool includeRemoved = false, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenAsync(ct);
        var sql = SelectColumns + (includeRemoved ? "" : " WHERE in_queue = 1") + " ORDER BY sort_order ASC, created_at ASC";
        await using var cmd = Cmd(conn, sql);
        var list = new List<DownloadTask>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(ReadTask(r));
        return list;
    }

    public async Task<DownloadTask?> GetTaskAsync(string id, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, SelectColumns + " WHERE id = $id LIMIT 1", ("$id", id));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadTask(r) : null;
    }

    public async Task<DownloadTask?> FindByRemoteAsync(OnlinePlatform platform, string remoteId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remoteId)) return null;
        await InitializeAsync(ct);
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn,
            SelectColumns + " WHERE platform = $p AND remote_id = $r AND in_queue = 1 ORDER BY sort_order ASC LIMIT 1",
            ("$p", platform.ToKey()), ("$r", remoteId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadTask(r) : null;
    }

    public async Task<DownloadTask?> FindCompletedByRemoteAsync(OnlinePlatform platform, string remoteId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remoteId)) return null;
        await InitializeAsync(ct);
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn,
            SelectColumns + " WHERE platform = $p AND remote_id = $r AND status = 'completed' AND file_path IS NOT NULL ORDER BY completed_at DESC LIMIT 1",
            ("$p", platform.ToKey()), ("$r", remoteId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadTask(r) : null;
    }

    public async Task AddAsync(DownloadTask task, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO download_tasks (
                id, url, platform, remote_id, extractor, title, uploader, duration_ms, thumbnail_url, thumbnail_path,
                format_selector, format_label, extension, video_width, video_height, estimated_size_bytes,
                status, progress_percent, downloaded_bytes, total_bytes, speed_bps, eta_seconds, phase,
                file_path, file_size_bytes, error_message, error_detail, source_video_id, sort_order, in_queue,
                formats_json, created_at, updated_at, started_at, completed_at, media_mode, audio_format)
            VALUES (
                $id, $url, $platform, $remote_id, $extractor, $title, $uploader, $duration_ms, $thumbnail_url, $thumbnail_path,
                $format_selector, $format_label, $extension, $video_width, $video_height, $estimated_size_bytes,
                $status, $progress_percent, $downloaded_bytes, $total_bytes, $speed_bps, $eta_seconds, $phase,
                $file_path, $file_size_bytes, $error_message, $error_detail, $source_video_id, $sort_order, $in_queue,
                $formats_json, $created_at, $updated_at, $started_at, $completed_at, $media_mode, $audio_format)
            """;
        BindTask(cmd, task);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UpdateAsync(DownloadTask task, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE download_tasks SET
                url = $url, platform = $platform, remote_id = $remote_id, extractor = $extractor, title = $title,
                uploader = $uploader, duration_ms = $duration_ms, thumbnail_url = $thumbnail_url, thumbnail_path = $thumbnail_path,
                format_selector = $format_selector, format_label = $format_label, extension = $extension,
                video_width = $video_width, video_height = $video_height, estimated_size_bytes = $estimated_size_bytes,
                status = $status, progress_percent = $progress_percent, downloaded_bytes = $downloaded_bytes,
                total_bytes = $total_bytes, speed_bps = $speed_bps, eta_seconds = $eta_seconds, phase = $phase,
                file_path = $file_path, file_size_bytes = $file_size_bytes, error_message = $error_message,
                error_detail = $error_detail, source_video_id = $source_video_id, sort_order = $sort_order,
                in_queue = $in_queue, formats_json = $formats_json, created_at = $created_at, updated_at = $updated_at,
                started_at = $started_at, completed_at = $completed_at, media_mode = $media_mode, audio_format = $audio_format
            WHERE id = $id
            """;
        BindTask(cmd, task);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "DELETE FROM download_tasks WHERE id = $id", ("$id", id));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> GetNextSortOrderAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "SELECT COALESCE(MAX(sort_order), 0) FROM download_tasks");
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? 1 : Convert.ToInt32(value, CultureInfo.InvariantCulture) + 1;
    }

    public async Task<int> RecoverInterruptedAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE download_tasks SET
                status = 'failed',
                phase = '下载中断',
                error_message = '上次下载被意外中断，可重试继续下载。',
                speed_bps = NULL,
                eta_seconds = NULL,
                updated_at = $now
            WHERE status = 'downloading'
            """;
        cmd.Parameters.AddWithValue("$now", ToText(now));
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void BindTask(SqliteCommand cmd, DownloadTask t)
    {
        cmd.Parameters.AddWithValue("$id", t.Id);
        cmd.Parameters.AddWithValue("$url", t.Url ?? "");
        cmd.Parameters.AddWithValue("$platform", t.Platform.ToKey());
        cmd.Parameters.AddWithValue("$remote_id", t.RemoteId ?? "");
        cmd.Parameters.AddWithValue("$extractor", t.Extractor ?? "");
        cmd.Parameters.AddWithValue("$title", t.Title ?? "");
        cmd.Parameters.AddWithValue("$uploader", t.Uploader ?? "");
        cmd.Parameters.AddWithValue("$duration_ms", t.DurationMs);
        cmd.Parameters.AddWithValue("$thumbnail_url", (object?)t.ThumbnailUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$thumbnail_path", (object?)t.ThumbnailPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$format_selector", string.IsNullOrWhiteSpace(t.FormatSelector) ? "best" : t.FormatSelector);
        cmd.Parameters.AddWithValue("$format_label", t.FormatLabel ?? "");
        cmd.Parameters.AddWithValue("$extension", (object?)t.Extension ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$video_width", t.VideoWidth);
        cmd.Parameters.AddWithValue("$video_height", t.VideoHeight);
        cmd.Parameters.AddWithValue("$estimated_size_bytes", (object?)t.EstimatedSizeBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", StatusKey(t.Status));
        cmd.Parameters.AddWithValue("$progress_percent", t.ProgressPercent);
        cmd.Parameters.AddWithValue("$downloaded_bytes", (object?)t.DownloadedBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$total_bytes", (object?)t.TotalBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$speed_bps", (object?)t.SpeedBps ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$eta_seconds", (object?)t.EtaSeconds ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$phase", string.IsNullOrWhiteSpace(t.Phase) ? "等待下载" : t.Phase);
        cmd.Parameters.AddWithValue("$file_path", (object?)t.FilePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$file_size_bytes", t.FileSizeBytes);
        cmd.Parameters.AddWithValue("$error_message", (object?)t.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$error_detail", (object?)t.ErrorDetail ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$source_video_id", (object?)t.SourceVideoId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sort_order", t.SortOrder);
        cmd.Parameters.AddWithValue("$in_queue", t.InQueue ? 1 : 0);
        cmd.Parameters.AddWithValue("$formats_json", JsonSerializer.Serialize(t.Formats ?? new List<MediaFormat>(), JsonOptions));
        cmd.Parameters.AddWithValue("$created_at", ToText(t.CreatedAt));
        cmd.Parameters.AddWithValue("$updated_at", ToText(t.UpdatedAt));
        cmd.Parameters.AddWithValue("$started_at", t.StartedAt.HasValue ? ToText(t.StartedAt.Value) : DBNull.Value);
        cmd.Parameters.AddWithValue("$completed_at", t.CompletedAt.HasValue ? ToText(t.CompletedAt.Value) : DBNull.Value);
        cmd.Parameters.AddWithValue("$media_mode", t.MediaMode == MediaMode.Audio ? "audio" : "video");
        cmd.Parameters.AddWithValue("$audio_format", string.IsNullOrWhiteSpace(t.AudioFormat) ? "original" : t.AudioFormat.Trim().ToLowerInvariant());
    }

    private static DownloadTask ReadTask(SqliteDataReader r)
    {
        var task = new DownloadTask
        {
            Id = r.GetString(0),
            Url = r.GetString(1),
            Platform = OnlinePlatformExtensions.ParseKey(r.GetString(2)),
            RemoteId = r.GetString(3),
            Extractor = r.GetString(4),
            Title = r.GetString(5),
            Uploader = r.GetString(6),
            DurationMs = r.GetInt64(7),
            ThumbnailUrl = r.IsDBNull(8) ? null : r.GetString(8),
            ThumbnailPath = r.IsDBNull(9) ? null : r.GetString(9),
            FormatSelector = r.GetString(10),
            FormatLabel = r.GetString(11),
            Extension = r.IsDBNull(12) ? null : r.GetString(12),
            VideoWidth = r.GetInt32(13),
            VideoHeight = r.GetInt32(14),
            EstimatedSizeBytes = r.IsDBNull(15) ? null : r.GetInt64(15),
            Status = ParseStatus(r.GetString(16)),
            ProgressPercent = r.GetDouble(17),
            DownloadedBytes = r.IsDBNull(18) ? null : r.GetInt64(18),
            TotalBytes = r.IsDBNull(19) ? null : r.GetInt64(19),
            SpeedBps = r.IsDBNull(20) ? null : r.GetDouble(20),
            EtaSeconds = r.IsDBNull(21) ? null : r.GetDouble(21),
            Phase = r.GetString(22),
            FilePath = r.IsDBNull(23) ? null : r.GetString(23),
            FileSizeBytes = r.GetInt64(24),
            ErrorMessage = r.IsDBNull(25) ? null : r.GetString(25),
            ErrorDetail = r.IsDBNull(26) ? null : r.GetString(26),
            SourceVideoId = r.IsDBNull(27) ? null : r.GetString(27),
            SortOrder = r.GetInt32(28),
            InQueue = r.GetInt32(29) != 0,
            Formats = ParseFormats(r.IsDBNull(30) ? null : r.GetString(30)),
            CreatedAt = FromText(r.GetString(31)),
            UpdatedAt = FromText(r.GetString(32)),
            StartedAt = r.IsDBNull(33) ? null : FromText(r.GetString(33)),
            CompletedAt = r.IsDBNull(34) ? null : FromText(r.GetString(34)),
            MediaMode = r.IsDBNull(35) || !string.Equals(r.GetString(35), "audio", StringComparison.OrdinalIgnoreCase) ? MediaMode.Video : MediaMode.Audio,
            AudioFormat = r.IsDBNull(36) ? "original" : r.GetString(36)
        };
        return task;
    }

    private static List<MediaFormat> ParseFormats(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<MediaFormat>();
        try
        {
            return JsonSerializer.Deserialize<List<MediaFormat>>(json, JsonOptions) ?? new List<MediaFormat>();
        }
        catch
        {
            return new List<MediaFormat>();
        }
    }

    private static string StatusKey(DownloadStatus status) => status switch
    {
        DownloadStatus.Ready => "ready",
        DownloadStatus.Downloading => "downloading",
        DownloadStatus.Completed => "completed",
        DownloadStatus.Failed => "failed",
        DownloadStatus.Cancelled => "cancelled",
        _ => "ready"
    };

    private static DownloadStatus ParseStatus(string key) => key switch
    {
        "ready" => DownloadStatus.Ready,
        "downloading" => DownloadStatus.Downloading,
        "completed" => DownloadStatus.Completed,
        "failed" => DownloadStatus.Failed,
        "cancelled" => DownloadStatus.Cancelled,
        _ => DownloadStatus.Ready
    };

    private static string ToText(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset FromText(string text)
    {
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
            ? value
            : DateTimeOffset.Now;
    }
}
