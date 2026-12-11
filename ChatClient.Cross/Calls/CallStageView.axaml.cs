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
        private bool _peerRinging;
        private bool _sliderReady;

        public event EventHandler HangUpClicked;
        public event EventHandler MuteClicked;
        public event EventHandler CameraClicked;
        public event EventHandler FlipCameraClicked;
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

        public void Show()
        {
            IsVisible = true;
            ApplyShellCallRow(true);
        }

        public void Collapse()
        {
            IsVisible = false;
            ApplyShellCallRow(false);
        }

        public void Hide()
        {
            ClearVideo();
            SetMyStatus(null, false);
            SetSpeaking(false);
            SetPeerRinging(false);
            SetPeerSelfMuted(false);
            IsVisible = false;
            ApplyShellCallRow(false);
        }

        private void ApplyShellCallRow(bool active)
        {
            if (Parent is not Grid grid || grid.RowDefinitions.Count < 3)
                return;

            int row = Grid.GetRow(this);
            if (row < 0 || row >= grid.RowDefinitions.Count)
                return;

            // Фиксированная высота сцены звонка — не растёт при увеличении окна.
            grid.RowDefinitions[row].Height = active
                ? new GridLength(410)
                : new GridLength(0);
        }

        public void SetMuted(bool muted)
        {
            if (muted)
                MuteButton.Classes.Add("muted");
            else
                MuteButton.Classes.Remove("muted");
            MuteButton.SetValue(ToolTip.TipProperty, muted ? "Включить микрофон" : "Микрофон");
        }

        public void SetCameraOn(bool on)
        {
            if (on)
                CameraButton.Classes.Add("live");
            else
                CameraButton.Classes.Remove("live");
            CameraButton.SetValue(ToolTip.TipProperty, on ? "Выключить камеру" : "Включить камеру");
            // Смена камеры только на телефоне; на Windows кнопку не показываем.
            FlipCameraButton.IsVisible = on && OperatingSystem.IsAndroid();
        }

        public void SetPeerSelfMuted(bool muted) => PeerSelfMutedBadge.IsVisible = muted;

        public void SetSpeaking(bool speaking) => MyGlow.Opacity = speaking ? 1 : 0;

        public void SetPeerRinging(bool ringing)
        {
            _peerRinging = ringing;
            PeerGlow.BorderBrush = new SolidColorBrush(Color.Parse("#23A559"));
            PeerGlow.Opacity = 0;
            PeerTile.Background = new SolidColorBrush(Color.Parse(ringing ? "#4E5058" : "#3C4A3E"));
            RemoteAvatar.Background = new SolidColorBrush(Color.Parse(ringing ? "#2B2D31" : "#3F4147"));
            RemoteAvatarIcon.Fill = new SolidColorBrush(Color.Parse(ringing ? "#949BA4" : "#DBDEE1"));
            RemoteImage.Opacity = ringing ? 0.35 : 1;
            PeerStatus.IsVisible = ringing || _peerMuted;
            PeerStatus.Text = ringing ? "Звоним…" : "Заглушен";
            PeerStatus.Foreground = new SolidColorBrush(Color.Parse(ringing ? "#949BA4" : "#ED4245"));
        }

        public void SetPeerSpeaking(bool speaking)
        {
            if (_peerRinging)
                return;

            PeerGlow.BorderBrush = new SolidColorBrush(Color.Parse("#23A559"));
            PeerGlow.Opacity = speaking ? 1 : 0;
        }

        public void SetMyStatus(string text, bool alert)
        {
            MyStatus.IsVisible = !string.IsNullOrWhiteSpace(text);
            MyStatus.Text = text ?? string.Empty;
            MyStatus.Foreground = new SolidColorBrush(Color.Parse(alert ? "#ED4245" : "#949BA4"));
        }

        public void SetLocalJpeg(byte[] jpeg) => JpegFrames.Set(jpeg, LocalImage, LocalAvatar, ref _local);

        public void SetRemoteJpeg(byte[] jpeg) => JpegFrames.Set(jpeg, RemoteImage, RemoteAvatar, ref _remote);

        public void ClearLocal() => JpegFrames.Clear(LocalImage, LocalAvatar, ref _local);

        public void ClearRemote() => JpegFrames.Clear(RemoteImage, RemoteAvatar, ref _remote);

        public void ClearVideo()
        {
            JpegFrames.Clear(LocalImage, LocalAvatar, ref _local);
            JpegFrames.Clear(RemoteImage, RemoteAvatar, ref _remote);
        }

        private void HangUp_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => HangUpClicked?.Invoke(this, EventArgs.Empty);
        private void Mute_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => MuteClicked?.Invoke(this, EventArgs.Empty);
        private void Camera_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => CameraClicked?.Invoke(this, EventArgs.Empty);
        private void FlipCamera_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => FlipCameraClicked?.Invoke(this, EventArgs.Empty);
        private void Own_Tapped(object sender, Avalonia.Input.TappedEventArgs e) => OwnTileClicked?.Invoke(this, EventArgs.Empty);

        private void PeerMute_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            _peerMuted = !_peerMuted;
            PeerMuteButton.Content = _peerMuted ? "Включить звук собеседника" : "Заглушить собеседника";
            if (!_peerRinging)
            {
                PeerStatus.IsVisible = _peerMuted;
                PeerStatus.Text = "Заглушен";
                PeerStatus.Foreground = new SolidColorBrush(Color.Parse("#ED4245"));
            }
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
