using ChatClient.Protocol_Signal;
using ChatClient.ProtocolSignal;
using ChatClient.ViewModel;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Configuration;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ChatClient
{
    public partial class MainWindow : Window
    {
        private ChatHubClient client;
        private readonly string _hubUrl;
        private readonly MainViewModel _viewModel = new MainViewModel();
        private ECDiffieHellman alice;
        private byte[] aliceSharedSecret;
        private byte[] aesKey;
        private byte[] hmacKey;
        private byte[] _publicKey;
        private byte[] _signPublicKey;
        private byte[] _ecdhD;
        private byte[] _peerEph;
        private byte[] _peerIdentity;
        private SessionEstablishment _session;
        private ulong _sendSeq;
        private readonly ReplayWindow _chatReplay = new ReplayWindow();
        private readonly ReplayWindow _controlReplay = new ReplayWindow();
        private Kuznechik kuznechik;
        private GostSignature _signature;
        private readonly Dictionary<string, MessageModel> _messageDict = new Dictionary<string, MessageModel>();
        private State state = State.NoSearch;
        private int ID = -1;

        private SimpleVoiceCall _voiceCall;
        private bool _isInCall;
        private bool _callRinging;
        private bool _cameraWhenConnected;
        private bool _incomingVideo;
        private bool _startCameraWhenVideoArrives;
        private const int VideoCallMark = 100000;
        private bool _isMuted;
        private string _myIP;
        private int _voicePort;
        private const string PortFile = "voice_port.txt";
        private const int VoicePortMin = 6100;
        private const int VoicePortMax = 7100;
        private float _peerVolume = 1.0f;
        private bool _isPeerMuted;
        private byte[] _voiceSessionKey;
        private byte[] _voiceIV;
        private readonly CallTonePlayer _callTones = new CallTonePlayer();
        private string _incomingCallerIP;
        private int _incomingCallerPort;
        private DirectPeerLink _directPeer;
        private CancellationTokenSource _directLinkCts;
        private int _peerId = -1;
        private bool _directP2PActive;
        private int _directPort;
        private const string DirectPortFile = "chat_direct_port.txt";
        private const int DirectPortMin = 7200;
        private const int DirectPortMax = 8200;
        private SimpleVideoCall _videoCall;
        private byte[] _videoSessionKey;
        private byte[] _videoIV;
        private byte[] _videoMacKey;
        private int _videoPort;
        private bool _isVideoActive;
        private bool _localCameraOn;
        private bool _videoViaServer;
        private bool _videoInvitePending;
        private bool _videoAcceptStarted;
        private string _pendingVideoHost;
        private int _pendingVideoPort;
        private const byte VideoTunnelMagic = 0x71;
        private const byte VideoTunnelKeys = 1;
        private const byte VideoTunnelInvite = 2;
        private const byte VideoTunnelAccept = 3;
        private const byte VideoTunnelFrame = 4;
        private readonly Queue<byte[]> _videoControlQueue = new Queue<byte[]>();
        private readonly object _videoQueueLock = new object();
        private byte[] _latestVideoFrame;
        private int _videoPumping;
        private const string VideoPortFile = "video_port.txt";
        private const int VideoPortMin = 8300;
        private const int VideoPortMax = 9300;
        private string _pendingDirectHost;
        private int _pendingDirectPort;
        private int _directReconnectVersion;
        private bool _directConnectInProgress;
        private int _activeDirectListenPort;

        private enum State
        {
            Search,
            Found,
            FoundNoClient,
            NoSearch
        }

        public MainWindow()
        {
            InitializeComponent();
            DataContext = _viewModel;
            _viewModel.Messages.CollectionChanged += Messages_CollectionChanged;
            _viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsCallActive))
                    UpdateCallRowLayout();
            };
            UpdateCallRowLayout();

            alice = ECDiffieHellman.Create(GostCurve.GetGost3410Curve());
            _publicKey = alice.PublicKey.ToByteArray();
            _ecdhD = alice.ExportParameters(true).D;
            _signature = IdentityStore.LoadOrCreate();
            _signPublicKey = _signature.GetPublicKey();

            _hubUrl = ConfigurationManager.AppSettings["ChatHubUrl"] ?? "http://72.56.77.55:8080/chat";
            client = new ChatHubClient(_hubUrl);
            client.GetConnectionAndPublicKey += GetConnectionAndPublicKey;
            client.CompareHMAC += CompareHMAC;
            client.SessionConfirm += OnSessionConfirm;
            client.LeftChat += LeftChat;
            client.MessageNotification += MessageNotification;
            client.MessageCallBack += MessageCallBack;
            client.MessageCallBackSigned += MessageCallBackSigned;
            client.IncomingCall += IncomingCall;
            client.CallAnswered += CallAnswered;
            client.CallEnded += CallEnded;
            client.ReceiveVoice += ReceiveVoice;
            client.ReceiveVoiceKeys += ReceiveVoiceKeys;
            client.ReceiveVideoKeys += ReceiveVideoKeys;
            client.ReceiveVideoInvite += ReceiveVideoInvite;
            client.ReceiveVideoAccept += ReceiveVideoAccept;
            client.ReceiveVideo += ReceiveVideo;
            client.EstablishDirectLink += OnEstablishDirectLink;

            _voicePort = GetPortFromFile();
            _directPort = GetDirectPortFromFile();
            _videoPort = GetVideoPortFromFile();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                await client.StartAsync();
                ID = await client.CreateUserAsync(_publicKey, _signPublicKey);
                _viewModel.IsFindEnabled = true;
            }
            catch (Exception ex)
            {
                _viewModel.IsFindEnabled = false;
                MessageBox.Show(
                    "Не удалось подключиться к серверу чата.\n" +
                    "Адрес: " + _hubUrl + "\n\n" +
                    ex.Message,
                    "Нет соединения",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private bool _isClosing;

        private async void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_isClosing)
                return;

            e.Cancel = true;
            _isClosing = true;
            await DisconnectUserAsync();
            EndVideoInternal(showMessage: false);
            _callTones.Dispose();
            client?.Dispose();
            Close();
        }

        private bool CanTalkToServer => client != null && client.IsConnected && ID != -1;

        private async Task FindAsync()
        {
            if (!CanTalkToServer)
                return;

            await client.ConnectAsync(ID);
        }

        private async Task DisconnectUserAsync(bool resetUi = true)
        {
            if (_isInCall)
            {
                try
                {
                    if (CanTalkToServer)
                        await client.SendCallEndAsync(ID);
                }
                catch
                {
                }

                EndCall();
            }

            if (CanTalkToServer)
            {
                try
                {
                    await client.DisconnectAsync(ID);
                }
                catch
                {
                }
            }

            EndVideoInternal(showMessage: false);
            TearDownDirectLink(notifyPeer: true);

            if (!resetUi)
                return;

            TextBoxMessage.Clear();
            _viewModel.ResetToIdle();
            _messageDict.Clear();
            state = State.NoSearch;
            _peerId = -1;
            _directP2PActive = false;
            ResetSessionCrypto();
        }

        public void GetConnectionAndPublicKey(byte[] publickey, byte[] signPublicKey)
        {
            if (publickey != null && signPublicKey != null)
            {
                ResetSessionCrypto();
                _signature.SetPeerKey(signPublicKey);
                _peerEph = publickey;
                _peerIdentity = signPublicKey;
                state = State.Found;
                _session = new SessionEstablishment();
                byte[] offer = _session.CreateOffer(_signature, _signPublicKey, _publicKey, signPublicKey, publickey);
                _ = client.SendHashProtocolAsync(_session.Handshake.OwnUkm, offer, ID);
                return;
            }

            state = State.Search;
            _viewModel.ShowSearching();
        }

        public async void CompareHMAC(byte[] key, byte[] hmac)
        {
            bool keysReady = false;
            try
            {
                keysReady = _session != null
                    && _peerEph != null
                    && _peerIdentity != null
                    && _session.AcceptAndDerive(
                        _signature,
                        _signPublicKey,
                        _publicKey,
                        _peerIdentity,
                        _peerEph,
                        key,
                        hmac,
                        (eph, ukm) => GostR501113.Vko512FromBlob(_ecdhD, eph, ukm));
            }
            catch
            {
                keysReady = false;
            }

            SessionEstablishment attempt = _session;
            if (!keysReady)
            {
                await SendConfirmAsync(Array.Empty<byte>());
                if (ReferenceEquals(_session, attempt))
                    FailHandshake();
                return;
            }

            SessionEstablishment session = _session;
            await SendConfirmAsync(session.CreateConfirmation());
            if (!ReferenceEquals(_session, session))
                return;
            if (session.ConsiderPending(out bool established, out int peerId))
            {
                if (established)
                    CompleteHandshake(peerId);
                else
                    FailHandshake();
            }
        }

        private void OnSessionConfirm(byte[] tag, int peerId)
        {
            if (_session == null || kuznechik != null)
                return;
            if (!_session.ConsiderConfirmation(tag, peerId, out bool established))
                return;
            if (established)
                CompleteHandshake(peerId);
            else
                FailHandshake();
        }

        private async Task SendConfirmAsync(byte[] tag)
        {
            try
            {
                if (client != null)
                    await client.SendSessionConfirmAsync(tag ?? Array.Empty<byte>(), ID);
            }
            catch
            {
            }
        }

        private void CompleteHandshake(int peerId)
        {
            if (kuznechik != null || _session == null || _session.MacKey == null)
                return;

            aliceSharedSecret = _session.SharedSecret;
            aesKey = _session.EncryptionKey;
            hmacKey = _session.MacKey;
            kuznechik = new Kuznechik();
            _sendSeq = 0;
            _chatReplay.Reset();
            _controlReplay.Reset();
            _peerId = peerId;
            _viewModel.ShowConnected();
            _myIP = GetLocalIPAddress();
            state = State.Found;
            _viewModel.AddSystemMessage("Защищённый канал установлен (VKO / Р 50.1.113—2016).");
            _viewModel.AddSystemMessage(_session.Handshake.TrustText());
            _ = BeginDirectPeerSessionAsync();
        }

        private void FailHandshake()
        {
            if (kuznechik != null)
                return;

            state = State.NoSearch;
            ResetSessionCrypto();
            _ = DisconnectUserAsync(resetUi: false);
            _viewModel.ShowProtocolFailed();
        }

        public void LeftChat()
        {
            EndCall();
            _viewModel.ShowPeerLeft();
            TextBoxMessage.Clear();
            state = State.FoundNoClient;
        }

        private void ResetSessionCrypto()
        {
            kuznechik = null;
            aesKey = null;
            hmacKey = null;
            aliceSharedSecret = null;
            _peerEph = null;
            _peerIdentity = null;
            _session = null;
            _sendSeq = 0;
            _chatReplay.Reset();
            _controlReplay.Reset();
        }

        private void Border_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
                DragMove();
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void WindowButtonState_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private async void ButtonFindAndCancelAndDisconnect_Click(object sender, RoutedEventArgs e)
        {
            if (state == State.NoSearch)
                await FindAsync();
            else if (state == State.Search)
                await CancelSearchAsync();
            else
                await DisconnectUserAsync();
        }

        private async Task CancelSearchAsync()
        {
            if (CanTalkToServer)
                await client.RemoveUserSearchAsync(ID);

            _viewModel.ResetToIdle();
            state = State.NoSearch;
        }

        public void MessageNotification(string text)
        {
            _viewModel.AddSystemMessage(text);
            ScrollToLast();
        }

        private void TextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter)
                return;

            if (Keyboard.Modifiers == ModifierKeys.Shift)
            {
                var textBox = (TextBox)sender;
                int caretPos = textBox.CaretIndex;
                textBox.Text = textBox.Text.Insert(caretPos, Environment.NewLine);
                textBox.CaretIndex = caretPos + Environment.NewLine.Length;
                e.Handled = true;
                return;
            }

            if (client == null || string.IsNullOrWhiteSpace(TextBoxMessage.Text) || kuznechik == null)
                return;

            e.Handled = true;
            _ = SendCurrentMessageAsync();
        }

        private void TextBoxMessage_TextChanged(object sender, TextChangedEventArgs e)
        {
            var textBox = (TextBox)sender;
            textBox.UpdateLayout();
            bool useTop = textBox.Text.Contains('\n')
                || textBox.Text.Contains('\r')
                || textBox.ActualHeight > textBox.MinHeight + 2;
            textBox.VerticalContentAlignment = useTop ? VerticalAlignment.Top : VerticalAlignment.Center;
        }

        private async void SendButton_Click(object sender, RoutedEventArgs e)
        {
            if (client == null || string.IsNullOrWhiteSpace(TextBoxMessage.Text) || kuznechik == null)
                return;

            await SendCurrentMessageAsync();
        }

        private async Task SendCurrentMessageAsync()
        {
            string text = TextBoxMessage.Text.Trim();
            if (string.IsNullOrEmpty(text) || state != State.Found || kuznechik == null)
                return;
            if (_directPeer?.IsConnected != true && !CanTalkToServer)
                return;

            var message = _viewModel.AddChatMessage(text, true, MessageStatus.Sent);
            _messageDict[message.Id] = message;
            ScrollToLast();
            TextBoxMessage.Text = string.Empty;

            try
            {
                byte[] messageBytes = Encoding.UTF8.GetBytes(text);
                byte[] signature = _signature.Sign(messageBytes);
                ulong seq = _sendSeq++;
                byte[] body = SessionCrypto.Protect(kuznechik, aesKey, hmacKey, seq, SessionContentType.Chat, messageBytes, out byte[] hmac);
                await SendSignedMessageRouteAsync(hmac, body, signature);
                message.Status = MessageStatus.Delivered;
            }
            catch (Exception ex)
            {
                _viewModel.AddSystemMessage("Не удалось отправить сообщение: " + ex.Message);
            }
        }

        public void MessageCallBack(byte[] hmac, string message, byte[] bytes)
        {
            string text = message ?? string.Empty;
            if (bytes != null && hmac != null && kuznechik != null && hmacKey != null)
            {
                if (SessionCrypto.Open(kuznechik, aesKey, hmacKey, _chatReplay, SessionContentType.Chat, bytes, hmac, out byte[] decryptedMessage, out _))
                    text += Encoding.UTF8.GetString(decryptedMessage);
                else
                    text += "⚠ ПОДДЕЛЬНОЕ ИЛИ ПОВТОРЁННОЕ СООБЩЕНИЕ";
            }

            _viewModel.AddChatMessage(text, false, MessageStatus.Delivered);
            ScrollToLast();
        }

        public void MessageCallBackSigned(byte[] hmac, string message, byte[] bytes, byte[] signature)
        {
            if (hmac == null || bytes == null || kuznechik == null || hmacKey == null ||
                !SessionCrypto.Open(kuznechik, aesKey, hmacKey, _chatReplay, SessionContentType.Chat, bytes, hmac, out byte[] decrypted, out _))
            {
                _viewModel.AddChatMessage("⚠ ПОДДЕЛЬНОЕ ИЛИ ПОВТОРЁННОЕ СООБЩЕНИЕ", false, MessageStatus.Delivered);
                ScrollToLast();
                return;
            }

            bool signatureValid = _signature.Verify(decrypted, signature);
            string messageText = Encoding.UTF8.GetString(decrypted);

            if (!signatureValid)
                messageText = "⚠ ПОДДЕЛЬНОЕ: " + messageText;

            _viewModel.AddChatMessage(messageText, false, MessageStatus.Delivered);
            ScrollToLast();
        }

        private void Messages_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Add)
                ScrollToLast();
        }

        private void ScrollToLast()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                ListViewMessage.UpdateLayout();
                ScrollViewer viewer = FindScrollViewer(ListViewMessage);
                if (viewer != null)
                    viewer.ScrollToEnd();
                else if (ListViewMessage.Items.Count > 0)
                    ListViewMessage.ScrollIntoView(ListViewMessage.Items[ListViewMessage.Items.Count - 1]);
            }), DispatcherPriority.Loaded);
        }

        private static ScrollViewer FindScrollViewer(DependencyObject root)
        {
            if (root is ScrollViewer viewer)
                return viewer;

            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                ScrollViewer child = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
                if (child != null)
                    return child;
            }

            return null;
        }

        private void MyAvatar_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isInCall)
            {
                _viewModel.AddSystemMessage("Нет активного звонка");
                return;
            }

            MuteButton_Click(sender, e);
        }

        private void PeerAvatar_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isInCall)
            {
                _viewModel.AddSystemMessage("Нет активного звонка");
                return;
            }

            PeerVolumeSlider.Value = _peerVolume * 100;
            UpdatePeerVolumePopupUi();
            PeerVolumePopup.PlacementTarget = PeerParticipantTile;
            PeerVolumePopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse;
            PeerVolumePopup.IsOpen = true;
            e.Handled = true;
        }

        private void UpdatePeerVolumePopupUi()
        {
            PeerVolumeHeader.Text = _isPeerMuted
                ? "Собеседник заглушен"
                : $"Громкость: {_peerVolume * 100:F0}%";
            PeerVolumeMuteButton.Content = _isPeerMuted
                ? "Включить звук собеседника"
                : "Заглушить собеседника";
        }

        private void PeerVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!PeerVolumePopup.IsOpen)
                return;

            _peerVolume = (float)(PeerVolumeSlider.Value / 100);
            if (!_isPeerMuted)
                _voiceCall?.SetSpeakerVolume(_peerVolume);

            UpdatePeerVolumePopupUi();
        }

        private void PeerVolumeMuteButton_Click(object sender, RoutedEventArgs e)
        {
            _isPeerMuted = !_isPeerMuted;
            _voiceCall?.SetSpeakerVolume(_isPeerMuted ? 0 : _peerVolume);
            if (_callRinging)
                ShowPeerRinging();
            else
                ShowPeerJoined();
            UpdatePeerVolumePopupUi();
        }

        private async void CallButton_Click(object sender, RoutedEventArgs e)
        {
            await StartOutgoingCallAsync(withCamera: false);
        }

        private async Task StartOutgoingCallAsync(bool withCamera)
        {
            if (_isInCall)
            {
                if (withCamera)
                    await ToggleCameraAsync();
                return;
            }

            try
            {
                await GenerateVoiceKeysAsync();
                _myIP = GetLocalIPAddress();
                _viewModel.ShowActiveCall();
                ApplyCameraButtonVisuals();

                _voiceCall = CreateVoiceCall(microphoneEnabled: true);
                ApplyVoiceKeysIfReady();
                _voicePort = _voiceCall.BindLocalPort(_voicePort);
                _myIP = GetLocalIPAddress();

                int advertisedPort = _voicePort + (withCamera ? VideoCallMark : 0);
                await SendCallRequestRouteAsync(_myIP, advertisedPort);
                _isInCall = true;
                _callRinging = true;
                _cameraWhenConnected = withCamera;
                ShowPeerRinging();
                _callTones.PlayOutgoing();
                _viewModel.AddSystemMessage(withCamera ? "Видеозвонок..." : "Звонок...");
            }
            catch (Exception ex)
            {
                _viewModel.AddSystemMessage("Ошибка звонка: " + ex.Message);
                EndCall();
            }
        }

        private void MuteButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_isInCall)
                return;

            _isMuted = !_isMuted;
            _voiceCall?.SetMute(_isMuted);
            ApplyMuteButtonVisuals();
            if (_isMuted)
            {
                MyGlowBorder.Opacity = 0;
                SetMyVoiceStatus("Микрофон выключен", muted: true);
            }
            else
            {
                SetMyVoiceStatus(null);
            }
        }

        private void ShowPeerRinging()
        {
            PeerGlowBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(35, 165, 89));
            PeerGlowBorder.Opacity = 0;
            PeerParticipantTile.Background = new SolidColorBrush(Color.FromRgb(78, 80, 88));
            PeerAvatarBorder.Background = new SolidColorBrush(Color.FromRgb(43, 45, 49));
            PeerAvatarIcon.Foreground = new SolidColorBrush(Color.FromRgb(148, 155, 164));
            RemoteVideoImage.Opacity = 0.35;
            PeerVoiceStatus.Text = "Звоним…";
            PeerVoiceStatus.Foreground = new SolidColorBrush(Color.FromRgb(148, 155, 164));
            PeerVoiceStatus.Visibility = Visibility.Visible;
        }

        private void ShowPeerJoined()
        {
            PeerGlowBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(35, 165, 89));
            PeerGlowBorder.Opacity = 0;
            PeerParticipantTile.Background = new SolidColorBrush(Color.FromRgb(60, 74, 62));
            PeerAvatarBorder.Background = new SolidColorBrush(Color.FromRgb(63, 65, 71));
            PeerAvatarIcon.Foreground = new SolidColorBrush(Color.FromRgb(219, 222, 225));
            RemoteVideoImage.Opacity = 1;
            PeerVoiceStatus.Text = _isPeerMuted ? "Заглушен" : string.Empty;
            PeerVoiceStatus.Foreground = new SolidColorBrush(Color.FromRgb(237, 66, 69));
            PeerVoiceStatus.Visibility = _isPeerMuted ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateCallRowLayout()
        {
            if (CallRow == null || ChatRow == null)
                return;

            // Фиксированная высота сцены звонка — не растёт при увеличении окна.
            const double callStageHeight = 410;
            if (_viewModel.IsCallActive)
            {
                CallRow.Height = new GridLength(callStageHeight);
                ChatRow.Height = new GridLength(1, GridUnitType.Star);
            }
            else
            {
                CallRow.Height = new GridLength(0);
                ChatRow.Height = new GridLength(1, GridUnitType.Star);
            }
        }

        private void SetMyVoiceStatus(string message, bool muted = false)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                MyStatusText.Visibility = Visibility.Collapsed;
                MyStatusText.Text = string.Empty;
                return;
            }

            MyStatusText.Visibility = Visibility.Visible;
            MyStatusText.Text = message;
            MyStatusText.Foreground = new SolidColorBrush(muted
                ? Color.FromRgb(237, 66, 69)
                : Color.FromRgb(148, 155, 164));
        }

        private void ApplyMuteButtonVisuals()
        {
            const string glyph = "\uE720";
            var normal = new SolidColorBrush(Color.FromRgb(78, 80, 88));
            var muted = new SolidColorBrush(Color.FromRgb(237, 66, 69));

            MuteButton.Content = glyph;
            MuteButton.Background = _isMuted ? muted : normal;

            if (VideoMuteButton != null)
            {
                VideoMuteButton.Content = glyph;
                VideoMuteButton.Background = _isMuted ? muted : normal;
            }
        }

        private void ApplyCameraButtonVisuals()
        {
            if (CallStageCameraButton == null)
                return;

            var normal = new SolidColorBrush(Color.FromRgb(78, 80, 88));
            var active = new SolidColorBrush(Color.FromRgb(35, 165, 89));

            CallStageCameraButton.Content = "\uE714";
            CallStageCameraButton.Background = _localCameraOn ? active : normal;
            CallStageCameraButton.ToolTip = _localCameraOn ? "Выключить камеру" : "Включить камеру";
        }

        private async void CallStageCameraButton_Click(object sender, RoutedEventArgs e)
        {
            await ToggleCameraAsync();
        }

        private async Task ToggleCameraAsync()
        {
            if (_localCameraOn)
            {
                _videoCall?.StopCapture();
                _localCameraOn = false;
                ClearLocalPreview();
                ApplyCameraButtonVisuals();
                _viewModel.AddSystemMessage("Камера выключена.");
                return;
            }

            if (_isVideoActive && _videoCall != null)
            {
                _videoCall.Start();
                _localCameraOn = true;
                ApplyCameraButtonVisuals();
                return;
            }

            if (state != State.Found || kuznechik == null)
            {
                _viewModel.AddSystemMessage("Сначала найдите собеседника.");
                return;
            }

            if (_directPeer?.IsConnected != true && !CanTalkToServer)
            {
                _viewModel.AddSystemMessage("Нет связи с сервером, видео отправить некуда.");
                return;
            }

            await StartVideoInviteAsync();
        }

        private async void EndCallButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_isInCall && !_isVideoActive)
                return;

            if (_isInCall)
            {
                try
                {
                    await SendCallEndRouteAsync();
                }
                catch
                {
                }
            }

            EndCall();
            _viewModel.AddSystemMessage("Звонок завершен");
        }

        private string GetLocalIPAddress()
        {
            try
            {
                using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
                {
                    socket.Connect("8.8.8.8", 65530);
                    if (socket.LocalEndPoint is IPEndPoint endPoint)
                        return endPoint.Address.ToString();
                }
            }
            catch
            {
            }

            return "127.0.0.1";
        }

        public void IncomingCall(int fromUserId, string callerIP, int callerPort)
        {
            if (_isInCall)
                return;

            bool video = callerPort >= VideoCallMark;
            if (video)
                callerPort -= VideoCallMark;

            _incomingCallerIP = callerIP;
            _incomingCallerPort = callerPort;
            _incomingVideo = false;
            _startCameraWhenVideoArrives = video;
            IncomingCallSubtitleText.Text = video
                ? "Входящий видеозвонок…"
                : "Входящий голосовой звонок…";
            _viewModel.IsIncomingCallVisible = true;
            _callTones.PlayIncoming();
        }

        private async void AcceptIncomingCall_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.IsIncomingCallVisible = false;
            _callTones.Stop();
            if (_incomingVideo && !_isInCall && string.IsNullOrEmpty(_incomingCallerIP))
            {
                _incomingVideo = false;
                _startCameraWhenVideoArrives = true;
                IncomingCallSubtitleText.Text = "Входящий голосовой звонок…";
                _ = AcceptVideoInviteAsync();
                return;
            }

            _incomingVideo = false;
            _viewModel.ShowActiveCall();
            ApplyCameraButtonVisuals();

            _voiceCall = CreateVoiceCall(microphoneEnabled: true);
            ApplyVoiceKeysIfReady();
            _voicePort = _voiceCall.BindLocalPort(_voicePort);
            _voiceCall.SetRemote(_incomingCallerIP, _incomingCallerPort);
            _myIP = GetLocalIPAddress();

            try
            {
                await SendCallAnswerRouteAsync(true, _myIP, _voicePort);
                _isInCall = true;
                _callRinging = false;
                ShowPeerJoined();
                _voiceCall.BeginLocalAudio();
                _viewModel.AddSystemMessage("Звонок принят");
                if (_videoInvitePending && _videoSessionKey != null)
                    _ = AcceptVideoInviteAsync();
            }
            catch (Exception ex)
            {
                _viewModel.AddSystemMessage("Не удалось принять звонок: " + ex.Message);
                EndCall();
            }
        }

        private async void DeclineIncomingCall_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.IsIncomingCallVisible = false;
            _callTones.Stop();
            bool videoOnly = _incomingVideo && string.IsNullOrEmpty(_incomingCallerIP);
            _incomingVideo = false;
            IncomingCallSubtitleText.Text = "Входящий голосовой звонок…";
            try
            {
                if (videoOnly)
                {
                    _videoInvitePending = false;
                    SendVideoAcceptRoute(false, string.Empty, 0);
                }
                else
                    await SendCallAnswerRouteAsync(false, "", 0);
            }
            catch
            {
            }
        }

        public void CallAnswered(int fromUserId, bool accept, string answererIP, int answererPort)
        {
            _callTones.Stop();
            _callRinging = false;
            _viewModel.IsIncomingCallVisible = false;

            if (accept)
            {
                bool alreadyLive = _isInCall && _voiceCall != null;
                _isInCall = true;
                ShowPeerJoined();
                ApplyVoiceKeysIfReady();
                if (!string.IsNullOrWhiteSpace(answererIP) && answererPort > 0)
                    _voiceCall?.SetRemote(answererIP, answererPort);
                _voiceCall?.BeginLocalAudio();
                if (!alreadyLive)
                    _viewModel.AddSystemMessage("Собеседник ответил");
                if (_cameraWhenConnected)
                {
                    _cameraWhenConnected = false;
                    _ = StartVideoInviteAsync();
                }
                return;
            }

            _viewModel.AddSystemMessage("Собеседник отклонил звонок");
            EndCall();
        }

        public void CallEnded(int fromUserId)
        {
            _viewModel.AddSystemMessage("Собеседник завершил звонок");
            EndCall();
        }

        private void EndCall()
        {
            if (_isVideoActive)
                EndVideoInternal(showMessage: false);

            _callTones.Stop();
            _voiceCall?.HangUp();
            _voiceCall?.Dispose();
            _voiceCall = null;
            _isInCall = false;
            _callRinging = false;
            _cameraWhenConnected = false;
            _incomingVideo = false;
            _startCameraWhenVideoArrives = false;
            _isMuted = false;
            _isPeerMuted = false;
            _viewModel.IsIncomingCallVisible = false;
            _viewModel.ShowIdleCall();

            ApplyMuteButtonVisuals();
            ApplyCameraButtonVisuals();
            MyGlowBorder.Opacity = 0;
            PeerSelfMutedBadge.Visibility = Visibility.Collapsed;
            ShowPeerJoined();
            SetMyVoiceStatus(null);
            UpdateVideoTilePresentation();

            if (_voiceSessionKey != null)
                Array.Clear(_voiceSessionKey, 0, _voiceSessionKey.Length);
            if (_voiceIV != null)
                Array.Clear(_voiceIV, 0, _voiceIV.Length);

            _voiceSessionKey = null;
            _voiceIV = null;
        }

        private byte[] ProtectVoiceKeys(byte[] sessionKey, byte[] iv)
        {
            if (kuznechik == null || aesKey == null)
                throw new InvalidOperationException("Сеансовый ключ шифрования ещё не выведен.");

            byte[] payload = new byte[48];
            Array.Copy(sessionKey, 0, payload, 0, 32);
            Array.Copy(iv, 0, payload, 32, 16);
            ulong seq = _sendSeq++;
            return SessionCrypto.WrapBlob(kuznechik, aesKey, hmacKey, seq, SessionContentType.Control, payload);
        }

        private bool TryUnprotectVoiceKeys(byte[] blob, out byte[] sessionKey, out byte[] iv)
        {
            sessionKey = null;
            iv = null;
            if (kuznechik == null || aesKey == null || hmacKey == null || blob == null)
                return false;

            if (!SessionCrypto.OpenBlob(kuznechik, aesKey, hmacKey, _controlReplay, SessionContentType.Control, blob, out byte[] plain))
                return false;
            if (plain == null || plain.Length != 48)
                return false;

            sessionKey = new byte[32];
            iv = new byte[16];
            Array.Copy(plain, 0, sessionKey, 0, 32);
            Array.Copy(plain, 32, iv, 0, 16);
            return true;
        }

        private async Task BeginDirectPeerSessionAsync()
        {
            TearDownDirectLink(notifyPeer: false);
            _directP2PActive = false;
            _directPeer = new DirectPeerLink();
            WireDirectPeerEvents(_directPeer);
            _directLinkCts = new CancellationTokenSource();

            string ip = GetDirectLinkAdvertiseAddress();
            bool loopbackListen = ip == "127.0.0.1";

            if (ID < _peerId)
            {
                int listenPort = AllocateDirectListenPort();
                _activeDirectListenPort = listenPort;
                try
                {
                    _directPeer.StartListening(listenPort, loopbackListen);
                }
                catch (Exception ex)
                {
                    NotifyTransportStatus("Не удалось открыть порт прямого канала: " + ex.Message);
                    _ = ScheduleDirectReconnectAsync();
                    return;
                }

                try
                {
                    await client.RegisterDirectEndpointAsync(ID, ip, listenPort);
                    await client.RefreshDirectLinkAsync(ID);
                }
                catch (Exception ex)
                {
                    NotifyTransportStatus("Не удалось зарегистрировать прямой канал: " + ex.Message);
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _directPeer.AcceptIncomingAsync(_directLinkCts.Token).ConfigureAwait(false);
                        await client.NotifyDirectLinkReadyAsync(ID).ConfigureAwait(false);
                        Dispatcher.BeginInvoke(new Action(OnDirectLinkReady));
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                            NotifyTransportStatus("Прямой канал: " + ex.Message)));
                        if (state == State.Found && !_isClosing)
                            _ = ScheduleDirectReconnectAsync();
                    }
                });
            }
            else
            {
                try
                {
                    await client.RegisterDirectEndpointAsync(ID, ip, 0);
                    await client.RefreshDirectLinkAsync(ID);
                }
                catch (Exception ex)
                {
                    NotifyTransportStatus("Не удалось зарегистрировать прямой канал: " + ex.Message);
                }

                TryConnectDirectPeer();
            }
        }

        private int AllocateDirectListenPort()
        {
            return GetDirectPortFromFile();
        }

        private void OnEstablishDirectLink(string host, int port)
        {
            _pendingDirectHost = host;
            _pendingDirectPort = port;
            TryConnectDirectPeer();
        }

        private void TryConnectDirectPeer()
        {
            if (_directPeer == null || _peerId < 0 || ID < _peerId)
                return;
            if (string.IsNullOrWhiteSpace(_pendingDirectHost) || _pendingDirectPort <= 0)
                return;
            if (_directP2PActive || _directConnectInProgress)
                return;

            _ = ConnectDirectClientAsync(_pendingDirectHost, _pendingDirectPort);
        }

        private async Task ConnectDirectClientAsync(string host, int port)
        {
            if (_directConnectInProgress || _directP2PActive)
                return;

            _directConnectInProgress = true;
            try
            {
                bool connected = false;
                for (int attempt = 0; attempt < 8 && !connected; attempt++)
                {
                    if (attempt > 0)
                    {
                        try
                        {
                            await client.RefreshDirectLinkAsync(ID).ConfigureAwait(false);
                        }
                        catch
                        {
                        }

                        await Task.Delay(250 + attempt * 150).ConfigureAwait(false);
                    }

                    if (_directLinkCts == null || _directPeer == null || state != State.Found)
                        return;

                    int targetPort = _pendingDirectPort > 0 ? _pendingDirectPort : port;
                    string targetHost = string.IsNullOrWhiteSpace(_pendingDirectHost) ? host : _pendingDirectHost;

                    connected = await TryConnectDirectAsync("127.0.0.1", targetPort).ConfigureAwait(false);
                    if (!connected && !string.IsNullOrWhiteSpace(targetHost)
                        && !string.Equals(targetHost, "127.0.0.1", StringComparison.OrdinalIgnoreCase))
                    {
                        connected = await TryConnectDirectAsync(targetHost, targetPort).ConfigureAwait(false);
                    }
                }

                if (!connected)
                    throw new InvalidOperationException("Не удалось установить прямое TCP-соединение.");

                await client.NotifyDirectLinkReadyAsync(ID);
                OnDirectLinkReady();
            }
            catch (Exception ex)
            {
                NotifyTransportStatus("Прямой канал: " + ex.Message);
                if (state == State.Found && !_isClosing)
                    _ = ScheduleDirectReconnectAsync();
            }
            finally
            {
                _directConnectInProgress = false;
            }
        }

        private async Task<bool> TryConnectDirectAsync(string host, int port)
        {
            try
            {
                await _directPeer.ConnectAsync(host, port, _directLinkCts.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        private void OnDirectLinkReady()
        {
            _directP2PActive = true;
            if (state == State.Found)
            {
                _viewModel.IsInputEnabled = true;
                _viewModel.StatusText = "Собеседник на связи";
            }

            _viewModel.SetDirectLinkStatus(
                "Прямой канал активен: сообщения и сигнализация звонков идут между вами, сервер их не передаёт.");
        }

        private void NotifyTransportStatus(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            _viewModel.SetDirectLinkStatus(message.Trim());
        }

        private void WireDirectPeerEvents(DirectPeerLink link)
        {
            link.SignedMessageReceived += (hmac, bytes, signature) =>
                Dispatcher.BeginInvoke(new Action(() => MessageCallBackSigned(hmac, string.Empty, bytes, signature)));
            link.CallRequestReceived += (callerIp, callerPort) =>
                Dispatcher.BeginInvoke(new Action(() => IncomingCall(_peerId, callerIp, callerPort)));
            link.CallAnswerReceived += (accept, ip, port) =>
                Dispatcher.BeginInvoke(new Action(() => CallAnswered(_peerId, accept, ip, port)));
            link.CallEndReceived += () =>
                Dispatcher.BeginInvoke(new Action(() => CallEnded(_peerId)));
            link.VoiceKeysReceived += (sessionKey, iv) =>
                Dispatcher.BeginInvoke(new Action(() => ReceiveVoiceKeys(_peerId, sessionKey, iv)));
            link.VideoKeysReceived += blob =>
                Dispatcher.BeginInvoke(new Action(() => OnDirectVideoKeys(blob)));
            link.VideoInviteReceived += (host, port) =>
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _videoViaServer = false;
                    OnDirectVideoInvite(host, port);
                }));
            link.VideoAcceptReceived += (accept, host, port) =>
                Dispatcher.BeginInvoke(new Action(() => OnDirectVideoAccept(accept, host, port)));
            link.PeerLeftReceived += () =>
                Dispatcher.BeginInvoke(new Action(OnDirectPeerLeft));
            link.LinkStatusChanged += msg =>
                Dispatcher.BeginInvoke(new Action(() => NotifyTransportStatus(msg)));

            TryConnectDirectPeer();
        }

        private void OnDirectPeerLeft()
        {
            if (state != State.Found || _isClosing)
                return;

            _directP2PActive = false;
            NotifyTransportStatus("Прямой канал закрыт. Переподключение…");
            _ = ScheduleDirectReconnectAsync();
        }

        private async Task ScheduleDirectReconnectAsync()
        {
            int version = Interlocked.Increment(ref _directReconnectVersion);
            await Task.Delay(1000).ConfigureAwait(false);
            if (version != _directReconnectVersion || state != State.Found || _isClosing || _directP2PActive)
                return;

            await Dispatcher.InvokeAsync(async () =>
            {
                if (state == State.Found && !_directP2PActive)
                    await BeginDirectPeerSessionAsync();
            });
        }

        private string GetDirectLinkAdvertiseAddress()
        {
            if (_hubUrl.IndexOf("localhost", StringComparison.OrdinalIgnoreCase) >= 0
                || _hubUrl.IndexOf("127.0.0.1", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "127.0.0.1";
            }

            return GetLocalIPAddress();
        }

        private void TearDownDirectLink(bool notifyPeer)
        {
            Interlocked.Increment(ref _directReconnectVersion);

            try
            {
                if (notifyPeer && _directPeer?.IsConnected == true)
                    _directPeer.SendPeerLeft();
            }
            catch
            {
            }

            try { _directLinkCts?.Cancel(); } catch { }
            _directLinkCts?.Dispose();
            _directLinkCts = null;
            _directPeer?.Dispose();
            _directPeer = null;
            _directP2PActive = false;

            if (notifyPeer)
            {
                _pendingDirectHost = null;
                _pendingDirectPort = 0;
                _viewModel.ClearDirectLinkStatus();
            }
        }

        private async Task SendSignedMessageRouteAsync(byte[] hmac, byte[] encrypted, byte[] signature)
        {
            if (_directPeer?.IsConnected == true)
            {
                _directPeer.SendSignedMessage(hmac, encrypted, signature);
                return;
            }

            if (_directP2PActive)
            {
                _directP2PActive = false;
                await ResetServerDirectRelayAsync().ConfigureAwait(false);
            }

            if (CanTalkToServer)
                await client.SendSignedMessageAsync(hmac, encrypted, signature, ID).ConfigureAwait(false);
        }

        private async Task ResetServerDirectRelayAsync()
        {
            if (!CanTalkToServer || _peerId < 0)
                return;

            try
            {
                string ip = GetDirectLinkAdvertiseAddress();
                int port = ID < _peerId ? _activeDirectListenPort : 0;
                await client.RegisterDirectEndpointAsync(ID, ip, port).ConfigureAwait(false);
                await client.RefreshDirectLinkAsync(ID).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private async Task SendCallRequestRouteAsync(string callerIp, int callerPort)
        {
            await SendCallSignalAsync(
                () => _directPeer.SendCallRequest(callerIp, callerPort),
                () => client.SendCallRequestAsync(ID, callerIp, callerPort));
        }

        private async Task SendCallAnswerRouteAsync(bool accept, string answererIp, int answererPort)
        {
            await SendCallSignalAsync(
                () => _directPeer.SendCallAnswer(accept, answererIp, answererPort),
                () => client.SendCallAnswerAsync(ID, accept, answererIp, answererPort));
        }

        private async Task SendCallEndRouteAsync()
        {
            await SendCallSignalAsync(
                () => _directPeer.SendCallEnd(),
                () => client.SendCallEndAsync(ID));
        }

        private async Task SendCallSignalAsync(Action directSend, Func<Task> hubSend)
        {
            Exception hubError = null;
            if (CanTalkToServer)
            {
                try
                {
                    await hubSend();
                }
                catch (Exception ex)
                {
                    hubError = ex;
                }
            }

            if (_directPeer?.IsConnected == true)
            {
                try
                {
                    directSend();
                }
                catch
                {
                }
            }

            if (hubError != null && _directPeer?.IsConnected != true)
                throw hubError;
        }

        private Task SendVoiceKeysRouteAsync(byte[] sessionKey, byte[] iv)
        {
            if (_directPeer?.IsConnected == true)
            {
                _directPeer.SendVoiceKeys(sessionKey, iv);
                return Task.CompletedTask;
            }

            if (CanTalkToServer)
                return client.SendVoiceKeysAsync(ID, sessionKey, iv);

            return Task.CompletedTask;
        }

        private async void VideoButton_Click(object sender, RoutedEventArgs e)
        {
            await StartOutgoingCallAsync(withCamera: true);
        }

        private void EndVideoButton_Click(object sender, RoutedEventArgs e)
        {
            EndVideoInternal(showMessage: true);
        }

        private async Task StartVideoInviteAsync()
        {
            try
            {
                _videoViaServer = _directPeer?.IsConnected != true;
                await GenerateVideoSessionKeysAsync();
                EnsureVideoCall();

                string ip = string.Empty;
                int port = 0;
                if (_videoViaServer)
                    AttachVideoRelay();
                else
                {
                    _videoPort = _videoCall.BindLocalPort(_videoPort);
                    ip = GetLocalIPAddress();
                    port = _videoPort;
                }

                SendVideoKeysRoute(ProtectVideoSession(_videoSessionKey, _videoIV, _videoMacKey));
                SendVideoInviteRoute(ip, port);
                ApplyVideoSessionKeys();
                _videoCall.Start();
                _isVideoActive = true;
                _localCameraOn = true;
                ShowVideoOverlay(true);
                if (!_viewModel.IsCallActive)
                    _viewModel.ShowActiveCall();
                ApplyCameraButtonVisuals();
                NotifyTransportStatus(_videoViaServer
                    ? "Видеозвонок: через сервер (ГОСТ)."
                    : "Видеозвонок: приглашение отправлено (ГОСТ).");
            }
            catch (Exception ex)
            {
                _viewModel.AddSystemMessage("Видео: " + ex.Message);
                EndVideoInternal(showMessage: false);
            }
        }

        private void OnDirectVideoKeys(byte[] blob)
        {
            if (!TryUnprotectVideoSession(blob, out byte[] key, out byte[] iv, out byte[] macKey))
            {
                _viewModel.AddSystemMessage("Видео: не удалось принять ключи сессии.");
                return;
            }

            _videoSessionKey = key;
            _videoIV = iv;
            _videoMacKey = macKey;
            ApplyVideoSessionKeys();

            if (_videoInvitePending && !_isVideoActive)
                PresentIncomingVideo();
        }

        private void OnDirectVideoInvite(string host, int port)
        {
            _pendingVideoHost = host;
            _pendingVideoPort = port;
            _videoInvitePending = true;

            if (_videoSessionKey == null)
            {
                NotifyTransportStatus("Видео: ожидание ключей ГОСТ…");
                return;
            }

            PresentIncomingVideo();
        }

        private void PresentIncomingVideo()
        {
            if (_isInCall || _viewModel.IsCallActive)
            {
                _ = AcceptVideoInviteAsync();
                return;
            }

            if (_viewModel.IsIncomingCallVisible)
                return;

            _incomingVideo = true;
            _incomingCallerIP = null;
            IncomingCallSubtitleText.Text = "Входящий видеозвонок…";
            _viewModel.IsIncomingCallVisible = true;
            _callTones.PlayIncoming();
        }

        private async Task AcceptVideoInviteAsync()
        {
            if (_isVideoActive || _videoAcceptStarted)
                return;

            _videoAcceptStarted = true;
            try
            {
                EnsureVideoCall();
                string ip = string.Empty;
                int port = 0;
                if (_videoViaServer)
                    AttachVideoRelay();
                else
                {
                    _videoPort = _videoCall.BindLocalPort(_videoPort);
                    _videoCall.SetRemote(_pendingVideoHost, _pendingVideoPort);
                    ip = GetLocalIPAddress();
                    port = _videoPort;
                }

                ApplyVideoSessionKeys();
                _isVideoActive = true;
                _localCameraOn = _startCameraWhenVideoArrives;
                _startCameraWhenVideoArrives = false;
                if (_localCameraOn)
                    _videoCall.Start();
                ShowVideoOverlay(true);
                ApplyCameraButtonVisuals();

                SendVideoAcceptRoute(true, ip, port);
                NotifyTransportStatus(_videoViaServer
                    ? "Видео: через сервер (Кузнечик)."
                    : "Видео: соединение P2P (Кузнечик).");
            }
            catch (Exception ex)
            {
                _viewModel.AddSystemMessage("Видео: " + ex.Message);
                SendVideoAcceptRoute(false, string.Empty, 0);
                EndVideoInternal(showMessage: false);
            }
        }

        private void OnDirectVideoAccept(bool accept, string host, int port)
        {
            if (!accept)
            {
                _viewModel.AddSystemMessage("Собеседник отклонил видео.");
                EndVideoInternal(showMessage: false);
                return;
            }

            if (!_videoViaServer)
                _videoCall?.SetRemote(host, port);
        }

        private async Task GenerateVideoSessionKeysAsync()
        {
            _videoSessionKey = new byte[32];
            _videoIV = new byte[16];
            _videoMacKey = new byte[32];

            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(_videoSessionKey);
                rng.GetBytes(_videoIV);
                rng.GetBytes(_videoMacKey);
            }

            await Task.CompletedTask;
        }

        private void EnsureVideoCall()
        {
            if (_videoCall != null)
                return;

            _videoCall = new SimpleVideoCall(Dispatcher);
            _videoCall.LocalFrameCaptured += src =>
                Dispatcher.BeginInvoke(new Action(() => ApplyLocalVideoFrame(src)));
            _videoCall.RemoteFrameReceived += src =>
                Dispatcher.BeginInvoke(new Action(() => ApplyRemoteVideoFrame(src)));
            _videoCall.RemoteCameraStopped += () =>
                Dispatcher.BeginInvoke(new Action(ClearRemotePreview));
            _videoCall.StatusChanged += NotifyTransportStatus;
        }

        private void ClearLocalPreview()
        {
            LocalVideoImage.Source = null;
            OverlayLocalVideoImage.Source = null;
            UpdateVideoTilePresentation();
        }

        private void ApplyLocalVideoFrame(ImageSource source)
        {
            LocalVideoImage.Source = source;
            OverlayLocalVideoImage.Source = source;
            UpdateVideoTilePresentation();
        }

        private void ApplyRemoteVideoFrame(ImageSource source)
        {
            RemoteVideoImage.Source = source;
            OverlayRemoteVideoImage.Source = source;
            OverlayRemoteVideoImage.Visibility = Visibility.Visible;
            OverlayRemoteAvatar.Visibility = Visibility.Collapsed;
            UpdateVideoTilePresentation();
        }

        private void ClearRemotePreview()
        {
            RemoteVideoImage.Source = null;
            OverlayRemoteVideoImage.Source = null;
            OverlayRemoteVideoImage.Visibility = Visibility.Collapsed;
            OverlayRemoteAvatar.Visibility = Visibility.Visible;
            UpdateVideoTilePresentation();
        }

        private void UpdateVideoTilePresentation()
        {
            bool showTiles = _isVideoActive && _viewModel.IsCallActive;

            LocalVideoImage.Visibility = _localCameraOn && LocalVideoImage.Source != null && showTiles
                ? Visibility.Visible
                : Visibility.Collapsed;
            RemoteVideoImage.Visibility = RemoteVideoImage.Source != null && showTiles
                ? Visibility.Visible
                : Visibility.Collapsed;

            MyAvatarBorder.Visibility = LocalVideoImage.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
            PeerAvatarBorder.Visibility = RemoteVideoImage.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private void ApplyVideoSessionKeys()
        {
            if (_videoCall == null || _videoSessionKey == null || _videoIV == null || _videoMacKey == null)
                return;

            _videoCall.SetSessionKeys(_videoSessionKey, _videoIV, _videoMacKey);
        }

        private void ShowVideoOverlay(bool visible)
        {
            VideoOverlay.Visibility = Visibility.Collapsed;
            if (visible && !_viewModel.IsCallActive)
                _viewModel.ShowActiveCall();
            if (!visible)
            {
                LocalVideoImage.Source = null;
                RemoteVideoImage.Source = null;
                OverlayLocalVideoImage.Source = null;
                OverlayRemoteVideoImage.Source = null;
                OverlayRemoteVideoImage.Visibility = Visibility.Collapsed;
                OverlayRemoteAvatar.Visibility = Visibility.Visible;
            }

            UpdateVideoTilePresentation();
            ApplyCameraButtonVisuals();
        }

        private void EndVideoInternal(bool showMessage)
        {
            _videoCall?.Stop();
            _videoCall?.Dispose();
            _videoCall = null;
            _isVideoActive = false;
            _localCameraOn = false;
            _videoViaServer = false;
            _videoInvitePending = false;
            _videoAcceptStarted = false;
            ShowVideoOverlay(false);

            if (_videoSessionKey != null)
                Array.Clear(_videoSessionKey, 0, _videoSessionKey.Length);
            if (_videoIV != null)
                Array.Clear(_videoIV, 0, _videoIV.Length);
            if (_videoMacKey != null)
                Array.Clear(_videoMacKey, 0, _videoMacKey.Length);

            _videoSessionKey = null;
            _videoIV = null;
            _videoMacKey = null;

            if (showMessage)
                _viewModel.AddSystemMessage("Видеозвонок завершён.");
        }

        private byte[] ProtectVideoSession(byte[] sessionKey, byte[] iv, byte[] macKey)
        {
            if (kuznechik == null || aesKey == null)
                throw new InvalidOperationException("Сеансовый ключ чата ещё не выведен.");

            byte[] payload = new byte[80];
            Array.Copy(sessionKey, 0, payload, 0, 32);
            Array.Copy(iv, 0, payload, 32, 16);
            Array.Copy(macKey, 0, payload, 48, 32);
            ulong seq = _sendSeq++;
            return SessionCrypto.WrapBlob(kuznechik, aesKey, hmacKey, seq, SessionContentType.Control, payload);
        }

        private bool TryUnprotectVideoSession(byte[] blob, out byte[] sessionKey, out byte[] iv, out byte[] macKey)
        {
            sessionKey = null;
            iv = null;
            macKey = null;
            if (blob == null || kuznechik == null || aesKey == null || hmacKey == null)
                return false;

            if (!SessionCrypto.OpenBlob(kuznechik, aesKey, hmacKey, _controlReplay, SessionContentType.Control, blob, out byte[] plain))
                return false;
            if (plain == null || plain.Length != 80)
                return false;

            sessionKey = new byte[32];
            iv = new byte[16];
            macKey = new byte[32];
            Array.Copy(plain, 0, sessionKey, 0, 32);
            Array.Copy(plain, 32, iv, 0, 16);
            Array.Copy(plain, 48, macKey, 0, 32);
            return true;
        }

        private void AttachVideoRelay()
        {
            _videoCall?.UseServerRelay(packet => SendVideoTunnel(VideoTunnelFrame, packet));
        }

        private void SendVideoKeysRoute(byte[] protectedBlob)
        {
            if (!_videoViaServer && _directPeer?.IsConnected == true)
            {
                _directPeer.SendVideoKeys(protectedBlob);
                return;
            }

            SendVideoTunnel(VideoTunnelKeys, protectedBlob);
        }

        private void SendVideoInviteRoute(string host, int port)
        {
            if (!_videoViaServer && _directPeer?.IsConnected == true)
            {
                _directPeer.SendVideoInvite(host, port);
                return;
            }

            SendVideoTunnel(VideoTunnelInvite, Array.Empty<byte>());
        }

        private void SendVideoAcceptRoute(bool accept, string host, int port)
        {
            if (!_videoViaServer && _directPeer?.IsConnected == true)
            {
                _directPeer.SendVideoAccept(accept, host, port);
                return;
            }

            SendVideoTunnel(VideoTunnelAccept, new[] { (byte)(accept ? 1 : 0) });
        }

        private void SendVideoTunnel(byte kind, byte[] payload)
        {
            if (!CanTalkToServer)
                return;

            payload = payload ?? Array.Empty<byte>();
            var packet = new byte[2 + payload.Length];
            packet[0] = VideoTunnelMagic;
            packet[1] = kind;
            if (payload.Length > 0)
                Array.Copy(payload, 0, packet, 2, payload.Length);

            if (kind == VideoTunnelFrame)
            {
                Volatile.Write(ref _latestVideoFrame, packet);
                _ = PumpVideoTunnelAsync();
                return;
            }

            lock (_videoQueueLock)
                _videoControlQueue.Enqueue(packet);
            _ = PumpVideoTunnelAsync();
        }

        private async Task PumpVideoTunnelAsync()
        {
            if (Interlocked.Exchange(ref _videoPumping, 1) == 1)
                return;

            try
            {
                while (CanTalkToServer)
                {
                    byte[] next = null;
                    lock (_videoQueueLock)
                    {
                        if (_videoControlQueue.Count > 0)
                            next = _videoControlQueue.Dequeue();
                    }

                    if (next == null)
                        next = Interlocked.Exchange(ref _latestVideoFrame, null);
                    if (next == null)
                        return;

                    try
                    {
                        await client.RelayVoiceAsync(ID, next).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                            NotifyTransportStatus("Видео: сервер не переслал данные — " + ex.Message)));
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _videoPumping, 0);
                bool more;
                lock (_videoQueueLock)
                    more = _videoControlQueue.Count > 0;
                if (more || Volatile.Read(ref _latestVideoFrame) != null)
                    _ = PumpVideoTunnelAsync();
            }
        }

        private void HandleVideoTunnel(int fromUserId, byte[] packet)
        {
            if (!IsVideoPeer(fromUserId) || packet == null || packet.Length < 2 || packet[0] != VideoTunnelMagic)
                return;

            _videoViaServer = true;
            byte kind = packet[1];
            if (kind == VideoTunnelKeys)
            {
                var blob = new byte[packet.Length - 2];
                Array.Copy(packet, 2, blob, 0, blob.Length);
                OnDirectVideoKeys(blob);
                return;
            }

            if (kind == VideoTunnelInvite)
            {
                OnDirectVideoInvite(string.Empty, 0);
                return;
            }

            if (kind == VideoTunnelAccept)
            {
                bool accept = packet.Length > 2 && packet[2] != 0;
                OnDirectVideoAccept(accept, string.Empty, 0);
                return;
            }

            if (kind == VideoTunnelFrame)
            {
                var frame = new byte[packet.Length - 2];
                Array.Copy(packet, 2, frame, 0, frame.Length);
                _videoCall?.IngestPacket(frame);
            }
        }

        public void ReceiveVideoKeys(int fromUserId, byte[] blob)
        {
            if (!IsVideoPeer(fromUserId))
                return;

            _videoViaServer = true;
            OnDirectVideoKeys(blob);
        }

        public void ReceiveVideoInvite(int fromUserId, string host, int port)
        {
            if (!IsVideoPeer(fromUserId))
                return;

            _videoViaServer = true;
            OnDirectVideoInvite(host, port);
        }

        public void ReceiveVideoAccept(int fromUserId, bool accept, string host, int port)
        {
            if (!IsVideoPeer(fromUserId))
                return;

            OnDirectVideoAccept(accept, host, port);
        }

        public void ReceiveVideo(int fromUserId, byte[] packet)
        {
            if (!IsVideoPeer(fromUserId))
                return;

            _videoCall?.IngestPacket(packet);
        }

        private bool IsVideoPeer(int fromUserId)
        {
            return _peerId < 0 || fromUserId == _peerId;
        }

        private int GetVideoPortFromFile()
        {
            try
            {
                if (File.Exists(VideoPortFile))
                {
                    string content = File.ReadAllText(VideoPortFile).Trim();
                    if (int.TryParse(content, out int port) && port >= VideoPortMin && port <= VideoPortMax)
                    {
                        int nextPort = port >= VideoPortMax ? VideoPortMin : port + 1;
                        File.WriteAllText(VideoPortFile, nextPort.ToString());
                        return port;
                    }
                }

                int newPort = new Random().Next(VideoPortMin, VideoPortMax);
                File.WriteAllText(VideoPortFile, (newPort + 1).ToString());
                return newPort;
            }
            catch
            {
                return new Random().Next(VideoPortMin, VideoPortMax);
            }
        }

        private int GetDirectPortFromFile()
        {
            try
            {
                if (File.Exists(DirectPortFile))
                {
                    string content = File.ReadAllText(DirectPortFile).Trim();
                    if (int.TryParse(content, out int port) && port >= DirectPortMin && port <= DirectPortMax)
                    {
                        int nextPort = port >= DirectPortMax ? DirectPortMin : port + 1;
                        File.WriteAllText(DirectPortFile, nextPort.ToString());
                        return port;
                    }
                }

                int newPort = new Random().Next(DirectPortMin, DirectPortMax);
                File.WriteAllText(DirectPortFile, (newPort + 1).ToString());
                return newPort;
            }
            catch
            {
                return new Random().Next(DirectPortMin, DirectPortMax);
            }
        }

        private int GetPortFromFile()
        {
            try
            {
                if (File.Exists(PortFile))
                {
                    string content = File.ReadAllText(PortFile).Trim();
                    if (int.TryParse(content, out int port) && port >= VoicePortMin && port <= VoicePortMax)
                    {
                        int nextPort = port >= VoicePortMax ? VoicePortMin : port + 1;
                        File.WriteAllText(PortFile, nextPort.ToString());
                        return port;
                    }
                }

                int newPort = new Random().Next(VoicePortMin, VoicePortMax);
                File.WriteAllText(PortFile, (newPort + 1).ToString());
                return newPort;
            }
            catch
            {
                return new Random().Next(VoicePortMin, VoicePortMax);
            }
        }

        public void ReceiveVoice(int fromUserId, byte[] voiceData)
        {
            if (voiceData != null && voiceData.Length >= 2 && voiceData[0] == VideoTunnelMagic)
            {
                byte[] copy = new byte[voiceData.Length];
                Array.Copy(voiceData, copy, voiceData.Length);
                Dispatcher.BeginInvoke(new Action(() => HandleVideoTunnel(fromUserId, copy)));
                return;
            }

            _voiceCall?.ReceiveVoice(voiceData);
        }

        private async Task GenerateVoiceKeysAsync()
        {
            _voiceSessionKey = new byte[32];
            _voiceIV = new byte[16];

            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(_voiceSessionKey);
                rng.GetBytes(_voiceIV);
            }

            await SendVoiceKeysRouteAsync(ProtectVoiceKeys(_voiceSessionKey, _voiceIV), Array.Empty<byte>());
        }

        public void ReceiveVoiceKeys(int fromUserId, byte[] sessionKey, byte[] iv)
        {
            if (!TryUnprotectVoiceKeys(sessionKey, out byte[] key, out byte[] voiceIv))
            {
                _viewModel.AddSystemMessage("Не удалось принять ключи голоса");
                return;
            }

            _voiceSessionKey = key;
            _voiceIV = voiceIv;
            ApplyVoiceKeysIfReady();
            if (_isInCall)
                _voiceCall?.BeginLocalAudio();
        }

        private SimpleVoiceCall CreateVoiceCall(bool microphoneEnabled)
        {
            var call = new SimpleVoiceCall(_directP2PActive ? null : client, ID);
            call.SetMicrophoneEnabled(microphoneEnabled);
            call.SetEncryptionEnabled(true);
            call.OnStatusChanged += msg => Dispatcher.BeginInvoke(new Action(() => NotifyTransportStatus(msg)));
            call.OnVolumeChanged += level =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    MyGlowBorder.Opacity = level > 0.012f && !_isMuted ? 1 : 0;
                    if (!_isMuted)
                        SetMyVoiceStatus(null);
                }));
            };
            call.OnPeerVolumeChanged += level =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_callRinging)
                        return;

                    PeerGlowBorder.Opacity = level > 0.012f ? 1 : 0;
                }));
            };
            call.PeerSelfMutedChanged += muted =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    PeerSelfMutedBadge.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
                }));
            };
            return call;
        }

        private void ApplyVoiceKeysIfReady()
        {
            if (_voiceCall == null || _voiceSessionKey == null || _voiceIV == null)
                return;

            _voiceCall.SetEncryptionKey(_voiceSessionKey, _voiceIV);
        }
    }
}
