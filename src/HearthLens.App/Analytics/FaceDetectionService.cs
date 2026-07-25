using System.IO;
using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace HearthLens.App.Analytics;

public sealed class FaceDetectionService
{
    private const float ScoreThreshold = 0.75f;
    private const float NmsThreshold = 0.3f;
    private const int TopK = 5000;

    private readonly string _modelPath;
    private readonly SemaphoreSlim _inferenceLock = new(1, 1);

    public FaceDetectionService()
    {
        _modelPath = Path.Combine(
            AppContext.BaseDirectory,
            "Models",
            "face_detection_yunet_2023mar.onnx");
    }

    public async Task<FaceDetectionResult> DetectAndAnnotateAsync(byte[] snapshotJpeg)
    {
        await _inferenceLock.WaitAsync();
        try
        {
            return await Task.Run(() => DetectCore(snapshotJpeg));
        }
        finally
        {
            _inferenceLock.Release();
        }
    }

    private FaceDetectionResult DetectCore(byte[] snapshotJpeg)
    {
        if (!File.Exists(_modelPath))
        {
            return new FaceDetectionResult(0, snapshotJpeg, 0, 0, []);
        }

        using var image = Cv2.ImDecode(snapshotJpeg, ImreadModes.Color);
        if (image.Empty())
        {
            return new FaceDetectionResult(0, snapshotJpeg, 0, 0, []);
        }

        using var detector = FaceDetectorYN.Create(
            _modelPath,
            string.Empty,
            image.Size(),
            ScoreThreshold,
            NmsThreshold,
            TopK,
            Backend.OPENCV,
            Target.CPU);
        using var faces = new Mat();
        detector.Detect(image, faces);

        var detectedFaces = new List<DetectedFace>(faces.Rows);
        var faceCount = faces.Rows;
        for (var row = 0; row < faceCount; row++)
        {
            var x = Math.Max(0, (int)Math.Round(faces.At<float>(row, 0)));
            var y = Math.Max(0, (int)Math.Round(faces.At<float>(row, 1)));
            var width = Math.Max(1, (int)Math.Round(faces.At<float>(row, 2)));
            var height = Math.Max(1, (int)Math.Round(faces.At<float>(row, 3)));
            var score = faces.At<float>(row, 14);

            width = Math.Min(width, image.Width - x);
            height = Math.Min(height, image.Height - y);
            if (width <= 0 || height <= 0)
            {
                continue;
            }

            detectedFaces.Add(new DetectedFace(x, y, width, height, score));

            Cv2.Rectangle(
                image,
                new Rect(x, y, width, height),
                new Scalar(64, 220, 120),
                thickness: 2);
            Cv2.PutText(
                image,
                $"Face {score:P0}",
                new Point(x, Math.Max(18, y - 7)),
                HersheyFonts.HersheySimplex,
                0.55,
                new Scalar(64, 220, 120),
                thickness: 2,
                lineType: LineTypes.AntiAlias);
        }

        Cv2.ImEncode(
            ".jpg",
            image,
            out var annotatedJpeg,
            [(int)ImwriteFlags.JpegQuality, 90]);

        return new FaceDetectionResult(
            detectedFaces.Count,
            annotatedJpeg,
            image.Width,
            image.Height,
            detectedFaces);
    }
}
