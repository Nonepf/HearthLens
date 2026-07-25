namespace HearthLens.App.Events;

public sealed record MotionEventRecord(
    long Id,
    Guid EventKey,
    string CameraName,
    string CameraPath,
    DateTimeOffset OccurredAt,
    double ChangedAreaRatio,
    int FaceCount,
    string SnapshotPath,
    string? ClipPath)
{
    public string LocalTimeText => OccurredAt.LocalDateTime.ToString("MM-dd HH:mm:ss");

    public string ChangedAreaText => ChangedAreaRatio.ToString("P1");

    public string MediaTypeText => string.IsNullOrWhiteSpace(ClipPath) ? "截图" : "视频";

    public string FaceCountText => FaceCount > 0 ? $"人脸 {FaceCount}" : "无人脸";
}
