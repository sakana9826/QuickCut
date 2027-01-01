using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.Services;

namespace QuickCut.Infrastructure.Data;

public sealed class QuickCutRepository : IQuickCutRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public string DatabasePath { get; }

    public QuickCutRepository(string databasePath)
    {
        DatabasePath = databasePath;
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true
        }.ToString();
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 8000;";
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

            // 轻量迁移：旧数据库补上在线视频来源相关列（source / online_task_id / platform）
            await EnsureVideoColumnsAsync(conn, ct);

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

            await using (var projectCmd = conn.CreateCommand())
            {
                projectCmd.Transaction = tx;
                projectCmd.CommandText = "INSERT OR IGNORE INTO project (id, input_dir, output_dir, current_video_id, updated_at) VALUES (1, '', '', NULL, $now)";
                projectCmd.Parameters.AddWithValue("$now", NowText());
                await projectCmd.ExecuteNonQueryAsync(ct);
            }

            long tagCount;
            await using (var countCmd = conn.CreateCommand())
            {
                countCmd.Transaction = tx;
                countCmd.CommandText = "SELECT COUNT(*) FROM tags";
                tagCount = (long)(await countCmd.ExecuteScalarAsync(ct))!;
            }

            if (tagCount == 0)
            {
                var defaults = DefaultData.CreateDefaultTags();
                for (int i = 0; i < defaults.Count; i++)
                {
                    var t = defaults[i];
                    t.SortOrder = i;
                    await using var ins = conn.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText = "INSERT INTO tags (id, name, color_hex, sort_order, include_in_filename, created_at) VALUES ($id, $name, $color, $sort, $inc, $now)";
                    ins.Parameters.AddWithValue("$id", t.Id);
                    ins.Parameters.AddWithValue("$name", t.Name);
                    ins.Parameters.AddWithValue("$color", t.ColorHex);
                    ins.Parameters.AddWithValue("$sort", t.SortOrder);
                    ins.Parameters.AddWithValue("$inc", t.IncludeInFileName ? 1 : 0);
                    ins.Parameters.AddWithValue("$now", NowText());
                    await ins.ExecuteNonQueryAsync(ct);
                }
            }

            await tx.CommitAsync(ct);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS videos (
            id TEXT PRIMARY KEY,
            file_path TEXT NOT NULL,
            file_name TEXT NOT NULL,
            base_name TEXT NOT NULL,
            extension TEXT NOT NULL,
            sort_index INTEGER NOT NULL DEFAULT 0,
            duration_ms INTEGER NOT NULL DEFAULT 0,
            video_codec TEXT NULL,
            audio_codec TEXT NULL,
            width INTEGER NOT NULL DEFAULT 0,
            height INTEGER NOT NULL DEFAULT 0,
            avg_fps REAL NOT NULL DEFAULT 0,
            nominal_fps REAL NOT NULL DEFAULT 0,
            is_vfr INTEGER NOT NULL DEFAULT 0,
            file_size_bytes INTEGER NOT NULL DEFAULT 0,
            status INTEGER NOT NULL DEFAULT 0,
            playback_position_ms INTEGER NOT NULL DEFAULT 0,
            in_point_ms INTEGER NULL,
            out_point_ms INTEGER NULL,
            next_clip_number INTEGER NOT NULL DEFAULT 1,
            error_message TEXT NULL,
            updated_at TEXT NOT NULL,
            source TEXT NOT NULL DEFAULT 'local',
            online_task_id TEXT NULL,
            platform TEXT NULL,
            task_id TEXT NULL,
            result_type TEXT NOT NULL DEFAULT 'none',
            exported_result_type TEXT NOT NULL DEFAULT 'none',
            exported_at TEXT NULL,
            output_file_path TEXT NULL,
            completed_at TEXT NULL,
            source_mtime_utc INTEGER NOT NULL DEFAULT 0
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_videos_file_path ON videos(file_path COLLATE NOCASE);

        CREATE TABLE IF NOT EXISTS tasks (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            task_type TEXT NOT NULL DEFAULT 'local_folder',
            media_type TEXT NOT NULL DEFAULT 'video',
            source TEXT NOT NULL DEFAULT '',
            output_dir TEXT NOT NULL DEFAULT '',
            recursive INTEGER NOT NULL DEFAULT 0,
            status TEXT NOT NULL DEFAULT 'waiting',
            progress REAL NOT NULL DEFAULT 0,
            current_item_id TEXT NULL,
            last_error TEXT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            last_accessed_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS project (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            input_dir TEXT NOT NULL DEFAULT '',
            output_dir TEXT NOT NULL DEFAULT '',
            current_video_id TEXT NULL REFERENCES videos(id) ON DELETE SET NULL,
            updated_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS tags (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL UNIQUE COLLATE NOCASE,
            color_hex TEXT NOT NULL,
            sort_order INTEGER NOT NULL DEFAULT 0,
            include_in_filename INTEGER NOT NULL DEFAULT 1,
            created_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS tag_presets (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL UNIQUE COLLATE NOCASE,
            tag_ids TEXT NOT NULL,
            sort_order INTEGER NOT NULL DEFAULT 0,
            updated_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS clips (
            id TEXT PRIMARY KEY,
            video_id TEXT NOT NULL REFERENCES videos(id) ON DELETE CASCADE,
            number INTEGER NOT NULL,
            start_ms INTEGER NOT NULL,
            end_ms INTEGER NOT NULL,
            actual_start_ms INTEGER NOT NULL,
            actual_end_ms INTEGER NOT NULL,
            file_name TEXT NOT NULL,
            thumbnail_path TEXT NULL,
            export_status INTEGER NOT NULL DEFAULT 0,
            export_error TEXT NULL,
            temp_path TEXT NULL,
            exported_path TEXT NULL,
            exported_at TEXT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_clips_video_number ON clips(video_id, number);
        CREATE INDEX IF NOT EXISTS idx_clips_video ON clips(video_id, number);

        CREATE TABLE IF NOT EXISTS clip_tags (
            clip_id TEXT NOT NULL REFERENCES clips(id) ON DELETE CASCADE,
            tag_id TEXT NOT NULL REFERENCES tags(id) ON DELETE CASCADE,
            sort_order INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (clip_id, tag_id)
        );

        CREATE TABLE IF NOT EXISTS settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        """;

    private static string NowText() => DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);

    private static async Task EnsureVideoColumnsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var info = conn.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(videos)";
            await using var r = await info.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) existing.Add(r.GetString(1));
        }
        bool exportedColumnAdded = false;
        foreach (var (name, ddl) in new[]
                 {
                     ("source", "ALTER TABLE videos ADD COLUMN source TEXT NOT NULL DEFAULT 'local'"),
                     ("online_task_id", "ALTER TABLE videos ADD COLUMN online_task_id TEXT NULL"),
                     ("platform", "ALTER TABLE videos ADD COLUMN platform TEXT NULL"),
                     ("task_id", "ALTER TABLE videos ADD COLUMN task_id TEXT NULL"),
                     ("result_type", "ALTER TABLE videos ADD COLUMN result_type TEXT NOT NULL DEFAULT 'none'"),
                     ("output_file_path", "ALTER TABLE videos ADD COLUMN output_file_path TEXT NULL"),
                     ("completed_at", "ALTER TABLE videos ADD COLUMN completed_at TEXT NULL"),
                     ("source_mtime_utc", "ALTER TABLE videos ADD COLUMN source_mtime_utc INTEGER NOT NULL DEFAULT 0"),
                     ("exported_result_type", "ALTER TABLE videos ADD COLUMN exported_result_type TEXT NOT NULL DEFAULT 'none'"),
                     ("exported_at", "ALTER TABLE videos ADD COLUMN exported_at TEXT NULL")
                 })
        {
            if (existing.Contains(name)) continue;
            await using var alter = conn.CreateCommand();
            alter.CommandText = ddl;
            await alter.ExecuteNonQueryAsync(ct);
            if (name == "exported_result_type") exportedColumnAdded = true;
        }
        // 旧版本（≤1.3.8）点「保留 / 放弃」即同步导出成功：升级时把这些已完成记录视为「已导出」，
        // 决定（result_type）保留不动，之后由重扫/确认处理复核输出文件是否仍存在。
        if (exportedColumnAdded)
        {
            await using var backfill = conn.CreateCommand();
            backfill.CommandText = "UPDATE videos SET exported_result_type = result_type, exported_at = COALESCE(completed_at, updated_at) WHERE result_type <> 'none'";
            await backfill.ExecuteNonQueryAsync(ct);
        }
        // 依赖 task_id 列的索引必须在补列之后创建（旧库升级路径）
        await using (var idx = conn.CreateCommand())
        {
            idx.CommandText = "CREATE INDEX IF NOT EXISTS idx_videos_task ON videos(task_id, sort_index)";
            await idx.ExecuteNonQueryAsync(ct);
        }
    }

    private static string? DateText(DateTimeOffset? d) => d?.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return DateTimeOffset.Now;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)
            ? d
            : DateTimeOffset.Now;
    }

    private static DateTimeOffset? ParseNullableDate(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : ParseDate(text);

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    // ---------------- Project ----------------

    public async Task<ProjectState> GetProjectAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "SELECT input_dir, output_dir, current_video_id, updated_at FROM project WHERE id = 1");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (await r.ReadAsync(ct))
        {
            return new ProjectState
            {
                InputDirectory = r.IsDBNull(0) ? "" : r.GetString(0),
                OutputDirectory = r.IsDBNull(1) ? "" : r.GetString(1),
                CurrentVideoId = r.IsDBNull(2) ? null : r.GetString(2),
                UpdatedAt = ParseDate(r.IsDBNull(3) ? null : r.GetString(3))
            };
        }
        return new ProjectState();
    }

    public async Task SaveProjectAsync(ProjectState project, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn,
            "UPDATE project SET input_dir = $in, output_dir = $out, current_video_id = $cur, updated_at = $now WHERE id = 1",
            ("$in", project.InputDirectory ?? ""), ("$out", project.OutputDirectory ?? ""),
            ("$cur", project.CurrentVideoId), ("$now", NowText()));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ResetProjectDataAsync(string inputDirectory, string outputDirectory, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            // 切换本地项目时只清理「旧版单一本地项目」的视频与片段（task_id 为空）；
            // 在线视频任务、以及新版多任务列表里的本地文件夹任务及其片段不受影响
            del.CommandText = "DELETE FROM clips WHERE video_id IN (SELECT id FROM videos WHERE source = 'local' AND task_id IS NULL); DELETE FROM videos WHERE source = 'local' AND task_id IS NULL;";
            await del.ExecuteNonQueryAsync(ct);
        }
        await using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "UPDATE project SET input_dir = $in, output_dir = $out, current_video_id = NULL, updated_at = $now WHERE id = 1";
            upd.Parameters.AddWithValue("$in", inputDirectory ?? "");
            upd.Parameters.AddWithValue("$out", outputDirectory ?? "");
            upd.Parameters.AddWithValue("$now", NowText());
            await upd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task UpdateProjectFoldersAsync(string inputDirectory, string outputDirectory, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn,
            "UPDATE project SET input_dir = $in, output_dir = $out, updated_at = $now WHERE id = 1",
            ("$in", inputDirectory ?? ""), ("$out", outputDirectory ?? ""), ("$now", NowText()));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetCurrentVideoAsync(string? videoId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "UPDATE project SET current_video_id = $cur, updated_at = $now WHERE id = 1",
            ("$cur", videoId), ("$now", NowText()));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------- Videos ----------------

    private const string VideoSelect = """
        SELECT id, file_path, file_name, base_name, extension, sort_index, duration_ms, video_codec, audio_codec,
               width, height, avg_fps, nominal_fps, is_vfr, file_size_bytes, status, playback_position_ms,
               in_point_ms, out_point_ms, next_clip_number, error_message, updated_at,
               source, online_task_id, platform, task_id,
               result_type, exported_result_type, exported_at, output_file_path, completed_at, source_mtime_utc
        FROM videos
        """;

    private static VideoItem ReadVideo(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        FilePath = r.GetString(1),
        FileName = r.GetString(2),
        BaseName = r.GetString(3),
        Extension = r.GetString(4),
        SortIndex = r.GetInt32(5),
        DurationMs = r.GetInt64(6),
        VideoCodec = r.IsDBNull(7) ? null : r.GetString(7),
        AudioCodec = r.IsDBNull(8) ? null : r.GetString(8),
        Width = r.GetInt32(9),
        Height = r.GetInt32(10),
        AvgFps = r.GetDouble(11),
        NominalFps = r.GetDouble(12),
        IsVfr = r.GetInt32(13) != 0,
        FileSizeBytes = r.GetInt64(14),
        Status = (VideoStatus)r.GetInt32(15),
        PlaybackPositionMs = r.GetInt64(16),
        InPointMs = r.IsDBNull(17) ? null : r.GetInt64(17),
        OutPointMs = r.IsDBNull(18) ? null : r.GetInt64(18),
        NextClipNumber = r.GetInt32(19),
        ErrorMessage = r.IsDBNull(20) ? null : r.GetString(20),
        UpdatedAt = ParseDate(r.IsDBNull(21) ? null : r.GetString(21)),
        Source = r.IsDBNull(22) || !string.Equals(r.GetString(22), "online", StringComparison.OrdinalIgnoreCase) ? VideoSource.Local : VideoSource.Online,
        OnlineTaskId = r.IsDBNull(23) ? null : r.GetString(23),
        Platform = r.IsDBNull(24) ? null : r.GetString(24),
        TaskId = r.IsDBNull(25) ? null : r.GetString(25),
        ResultKind = r.IsDBNull(26) ? VideoResultKind.None : ClipExportStatusExtensions.ParseResultKey(r.GetString(26)),
        ExportedResultKind = r.IsDBNull(27) ? VideoResultKind.None : ClipExportStatusExtensions.ParseResultKey(r.GetString(27)),
        ExportedAt = ParseNullableDate(r.IsDBNull(28) ? null : r.GetString(28)),
        OutputFilePath = r.IsDBNull(29) ? null : r.GetString(29),
        CompletedAt = ParseNullableDate(r.IsDBNull(30) ? null : r.GetString(30)),
        SourceModifiedUtcTicks = r.IsDBNull(31) ? 0 : r.GetInt64(31)
    };

    public async Task<IReadOnlyList<VideoItem>> GetVideosAsync(VideoSource source = VideoSource.Local, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        // 旧版单一本地项目只包含 task_id 为空的本地视频；多任务列表中的本地文件夹任务通过 GetVideosByTaskAsync 读取
        await using var cmd = Cmd(conn, VideoSelect + " WHERE source = $src AND task_id IS NULL ORDER BY sort_index, id", ("$src", SourceKey(source)));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<VideoItem>();
        while (await r.ReadAsync(ct)) list.Add(ReadVideo(r));
        return list;
    }

    public async Task<IReadOnlyList<VideoItem>> GetVideosByTaskAsync(string taskId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, VideoSelect + " WHERE task_id = $tid ORDER BY sort_index, id", ("$tid", taskId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<VideoItem>();
        while (await r.ReadAsync(ct)) list.Add(ReadVideo(r));
        return list;
    }

    public async Task<VideoItem?> GetVideoAsync(string id, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, VideoSelect + " WHERE id = $id", ("$id", id));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadVideo(r) : null;
    }

    public async Task<VideoItem?> GetVideoByPathAsync(string filePath, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, VideoSelect + " WHERE file_path = $path COLLATE NOCASE", ("$path", filePath));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadVideo(r) : null;
    }

    private static string SourceKey(VideoSource source) => source == VideoSource.Online ? "online" : "local";

    public async Task AddVideoAsync(VideoItem v, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO videos (id, file_path, file_name, base_name, extension, sort_index, duration_ms, video_codec, audio_codec,
                width, height, avg_fps, nominal_fps, is_vfr, file_size_bytes, status, playback_position_ms, in_point_ms, out_point_ms,
                next_clip_number, error_message, updated_at, source, online_task_id, platform, task_id,
                result_type, exported_result_type, exported_at, output_file_path, completed_at, source_mtime_utc)
            VALUES ($id, $path, $fileName, $base, $ext, $sort, $dur, $vc, $ac, $w, $h, $avgFps, $nomFps, $vfr, $size, $status,
                $pos, $inp, $outp, $next, $err, $now, $source, $taskId, $platform, $taskIdLocal,
                $resultType, $exportedResultType, $exportedAt, $outputPath, $completedAt, $sourceMtime)
            """;
        AddVideoParams(cmd, v);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void AddVideoParams(SqliteCommand cmd, VideoItem v)
    {
        cmd.Parameters.AddWithValue("$id", v.Id);
        cmd.Parameters.AddWithValue("$path", v.FilePath);
        cmd.Parameters.AddWithValue("$fileName", v.FileName);
        cmd.Parameters.AddWithValue("$base", v.BaseName);
        cmd.Parameters.AddWithValue("$ext", v.Extension);
        cmd.Parameters.AddWithValue("$sort", v.SortIndex);
        cmd.Parameters.AddWithValue("$dur", v.DurationMs);
        cmd.Parameters.AddWithValue("$vc", (object?)v.VideoCodec ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ac", (object?)v.AudioCodec ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$w", v.Width);
        cmd.Parameters.AddWithValue("$h", v.Height);
        cmd.Parameters.AddWithValue("$avgFps", v.AvgFps);
        cmd.Parameters.AddWithValue("$nomFps", v.NominalFps);
        cmd.Parameters.AddWithValue("$vfr", v.IsVfr ? 1 : 0);
        cmd.Parameters.AddWithValue("$size", v.FileSizeBytes);
        cmd.Parameters.AddWithValue("$status", (int)v.Status);
        cmd.Parameters.AddWithValue("$pos", v.PlaybackPositionMs);
        cmd.Parameters.AddWithValue("$inp", (object?)v.InPointMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$outp", (object?)v.OutPointMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$next", v.NextClipNumber);
        cmd.Parameters.AddWithValue("$err", (object?)v.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateText(v.UpdatedAt) ?? NowText());
        cmd.Parameters.AddWithValue("$source", SourceKey(v.Source));
        cmd.Parameters.AddWithValue("$taskId", (object?)v.OnlineTaskId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$platform", (object?)v.Platform ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$taskIdLocal", (object?)v.TaskId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$resultType", v.ResultKind.ToKey());
        cmd.Parameters.AddWithValue("$exportedResultType", v.ExportedResultKind.ToKey());
        cmd.Parameters.AddWithValue("$exportedAt", (object?)DateText(v.ExportedAt) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$outputPath", (object?)v.OutputFilePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$completedAt", (object?)DateText(v.CompletedAt) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sourceMtime", v.SourceModifiedUtcTicks);
    }

    public async Task UpdateVideoAsync(VideoItem v, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE videos SET file_path = $path, file_name = $fileName, base_name = $base, extension = $ext, sort_index = $sort,
                duration_ms = $dur, video_codec = $vc, audio_codec = $ac, width = $w, height = $h, avg_fps = $avgFps,
                nominal_fps = $nomFps, is_vfr = $vfr, file_size_bytes = $size, status = $status, playback_position_ms = $pos,
                in_point_ms = $inp, out_point_ms = $outp, next_clip_number = $next, error_message = $err, updated_at = $now,
                source = $source, online_task_id = $taskId, platform = $platform, task_id = $taskIdLocal,
                result_type = $resultType, exported_result_type = $exportedResultType, exported_at = $exportedAt,
                output_file_path = $outputPath, completed_at = $completedAt,
                source_mtime_utc = $sourceMtime
            WHERE id = $id
            """;
        AddVideoParams(cmd, v);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteVideosAsync(IEnumerable<string> ids, CancellationToken ct = default)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0) return;
        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        foreach (var id in idList)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM videos WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    // ---------------- Clips ----------------

    private const string ClipSelect = """
        SELECT id, video_id, number, start_ms, end_ms, actual_start_ms, actual_end_ms, file_name, thumbnail_path,
               export_status, export_error, temp_path, exported_path, exported_at, created_at, updated_at
        FROM clips
        """;

    private static ClipItem ReadClip(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        VideoId = r.GetString(1),
        Number = r.GetInt32(2),
        StartMs = r.GetInt64(3),
        EndMs = r.GetInt64(4),
        ActualStartMs = r.GetInt64(5),
        ActualEndMs = r.GetInt64(6),
        FileName = r.GetString(7),
        ThumbnailPath = r.IsDBNull(8) ? null : r.GetString(8),
        ExportStatus = (ClipExportStatus)r.GetInt32(9),
        ExportError = r.IsDBNull(10) ? null : r.GetString(10),
        TempPath = r.IsDBNull(11) ? null : r.GetString(11),
        ExportedPath = r.IsDBNull(12) ? null : r.GetString(12),
        ExportedAt = ParseNullableDate(r.IsDBNull(13) ? null : r.GetString(13)),
        CreatedAt = ParseDate(r.IsDBNull(14) ? null : r.GetString(14)),
        UpdatedAt = ParseDate(r.IsDBNull(15) ? null : r.GetString(15))
    };

    private static async Task<List<TagDefinition>> LoadClipTagsAsync(SqliteConnection conn, SqliteTransaction? tx, string clipId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT t.id, t.name, t.color_hex, t.sort_order, t.include_in_filename
            FROM clip_tags ct JOIN tags t ON t.id = ct.tag_id
            WHERE ct.clip_id = $cid
            ORDER BY ct.sort_order, t.sort_order
            """;
        cmd.Parameters.AddWithValue("$cid", clipId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var tags = new List<TagDefinition>();
        while (await r.ReadAsync(ct))
        {
            tags.Add(new TagDefinition
            {
                Id = r.GetString(0),
                Name = r.GetString(1),
                ColorHex = r.GetString(2),
                SortOrder = r.GetInt32(3),
                IncludeInFileName = r.GetInt32(4) != 0
            });
        }
        return tags;
    }

    public async Task<IReadOnlyList<ClipItem>> GetClipsAsync(string videoId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var clips = new List<ClipItem>();
        await using (var cmd = Cmd(conn, ClipSelect + " WHERE video_id = $vid ORDER BY number", ("$vid", videoId)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct)) clips.Add(ReadClip(r));
        }
        foreach (var clip in clips)
            clip.Tags = await LoadClipTagsAsync(conn, null, clip.Id, ct);
        return clips;
    }

    public async Task<ClipItem?> GetClipAsync(string clipId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        ClipItem? clip = null;
        await using (var cmd = Cmd(conn, ClipSelect + " WHERE id = $id", ("$id", clipId)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct)) clip = ReadClip(r);
        }
        if (clip is not null) clip.Tags = await LoadClipTagsAsync(conn, null, clip.Id, ct);
        return clip;
    }

    public async Task<IReadOnlyList<ClipItem>> GetAllClipsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var clips = new List<ClipItem>();
        await using (var cmd = Cmd(conn, ClipSelect + " ORDER BY video_id, number"))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct)) clips.Add(ReadClip(r));
        }
        foreach (var clip in clips)
            clip.Tags = await LoadClipTagsAsync(conn, null, clip.Id, ct);
        return clips;
    }

    private static void AddClipParams(SqliteCommand cmd, ClipItem c)
    {
        cmd.Parameters.AddWithValue("$id", c.Id);
        cmd.Parameters.AddWithValue("$vid", c.VideoId);
        cmd.Parameters.AddWithValue("$num", c.Number);
        cmd.Parameters.AddWithValue("$start", c.StartMs);
        cmd.Parameters.AddWithValue("$end", c.EndMs);
        cmd.Parameters.AddWithValue("$actualStart", c.ActualStartMs);
        cmd.Parameters.AddWithValue("$actualEnd", c.ActualEndMs);
        cmd.Parameters.AddWithValue("$fileName", c.FileName);
        cmd.Parameters.AddWithValue("$thumb", (object?)c.ThumbnailPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", (int)c.ExportStatus);
        cmd.Parameters.AddWithValue("$err", (object?)c.ExportError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$temp", (object?)c.TempPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$exportedPath", (object?)c.ExportedPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$exportedAt", (object?)DateText(c.ExportedAt) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", DateText(c.CreatedAt) ?? NowText());
        cmd.Parameters.AddWithValue("$updated", DateText(c.UpdatedAt) ?? NowText());
    }

    private static async Task ReplaceClipTagsAsync(SqliteConnection conn, SqliteTransaction tx, string clipId, IEnumerable<string> tagIds, CancellationToken ct)
    {
        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM clip_tags WHERE clip_id = $cid";
            del.Parameters.AddWithValue("$cid", clipId);
            await del.ExecuteNonQueryAsync(ct);
        }
        int order = 0;
        foreach (var tagId in tagIds)
        {
            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR IGNORE INTO clip_tags (clip_id, tag_id, sort_order) VALUES ($cid, $tid, $ord)";
            ins.Parameters.AddWithValue("$cid", clipId);
            ins.Parameters.AddWithValue("$tid", tagId);
            ins.Parameters.AddWithValue("$ord", order++);
            await ins.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task AddClipAsync(ClipItem c, IEnumerable<string> tagIds, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO clips (id, video_id, number, start_ms, end_ms, actual_start_ms, actual_end_ms, file_name, thumbnail_path,
                    export_status, export_error, temp_path, exported_path, exported_at, created_at, updated_at)
                VALUES ($id, $vid, $num, $start, $end, $actualStart, $actualEnd, $fileName, $thumb,
                    $status, $err, $temp, $exportedPath, $exportedAt, $created, $updated)
                """;
            AddClipParams(cmd, c);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await ReplaceClipTagsAsync(conn, tx, c.Id, tagIds, ct);
        await tx.CommitAsync(ct);
    }

    public async Task UpdateClipAsync(ClipItem c, IEnumerable<string>? tagIds = null, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE clips SET video_id = $vid, number = $num, start_ms = $start, end_ms = $end, actual_start_ms = $actualStart,
                    actual_end_ms = $actualEnd, file_name = $fileName, thumbnail_path = $thumb, export_status = $status,
                    export_error = $err, temp_path = $temp, exported_path = $exportedPath, exported_at = $exportedAt,
                    created_at = $created, updated_at = $updated
                WHERE id = $id
                """;
            AddClipParams(cmd, c);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        if (tagIds is not null) await ReplaceClipTagsAsync(conn, tx, c.Id, tagIds, ct);
        await tx.CommitAsync(ct);
    }

    public async Task DeleteClipAsync(string clipId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "DELETE FROM clips WHERE id = $id", ("$id", clipId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<ClipItem>> RecoverInterruptedExportsAsync(DateTimeOffset now, string errorMessage, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        var affected = new List<ClipItem>();
        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = ClipSelect + " WHERE export_status = $st ORDER BY video_id, number";
            sel.Parameters.AddWithValue("$st", (int)ClipExportStatus.Exporting);
            await using var r = await sel.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) affected.Add(ReadClip(r));
        }
        foreach (var clip in affected)
        {
            clip.ExportStatus = ClipExportStatus.Failed;
            clip.ExportError = errorMessage;
            clip.UpdatedAt = now;
            await using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE clips SET export_status = $st, export_error = $err, updated_at = $now WHERE id = $id";
            upd.Parameters.AddWithValue("$st", (int)ClipExportStatus.Failed);
            upd.Parameters.AddWithValue("$err", errorMessage);
            upd.Parameters.AddWithValue("$now", DateText(now) ?? NowText());
            upd.Parameters.AddWithValue("$id", clip.Id);
            await upd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return affected;
    }

    // ---------------- Tags ----------------

    public async Task<IReadOnlyList<TagDefinition>> GetTagsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "SELECT id, name, color_hex, sort_order, include_in_filename FROM tags ORDER BY sort_order, name COLLATE NOCASE");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<TagDefinition>();
        while (await r.ReadAsync(ct))
        {
            list.Add(new TagDefinition
            {
                Id = r.GetString(0),
                Name = r.GetString(1),
                ColorHex = r.GetString(2),
                SortOrder = r.GetInt32(3),
                IncludeInFileName = r.GetInt32(4) != 0
            });
        }
        return list;
    }

    public async Task AddTagAsync(TagDefinition tag, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO tags (id, name, color_hex, sort_order, include_in_filename, created_at) VALUES ($id, $name, $color, $sort, $inc, $now)";
        cmd.Parameters.AddWithValue("$id", tag.Id);
        cmd.Parameters.AddWithValue("$name", tag.Name);
        cmd.Parameters.AddWithValue("$color", tag.ColorHex);
        cmd.Parameters.AddWithValue("$sort", tag.SortOrder);
        cmd.Parameters.AddWithValue("$inc", tag.IncludeInFileName ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", NowText());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UpdateTagAsync(TagDefinition tag, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE tags SET name = $name, color_hex = $color, sort_order = $sort, include_in_filename = $inc WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", tag.Id);
        cmd.Parameters.AddWithValue("$name", tag.Name);
        cmd.Parameters.AddWithValue("$color", tag.ColorHex);
        cmd.Parameters.AddWithValue("$sort", tag.SortOrder);
        cmd.Parameters.AddWithValue("$inc", tag.IncludeInFileName ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteTagAsync(string tagId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "DELETE FROM tags WHERE id = $id", ("$id", tagId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SaveTagOrderAsync(IEnumerable<TagDefinition> tags, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        int order = 0;
        foreach (var tag in tags)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE tags SET sort_order = $sort WHERE id = $id";
            cmd.Parameters.AddWithValue("$sort", order++);
            cmd.Parameters.AddWithValue("$id", tag.Id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    // ---------------- Presets ----------------

    public async Task<IReadOnlyList<TagPreset>> GetPresetsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "SELECT id, name, tag_ids, sort_order FROM tag_presets ORDER BY sort_order, name COLLATE NOCASE");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<TagPreset>();
        while (await r.ReadAsync(ct))
        {
            var preset = new TagPreset
            {
                Id = r.GetString(0),
                Name = r.GetString(1),
                SortOrder = r.GetInt32(3)
            };
            try { preset.TagIds = JsonSerializer.Deserialize<List<string>>(r.GetString(2)) ?? new List<string>(); }
            catch { preset.TagIds = new List<string>(); }
            list.Add(preset);
        }
        return list;
    }

    public async Task SavePresetAsync(TagPreset preset, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO tag_presets (id, name, tag_ids, sort_order, updated_at) VALUES ($id, $name, $tags, $sort, $now)
            ON CONFLICT(id) DO UPDATE SET name = excluded.name, tag_ids = excluded.tag_ids, sort_order = excluded.sort_order, updated_at = excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$id", preset.Id);
        cmd.Parameters.AddWithValue("$name", preset.Name);
        cmd.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(preset.TagIds));
        cmd.Parameters.AddWithValue("$sort", preset.SortOrder);
        cmd.Parameters.AddWithValue("$now", NowText());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeletePresetAsync(string presetId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "DELETE FROM tag_presets WHERE id = $id", ("$id", presetId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------- Settings ----------------

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "SELECT value FROM settings WHERE key = $k", ("$k", key));
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : (string)value;
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------- Tasks（本地文件夹任务 / 统一任务列表持久化）----------------

    private const string TaskSelect = """
        SELECT id, name, task_type, media_type, source, output_dir, recursive, status, progress,
               current_item_id, last_error, created_at, updated_at, last_accessed_at
        FROM tasks
        """;

    private static ProjectTask ReadTask(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        Name = r.GetString(1),
        TaskType = string.Equals(r.GetString(2), "online_media", StringComparison.OrdinalIgnoreCase) ? ProjectTaskType.OnlineMedia : ProjectTaskType.LocalFolder,
        MediaType = string.Equals(r.GetString(3), "audio", StringComparison.OrdinalIgnoreCase) ? MediaMode.Audio : MediaMode.Video,
        Source = r.IsDBNull(4) ? "" : r.GetString(4),
        OutputDirectory = r.IsDBNull(5) ? "" : r.GetString(5),
        Recursive = r.GetInt32(6) != 0,
        Status = ProjectTaskStatuses.ParseKey(r.IsDBNull(7) ? null : r.GetString(7)),
        Progress = r.GetDouble(8),
        CurrentItemId = r.IsDBNull(9) ? null : r.GetString(9),
        LastError = r.IsDBNull(10) ? null : r.GetString(10),
        CreatedAt = ParseDate(r.IsDBNull(11) ? null : r.GetString(11)),
        UpdatedAt = ParseDate(r.IsDBNull(12) ? null : r.GetString(12)),
        LastAccessedAt = ParseDate(r.IsDBNull(13) ? null : r.GetString(13))
    };

    private static string TaskTypeKey(ProjectTaskType t) => t == ProjectTaskType.OnlineMedia ? "online_media" : "local_folder";
    private static string MediaTypeKey(MediaMode m) => m == MediaMode.Audio ? "audio" : "video";

    public async Task<IReadOnlyList<ProjectTask>> GetTasksAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, TaskSelect + " ORDER BY last_accessed_at DESC, id");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<ProjectTask>();
        while (await r.ReadAsync(ct)) list.Add(ReadTask(r));
        return list;
    }

    public async Task<ProjectTask?> GetTaskAsync(string id, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, TaskSelect + " WHERE id = $id", ("$id", id));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadTask(r) : null;
    }

    public async Task UpsertTaskAsync(ProjectTask t, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO tasks (id, name, task_type, media_type, source, output_dir, recursive, status, progress,
                current_item_id, last_error, created_at, updated_at, last_accessed_at)
            VALUES ($id, $name, $type, $media, $src, $out, $rec, $status, $progress, $cur, $err, $created, $updated, $accessed)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name, task_type = excluded.task_type, media_type = excluded.media_type,
                source = excluded.source, output_dir = excluded.output_dir, recursive = excluded.recursive,
                status = excluded.status, progress = excluded.progress, current_item_id = excluded.current_item_id,
                last_error = excluded.last_error, updated_at = excluded.updated_at, last_accessed_at = excluded.last_accessed_at
            """;
        cmd.Parameters.AddWithValue("$id", t.Id);
        cmd.Parameters.AddWithValue("$name", t.Name ?? "");
        cmd.Parameters.AddWithValue("$type", TaskTypeKey(t.TaskType));
        cmd.Parameters.AddWithValue("$media", MediaTypeKey(t.MediaType));
        cmd.Parameters.AddWithValue("$src", t.Source ?? "");
        cmd.Parameters.AddWithValue("$out", t.OutputDirectory ?? "");
        cmd.Parameters.AddWithValue("$rec", t.Recursive ? 1 : 0);
        cmd.Parameters.AddWithValue("$status", t.Status.ToKey());
        cmd.Parameters.AddWithValue("$progress", t.Progress);
        cmd.Parameters.AddWithValue("$cur", (object?)t.CurrentItemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$err", (object?)t.LastError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", DateText(t.CreatedAt) ?? NowText());
        cmd.Parameters.AddWithValue("$updated", DateText(t.UpdatedAt) ?? NowText());
        cmd.Parameters.AddWithValue("$accessed", DateText(t.LastAccessedAt) ?? NowText());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>删除任务记录及其任务内视频与片段记录；不会删除任何磁盘上的源文件或已导出文件。</summary>
    public async Task DeleteTaskAsync(string id, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM clips WHERE video_id IN (SELECT id FROM videos WHERE task_id = $tid); DELETE FROM videos WHERE task_id = $tid; DELETE FROM tasks WHERE id = $tid;";
            del.Parameters.AddWithValue("$tid", id);
            await del.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }
}