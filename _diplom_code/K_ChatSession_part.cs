using ChatClient;
using ChatClient.Protocol_Signal;
using ChatClient.ProtocolSignal;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ChatCore
{
    public enum ChatPhase
    {
        Offline,
        Ready,
        Searching,
        InChat,
        PeerLeft
    }

    public sealed class ChatLine
    {
        public string Text { get; init; }
        public bool IsOwn { get; init; }
        public bool IsSystem { get; init; }
    }

    public sealed class ChatSession : IAsyncDisposable
    {
        private readonly PortableEcdh _ecdh = new PortableEcdh();
        private readonly GostSignature _signature = IdentityStore.LoadOrCreate();
        private ChatHubClient _hub;
        private DirectPeerLink _direct;
        private CancellationTokenSource _directCts;
        private Kuznechik _cipher;
        private byte[] _sharedSecret;
        private byte[] _aesKey;
        private byte[] _hmacKey;
        private byte[] _peerEph;
        private byte[] _peerIdentity;
        private SessionEstablishment _session;
        private bool _sessionReady;
        private ulong _sendSeq;
        private readonly ReplayWindow _chatReplay = new ReplayWindow();
        private readonly ReplayWindow _controlReplay = new ReplayWindow();
        private int _userId = -1;
        private int _peerId = -1;
        private string _pendingHost;
        private int _pendingPort;
        private bool _connectInProgress;
        private bool _directAnnounced;
        private int _listenPort;
        private string _hubUrl = string.Empty;

        public bool CanSend { get; private set; }
        public string Status { get; private set; } = "Не подключено";
        public ChatPhase Phase { get; private set; } = ChatPhase.Offline;
        public bool HasCipher => _cipher != null && _aesKey != null;
        public bool IsDirectConnected => _direct?.IsConnected == true;
        public bool CanRelay => _hub?.IsConnected == true && _userId >= 0;
        public string LocalAddress => AdvertiseAddress();

        public event Action<string> StatusChanged;
        public event Action<ChatLine> LineAdded;
        public event Action PhaseChanged;
        public event Action<string, int> IncomingCall;
        public event Action<bool, string, int> CallAnswered;
        public event Action CallEnded;
        public event Action<byte[], byte[]> VoiceKeysReceived;
        public event Action<byte[]> VoicePacketReceived;
        public event Action<string, int> VideoInvited;
        public event Action<bool, string, int> VideoAccepted;
        public event Action<byte[]> VideoKeysArrived;
        public event Action<byte[]> VideoRelayKeys;
        public event Action VideoRelayInvite;
        public event Action<bool> VideoRelayAccept;
        public event Action<byte[]> VideoRelayFrame;
        public event Action<bool> DirectStateChanged;

        private readonly Queue<byte[]> _videoControlQueue = new Queue<byte[]>();
        private readonly object _videoQueueLock = new object();
        private byte[] _latestVideoFrame;
        private int _videoPumping;
        private const byte VideoTunnelMagic = 0x71;
        private const byte VideoTunnelKeys = 1;
        private const byte VideoTunnelInvite = 2;
        private const byte VideoTunnelAccept = 3;
        private const byte VideoTunnelFrame = 4;

        public async Task ConnectAsync(string hubUrl)
        {
            await DisposeHubAsync();
            _hubUrl = hubUrl ?? string.Empty;
            _hub = new ChatHubClient(hubUrl);
            _hub.GetConnectionAndPublicKey += OnPeerKeys;
            _hub.CompareHMAC += OnCompareHmac;
            _hub.SessionConfirm += OnSessionConfirm;
            _hub.LeftChat += OnPeerLeft;
            _hub.MessageNotification += text => Add(new ChatLine { Text = text, IsSystem = true });
            _hub.MessageCallBackSigned += OnSignedMessage;
            _hub.EstablishDirectLink += (host, port) =>
            {
                _pendingHost = host;
                _pendingPort = port;
                _ = ConnectDirectAsync();
            };
            _hub.IncomingCall += (_, ip, port) => IncomingCall?.Invoke(ip, port);
            _hub.CallAnswered += (_, accept, ip, port) => CallAnswered?.Invoke(accept, ip, port);
            _hub.CallEnded += _ => CallEnded?.Invoke();
            _hub.ReceiveVoice += (_, data) =>
            {
                if (TryDispatchVideoTunnel(data))
                    return;
                VoicePacketReceived?.Invoke(data);
            };
            _hub.ReceiveVoiceKeys += (_, key, iv) => VoiceKeysReceived?.Invoke(key, iv);

            await _hub.StartAsync();
            _userId = await _hub.CreateUserAsync(_ecdh.PublicBlob, _signature.GetPublicKey());
            SetPhase(ChatPhase.Ready);
            SetStatus("Готов к поиску");
        }

        public async Task CancelSearchAsync()
        {
            if (_hub != null && _userId >= 0)
                await _hub.RemoveUserSearchAsync(_userId);

            SetPhase(ChatPhase.Ready);
            SetStatus("Готов к поиску");
        }

        public async Task FindAsync()
        {
            if (_hub == null || _userId < 0)
                return;

            CanSend = false;
            SetPhase(ChatPhase.Searching);
            SetStatus("Ищем собеседника…");
            await _hub.ConnectAsync(_userId);
        }

        public async Task LeaveAsync()
        {
            CanSend = false;
            try
            {
                if (_hub != null && _userId >= 0)
                    await _hub.DisconnectAsync(_userId);
            }
            catch
            {
            }

            TearDownDirect();
            ResetCrypto();
            _peerId = -1;
            SetPhase(ChatPhase.Ready);
            SetStatus("Готов к поиску");
        }

        public async Task SendAsync(string text)
        {
            if (!CanSend || _cipher == null || string.IsNullOrWhiteSpace(text))
                return;

            byte[] plain = Encoding.UTF8.GetBytes(text.Trim());
            byte[] signature = _signature.Sign(plain);
            ulong seq = _sendSeq++;
            byte[] body = SessionCrypto.Protect(_cipher, _aesKey, _hmacKey, seq, SessionContentType.Chat, plain, out byte[] hmac);

            if (_direct?.IsConnected == true)
                _direct.SendSignedMessage(hmac, body, signature);
            else if (_hub != null)
                await _hub.SendSignedMessageAsync(hmac, body, signature, _userId);

            Add(new ChatLine { Text = text.Trim(), IsOwn = true });
        }

        public async ValueTask DisposeAsync()
        {
            await LeaveAsync();
            await DisposeHubAsync();
        }

        private void OnPeerKeys(byte[] publicKey, byte[] signPublicKey)
        {
            if (publicKey == null || signPublicKey == null)
            {
                SetStatus("Ищем собеседника…");
                return;
            }

            ResetCrypto();
            _peerEph = publicKey;
            _peerIdentity = signPublicKey;
            _signature.SetPeerKey(signPublicKey);
            _session = new SessionEstablishment();
            byte[] offer = _session.CreateOffer(
                _signature,
                _signature.GetPublicKey(),
                _ecdh.PublicBlob,
                signPublicKey,
                publicKey);
            _ = _hub.SendHashProtocolAsync(_session.Handshake.OwnUkm, offer, _userId);
        }

        private async void OnCompareHmac(byte[] key, byte[] hmac)
        {
            bool keysReady = false;
            try
            {
                keysReady = _session != null
                    && _peerEph != null
                    && _peerIdentity != null
                    && _session.AcceptAndDerive(
                        _signature,
                        _signature.GetPublicKey(),
                        _ecdh.PublicBlob,
                        _peerIdentity,
                        _peerEph,
                        key,
                        hmac,
                        (eph, ukm) => _ecdh.AgreeVko512(eph, ukm));
            }
            catch
            {
                keysReady = false;
            }

            SessionEstablishment attempt = _session;
            if (!keysReady || _hub == null)
            {
                if (_hub != null)
                    await _hub.SendSessionConfirmAsync(Array.Empty<byte>(), _userId);
                if (ReferenceEquals(_session, attempt))
                    FailHandshake();
                return;
            }

            SessionEstablishment session = _session;
            try
            {
                await _hub.SendSessionConfirmAsync(session.CreateConfirmation(), _userId);
            }
            catch
            {
                FailHandshake();
                return;
            }

            if (!ReferenceEquals(_session, session))
                return;
            if (session.ConsiderPending(out bool established, out int peerId))
                FinishHandshake(established, peerId);
        }

        private void OnSessionConfirm(byte[] tag, int peerId)
        {
            if (_session == null || _sessionReady)
                return;
            if (!_session.ConsiderConfirmation(tag, peerId, out bool established))
                return;

            FinishHandshake(established, peerId);
        }

        private void FinishHandshake(bool established, int peerId)
        {
            if (_sessionReady)
                return;
            if (!established || _session == null || _session.MacKey == null)
            {
                FailHandshake();
                return;
            }

            _sessionReady = true;
            _sharedSecret = _session.SharedSecret;
            _aesKey = _session.EncryptionKey;
            _hmacKey = _session.MacKey;
            _cipher = new Kuznechik();
            _sendSeq = 0;
            _chatReplay.Reset();
            _controlReplay.Reset();
            _peerId = peerId;
            CanSend = true;
            SetPhase(ChatPhase.InChat);
            SetStatus("Собеседник на связи");
            Add(new ChatLine { Text = "Защищённый канал установлен (VKO / Р 50.1.113—2016).", IsSystem = true });
            Add(new ChatLine { Text = _session.Handshake.TrustText(), IsSystem = true });
            _ = BeginDirectAsync();
        }

        private void FailHandshake()
        {
            if (_sessionReady)
                return;

            CanSend = false;
            ResetCrypto();
            SetPhase(ChatPhase.Ready);
            SetStatus("Не удалось установить защищённый канал");
        }

        private void OnSignedMessage(byte[] hmac, string caption, byte[] bytes, byte[] signature)
        {
            if (!_sessionReady || _cipher == null || hmac == null || bytes == null)
                return;

            if (!SessionCrypto.Open(_cipher, _aesKey, _hmacKey, _chatReplay, SessionContentType.Chat, bytes, hmac, out byte[] plain, out _))
            {
                Add(new ChatLine { Text = "Поддельное или повторённое сообщение", IsSystem = true });
                return;
            }

            bool valid = _signature.Verify(plain, signature);
            string text = Encoding.UTF8.GetString(plain);
            if (!valid)
                text = "Подпись не сошлась: " + text;

            Add(new ChatLine { Text = text, IsOwn = false });
        }

        private void OnPeerLeft()
        {
            CanSend = false;
            TearDownDirect();
            CallEnded?.Invoke();
            SetPhase(ChatPhase.PeerLeft);
            SetStatus("Собеседник отключился");
            Add(new ChatLine { Text = "Собеседник покинул чат.", IsSystem = true });
        }

        private async Task BeginDirectAsync()
        {
            TearDownDirect();
            _direct = new DirectPeerLink();
            _direct.SignedMessageReceived += (hmac, bytes, signature) => OnSignedMessage(hmac, string.Empty, bytes, signature);
            AttachCall(_direct);
            _directCts = new CancellationTokenSource();
            string advertise = AdvertiseAddress();

            if (_userId < _peerId)
            {
                _listenPort = FreePort();
                _direct.StartListening(_listenPort, advertise == "127.0.0.1");
                await _hub.RegisterDirectEndpointAsync(_userId, advertise, _listenPort);
                await _hub.RefreshDirectLinkAsync(_userId);
                try
