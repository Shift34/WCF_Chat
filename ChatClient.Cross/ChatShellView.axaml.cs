using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ChatClient.Cross
{
    public partial class ChatShellView : UserControl
    {
        public static readonly StyledProperty<bool> ShowAppTitleProperty =
            AvaloniaProperty.Register<ChatShellView, bool>(nameof(ShowAppTitle), true);

        private readonly ChatUiController _ui;
        private IInputPane _inputPane;
        private Thickness _basePadding;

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
            _basePadding = Padding;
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

            AttachedToVisualTree += OnAttachedToVisualTree;
            DetachedFromVisualTree += OnDetachedFromVisualTree;
        }

        private void OnAttachedToVisualTree(object sender, VisualTreeAttachmentEventArgs e)
        {
            TopLevel top = TopLevel.GetTopLevel(this);
            if (top == null)
                return;

            _inputPane = top.InputPane;
            if (_inputPane == null)
                return;

            _inputPane.StateChanged += OnInputPaneStateChanged;
            ApplyKeyboardInset(_inputPane);
        }

        private void OnDetachedFromVisualTree(object sender, VisualTreeAttachmentEventArgs e)
        {
            if (_inputPane != null)
            {
                _inputPane.StateChanged -= OnInputPaneStateChanged;
                _inputPane = null;
            }

            Padding = _basePadding;
        }

        private void OnInputPaneStateChanged(object sender, InputPaneStateEventArgs e)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_inputPane != null)
                    ApplyKeyboardInset(_inputPane);
            });
        }

        private void ApplyKeyboardInset(IInputPane pane)
        {
            double bottom = 0;
            if (pane.State == InputPaneState.Open && pane.OccludedRect.Height > 0)
            {
                TopLevel top = TopLevel.GetTopLevel(this);
                if (top != null)
                {
                    Point origin = this.TranslatePoint(new Point(0, Bounds.Height), top) ?? new Point(0, Bounds.Height);
                    double overlap = origin.Y - pane.OccludedRect.Y;
                    if (overlap > 0)
                        bottom = overlap;
                }
                else
                {
                    bottom = pane.OccludedRect.Height;
                }
            }

            Padding = new Thickness(_basePadding.Left, _basePadding.Top, _basePadding.Right, _basePadding.Bottom + bottom);
            if (bottom > 0 && Messages.IsVisible && Messages.ItemCount > 0)
            {
                object last = Messages.Items[Messages.ItemCount - 1];
                if (last != null)
                    Messages.ScrollIntoView(last);
            }
        }

        private async void Find_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => await _ui.FindAsync();
        private async void CallButton_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => await _ui.StartCallAsync();
        private async void VideoButton_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => await _ui.ToggleVideoAsync();
        private async void Send_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => await _ui.SendFromInputAsync();
        private async void Input_KeyDown(object sender, KeyEventArgs e) => await _ui.OnInputKeyAsync(e);
    }
}
