namespace HearthLens.App.Analytics;

public sealed record MotionClipCompleted(
    Guid EventKey,
    string ClipPath);
