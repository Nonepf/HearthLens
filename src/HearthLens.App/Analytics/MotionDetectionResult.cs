namespace HearthLens.App.Analytics;

public sealed record MotionDetectionResult(
    bool IsMotionDetected,
    double ChangedAreaRatio,
    DateTimeOffset Timestamp,
    byte[]? SnapshotJpeg = null);
