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
        public event EventHandler EndClicked;

        public VideoOverlayView()
        {
            InitializeComponent();
        }

        public void Show() => IsVisible = true;

        public void Collapse() => IsVisible = false;

        public void SetMuted(bool muted)
        {
            MuteButton.Background = new SolidColorBrush(Color.Parse(muted ? "#ED4245" : "#4E5058"));
        }

        public void SetLocalJpeg(byte[] jpeg) => JpegFrames.Set(jpeg, LocalImage, LocalAvatar, ref _local);

        public void SetRemoteJpeg(byte[] jpeg) => JpegFrames.Set(jpeg, RemoteImage, null, ref _remote);

        public void Clear()
        {
            JpegFrames.Clear(LocalImage, LocalAvatar, ref _local);
            JpegFrames.Clear(RemoteImage, null, ref _remote);
        }

        private void Mute_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => MuteClicked?.Invoke(this, EventArgs.Empty);
        private void End_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => EndClicked?.Invoke(this, EventArgs.Empty);
    }
}
