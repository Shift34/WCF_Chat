using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ChatCore;
using System.Collections.ObjectModel;

namespace ChatClient.Cross
{
    public class Bubble
    {
        public string Text { get; init; }
        public string Time { get; init; }
        public bool IsSystem { get; init; }
        public bool IsChat => !IsSystem;
        public HorizontalAlignment Align { get; init; }
        public IBrush BubbleBrush { get; init; }
    }

    public sealed class ChatUiController
    {
        private readonly ChatSession _session = new ChatSession();
        private readonly ObservableCollection<Bubble> _lines = new ObservableCollection<Bubble>();
        private readonly TextBlock _statusText;
        private readonly Button _findButton;
        private readonly Button _callButton;
        private readonly Button _videoButton;
        private readonly Control _emptyState;
        private readonly ListBox _messages;
        private readonly Control _composer;
        private readonly TextBox _input;
        private readonly Button _sendButton;
        private readonly Control _directLink;
        private readonly CallController _calls;

        public ChatUiController(
            Control root,
            TextBlock statusText,
            Button findButton,
            Button callButton,
            Button videoButton,
            Control emptyState,
            ListBox messages,
            Control composer,
            TextBox input,
            Button sendButton,
            CallStageView callStage,
            IncomingCallView incoming,
            Control directLink,
            VideoOverlayView videoOverlay)
        {
            _statusText = statusText;
            _findButton = findButton;
            _callButton = callButton;
            _videoButton = videoButton;
            _emptyState = emptyState;
            _messages = messages;
            _composer = composer;
            _input = input;
            _sendButton = sendButton;
            _directLink = directLink;
            _calls = new CallController(_session, callStage, incoming, videoOverlay);

            _messages.ItemsSource = _lines;
            _session.StatusChanged += text => Dispatcher.UIThread.Post(() => _statusText.Text = text);
            _session.PhaseChanged += () => Dispatcher.UIThread.Post(ApplyPhase);
            _session.LineAdded += line => Dispatcher.UIThread.Post(() => AddLine(line));
            _session.DirectStateChanged += up => Dispatcher.UIThread.Post(() => _directLink.IsVisible = up);
            root.AttachedToVisualTree += async (_, _) => await ConnectAsync();
        }

        public async Task FindAsync()
        {
            try
            {
                if (_session.Phase == ChatPhase.Offline)
                {
                    await ConnectAsync();
                    return;
                }

                if (_session.Phase == ChatPhase.Searching)
                {
                    await _session.CancelSearchAsync();
                    return;
                }

                if (_session.Phase is ChatPhase.InChat or ChatPhase.PeerLeft)
                {
                    await _calls.HangUpAsync();
                    _lines.Clear();
                    await _session.LeaveAsync();
                    return;
                }

                await _session.FindAsync();
            }
            catch (Exception ex)
            {
                AddLine(new ChatLine { Text = ex.Message, IsSystem = true });
            }
        }

        public Task StartCallAsync() => _calls.StartVoiceAsync();

        public Task ToggleVideoAsync() => _calls.ToggleVideoAsync();

        public async Task SendFromInputAsync()
        {
            string text = _input.Text;
            _input.Text = string.Empty;
            if (string.IsNullOrWhiteSpace(text))
                return;

            try
            {
                await _session.SendAsync(text);
            }
            catch (Exception ex)
            {
                AddLine(new ChatLine { Text = ex.Message, IsSystem = true });
            }
        }

        public async Task OnInputKeyAsync(KeyEventArgs e)
        {
            if (e.Key != Key.Enter)
                return;

            e.Handled = true;
            await SendFromInputAsync();
        }

        private async Task ConnectAsync()
        {
            try
            {
                _findButton.IsEnabled = false;
                await _session.ConnectAsync(ChatHubConfig.Resolve());
                ApplyPhase();
            }
            catch (Exception ex)
            {
                _statusText.Text = "Нет соединения";
                AddLine(new ChatLine { Text = ex.Message, IsSystem = true });
                _findButton.Content = "Повторить";
                _findButton.IsEnabled = true;
            }
        }

        private void ApplyPhase()
        {
            bool inChat = _session.Phase is ChatPhase.InChat or ChatPhase.PeerLeft;
            _emptyState.IsVisible = !inChat;
            _messages.IsVisible = inChat;
            _composer.IsVisible = inChat;
            bool canType = _session.Phase == ChatPhase.InChat;
            _input.IsEnabled = canType;
            _sendButton.IsEnabled = canType;
            _input.Watermark = canType ? "Написать сообщение" : "Собеседник ещё не подключён";
            _callButton.IsVisible = inChat;
            _videoButton.IsVisible = inChat;
            _callButton.IsEnabled = _session.Phase == ChatPhase.InChat;
            _videoButton.IsEnabled = _session.Phase == ChatPhase.InChat;
            _findButton.IsEnabled = _session.Phase != ChatPhase.Offline;

            _findButton.Content = _session.Phase switch
            {
                ChatPhase.Searching => "Отменить поиск",
                ChatPhase.InChat or ChatPhase.PeerLeft => "Отключиться",
                ChatPhase.Offline => "Повторить",
                _ => "Найти собеседника"
            };

            _findButton.Background = _session.Phase switch
            {
                ChatPhase.Searching => new SolidColorBrush(Color.Parse("#F0B429")),
                ChatPhase.InChat or ChatPhase.PeerLeft => new SolidColorBrush(Color.Parse("#E25863")),
                _ => new SolidColorBrush(Color.Parse("#7C6BF2"))
            };
            _findButton.Foreground = _session.Phase == ChatPhase.Searching
                ? new SolidColorBrush(Color.Parse("#1C1403"))
                : Brushes.White;
        }

        private void AddLine(ChatLine line)
        {
            IBrush brush;
            HorizontalAlignment align;
            if (line.IsSystem)
            {
                brush = new SolidColorBrush(Color.Parse("#1C212C"));
                align = HorizontalAlignment.Center;
            }
            else if (line.IsOwn)
            {
                brush = new SolidColorBrush(Color.Parse("#5C4ED1"));
                align = HorizontalAlignment.Left;
            }
            else
            {
                brush = new SolidColorBrush(Color.Parse("#262C3A"));
                align = HorizontalAlignment.Right;
            }

            var bubble = new Bubble
            {
                Text = line.Text,
                Time = line.IsSystem ? string.Empty : DateTime.Now.ToString("HH:mm"),
                IsSystem = line.IsSystem,
                Align = align,
                BubbleBrush = brush
            };
            _lines.Add(bubble);
            _messages.ScrollIntoView(bubble);
        }
    }
}
