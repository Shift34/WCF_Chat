using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ChatClient.Cross
{
    public partial class VideoOverlayView : UserControl
    {
        private Bitmap _local;
        private Bitmap _remote;

        public event EventHandler MuteClicked;
        public event EventHandler FlipCameraClicked;
        public event EventHandler EndClicked;

        public VideoOverlayView()
        {
            InitializeComponent();
        }

        public void Show() => IsVisible = true;

        public void Collapse() => IsVisible = false;

        public void SetMuted(bool muted)
        {
            if (muted)
                MuteButton.Classes.Add("muted");
            else
                MuteButton.Classes.Remove("muted");
        }

        public void SetCameraOn(bool on) => FlipCameraButton.IsVisible = on && OperatingSystem.IsAndroid();

        public void SetLocalJpeg(byte[] jpeg) => JpegFrames.Set(jpeg, LocalImage, LocalAvatar, ref _local);

        public void SetRemoteJpeg(byte[] jpeg) => JpegFrames.Set(jpeg, RemoteImage, RemoteAvatar, ref _remote);

        public void ClearLocal() => JpegFrames.Clear(LocalImage, LocalAvatar, ref _local);

        public void ClearRemote() => JpegFrames.Clear(RemoteImage, RemoteAvatar, ref _remote);

        public void Clear()
        {
            JpegFrames.Clear(LocalImage, LocalAvatar, ref _local);
            JpegFrames.Clear(RemoteImage, RemoteAvatar, ref _remote);
        }

        private void Mute_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => MuteClicked?.Invoke(this, EventArgs.Empty);
        private void FlipCamera_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => FlipCameraClicked?.Invoke(this, EventArgs.Empty);
        private void End_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => EndClicked?.Invoke(this, EventArgs.Empty);
    }
}
