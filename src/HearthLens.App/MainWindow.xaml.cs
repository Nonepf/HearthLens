using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LibVLCSharp.Shared;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace HearthLens.App;

public partial class MainWindow : Window
{
    private readonly LibVLC _libVlc;
    private readonly VlcMediaPlayer _mediaPlayer;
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
        VideoView.MediaPlayer = _mediaPlayer;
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
        }
        catch (Exception exception)
        {
            SetStatus($"地址无效：{exception.Message}", "#F05252", true);
        }
    }

    private void DisconnectButton_Click(object sender, RoutedEventArgs e) => _mediaPlayer.Stop();

    private void StreamComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && _mediaPlayer.IsPlaying)
        {
            ConnectButton_Click(sender, e);
        }
    }

    private string SelectedStreamPath() =>
        (StreamComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "/live/ch01_0";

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

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _isClosing = true;
        VideoView.MediaPlayer = null;
        _mediaPlayer.Stop();
        _mediaPlayer.Dispose();
        _libVlc.Dispose();
    }
}
