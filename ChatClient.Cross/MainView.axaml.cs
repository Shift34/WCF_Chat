using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ChatClient.Cross.Services;
using ChatClient.Cross.Video;
using ChatClient.Shared.ViewModels;

namespace ChatClient.Cross
{
    public partial class MainView : UserControl
    {
        private ChatApplicationService _service;

        public MainView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (Design.IsDesignMode)
                return;

            _service = App.ChatService;
            if (_service == null)
                return;

            DataContext = _service.ViewModel;
            _service.ScrollMessagesRequested += ScrollMessagesToEnd;
            _service.LocalVideoFrame += frame => SetVideo(LocalTileVideo, OverlayLocal, frame);
            _service.RemoteVideoFrame += frame => SetVideo(RemoteTileVideo, OverlayRemote, frame);
            _service.ConnectionFailed += ShowConnectionFailed;
        }

        private void ShowConnectionFailed(string message, string hubUrl)
        {
            Dispatcher.UIThread.Post(async () =>
            {
                var dlg = new Window
                {
                    Title = "Нет соединения",
                    Width = 420,
                    Height = 200,
                    Content = new TextBlock
                    {
                        Text = message + "\n\nАдрес: " + hubUrl,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Margin = new Avalonia.Thickness(16)
                    }
                };
                if (TopLevel.GetTopLevel(this) is Window owner)
                    await dlg.ShowDialog(owner);
                else
                    dlg.Show();
            });
        }

        private void SetVideo(Image tile, Image overlay, byte[] jpeg)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var bmp = JpegBitmapHelper.FromJpeg(jpeg);
                tile.Source = bmp;
                overlay.Source = bmp;
            });
        }

        private void ScrollMessagesToEnd()
        {
            Dispatcher.UIThread.Post(() => MessageScroller?.ScrollToEnd());
        }

        private async void Find_Click(object sender, RoutedEventArgs e)
        {
            if (_service != null)
                await _service.FindCancelOrDisconnectAsync();
        }

        private async void Send_Click(object sender, RoutedEventArgs e) => await SendCurrentAsync();

        private async void MessageInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && e.KeyModifiers != KeyModifiers.Shift)
            {
                e.Handled = true;
                await SendCurrentAsync();
            }
        }

        private async Task SendCurrentAsync()
        {
            if (_service == null || string.IsNullOrWhiteSpace(MessageInput.Text))
                return;

            string text = MessageInput.Text;
            MessageInput.Text = string.Empty;
            await _service.SendMessageAsync(text);
        }

        private async void Call_Click(object sender, RoutedEventArgs e)
        {
            if (_service != null)
                await _service.StartOutgoingCallAsync();
        }

        private void Mute_Click(object sender, RoutedEventArgs e) => _service?.ToggleMute();

        private async void EndCall_Click(object sender, RoutedEventArgs e)
        {
            if (_service != null)
                await _service.EndCallAsync();
        }

        private async void Video_Click(object sender, RoutedEventArgs e)
        {
            if (_service != null)
                await _service.ToggleCameraAsync();
        }

        private async void EndVideo_Click(object sender, RoutedEventArgs e)
        {
            if (_service != null)
                await _service.EndVideoAsync();
        }

        private async void AcceptIncoming_Click(object sender, RoutedEventArgs e)
        {
            if (_service != null)
                await _service.AcceptIncomingCallAsync();
        }

        private async void DeclineIncoming_Click(object sender, RoutedEventArgs e)
        {
            if (_service != null)
                await _service.DeclineIncomingCallAsync();
        }

        private void PeerTile_PointerReleased(object sender, PointerReleasedEventArgs e)
        {
            if (_service?.ViewModel.IsCallActive != true || e.InitialPressMouseButton != MouseButton.Right)
                return;

            _service.OpenPeerVolumeUi();
            if (PeerVolumePopup != null)
            {
                PeerVolumePopup.PlacementTarget = (Control)sender;
                PeerVolumePopup.IsOpen = true;
            }
        }

        private void PeerVolume_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_service == null || PeerVolumePopup?.IsOpen != true)
                return;

            _service.SetPeerVolume((float)(e.NewValue / 100.0));
        }

        private void PeerMute_Click(object sender, RoutedEventArgs e) => _service?.TogglePeerMute();
    }
}