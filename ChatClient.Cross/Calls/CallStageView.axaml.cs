using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ChatClient.Cross
{
    public partial class CallStageView : UserControl
    {
        private Bitmap _local;
        private Bitmap _remote;
        private bool _peerMuted;
        private bool _sliderReady;

        public event EventHandler HangUpClicked;
        public event EventHandler MuteClicked;
        public event EventHandler CameraClicked;
        public event EventHandler OwnTileClicked;
        public event Action<float> VolumeChanged;

        public CallStageView()
        {
            InitializeComponent();
            VolumeSlider.PropertyChanged += (_, e) =>
            {
                if (!_sliderReady || e.Property != Avalonia.Controls.Primitives.RangeBase.ValueProperty)
                    return;

                UpdateVolumeHeader();
                if (!_peerMuted)
                    VolumeChanged?.Invoke((float)VolumeSlider.Value / 100f);
            };
            _sliderReady = true;
        }

        public void Show() => IsVisible = true;

        public void Collapse() => IsVisible = false;

        public void Hide()
        {
            ClearVideo();
            SetMyStatus(null, false);
            SetSpeaking(false);
            PeerStatus.Text = "В голосовом чате";
            PeerStatus.Foreground = new SolidColorBrush(Color.Parse("#949BA4"));
            IsVisible = false;
        }

        public void SetMuted(bool muted)
        {
            MuteButton.Background = new SolidColorBrush(Color.Parse(muted ? "#ED4245" : "#4E5058"));
            MuteButton.SetValue(ToolTip.TipProperty, muted ? "Включить микрофон" : "Микрофон");
        }

        public void SetCameraOn(bool on)
        {
            CameraButton.Background = new SolidColorBrush(Color.Parse(on ? "#23A559" : "#4E5058"));
            CameraButton.SetValue(ToolTip.TipProperty, on ? "Выключить камеру" : "Включить камеру");
        }

        public void SetSpeaking(bool speaking) => MyGlow.Opacity = speaking ? 1 : 0;

        public void SetMyStatus(string text, bool alert)
        {
            MyStatus.IsVisible = !string.IsNullOrWhiteSpace(text);
            MyStatus.Text = text ?? string.Empty;
            MyStatus.Foreground = new SolidColorBrush(Color.Parse(alert ? "#ED4245" : "#949BA4"));
        }

        public void SetLocalJpeg(byte[] jpeg) => JpegFrames.Set(jpeg, LocalImage, LocalAvatar, ref _local);

        public void SetRemoteJpeg(byte[] jpeg) => JpegFrames.Set(jpeg, RemoteImage, RemoteAvatar, ref _remote);

        public void ClearVideo()
        {
            JpegFrames.Clear(LocalImage, LocalAvatar, ref _local);
            JpegFrames.Clear(RemoteImage, RemoteAvatar, ref _remote);
        }

        private void HangUp_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => HangUpClicked?.Invoke(this, EventArgs.Empty);
        private void Mute_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => MuteClicked?.Invoke(this, EventArgs.Empty);
        private void Camera_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => CameraClicked?.Invoke(this, EventArgs.Empty);
        private void Own_Tapped(object sender, Avalonia.Input.TappedEventArgs e) => OwnTileClicked?.Invoke(this, EventArgs.Empty);

        private void PeerMute_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            _peerMuted = !_peerMuted;
            PeerMuteButton.Content = _peerMuted ? "Включить звук собеседника" : "Заглушить собеседника";
            PeerStatus.Text = _peerMuted ? "Заглушен" : "В голосовом чате";
            PeerStatus.Foreground = new SolidColorBrush(Color.Parse(_peerMuted ? "#ED4245" : "#949BA4"));
            UpdateVolumeHeader();
            VolumeChanged?.Invoke(_peerMuted ? 0f : (float)VolumeSlider.Value / 100f);
        }

        private void UpdateVolumeHeader()
        {
            VolumeHeader.Text = _peerMuted
                ? "Собеседник заглушен"
                : $"Громкость: {VolumeSlider.Value:F0}%";
        }
    }
}
