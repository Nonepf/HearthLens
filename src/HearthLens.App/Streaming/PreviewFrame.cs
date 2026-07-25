namespace HearthLens.App.Streaming;

public sealed record PreviewFrame(
    int Width,
    int Height,
    int Stride,
    byte[] BgrPixels);
