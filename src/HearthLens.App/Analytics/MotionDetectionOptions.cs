namespace HearthLens.App.Analytics;

public sealed record MotionDetectionOptions(
    double MinimumAreaRatio = 0.015,
    int ConsecutiveFrames = 3,
    int AnalysisFramesPerSecond = 5,
    int AnalysisWidth = 640,
    int WarmupFrames = 15);
