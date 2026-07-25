namespace HearthLens.App.Events;

public sealed record MotionEventRecord(
    long Id,
    string CameraName,
    string CameraPath,
    DateTimeOffset OccurredAt,
    double ChangedAreaRatio,
    string SnapshotPath)
{
    public string LocalTimeText => OccurredAt.LocalDateTime.ToString("MM-dd HH:mm:ss");

    public string ChangedAreaText => ChangedAreaRatio.ToString("P1");
}
