using System.IO;
using HearthLens.App.Analytics;
using Microsoft.Data.Sqlite;

namespace HearthLens.App.Events;

public sealed class MotionEventStore
{
    private readonly string _databasePath;
    private readonly string _snapshotsRoot;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public MotionEventStore()
    {
        var appDataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HearthLens");

        _databasePath = Path.Combine(appDataRoot, "events.db");
        _snapshotsRoot = Path.Combine(appDataRoot, "Events");
    }

    public string EventsDirectory => _snapshotsRoot;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        Directory.CreateDirectory(_snapshotsRoot);

        await using var connection = CreateConnection();
        await connection.OpenAsync();

        var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS MotionEvents (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                EventKey TEXT NOT NULL DEFAULT '',
                CameraName TEXT NOT NULL,
                CameraPath TEXT NOT NULL,
                OccurredAtUtc TEXT NOT NULL,
                ChangedAreaRatio REAL NOT NULL,
                FaceCount INTEGER NOT NULL DEFAULT 0,
                SnapshotPath TEXT NOT NULL,
                ClipPath TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_MotionEvents_OccurredAtUtc
                ON MotionEvents (OccurredAtUtc DESC);
            """;
        await command.ExecuteNonQueryAsync();
        await EnsureColumnAsync(connection, "EventKey", "TEXT NOT NULL DEFAULT ''");
        await EnsureColumnAsync(connection, "ClipPath", "TEXT NULL");
        await EnsureColumnAsync(connection, "FaceCount", "INTEGER NOT NULL DEFAULT 0");
    }

    public async Task<MotionEventRecord> SaveAsync(
        string cameraName,
        string cameraPath,
        MotionDetectionResult result,
        int faceCount)
    {
        ArgumentNullException.ThrowIfNull(result.SnapshotJpeg);
        if (result.EventKey is null)
        {
            throw new ArgumentException("A motion event key is required.", nameof(result));
        }

        await _writeLock.WaitAsync();
        try
        {
            var dateDirectory = Path.Combine(
                _snapshotsRoot,
                result.Timestamp.LocalDateTime.ToString("yyyy-MM-dd"));
            Directory.CreateDirectory(dateDirectory);

            var safeCameraName = string.Concat(
                cameraName.Select(character =>
                    Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
            var fileName =
                $"{result.Timestamp.LocalDateTime:HH-mm-ss-fff}_{safeCameraName}_{Guid.NewGuid():N}.jpg";
            var snapshotPath = Path.Combine(dateDirectory, fileName);

            await File.WriteAllBytesAsync(snapshotPath, result.SnapshotJpeg);

            await using var connection = CreateConnection();
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO MotionEvents (
                    EventKey,
                    CameraName,
                    CameraPath,
                    OccurredAtUtc,
                    ChangedAreaRatio,
                    FaceCount,
                    SnapshotPath)
                VALUES (
                    $eventKey,
                    $cameraName,
                    $cameraPath,
                    $occurredAtUtc,
                    $changedAreaRatio,
                    $faceCount,
                    $snapshotPath);
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$eventKey", result.EventKey.Value.ToString("D"));
            command.Parameters.AddWithValue("$cameraName", cameraName);
            command.Parameters.AddWithValue("$cameraPath", cameraPath);
            command.Parameters.AddWithValue(
                "$occurredAtUtc",
                result.Timestamp.UtcDateTime.ToString("O"));
            command.Parameters.AddWithValue("$changedAreaRatio", result.ChangedAreaRatio);
            command.Parameters.AddWithValue("$faceCount", faceCount);
            command.Parameters.AddWithValue("$snapshotPath", snapshotPath);

            var id = (long)(await command.ExecuteScalarAsync() ?? 0L);
            return new MotionEventRecord(
                id,
                result.EventKey.Value,
                cameraName,
                cameraPath,
                result.Timestamp,
                result.ChangedAreaRatio,
                faceCount,
                snapshotPath,
                null);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<MotionEventRecord>> GetRecentAsync(int limit = 50)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                Id,
                EventKey,
                CameraName,
                CameraPath,
                OccurredAtUtc,
                ChangedAreaRatio,
                FaceCount,
                SnapshotPath,
                ClipPath
            FROM MotionEvents
            ORDER BY OccurredAtUtc DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);

        var records = new List<MotionEventRecord>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            records.Add(
                new MotionEventRecord(
                    reader.GetInt64(0),
                    Guid.TryParse(reader.GetString(1), out var eventKey)
                        ? eventKey
                        : Guid.Empty,
                    reader.GetString(2),
                    reader.GetString(3),
                    DateTimeOffset.Parse(reader.GetString(4)),
                    reader.GetDouble(5),
                    reader.GetInt32(6),
                    reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return records;
    }

    public async Task UpdateClipPathAsync(Guid eventKey, string clipPath)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE MotionEvents
                SET ClipPath = $clipPath
                WHERE EventKey = $eventKey;
                """;
            command.Parameters.AddWithValue("$clipPath", clipPath);
            command.Parameters.AddWithValue("$eventKey", eventKey.ToString("D"));
            await command.ExecuteNonQueryAsync();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string columnName,
        string columnDefinition)
    {
        var inspectCommand = connection.CreateCommand();
        inspectCommand.CommandText = "PRAGMA table_info(MotionEvents);";
        await using var reader = await inspectCommand.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await reader.DisposeAsync();
        var alterCommand = connection.CreateCommand();
        alterCommand.CommandText =
            $"ALTER TABLE MotionEvents ADD COLUMN {columnName} {columnDefinition};";
        await alterCommand.ExecuteNonQueryAsync();
    }

    private SqliteConnection CreateConnection()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        return new SqliteConnection(connectionString);
    }
}
