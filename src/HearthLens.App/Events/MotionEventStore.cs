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
                CameraName TEXT NOT NULL,
                CameraPath TEXT NOT NULL,
                OccurredAtUtc TEXT NOT NULL,
                ChangedAreaRatio REAL NOT NULL,
                SnapshotPath TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_MotionEvents_OccurredAtUtc
                ON MotionEvents (OccurredAtUtc DESC);
            """;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<MotionEventRecord> SaveAsync(
        string cameraName,
        string cameraPath,
        MotionDetectionResult result)
    {
        ArgumentNullException.ThrowIfNull(result.SnapshotJpeg);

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
                    CameraName,
                    CameraPath,
                    OccurredAtUtc,
                    ChangedAreaRatio,
                    SnapshotPath)
                VALUES (
                    $cameraName,
                    $cameraPath,
                    $occurredAtUtc,
                    $changedAreaRatio,
                    $snapshotPath);
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$cameraName", cameraName);
            command.Parameters.AddWithValue("$cameraPath", cameraPath);
            command.Parameters.AddWithValue(
                "$occurredAtUtc",
                result.Timestamp.UtcDateTime.ToString("O"));
            command.Parameters.AddWithValue("$changedAreaRatio", result.ChangedAreaRatio);
            command.Parameters.AddWithValue("$snapshotPath", snapshotPath);

            var id = (long)(await command.ExecuteScalarAsync() ?? 0L);
            return new MotionEventRecord(
                id,
                cameraName,
                cameraPath,
                result.Timestamp,
                result.ChangedAreaRatio,
                snapshotPath);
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
                CameraName,
                CameraPath,
                OccurredAtUtc,
                ChangedAreaRatio,
                SnapshotPath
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
                    reader.GetString(1),
                    reader.GetString(2),
                    DateTimeOffset.Parse(reader.GetString(3)),
                    reader.GetDouble(4),
                    reader.GetString(5)));
        }

        return records;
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
