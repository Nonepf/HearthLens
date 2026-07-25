using System.Runtime.InteropServices;
using HearthLens.App.Streaming;
using OpenCvSharp;

namespace HearthLens.App.Analytics;

public sealed class MotionDetectionService : IAsyncDisposable
{
    private const int MaximumConsecutiveReadFailures = 5;
    private const int ReconnectSuppressionFrames = 3;
    private static readonly TimeSpan FailedReadDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaximumReconnectDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PreviewInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan FaceAnalysisInterval = TimeSpan.FromSeconds(1);

    private readonly object _sync = new();
    private volatile bool _motionDetectionEnabled;
    private CancellationTokenSource? _cancellation;
    private Task? _worker;

    public event EventHandler<PreviewFrame>? PreviewFrameAvailable;
    public event EventHandler<FaceAnalysisFrame>? FaceAnalysisFrameAvailable;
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

    public void SetMotionDetectionEnabled(bool enabled)
    {
        _motionDetectionEnabled = enabled;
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
        Environment.SetEnvironmentVariable(
            "OPENCV_FFMPEG_CAPTURE_OPTIONS",
            "rtsp_transport;tcp");

        using var subtractor = BackgroundSubtractorMOG2.Create(
            history: 250,
            varThreshold: 24,
            detectShadows: true);
        using var frame = new Mat();
        using var resized = new Mat();
        using var foreground = new Mat();
        using var cleaned = new Mat();
        using var faceFrame = new Mat();
        using var kernel = Cv2.GetStructuringElement(
            MorphShapes.Rect,
            new OpenCvSharp.Size(3, 3));
        using var clipWriter = new MotionClipWriter(options);

        var warmupFramesRemaining = options.WarmupFrames;
        var reconnectSuppressionRemaining = 0;
        var consecutiveMotionFrames = 0;
        var lastReportedMotion = false;
        var nextPreviewAt = DateTimeOffset.MinValue;
        var nextMotionAnalysisAt = DateTimeOffset.MinValue;
        var nextFaceAnalysisAt = DateTimeOffset.MinValue;
        var reconnectDelay = TimeSpan.FromSeconds(1);
        var isFirstConnection = true;

        while (!cancellationToken.IsCancellationRequested)
        {
            StatusChanged?.Invoke(
                this,
                isFirstConnection
                    ? "正在连接摄像头…"
                    : $"正在重连摄像头（{reconnectDelay.TotalSeconds:0} 秒）…");

            using var capture = new VideoCapture();
            if (!capture.Open(streamUri.ToString(), VideoCaptureAPIs.FFMPEG))
            {
                await Task.Delay(reconnectDelay, cancellationToken).ConfigureAwait(false);
                reconnectDelay = NextReconnectDelay(reconnectDelay);
                isFirstConnection = false;
                continue;
            }

            capture.Set(VideoCaptureProperties.BufferSize, 1);
            var consecutiveReadFailures = 0;
            var receivedFrame = false;

            StatusChanged?.Invoke(
                this,
                warmupFramesRemaining > 0
                    ? "运动检测预热中…"
                    : "摄像头已重新连接");

            while (!cancellationToken.IsCancellationRequested)
            {
                if (!capture.Read(frame) || frame.Empty())
                {
                    consecutiveReadFailures++;
                    if (consecutiveReadFailures >= MaximumConsecutiveReadFailures)
                    {
                        StatusChanged?.Invoke(this, "摄像头连接中断，准备重连…");
                        break;
                    }

                    await Task.Delay(FailedReadDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!receivedFrame)
                {
                    receivedFrame = true;
                    reconnectDelay = TimeSpan.FromSeconds(1);
                    if (!isFirstConnection)
                    {
                        reconnectSuppressionRemaining = ReconnectSuppressionFrames;
                    }
                }

                isFirstConnection = false;
                consecutiveReadFailures = 0;
                var timestamp = DateTimeOffset.Now;

                if (timestamp >= nextPreviewAt)
                {
                    PreviewFrameAvailable?.Invoke(this, CopyPreviewFrame(frame));
                    nextPreviewAt = timestamp.Add(PreviewInterval);
                }

                if (timestamp >= nextFaceAnalysisAt)
                {
                    ResizeForAnalysis(frame, faceFrame, options.AnalysisWidth);
                    Cv2.ImEncode(
                        ".jpg",
                        faceFrame,
                        out var faceJpeg,
                        [(int)ImwriteFlags.JpegQuality, 85]);
                    FaceAnalysisFrameAvailable?.Invoke(
                        this,
                        new FaceAnalysisFrame(timestamp, faceJpeg));
                    nextFaceAnalysisAt = timestamp.Add(FaceAnalysisInterval);
                }

                if (timestamp < nextMotionAnalysisAt)
                {
                    continue;
                }

                nextMotionAnalysisAt = timestamp.AddMilliseconds(
                    1_000d / Math.Max(1, options.AnalysisFramesPerSecond));
                ResizeForAnalysis(frame, resized, options.AnalysisWidth);
                subtractor.Apply(resized, foreground);
                Cv2.Threshold(foreground, cleaned, 200, 255, ThresholdTypes.Binary);
                Cv2.MorphologyEx(cleaned, cleaned, MorphTypes.Open, kernel);
                Cv2.Dilate(cleaned, cleaned, kernel, iterations: 2);

                if (warmupFramesRemaining > 0)
                {
                    warmupFramesRemaining--;
                    if (warmupFramesRemaining == 0)
                    {
                        StatusChanged?.Invoke(this, "运动检测运行中");
                    }

                    continue;
                }

                if (reconnectSuppressionRemaining > 0)
                {
                    reconnectSuppressionRemaining--;
                    continue;
                }

                if (!_motionDetectionEnabled)
                {
                    consecutiveMotionFrames = 0;
                    lastReportedMotion = false;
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
                            timestamp,
                            eventKey,
                            snapshotJpeg));
                }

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
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            await Task.Delay(reconnectDelay, cancellationToken).ConfigureAwait(false);
            reconnectDelay = NextReconnectDelay(reconnectDelay);
        }
    }

    private static PreviewFrame CopyPreviewFrame(Mat frame)
    {
        var stride = checked((int)frame.Step());
        var pixels = new byte[checked(stride * frame.Rows)];
        Marshal.Copy(frame.Data, pixels, 0, pixels.Length);
        return new PreviewFrame(frame.Width, frame.Height, stride, pixels);
    }

    private static TimeSpan NextReconnectDelay(TimeSpan current)
    {
        return TimeSpan.FromSeconds(
            Math.Min(MaximumReconnectDelay.TotalSeconds, current.TotalSeconds * 2));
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
