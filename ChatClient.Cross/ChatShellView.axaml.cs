using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace ChatClient.Cross
{
    public partial class ChatShellView : UserControl
    {
        public static readonly StyledProperty<bool> ShowAppTitleProperty =
            AvaloniaProperty.Register<ChatShellView, bool>(nameof(ShowAppTitle), true);

        private readonly ChatUiController _ui;

        static ChatShellView()
        {
            ShowAppTitleProperty.Changed.AddClassHandler<ChatShellView>((view, e) =>
            {
                if (view.AppTitle != null)
                    view.AppTitle.IsVisible = e.GetNewValue<bool>();
            });
        }

        public bool ShowAppTitle
        {
            get => GetValue(ShowAppTitleProperty);
            set => SetValue(ShowAppTitleProperty, value);
        }

        public ChatShellView()
        {
            InitializeComponent();
            _ui = new ChatUiController(
                this,
                StatusText,
                FindButton,
                CallButton,
                VideoButton,
                EmptyState,
                Messages,
                Composer,
                Input,
                SendButton,
                CallStage,
                IncomingCall,
                DirectLink,
                VideoOverlay);
        }

        private async void Find_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => await _ui.FindAsync();
        private async void CallButton_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => await _ui.StartCallAsync();
        private async void VideoButton_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => await _ui.ToggleVideoAsync();
        private async void Send_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => await _ui.SendFromInputAsync();
        private async void Input_KeyDown(object sender, KeyEventArgs e) => await _ui.OnInputKeyAsync(e);
    }
}
