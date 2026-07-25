using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using HearthLens.App.Analytics;
using HearthLens.App.Events;
using HearthLens.App.Streaming;

namespace HearthLens.App;

public partial class MainWindow : Window
{
    private readonly MotionDetectionService _stream = new();
    private readonly FaceDetectionService _faceDetection = new();
    private readonly MotionEventStore _motionEventStore = new();
    private readonly ObservableCollection<MotionEventRecord> _motionEvents = [];
    private string _activeCameraName = string.Empty;
    private string _activeCameraPath = string.Empty;
    private WriteableBitmap? _previewBitmap;
    private int _previewUpdatePending;
    private int _faceAnalysisBusy;
    private bool _hasPreview;
    private FaceDetectionResult? _latestFaceDetection;
    private bool _isClosing;

    public MainWindow()
    {
        InitializeComponent();
        _stream.PreviewFrameAvailable += Stream_PreviewFrameAvailable;
        _stream.FaceAnalysisFrameAvailable += Stream_FaceAnalysisFrameAvailable;
        _stream.ResultAvailable += MotionDetection_ResultAvailable;
        _stream.ClipCompleted += MotionDetection_ClipCompleted;
        _stream.StatusChanged += Stream_StatusChanged;
        MotionEventsList.ItemsSource = _motionEvents;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _motionEventStore.InitializeAsync();
            foreach (var motionEvent in await _motionEventStore.GetRecentAsync())
            {
                _motionEvents.Add(motionEvent);
            }
            UpdateEventCount();
        }
        catch
        {
            SetMotionStatus("事件数据库初始化失败", "#F05252");
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(HostTextBox.Text) ||
            string.IsNullOrWhiteSpace(UserNameTextBox.Text) ||
            string.IsNullOrEmpty(PasswordInput.Password))
        {
            SetStatus("请输入主机、用户名和密码", "#F5A623", true);
            return;
        }

