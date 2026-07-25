namespace HearthLens.App.Analytics;

public sealed record FaceDetectionResult(
    int FaceCount,
    byte[] AnnotatedSnapshotJpeg,
    int ImageWidth,
    int ImageHeight,
    IReadOnlyList<DetectedFace> Faces);

public sealed record DetectedFace(
    double X,
    double Y,
    double Width,
    double Height,
    double Confidence);
