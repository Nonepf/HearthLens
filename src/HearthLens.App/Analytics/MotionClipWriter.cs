using System.IO;
using OpenCvSharp;

namespace HearthLens.App.Analytics;

internal sealed class MotionClipWriter : IDisposable
{
    private readonly MotionDetectionOptions _options;
    private VideoWriter? _writer;
    private Guid _eventKey;
    private string? _clipPath;
    private DateTimeOffset _endsAt;

    public MotionClipWriter(MotionDetectionOptions options)
    {
        _options = options;
    }

    public bool IsRecording => _writer is { IsDisposed: false };

    public void Start(Guid eventKey, DateTimeOffset timestamp, Mat frame)
    {
        if (IsRecording || string.IsNullOrWhiteSpace(_options.ClipDirectory))
        {
            return;
        }

        var dateDirectory = Path.Combine(
            _options.ClipDirectory,
            timestamp.LocalDateTime.ToString("yyyy-MM-dd"));
        Directory.CreateDirectory(dateDirectory);

        var safeCameraName = string.Concat(
            _options.CameraName.Select(character =>
                Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        _clipPath = Path.Combine(
            dateDirectory,
            $"{timestamp.LocalDateTime:HH-mm-ss-fff}_{safeCameraName}_{eventKey:N}.avi");

        _writer = new VideoWriter(
            _clipPath,
            VideoWriter.FourCC('M', 'J', 'P', 'G'),
            Math.Max(1, _options.AnalysisFramesPerSecond),
            frame.Size(),
            isColor: true);

        if (!_writer.IsOpened())
        {
            _writer.Dispose();
            _writer = null;
            _clipPath = null;
            return;
        }

        _eventKey = eventKey;
        _endsAt = timestamp.AddSeconds(Math.Max(1, _options.ClipDurationSeconds));
    }

    public MotionClipCompleted? Write(Mat frame, DateTimeOffset timestamp)
    {
        if (!IsRecording)
        {
            return null;
        }

        _writer!.Write(frame);
        return timestamp >= _endsAt ? Complete() : null;
    }

    public MotionClipCompleted? Complete()
    {
        if (!IsRecording || _clipPath is null)
        {
            return null;
        }

        _writer!.Release();
        _writer.Dispose();
        _writer = null;

        var completed = new MotionClipCompleted(_eventKey, _clipPath);
        _clipPath = null;
        return completed;
    }

    public void Dispose()
    {
        Complete();
    }
}
