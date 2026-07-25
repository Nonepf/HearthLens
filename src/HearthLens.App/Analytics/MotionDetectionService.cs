using OpenCvSharp;

namespace HearthLens.App.Analytics;

public sealed class MotionDetectionService : IAsyncDisposable
{
    private const int MaximumConsecutiveReadFailures = 5;
    private static readonly TimeSpan FailedReadDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(2);

    private readonly object _sync = new();
    private CancellationTokenSource? _cancellation;
    private Task? _worker;

    public event EventHandler<MotionDetectionResult>? ResultAvailable;
    public event EventHandler<MotionClipCompleted>? ClipCompleted;
    public event EventHandler<string>? StatusChanged;

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _worker is { IsCompleted: false };
            }
        }
    }

    public Task StartAsync(Uri streamUri, MotionDetectionOptions options)
    {
        lock (_sync)
        {
            if (_worker is { IsCompleted: false })
            {
                return Task.CompletedTask;
            }

            _cancellation = new CancellationTokenSource();
            _worker = Task.Run(
                () => RunAsync(streamUri, options, _cancellation.Token),
                CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        Task? worker;
        CancellationTokenSource? cancellation;

        lock (_sync)
        {
            worker = _worker;
            cancellation = _cancellation;
            _worker = null;
            _cancellation = null;
        }

        if (worker is null)
        {
            return;
        }

        cancellation?.Cancel();

        try
        {
            await worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cancellation?.Dispose();
        }
    }

    private async Task RunAsync(
        Uri streamUri,
        MotionDetectionOptions options,
        CancellationToken cancellationToken)
    {
        // OpenCV documents this environment variable as the way to pass
        // per-process FFmpeg capture options. HearthLens only creates RTSP
        // analysis captures through OpenCV, so forcing TCP here is scoped.
        Environment.SetEnvironmentVariable(
            "OPENCV_FFMPEG_CAPTURE_OPTIONS",
            "rtsp_transport;tcp");

        var isFirstConnection = true;

        while (!cancellationToken.IsCancellationRequested)
        {
            StatusChanged?.Invoke(
                this,
                isFirstConnection
                    ? "正在连接分析画面…"
                    : "正在重新连接分析画面…");

            using var capture = new VideoCapture();
            if (!capture.Open(streamUri.ToString(), VideoCaptureAPIs.FFMPEG))
            {
                StatusChanged?.Invoke(this, "分析连接失败，稍后重试");
                isFirstConnection = false;
                await Task.Delay(ReconnectDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            capture.Set(VideoCaptureProperties.BufferSize, 1);
            isFirstConnection = false;

            var shouldReconnect = await AnalyzeConnectionAsync(
                capture,
                options,
                cancellationToken).ConfigureAwait(false);

            if (!shouldReconnect)
            {
                return;
            }

            await Task.Delay(ReconnectDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> AnalyzeConnectionAsync(
        VideoCapture capture,
        MotionDetectionOptions options,
        CancellationToken cancellationToken)
    {
        using var subtractor = BackgroundSubtractorMOG2.Create(
            history: 250,
            varThreshold: 24,
            detectShadows: true);
        using var frame = new Mat();
        using var resized = new Mat();
        using var foreground = new Mat();
        using var cleaned = new Mat();
        using var kernel = Cv2.GetStructuringElement(
            MorphShapes.Rect,
            new OpenCvSharp.Size(3, 3));
        using var clipWriter = new MotionClipWriter(options);

        var frameDelay = TimeSpan.FromMilliseconds(
            1_000d / Math.Max(1, options.AnalysisFramesPerSecond));
        var analyzedFrames = 0;
        var consecutiveMotionFrames = 0;
        var consecutiveReadFailures = 0;
        var lastReportedMotion = false;

        StatusChanged?.Invoke(this, "运动检测预热中…");

        while (!cancellationToken.IsCancellationRequested)
        {
            var startedAt = DateTime.UtcNow;

            if (!capture.Read(frame) || frame.Empty())
            {
                consecutiveReadFailures++;

                if (consecutiveReadFailures >= MaximumConsecutiveReadFailures)
                {
                    StatusChanged?.Invoke(this, "分析连接中断，正在恢复…");
                    return true;
                }

                await Task.Delay(FailedReadDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (consecutiveReadFailures > 0)
            {
                // A few dropped frames are normal on a home network. Recover
                // silently instead of flashing a warning in the UI.
                consecutiveReadFailures = 0;
            }

            ResizeForAnalysis(frame, resized, options.AnalysisWidth);
            subtractor.Apply(resized, foreground);

            // MOG2 represents shadows as 127 and foreground as 255.
            Cv2.Threshold(foreground, cleaned, 200, 255, ThresholdTypes.Binary);
            Cv2.MorphologyEx(cleaned, cleaned, MorphTypes.Open, kernel);
            Cv2.Dilate(cleaned, cleaned, kernel, iterations: 2);

            analyzedFrames++;
            if (analyzedFrames <= options.WarmupFrames)
            {
                continue;
            }

            var changedPixels = Cv2.CountNonZero(cleaned);
            var framePixels = Math.Max(1, cleaned.Rows * cleaned.Cols);
            var changedAreaRatio = changedPixels / (double)framePixels;
            var isCandidate = changedAreaRatio >= options.MinimumAreaRatio;

            consecutiveMotionFrames = isCandidate
                ? consecutiveMotionFrames + 1
                : 0;

            var isMotion = consecutiveMotionFrames >= options.ConsecutiveFrames;
            Guid? eventKey = null;
            byte[]? snapshotJpeg = null;
            if (isMotion && !lastReportedMotion && !clipWriter.IsRecording)
            {
                eventKey = Guid.NewGuid();
                Cv2.ImEncode(
                    ".jpg",
                    resized,
                    out snapshotJpeg,
                    [(int)ImwriteFlags.JpegQuality, 88]);
            }

            if (isMotion || lastReportedMotion != isMotion)
            {
                ResultAvailable?.Invoke(
                    this,
                    new MotionDetectionResult(
                        isMotion,
                        changedAreaRatio,
                        DateTimeOffset.Now,
                        eventKey,
                        snapshotJpeg));
            }

            var timestamp = DateTimeOffset.Now;
            if (eventKey is { } startedEventKey)
            {
                clipWriter.Start(startedEventKey, timestamp, resized);
            }

            var completedClip = clipWriter.Write(resized, timestamp);
            if (completedClip is not null)
            {
                ClipCompleted?.Invoke(this, completedClip);
            }

            lastReportedMotion = isMotion;

            var elapsed = DateTime.UtcNow - startedAt;
            var remaining = frameDelay - elapsed;
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
            }
        }

        return false;
    }

    private static void ResizeForAnalysis(Mat source, Mat destination, int targetWidth)
    {
        if (source.Width <= targetWidth)
        {
            source.CopyTo(destination);
            return;
        }

        var scale = targetWidth / (double)source.Width;
        var targetHeight = Math.Max(1, (int)Math.Round(source.Height * scale));
        Cv2.Resize(
            source,
            destination,
            new OpenCvSharp.Size(targetWidth, targetHeight),
            interpolation: InterpolationFlags.Area);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}
