namespace HearthLens.App.Analytics;

public sealed record FaceAnalysisFrame(
    DateTimeOffset Timestamp,
    byte[] SnapshotJpeg);
