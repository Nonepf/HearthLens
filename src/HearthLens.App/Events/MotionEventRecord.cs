namespace HearthLens.App.Events;

public sealed record MotionEventRecord(
    long Id,
    Guid EventKey,
    string CameraName,
    string CameraPath,
    DateTimeOffset OccurredAt,
    double ChangedAreaRatio,
    string SnapshotPath,
    string? ClipPath)
{
    public string LocalTimeText => OccurredAt.LocalDateTime.ToString("MM-dd HH:mm:ss");

    public string ChangedAreaText => ChangedAreaRatio.ToString("P1");

    public string MediaTypeText => string.IsNullOrWhiteSpace(ClipPath) ? "截图" : "视频";
}
