using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HearthLens.App.Analytics;
using HearthLens.App.Events;
using LibVLCSharp.Shared;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace HearthLens.App;

public partial class MainWindow : Window
{
    private readonly LibVLC _libVlc;
    private readonly VlcMediaPlayer _mediaPlayer;
    private readonly MotionDetectionService _motionDetection = new();
    private readonly MotionEventStore _motionEventStore = new();
    private readonly ObservableCollection<MotionEventRecord> _motionEvents = [];
    private string _activeAnalysisCameraName = string.Empty;
    private string _activeAnalysisCameraPath = string.Empty;
    private bool _isClosing;

    public MainWindow()
    {
        Core.Initialize();
        InitializeComponent();

        _libVlc = new LibVLC("--no-video-title-show");
        _mediaPlayer = new VlcMediaPlayer(_libVlc);
        _mediaPlayer.Playing += (_, _) => SetStatus("正在播放", "#38C172", false);
        _mediaPlayer.Buffering += (_, e) => SetStatus($"缓冲中 {e.Cache:0}%", "#F5A623", true);
        _mediaPlayer.Stopped += (_, _) => SetStatus("已断开", "#66717D", true);
        _mediaPlayer.EncounteredError += (_, _) => SetStatus("连接失败，请检查密码或码流地址", "#F05252", true);
        _motionDetection.ResultAvailable += MotionDetection_ResultAvailable;
        _motionDetection.ClipCompleted += MotionDetection_ClipCompleted;
        _motionDetection.StatusChanged += MotionDetection_StatusChanged;
        MotionEventsList.ItemsSource = _motionEvents;
        VideoView.MediaPlayer = _mediaPlayer;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _motionEventStore.InitializeAsync();
            var recentEvents = await _motionEventStore.GetRecentAsync();
            foreach (var motionEvent in recentEvents)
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

    private void ConnectButton_Click(object sender, RoutedEventArgs e)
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
            var hostParts = HostTextBox.Text.Split(':', 2);
            var builder = new UriBuilder("rtsp", hostParts[0])
            {
                Port = hostParts.Length == 2 && int.TryParse(hostParts[1], out var port) ? port : 554,
                Path = SelectedStreamPath(),
                UserName = UserNameTextBox.Text,
                Password = PasswordInput.Password
            };

            using var media = new Media(_libVlc, builder.Uri);
            media.AddOption(":rtsp-tcp");
            media.AddOption(":network-caching=300");
            media.AddOption(":clock-jitter=0");
            SetStatus("正在连接…", "#2878FF", true);
            _mediaPlayer.Play(media);

            if (MotionDetectionCheckBox.IsChecked == true)
            {
                _ = RestartMotionDetectionAsync();
            }
        }
        catch (Exception exception)
        {
            SetStatus($"地址无效：{exception.Message}", "#F05252", true);
        }
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        await _motionDetection.StopAsync();
        _mediaPlayer.Stop();
        SetMotionStatus("检测未启用", "#66717D");
    }

    private void StreamComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && _mediaPlayer.IsPlaying)
        {
            ConnectButton_Click(sender, e);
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

    private async void MotionDetectionCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        if (MotionDetectionCheckBox.IsChecked == true)
        {
            if (!_mediaPlayer.IsPlaying)
            {
                MotionDetectionCheckBox.IsChecked = false;
                SetMotionStatus("请先连接摄像头", "#F5A623");
                return;
            }

            await RestartMotionDetectionAsync();
        }
        else
        {
            await _motionDetection.StopAsync();
            SetMotionStatus("检测未启用", "#66717D");
        }
    }

    private async void MotionSetting_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded)
        {
            return;
        }

        MinimumAreaText.Text = $"{MinimumAreaSlider.Value:0.0}%";
        AnalysisFpsText.Text = $"{AnalysisFpsSlider.Value:0} FPS";

        if (MotionDetectionCheckBox.IsChecked == true && _mediaPlayer.IsPlaying)
        {
            await RestartMotionDetectionAsync();
        }
    }

    private async Task RestartMotionDetectionAsync()
    {
        await _motionDetection.StopAsync();

        // Analyze the camera currently selected for live viewing.
        _activeAnalysisCameraPath = SelectedStreamPath();
        _activeAnalysisCameraName =
            (StreamComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString()
            ?? _activeAnalysisCameraPath;
        var streamUri = BuildStreamUri(_activeAnalysisCameraPath);
        var options = new MotionDetectionOptions(
            MinimumAreaRatio: MinimumAreaSlider.Value / 100d,
            AnalysisFramesPerSecond: (int)AnalysisFpsSlider.Value,
            ClipDirectory: _motionEventStore.EventsDirectory,
            CameraName: _activeAnalysisCameraName);

        await _motionDetection.StartAsync(streamUri, options);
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
            var motionEvent = await _motionEventStore.SaveAsync(
                _activeAnalysisCameraName,
                _activeAnalysisCameraPath,
                result);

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

    private void UpdateEventCount()
    {
        EventCountText.Text = $"{_motionEvents.Count} 条";
    }

    private async void MotionDetection_ClipCompleted(object? sender, MotionClipCompleted clip)
    {
        try
        {
            await _motionEventStore.UpdateClipPathAsync(clip.EventKey, clip.ClipPath);
            await Dispatcher.InvokeAsync(() =>
            {
                var existing = _motionEvents.FirstOrDefault(
                    motionEvent => motionEvent.EventKey == clip.EventKey);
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

    private void MotionEventsList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (MotionEventsList.SelectedItem is not MotionEventRecord motionEvent)
        {
            return;
        }

        OpenWithSystemShell(
            !string.IsNullOrWhiteSpace(motionEvent.ClipPath)
                ? motionEvent.ClipPath
                : motionEvent.SnapshotPath);
    }

    private void OpenEventsDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_motionEventStore.EventsDirectory);
        OpenWithSystemShell(_motionEventStore.EventsDirectory);
    }

    private static void OpenWithSystemShell(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return;
        }

        Process.Start(
            new ProcessStartInfo(path)
            {
                UseShellExecute = true
            });
    }

    private void MotionDetection_StatusChanged(object? sender, string status)
    {
        SetMotionStatus(status, "#F5A623");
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
        await _motionDetection.DisposeAsync();
        VideoView.MediaPlayer = null;
        _mediaPlayer.Stop();
        _mediaPlayer.Dispose();
        _libVlc.Dispose();
    }
}