        try
        {
            await RestartStreamAsync();
        }
        catch (Exception exception)
        {
            SetStatus($"地址无效：{exception.Message}", "#F05252", true);
        }
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        await _stream.StopAsync();
        PreviewImage.Source = null;
        _previewBitmap = null;
        _hasPreview = false;
        _latestFaceDetection = null;
        FaceOverlay.Children.Clear();
        SetStatus("已断开", "#66717D", true);
        SetMotionStatus("检测未启用", "#66717D");
        LiveFaceStatusText.Text = "人脸扫描等待中";
    }

    private async void StreamComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && _stream.IsRunning)
        {
            await RestartStreamAsync();
        }
    }

    private string SelectedStreamPath() =>
        (StreamComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "/live/ch01_0";

    private Uri BuildStreamUri(string path)
    {
        var hostParts = HostTextBox.Text.Split(':', 2);
        return new UriBuilder("rtsp", hostParts[0])
        {
            Port = hostParts.Length == 2 && int.TryParse(hostParts[1], out var port) ? port : 554,
            Path = path,
            UserName = UserNameTextBox.Text,
            Password = PasswordInput.Password
        }.Uri;
    }

    private void MotionDetectionCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        var enabled = MotionDetectionCheckBox.IsChecked == true;
        _stream.SetMotionDetectionEnabled(enabled);
        SetMotionStatus(
            enabled ? (_stream.IsRunning ? "运动检测运行中" : "连接后开始检测") : "检测未启用",
            enabled ? "#38C172" : "#66717D");
    }

    private async void MotionSetting_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded)
        {
            return;
        }

        MinimumAreaText.Text = $"{MinimumAreaSlider.Value:0.0}%";
        AnalysisFpsText.Text = $"{AnalysisFpsSlider.Value:0} FPS";
        if (_stream.IsRunning)
        {
            await RestartStreamAsync();
        }
    }

    private async Task RestartStreamAsync()
    {
        await _stream.StopAsync();
        _activeCameraPath = SelectedStreamPath();
        _activeCameraName =
            (StreamComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString()
            ?? _activeCameraPath;
        var options = new MotionDetectionOptions(
            MinimumAreaRatio: MinimumAreaSlider.Value / 100d,
            AnalysisFramesPerSecond: (int)AnalysisFpsSlider.Value,
            ClipDirectory: _motionEventStore.EventsDirectory,
            CameraName: _activeCameraName);

        _stream.SetMotionDetectionEnabled(MotionDetectionCheckBox.IsChecked == true);
        _hasPreview = false;
        SetStatus("正在连接…", "#2878FF", true);
        await _stream.StartAsync(BuildStreamUri(_activeCameraPath), options);
    }

    private void Stream_PreviewFrameAvailable(object? sender, PreviewFrame frame)
    {
        if (_isClosing || Interlocked.Exchange(ref _previewUpdatePending, 1) != 0)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                try
                {
                    if (_previewBitmap is null ||
                        _previewBitmap.PixelWidth != frame.Width ||
                        _previewBitmap.PixelHeight != frame.Height)
                    {
                        _previewBitmap = new WriteableBitmap(
                            frame.Width, frame.Height, 96, 96, PixelFormats.Bgr24, null);
                        PreviewImage.Source = _previewBitmap;
                    }

                    _previewBitmap.WritePixels(
                        new Int32Rect(0, 0, frame.Width, frame.Height),
                        frame.BgrPixels,
                        frame.Stride,
                        0);
                    if (!_hasPreview)
                    {
                        _hasPreview = true;
                        SetStatus("正在播放", "#38C172", false);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _previewUpdatePending, 0);
                }
            }),
            DispatcherPriority.Render);
    }

    private async void Stream_FaceAnalysisFrameAvailable(object? sender, FaceAnalysisFrame frame)
    {
        if (_isClosing || Interlocked.Exchange(ref _faceAnalysisBusy, 1) != 0)
        {
            return;
        }

        try
        {
            var result = await _faceDetection.DetectAndAnnotateAsync(frame.SnapshotJpeg);
            await Dispatcher.InvokeAsync(() =>
            {
                _latestFaceDetection = result;
                RenderFaceOverlay();
                LiveFaceStatusText.Text =
                    result.FaceCount > 0 ? $"画面人脸 {result.FaceCount}" : "未发现人脸";
            });
        }
        catch
        {
            await Dispatcher.InvokeAsync(() => LiveFaceStatusText.Text = "人脸扫描暂不可用");
        }
        finally
        {
            Interlocked.Exchange(ref _faceAnalysisBusy, 0);
        }
    }

    private void PreviewHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RenderFaceOverlay();
    }

    private void RenderFaceOverlay()
    {
        FaceOverlay.Children.Clear();
        var result = _latestFaceDetection;
        if (result is null ||
            result.ImageWidth <= 0 ||
            result.ImageHeight <= 0 ||
            FaceOverlay.ActualWidth <= 0 ||
            FaceOverlay.ActualHeight <= 0)
        {
            return;
        }

        var scale = Math.Min(
            FaceOverlay.ActualWidth / result.ImageWidth,
            FaceOverlay.ActualHeight / result.ImageHeight);
        var offsetX = (FaceOverlay.ActualWidth - result.ImageWidth * scale) / 2;
        var offsetY = (FaceOverlay.ActualHeight - result.ImageHeight * scale) / 2;

        foreach (var face in result.Faces)
        {
            var rectangle = new Rectangle
            {
                Width = face.Width * scale,
                Height = face.Height * scale,
                Stroke = new SolidColorBrush(Color.FromRgb(64, 220, 120)),
                StrokeThickness = 2
            };
            Canvas.SetLeft(rectangle, offsetX + face.X * scale);
            Canvas.SetTop(rectangle, offsetY + face.Y * scale);
            FaceOverlay.Children.Add(rectangle);

            var label = new TextBlock
            {
                Text = $"人脸 {face.Confidence:P0}",
                Foreground = Brushes.White,
                Background = new SolidColorBrush(Color.FromArgb(210, 34, 139, 86)),
                Padding = new Thickness(4, 1, 4, 1),
                FontSize = 12
            };
            Canvas.SetLeft(label, offsetX + face.X * scale);
            Canvas.SetTop(label, Math.Max(0, offsetY + face.Y * scale - 22));
            FaceOverlay.Children.Add(label);
        }
    }

    private async void MotionDetection_ResultAvailable(object? sender, MotionDetectionResult result)
    {
        SetMotionStatus(
            result.IsMotionDetected
                ? $"检测到运动 · {result.ChangedAreaRatio:P1}"
                : "画面稳定",
            result.IsMotionDetected ? "#F05252" : "#38C172");

        if (result.SnapshotJpeg is null)
        {
            return;
        }

        try
        {
            var faceDetection = await _faceDetection.DetectAndAnnotateAsync(result.SnapshotJpeg);
            var motionEvent = await _motionEventStore.SaveAsync(
                _activeCameraName,
                _activeCameraPath,
                result with { SnapshotJpeg = faceDetection.AnnotatedSnapshotJpeg },
                faceDetection.FaceCount);

            await Dispatcher.InvokeAsync(() =>
            {
                _motionEvents.Insert(0, motionEvent);
                while (_motionEvents.Count > 50)
                {
                    _motionEvents.RemoveAt(_motionEvents.Count - 1);
                }
                UpdateEventCount();
            });
        }
        catch
        {
            SetMotionStatus("检测到运动，但事件保存失败", "#F05252");
        }
    }

    private async void MotionDetection_ClipCompleted(object? sender, MotionClipCompleted clip)
    {
        try
        {
            await _motionEventStore.UpdateClipPathAsync(clip.EventKey, clip.ClipPath);
            await Dispatcher.InvokeAsync(() =>
            {
                var existing = _motionEvents.FirstOrDefault(item => item.EventKey == clip.EventKey);
                if (existing is null)
                {
                    return;
                }
                var index = _motionEvents.IndexOf(existing);
                _motionEvents[index] = existing with { ClipPath = clip.ClipPath };
            });
        }
        catch
        {
            SetMotionStatus("运动已记录，但视频关联失败", "#F5A623");
        }
    }

    private void Stream_StatusChanged(object? sender, string status)
    {
        var reconnecting = status.Contains("中断", StringComparison.Ordinal) ||
                           status.Contains("重连", StringComparison.Ordinal);
        SetStatus(status, reconnecting ? "#F5A623" : "#2878FF", false);
        if (status.Contains("运动检测", StringComparison.Ordinal))
        {
            SetMotionStatus(status, "#F5A623");
        }
    }

    private void UpdateEventCount() => EventCountText.Text = $"{_motionEvents.Count} 条";

    private void MotionEventsList_MouseDoubleClick(
        object sender,
        System.Windows.Input.MouseButtonEventArgs e)
    {
        if (MotionEventsList.SelectedItem is MotionEventRecord motionEvent)
        {
            OpenWithSystemShell(
                !string.IsNullOrWhiteSpace(motionEvent.ClipPath)
                    ? motionEvent.ClipPath
                    : motionEvent.SnapshotPath);
        }
    }

    private void OpenEventsDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_motionEventStore.EventsDirectory);
        OpenWithSystemShell(_motionEventStore.EventsDirectory);
    }

    private static void OpenWithSystemShell(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
    }

    private void SetMotionStatus(string text, string color)
    {
        if (_isClosing)
        {
            return;
        }

        Dispatcher.InvokeAsync(() =>
        {
            MotionStatusText.Text = text;
            MotionDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        });
    }

    private void SetStatus(string text, string color, bool showEmptyState)
    {
        if (_isClosing)
        {
            return;
        }

        Dispatcher.InvokeAsync(() =>
        {
            StatusText.Text = text;
            StatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            EmptyState.Visibility = showEmptyState ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        _isClosing = true;
        await _stream.DisposeAsync();
    }
}
